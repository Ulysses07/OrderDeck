using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.Shared.Sales;
using Xunit;
using Item = OrderDeck.LicenseServer.Tests.Controllers.Licenses.OrderSyncV2Tests.Item;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;
using LinkItem = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesBackfillTests.LinkItem;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// G29: iade kaydı (<c>POST /api/panel/returns</c>) ve kaybolan sonucun okunması (<c>GET /api/panel/returns/{batchId}</c>)
/// gerçek HTTP ve gerçek SQL Server üzerinde (iade planı 2026-12-16; değişim v1 = iade + not). Kesişen paketlerde yalnız
/// biri kazanır, aynı paketin ikinci kaydı 409'dur, GET kayıt anındaki değerleri yazmadan döner. Doğrudan POST liste
/// kuralını yeniden uygular; iptal ve iade tek ekonomik sonuç verir; yedeğin ürün bağı doğrulanmadan hasar kaydı
/// kesinleşmez; sayım sürümü iade, iptal ve fireyle değişir, not kapanışıyla değişmez.
///
/// <para>Neden gerçek SQL Server: lisans, kargo ve ürün yapısı kilitleri (<c>sp_getapplock</c>), koşullu sipariş
/// güncellemesi, benzersizlik ve işlemin bütünüyle geri alınması InMemory'de görünmez. Yarışlar kayıttan hemen önce
/// koşan kancayla ya da iki eşzamanlı istekle kurulur. Sayılar ayrı bağlamdan okunur. Örnek ürün 1000 ₺, dönüş ücreti
/// 150 ₺, hedef bedende 5 adet. Kişisel veri yok: müşteri, eleman ve kimlikler koşumda üretilir.</para>
/// Canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelReturnsConcurrencyTests(SqlServerContainerFixture sql) : IAsyncLifetime
{
    private const decimal Price = 1000m;
    private const decimal Fee = 150m;
    private const string TargetSize = "L";
    private const string ReturnsPath = "/api/panel/returns";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private RaceFactory _factory = null!;
    private string _connection = null!;

    public async Task InitializeAsync()
    {
        _connection = await sql.CreateDatabaseAsync();
        _factory = new RaceFactory(_connection);
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer()
            .Should().BeTrue("kilitler, koşullu güncelleme ve geri alma gerçek SQL Server ister");
    }

    public Task DisposeAsync()
    {
        _factory.Saves.Disarm();
        return _factory.DisposeAsync().AsTask();
    }

    // ── Tekillik ──────────────────────────────────────────────────────────────

    /// <summary>
    /// İki bağımsız istemci ortak bir satır içeren iki ayrı paket gönderir: bir başarı, bir 409. Tek iade alacağı, tek
    /// not, hedefte sıfır hareket, tek mesaj; kaybedenin özgün satırında sıfır etki. Önce kayıttan hemen önce başlayan
    /// ikinci istekle (kilit sırası belirli), sonra iki eşzamanlı istekle.
    /// </summary>
    [Fact]
    public async Task KesisenPaketler_TekKazanan()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var targetMoves = await MovementCountAsync(s, s.Target);

        // Kazanan kaydını yazmak üzereyken kesişen paket başlar.
        var (x, shared, y) = (await SaleAsync(s), await SaleAsync(s), await SaleAsync(s));
        var first = Request(s, Line(x, "Refund"), Line(shared, "Exchange", target: s.Target));
        var second = Request(s, Line(shared, "Exchange", target: s.Target), Line(y, "Refund"));
        Task<HttpResponseMessage>? late = null;
        _factory.Saves.Arm(db => db.ChangeTracker.Entries<ReturnBatch>().Any(e => e.State == EntityState.Added),
            () =>
            {
                late = PostAsync(s.Kit.Client, second);
                return Task.CompletedTask;
            });
        using (var won = await PostAsync(s.Kit.Client, first))
            await ExpectOkAsync(won);
        late.Should().NotBeNull("kanca kesişen paketi kazananın kaydından önce başlatmalı");
        using (var lost = await late!)
            await ExpectConflictAsync(lost, null);
        await SingleWinnerAsync(s, winner: first, loserOwn: y, targetMoves, credits: 1, notes: 1);

        // İki eşzamanlı istek: yine tek kazanan.
        var (x2, shared2, y2) = (await SaleAsync(s), await SaleAsync(s), await SaleAsync(s));
        var a = Request(s, Line(x2, "Refund"), Line(shared2, "Exchange", target: s.Target));
        var b = Request(s, Line(shared2, "Exchange", target: s.Target), Line(y2, "Refund"));
        var responses = await Task.WhenAll(PostAsync(s.Kit.Client, a), PostAsync(s.Kit.Client, b));
        responses.Select(r => r.StatusCode).Should().BeEquivalentTo(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict },
            string.Join(" | ", await Task.WhenAll(responses.Select(r => r.Content.ReadAsStringAsync()))));
        var aWon = responses[0].StatusCode == HttpStatusCode.OK;
        foreach (var r in responses) r.Dispose();
        await SingleWinnerAsync(s, winner: aWon ? a : b, loserOwn: aWon ? y2 : x2, targetMoves, credits: 2, notes: 2);
        (await QuantityAsync(s, s.Target)).Should().Be(5, "not hedef bedeni stoktan düşmez");
    }

    /// <summary>
    /// Aynı paket kimliğinin aynı ya da farklı gövdeyle ikinci kaydı 409 <c>return-batch-exists</c>; GET kayıt anındaki
    /// sonucu yazmadan verir. Aynı GUID mal kabulünde <c>RequestId</c> olur (tekrarı 200), iade paketinde olmaz (tekrarı
    /// 409); ikisi birbirini etkilemez. Başka lisanstaki aynı kimlikli paket bu kaydı değiştirmez.
    /// </summary>
    [Fact]
    public async Task AyniPaket_Ret_SonucOkunur()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var (a, b, c) = (await SaleAsync(s), await SaleAsync(s), await SaleAsync(s));
        var shared = Guid.NewGuid();

        // Aynı GUID ile önce mal kabulü: RequestId dolu, tekrarı 200.
        var entry = new { productId = s.Product, productVariantId = s.Target, quantity = 2, note = (string?)null, requestId = shared };
        using (var created = await s.Kit.Client.PostAsJsonAsync("/api/panel/stock/entries", entry))
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        var request = Request(s, Line(a, "Refund"), Line(b, "Damaged", refund: true)) with { BatchId = shared };
        var saved = await SaveOkAsync(s.Kit.Client, request);
        saved.StockSummary.Should().Be(new ReturnStockSummary(1, 1, 0));
        saved.Totals.Should().Be(new ReturnTotals(2 * Price, Fee, 2 * Price - Fee));

        var before = await SnapshotAsync(s);
        await ExpectConflictAsync(await PostAsync(s.Kit.Client, request), ReturnService.CodeBatchExists);
        await ExpectConflictAsync(await PostAsync(s.Kit.Client, Request(s, Line(c, "Refund")) with { BatchId = shared }),
            ReturnService.CodeBatchExists);
        using (var again = await s.Kit.Client.PostAsJsonAsync("/api/panel/stock/entries", entry))
            again.StatusCode.Should().Be(HttpStatusCode.OK, "mal kabulünün tekrarı");
        (await ResultAsync(s.Kit.Client, shared)).Should().BeEquivalentTo(saved);
        (await ResultAsync(s.Kit.Client, shared)).Should().BeEquivalentTo(saved, "GET yazmaz, tekrar aynı");
        (await SnapshotAsync(s)).Should().BeEquivalentTo(before, "ikinci kayıt, mal kabulü tekrarı ve GET yazmaz");
        (await s.Kit.OrderAsync(c.Id)).ReturnBatchId.Should().BeNull();

        var requestIds = await s.Kit.ReadDbAsync(db => db.StockMovements.AsNoTracking()
            .Where(m => m.LicenseId == s.Kit.LicenseId && m.RequestId == shared).Select(m => m.Reason).ToListAsync());
        requestIds.Should().Equal(StockMovementReason.Entry);
        (await s.Kit.ReadDbAsync(db => db.StockMovements.CountAsync(m =>
                m.LicenseId == s.Kit.LicenseId && m.OrderId != null && (m.OrderId == a.Id || m.OrderId == b.Id)
                && m.RequestId != null)))
            .Should().Be(0, "iade hareketinde RequestId yok");

        // Başka lisans: B'nin elemanı aynı kimlikle kendi paketini kaydeder; A'nın sonucu değişmez.
        var other = await SeedAsync(SalesSyncMode.Off, await s.Kit.SecondLicenseAsync(SalesSyncMode.Off));
        var foreign = await SaleAsync(other);
        using var member = await OperatorAsync(other.Kit.LicenseId, PanelSection.Returns);
        var foreignResult = await SaveOkAsync(member, Request(other, Line(foreign, "Refund")) with { BatchId = shared });
        foreignResult.BatchId.Should().Be(shared);
        (await ResultAsync(s.Kit.Client, shared)).Should().BeEquivalentTo(saved, "başka lisansın paketi etkilemez");
        (await ResultAsync(member, shared)).Should().BeEquivalentTo(foreignResult);
    }

    [Fact]
    public async Task Kopya_KayipYanit_BosListedenAyniPaket()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var copy = Guid.NewGuid();
        await s.Kit.SeedProjectionAsync(copy, mergedInto: s.Customer);
        var sold = await SaleAsync(s);
        var client = s.Kit.Client;
        async Task<JsonElement> Options(Guid id) =>
            await client.GetFromJsonAsync<JsonElement>($"{ReturnsPath}/customers/{id}/orders");

        var initial = await Options(copy);
        var original = initial.GetProperty("customerId").GetGuid();
        original.Should().Be(s.Customer);
        initial.GetProperty("orders").EnumerateArray().Single().GetProperty("orderId").GetGuid().Should().Be(sold.Id);
        var request = Request(s, Line(sold, "Refund")) with { CustomerId = original };
        HttpStatusCode? first = null;
        _factory.Saves.Arm(db => db.ChangeTracker.Entries<ReturnBatch>().Any(e => e.State == EntityState.Added),
            async () =>
            {
                using var early = await client.GetAsync($"{ReturnsPath}/{request.BatchId}");
                first = early.StatusCode;
            });
        // Yanıt gövdesi kayboldu. İlk sorgu kayıt kesinleşmeden, ikincisi aramadan dönüşte.
        using (var response = await PostAsync(client, request))
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        first.Should().Be(HttpStatusCode.NotFound);
        var username = await s.Kit.ReadDbAsync(db => db.WpfCustomerProjections
            .Where(p => p.Id == original).Select(p => p.Username).SingleAsync());
        using var search = await client.PostAsJsonAsync($"{ReturnsPath}/search", new { query = username });
        var found = (await search.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Single();
        var empty = await Options(found.GetProperty("customerId").GetGuid());
        empty.GetProperty("orders").GetArrayLength().Should().Be(0);
        empty.GetProperty("customerId").GetGuid().Should().Be(original);
        var result = await ResultAsync(client, request.BatchId);
        result.BatchId.Should().Be(request.BatchId);
        result.Totals.Credit.Should().Be(Price - Fee);
        result.Message.Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// Kayıt anında sabitlenen metin iki son karardan sonra da aynıdır: “Gönderildi” ve “İptal” notu kapatır, GET aynı
    /// metni, durumu, tutarları, özeti ve not kimliklerini verir. Kapatma ve tekrarı alacak, defter ya da mesaj yazmaz.
    /// </summary>
    [Fact]
    public async Task Kopya_KayitMetni_Degismez()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        foreach (var decision in new[] { "Dispatched", "Cancelled" })
        {
            var sold = await SaleAsync(s);
            var saved = await SaveOkAsync(s.Kit.Client, Request(s, Line(sold, "Exchange", target: s.Target)));
            saved.Message.Should().NotBeNullOrEmpty();
            saved.MessageStatus.Should().Be("CopyOnly", "lisansın hattı yok");
            var note = saved.ExchangeNoteIds.Should().ContainSingle().Subject;

            var before = await SnapshotAsync(s);
            for (var round = 0; round < 2; round++)
            {
                using var closed = await s.Kit.Client.PostAsJsonAsync(
                    $"{ReturnsPath}/pending-exchanges/{note}/close", new { status = decision });
                closed.StatusCode.Should().Be(HttpStatusCode.NoContent, await closed.Content.ReadAsStringAsync());
                (await ResultAsync(s.Kit.Client, saved.BatchId)).Should().BeEquivalentTo(saved, $"{decision} sonrası");
            }
            var after = await SnapshotAsync(s);
            after.Should().BeEquivalentTo(before, o => o.Excluding(x => x.OpenNotes), "kapatma yalnız notu kapatır");
            after.OpenNotes.Should().Be(before.OpenNotes - 1);
        }
    }

    // ── Doğrudan POST ─────────────────────────────────────────────────────────

    /// <summary>
    /// Liste kuralı kayıtta yeniden uygulanır: ücret, geçici yedek, kargo öncesi iptal, yanlış dosya, işlenmiş satır ve
    /// başka müşterinin siparişi, geçerli satırla karışık gönderildiğinde stok, bakiye, not, paket ve mesajın hiçbiri
    /// yazılmaz. Aynı varyant, başka ürün, pasif ya da eksik hedef reddedilir. Uygun satış Mod On, Mod Off ve
    /// devredilmemiş yayında iade, değişim ve iki hasar yanıtıyla kaydedilir.
    /// </summary>
    [Fact]
    public async Task DogrudanPost_Uygunluk()
    {
        foreach (var mode in new[] { SalesSyncMode.On, SalesSyncMode.Off })
        {
            var s = await SeedAsync(mode);
            var valid = await SaleAsync(s);
            var processed = await SaleAsync(s);
            await SaveOkAsync(s.Kit.Client, Request(s, Line(processed, "Refund")));
            processed = await s.Kit.OrderAsync(processed.Id);
            var pending = await s.Kit.SeedShipmentAsync(s.Customer.ToString("N"), ShipmentStatus.Pending, 1000m, false);
            var stranger = Guid.NewGuid();
            await s.Kit.SeedProjectionAsync(stranger);

            var refused = new (string Why, Order Order, HttpStatusCode Status, string Title)[]
            {
                ("kargo ücreti", await SaleAsync(s, o => o.IsShippingFee = true, sale: false), HttpStatusCode.Conflict,
                    ReturnService.CodeNotEligible),
                ("geçici yedek", await SaleAsync(s, o =>
                {
                    o.IsBackupPromoted = true;
                    o.IsTentativeBackup = true;
                }, sale: false), HttpStatusCode.Conflict, ReturnService.CodeNotEligible),
                ("kargo öncesi iptal", await SaleAsync(s, Cancelled(StockCancellation.BeforeShipment)),
                    HttpStatusCode.Conflict, ReturnService.CodeNotEligible),
                ("yanlış dosya", await SaleAsync(s, o => o.ShipmentId = pending.Id), HttpStatusCode.Conflict,
                    ReturnService.CodeNotEligible),
                ("işlenmiş satır", processed, HttpStatusCode.Conflict, ReturnService.CodeAlreadyReturned),
                ("başka müşteri", await SaleAsync(s, o => o.CustomerId = stranger.ToString("N")), HttpStatusCode.NotFound,
                    "return-not-found"),
            };
            foreach (var (why, order, status, title) in refused)
                await RefusedAsync(s, Request(s, Line(valid, "Refund"), Line(order, "Refund")), status, title, $"{mode} · {why}");

            // Hedef: aynı varyant, başka ürün, pasif ve var olmayan varyant 409; değişimde eksik hedef 400.
            var (otherProduct, otherVariant) = await s.Kit.SeedVariantAsync();
            otherProduct.Should().NotBe(s.Product);
            var passive = await AddVariantAsync(s, "XL", active: false);
            foreach (var (why, target) in new[]
                     {
                         ("aynı varyant", s.Source), ("başka ürün", otherVariant), ("pasif", passive), ("yok", Guid.NewGuid()),
                     })
                await RefusedAsync(s, Request(s, Line(valid, "Exchange", target: target)), HttpStatusCode.Conflict,
                    ReturnService.CodeTargetUnavailable, $"{mode} · {why}");
            await RefusedAsync(s, Request(s, Line(valid, "Exchange")), HttpStatusCode.BadRequest,
                ReturnService.CodeInvalidRequest, $"{mode} · eksik hedef");

            // Uygun satışlar, devredilmiş ve devredilmemiş yayında: dört tür tek pakette.
            var live = await s.Kit.SeedSessionAsync(Kit.Phase.Live);
            var lines = new[]
            {
                Line(valid, "Refund"),
                Line(await SaleAsync(s, session: live), "Exchange", target: s.Target),
                Line(await SaleAsync(s), "Damaged", refund: true),
                Line(await SaleAsync(s, session: live), "Damaged", refund: false),
            };
            var saved = await SaveOkAsync(s.Kit.Client, Request(s, lines));
            saved.Totals.Should().Be(new ReturnTotals(3 * Price, Fee, 3 * Price - Fee), mode.ToString());
            saved.StockSummary.Should().Be(new ReturnStockSummary(2, 2, 0), mode.ToString());
            saved.ExchangeNoteIds.Should().ContainSingle(mode.ToString());
        }
    }

    // ── Kayıp yanıt ve eski iptal ─────────────────────────────────────────────

    /// <summary>
    /// Alacaksız iki hasar, ayrı paketlerde: başarılı POST'un yanıtı istemciye ulaşmaz, araya başka stok hareketi girer.
    /// Aynı oturumdaki GET kayıt anındaki özeti verir: eski +1 telafili iptalde (−1, 0, 1), telafisiz satışta (0, 1, 0).
    /// Sonraki GET ve reddedilen ikinci POST özeti değiştirmez.
    /// </summary>
    [Fact]
    public async Task AlacaksizHasar_KayipYanit()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        foreach (var (why, order, expected) in new[]
                 {
                     ("eski telafi", await CompensatedAsync(s), new ReturnStockSummary(-1, 0, 1)),
                     ("telafisiz", await SaleAsync(s), new ReturnStockSummary(0, 1, 0)),
                 })
        {
            var request = Request(s, Line(order, "Damaged", refund: false));
            // Yanıt kaybolur: gövde okunmadan bırakılır.
            (await PostAsync(s.Kit.Client, request)).Dispose();
            using (var entry = await s.Kit.Client.PostAsJsonAsync("/api/panel/stock/entries",
                       new { productId = s.Product, productVariantId = s.Source, quantity = 3, note = (string?)null }))
                entry.IsSuccessStatusCode.Should().BeTrue(await entry.Content.ReadAsStringAsync());

            var read = await ResultAsync(s.Kit.Client, request.BatchId);
            read.StockSummary.Should().Be(expected, why);
            read.Totals.Credit.Should().Be(0m, why);
            read.ExchangeNoteIds.Should().BeEmpty(why);
            var stored = await StoredBatchAsync(s, request.BatchId);
            new ReturnStockSummary(stored.StockDelta, stored.WasteZeroCount, stored.WasteMinusOneCount).Should().Be(expected);

            await ExpectConflictAsync(await PostAsync(s.Kit.Client, request), ReturnService.CodeBatchExists);
            (await ResultAsync(s.Kit.Client, request.BatchId)).Should().BeEquivalentTo(read, $"{why}: sonraki GET");
        }
    }

    /// <summary>
    /// Damga öncesi kargolu iptal: −1 Sale ve eski kuraldaki +1 CancelReturn (sınıf boş). Etkinleştirdikten sonra iki
    /// ayrı siparişte Hasarlı için Evet ve Hayır: alacak 0 ₺, tek −1 Waste, net −1, üç hareket, sıfır bildirim, iptal
    /// alanları aynı. Aynı paket ve aynı satırla farklı paket 409; iki senkron turunda hareket sayısı üç kalır. Kontrol:
    /// telafisiz eski iptalde (net −1) yalnız 0 Waste. GET özetleri (−1, 0, 1) ve (0, 1, 0) değişmez.
    /// </summary>
    [Fact]
    public async Task EskiIptal_Hasar_IkiYanit_TekFire()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        await SetStampAsync(s, null);
        var yes = await CompensatedAsync(s);
        var no = await CompensatedAsync(s);
        var control = await SaleAsync(s, Cancelled(null));
        await SetStampAsync(s, DateTimeOffset.UtcNow.AddMinutes(-1));

        foreach (var (why, order, refund, expected, moves) in new[]
                 {
                     ("Evet", yes, true, new ReturnStockSummary(-1, 0, 1), 3),
                     ("Hayır", no, false, new ReturnStockSummary(-1, 0, 1), 3),
                     ("telafisiz", control, false, new ReturnStockSummary(0, 1, 0), 2),
                 })
        {
            var request = Request(s, Line(order, "Damaged", refund: refund));
            var saved = await SaveOkAsync(s.Kit.Client, request);
            saved.StockSummary.Should().Be(expected, why);
            saved.Totals.Credit.Should().Be(0m, why);
            saved.ExchangeNoteIds.Should().BeEmpty(why);
            saved.Message.Should().BeNull(why);
            saved.MessageStatus.Should().BeNull(why);

            var row = await s.Kit.OrderAsync(order.Id);
            (row.CancelledAt, row.CancelReason, row.StockCancellation)
                .Should().Be((order.CancelledAt, order.CancelReason, order.StockCancellation), why);
            var movements = await s.Kit.MovementsAsync(order.Id);
            movements.Should().HaveCount(moves, why);
            movements.Sum(m => m.Quantity).Should().Be(-1, $"{why}: net −1");
            movements.Where(m => m.Reason == StockMovementReason.Waste).Should().ContainSingle(why)
                .Which.Quantity.Should().Be(expected.WasteMinusOneCount == 1 ? -1 : 0, why);

            // Aynı paket ve aynı satırla farklı paket 409; iki senkron turu hareketi değiştirmez.
            await ExpectConflictAsync(await PostAsync(s.Kit.Client, request), ReturnService.CodeBatchExists);
            await ExpectConflictAsync(await PostAsync(s.Kit.Client,
                Request(s, Line(row, "Damaged", refund: refund))), ReturnService.CodeAlreadyReturned);
            for (var round = 0; round < 2; round++)
            {
                using var push = await s.Kit.SendToAsync($"/api/v1/licenses/{s.Kit.LicenseId}/orders/sync",
                    new { orders = new[] { ItemOf(row) }, catalogAware = true });
                push.StatusCode.Should().Be(HttpStatusCode.OK, await push.Content.ReadAsStringAsync());
                (await s.Kit.MovementsAsync(order.Id)).Should().HaveCount(moves, $"{why}: senkron turu {round}");
            }
            (await ResultAsync(s.Kit.Client, request.BatchId)).Should().BeEquivalentTo(saved, why);
        }
        (await BatchMessagesAsync(s)).Should().Be(0, "iptal nedeniyle alacaksız teslimde bildirim yok");
        (await TransactionsAsync(s)).Should().BeEmpty();
    }

    // ── Uçtan uca not ─────────────────────────────────────────────────────────

    /// <summary>
    /// Gerçek POST'tan başlayan değişim notu, Mod Off'ta ve Mod On'dan Off'a geçişte: 5 adetlik hedefe not açılır (5 ve
    /// açık 1). Satışsız “İptal” ile 5 ve 0. Yeni notta olağan satışla 4 ve 1, “Gönderildi” ile 4 ve 0. Kapatma ve
    /// tekrarları +850 ₺ alacağı, defteri ve mesajı değiştirmez.
    /// </summary>
    [Fact]
    public async Task IkiKip_NotSatisElleKapat_UctanUca()
    {
        foreach (var mode in new[] { SalesSyncMode.Off, SalesSyncMode.On })
        {
            var s = await SeedAsync(mode);
            var because = mode == SalesSyncMode.Off ? "Mod Off" : "Mod On'dan Off'a";

            // Satışsız İptal.
            var cancelNote = await ExchangeAsync(s, because);
            if (mode == SalesSyncMode.On) await SwitchOffAsync(s);
            await CloseTwiceAsync(s, cancelNote, "Cancelled", target: 5, because);

            // Olağan satış, sonra Gönderildi.
            var dispatchNote = await ExchangeAsync(s, because);
            using (var sale = await s.Kit.SendToAsync($"/api/v1/licenses/{s.Kit.LicenseId}/orders/sync", new
                   {
                       orders = new[]
                       {
                           OrderSyncV2Tests.NewItem(null) with
                           {
                               ProductId = s.Product, ProductVariantId = s.Target, Price = Price,
                               AddedAt = Kit.StartedAt.AddDays(1), PrintedAt = Kit.StartedAt.AddDays(1),
                           },
                       },
                       catalogAware = true,
                   }))
                sale.StatusCode.Should().Be(HttpStatusCode.OK, await sale.Content.ReadAsStringAsync());
            (await QuantityAsync(s, s.Target)).Should().Be(4, $"{because}: olağan satış hedefi düşer");
            (await ReservedAsync(s)).Should().Be(1, $"{because}: satış notu aramaz");
            await CloseTwiceAsync(s, dispatchNote, "Dispatched", target: 4, because);

            (await TransactionsAsync(s)).Select(t => t.Amount).Should().Equal([850m, 850m], because);
        }
    }

    // ── İptal ve iade ─────────────────────────────────────────────────────────

    /// <summary>
    /// Ödenmiş, kargolanmış 1000 ₺'lik satışta iptal ve iade, her izinli yazma yolunda (komut Mod On, v1 ve v2 Mod Off),
    /// iki sırada gerçek yarışla: üretim kilit sırası değişmez, öndeki işlem kaydını yazmak üzereyken (kilitleri elinde)
    /// öbürü başlar ve SQL Server'da kilit beklediği görülür; ikisi de uçuştayken öndeki kesinleşir.
    /// İptal önce: katkı 0, stok −1 (kargodan sonra iptal), eski sürümlü iade 409 <c>return-stale</c>, paket ve alacak
    /// yok; güncel sürümle fiziksel teslim stok 0, alacak 0, mesaj yok. İade önce: tek 850 ₺ alacak, katkı 1000 ₺, stok
    /// 0, satış ve iade için tam iki hareket; uçuştaki iptal geri alınır (komut 409 <c>stale</c>, v1/v2 409
    /// <c>sync-conflict</c>), bayat iptalin tekrarları da etkisiz (komut 409 <c>stale</c>, v1/v2 200 ve satırda
    /// <c>rejected</c>/<c>order-returned</c>).
    /// </summary>
    [Fact]
    public async Task IptalVeIade_TekEkonomikSonuc()
    {
        foreach (var path in new[] { "komut", "v1", "v2" })
        {
            var s = await SeedAsync(path == "komut" ? SalesSyncMode.On : SalesSyncMode.Off);

            // İptal önce: iptal siparişi yazmak üzereyken (müşterinin kargo kilidi elinde) eski sürümlü iade başlar.
            var first = await SaleAsync(s);
            var lateReturn = Request(s, Line(first, "Refund"));
            Task<HttpResponseMessage>? returning = null;
            var returnWaited = false;
            _factory.Saves.Arm(db => db.ChangeTracker.Entries<Order>().Any(e =>
                    e.State == EntityState.Modified && e.Entity.Id == first.Id && e.Entity.CancelledAt != null),
                async () =>
                {
                    returning = PostAsync(s.Kit.Client, lateReturn);
                    returnWaited = await WaitsOnLockAsync(s, returning);
                });
            using (var cancel = await CancelAsync(s, path, first))
                cancel.StatusCode.Should().Be(HttpStatusCode.OK, await cancel.Content.ReadAsStringAsync());
            returning.Should().NotBeNull($"{path}: kanca iadeyi iptalin kaydından önce başlatmalı");
            returnWaited.Should().BeTrue($"{path}: iade, iptal kesinleşirken kilit beklemeli (ikisi de uçuşta)");
            await ExpectConflictAsync(await returning!, ReturnService.CodeStale);
            var cancelled = await s.Kit.OrderAsync(first.Id);
            cancelled.CancelledAt.Should().NotBeNull(path);
            cancelled.StockCancellation.Should().Be(StockCancellation.AfterShipment, path);
            cancelled.ReturnBatchId.Should().BeNull($"{path}: kaybeden iade satıra dokunmaz");
            LabelRules.Contribution(cancelled.ToLabelFacts()).Should().Be((0, 0m), $"{path}: iptal katkıyı sıfırlar");
            (await s.Kit.MovementsAsync(first.Id)).Select(m => m.Quantity).Should().Equal([-1], path);
            (await BatchCountAsync(s, lateReturn.BatchId)).Should().Be(0, $"{path}: kaybeden paket yazılmaz");
            (await TransactionsAsync(s)).Should().BeEmpty($"{path}: kaybeden iade alacak yazmaz");

            await ExpectConflictAsync(await PostAsync(s.Kit.Client, Request(s, Line(first, "Refund"))),
                ReturnService.CodeStale);
            var delivered = await SaveOkAsync(s.Kit.Client, Request(s, Line(cancelled, "Refund")));
            delivered.Totals.Should().Be(new ReturnTotals(0m, 0m, 0m), path);
            delivered.Message.Should().BeNull(path);
            (await s.Kit.MovementsAsync(first.Id)).Sum(m => m.Quantity).Should().Be(0, $"{path}: fiziksel teslimde stok 0");
            (await TransactionsAsync(s)).Should().BeEmpty($"{path}: iptalli teslim alacak yazmaz");

            // İade önce: iade paketini yazmak üzereyken (kargo ve ürün kilitleri elinde) aynı sürümlü iptal başlar.
            var second = await SaleAsync(s);
            Task<HttpResponseMessage>? cancelling = null;
            var cancelWaited = false;
            _factory.Saves.Arm(db => db.ChangeTracker.Entries<ReturnBatch>().Any(e => e.State == EntityState.Added),
                async () =>
                {
                    cancelling = CancelAsync(s, path, second);
                    cancelWaited = await WaitsOnLockAsync(s, cancelling);
                });
            var refund = await SaveOkAsync(s.Kit.Client, Request(s, Line(second, "Refund")));
            refund.Totals.Credit.Should().Be(850m, path);
            cancelling.Should().NotBeNull($"{path}: kanca iptali iadenin kaydından önce başlatmalı");
            cancelWaited.Should().BeTrue($"{path}: iptal, iade kesinleşirken kilit beklemeli (ikisi de uçuşta)");
            (await CancelOutcomeAsync(await cancelling!, second.Id)).Should().Be(
                path == "komut" ? (HttpStatusCode.Conflict, "stale") : (HttpStatusCode.Conflict, "sync-conflict"),
                $"{path}: uçuştaki iptal geri alınır");
            await ReturnWonAsync(s, second, $"{path}: yarış");

            // Bayat iptalin tekrarları (iade kesinleştikten sonra) da etkisiz.
            for (var round = 0; round < 2; round++)
            {
                (await CancelOutcomeAsync(await CancelAsync(s, path, second), second.Id)).Should().Be(
                    path == "komut"
                        ? (HttpStatusCode.Conflict, "stale")
                        : (HttpStatusCode.OK, "rejected/" + OrderUnitMerge.ReasonOrderReturned),
                    $"{path}: bayat iptal, tur {round}");
                await ReturnWonAsync(s, second, $"{path}: tekrar {round}");
            }
        }
    }

    /// <summary>İade kazandı: iptal yok, katkı 1000 ₺, satış ve iade için tam iki hareket (net 0), tek 850 ₺ alacak.</summary>
    private static async Task ReturnWonAsync(Setup s, Order sale, string because)
    {
        var kept = await s.Kit.OrderAsync(sale.Id);
        kept.CancelledAt.Should().BeNull($"{because}: iade satışı iptal ettirmez");
        kept.ReturnBatchId.Should().NotBeNull(because);
        LabelRules.Contribution(kept.ToLabelFacts()).Should().Be((1, Price), because);
        (await s.Kit.MovementsAsync(sale.Id)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal([(-1, StockMovementReason.Sale), (1, StockMovementReason.Return)], because);
        (await TransactionsAsync(s)).Select(t => t.Amount).Should().Equal([850m], $"{because}: tek alacak");
    }

    /// <summary>
    /// İptal yanıtının sonucu: komutta durum ve sorun başlığı; v1/v2'de durum ve siparişin satırındaki
    /// <c>status/reason</c> (200), ya da 409'da sorun başlığı.
    /// </summary>
    private static async Task<(HttpStatusCode Status, string? Code)> CancelOutcomeAsync(
        HttpResponseMessage response, Guid orderId)
    {
        using (response)
        {
            var raw = await response.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(raw);
            if (json.RootElement.ValueKind != JsonValueKind.Array)
                return (response.StatusCode,
                    json.RootElement.TryGetProperty("title", out var title) ? title.GetString() : raw);
            var row = json.RootElement.EnumerateArray().Single(o => o.GetProperty("id").GetGuid() == orderId);
            string? Text(string name) => row.TryGetProperty(name, out var v) ? v.GetString() : null;
            return (response.StatusCode, $"{Text("status")}/{Text("reason")}");
        }
    }

    /// <summary>
    /// Kayıt kancasının içinde: öbür işlem bu veritabanında bir kilit beklemeye başlayınca true; kilide takılmadan
    /// biterse ya da 30 sn içinde beklemeye girmezse false. Bekleme <c>sys.dm_tran_locks</c>'tan ayrı bağlamla okunur.
    /// <para>Sayım bilerek veritabanı geneli, geç gelen işlemin oturumuna daraltılmaz: her test kendi veritabanında, koleksiyon
    /// testleri sırayla koşar ve öndeki işlem kayıt kancasında park edilmiştir; bu veritabanında bekleyebilecek tek istek
    /// geç gelen işlemdir. Aynı veritabanına yazan arka plan işi eklenirse sorgu o oturuma
    /// (<c>sys.dm_exec_requests.blocking_session_id</c>) daraltılmalı. Görünüm <c>VIEW SERVER STATE</c> ister
    /// (Testcontainers'ın <c>sa</c> girişinde var).</para>
    /// </summary>
    private static async Task<bool> WaitsOnLockAsync(Setup s, Task other)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!other.IsCompleted && DateTime.UtcNow < deadline)
        {
            var waiting = await s.Kit.ReadDbAsync(db => db.Database.SqlQuery<int>(
                    $"SELECT COUNT(*) AS [Value] FROM sys.dm_tran_locks WHERE resource_database_id = DB_ID() AND request_status = 'WAIT'")
                .SingleAsync());
            if (waiting > 0) return true;
            await Task.Delay(20);
        }
        return false;
    }

    private static Task<int> BatchCountAsync(Setup s, Guid batchId) =>
        s.Kit.ReadDbAsync(db => db.ReturnBatches.CountAsync(b => b.LicenseId == s.Kit.LicenseId && b.Id == batchId));

    // ── Yedek ve geç gelen asıl ───────────────────────────────────────────────

    /// <summary>
    /// Katalog bilen kesin yedek gerçek <c>orders/sync</c> ile asıldan önce gelir ve Shipped dosyaya bağlanır. Ürün bağı
    /// boşken doğrudan hasarlı POST: 409 <c>backup-unresolved</c>, boş iade bağı, sürüm aynı, paket, alacak, not, hareket
    /// ve bildirim yok; aynı paketteki geçerli satır da yazılmaz. Kargodan önce iptal edilmiş asıl gelince S02 bağı kurar,
    /// yedekte tek −1 Sale. Eski sürüm 409; güncel sürümle tek 0 Waste ve (0, 1, 0) özeti aynı pakette. Yanıt kaybolur,
    /// GET aynı özeti verir; eşitleme tekrarı ve ikinci POST özeti ve defteri değiştirmez. Asılın gelişiyle iade iki
    /// bağlantıda yarışınca paket ya bütünüyle reddedilir ya da doğrulanmış bağ ve fireyle kaydedilir.
    /// </summary>
    [Fact]
    public async Task Yedek_AsilGecGelir_HasarTekPaket()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var valid = await SaleAsync(s);
        var (parent, backup) = Pair(s);
        await PushV2Async(s, backup);
        await LinkShipmentAsync(s, backup.Id);
        var waiting = await s.Kit.OrderAsync(backup.Id);
        (waiting.ProductId, waiting.ShipmentId, waiting.IsTentativeBackup).Should().Be((null, s.Shipment, false));
        (await s.Kit.ShipmentAsync(s.Shipment)).Status.Should().Be(ShipmentStatus.Shipped);

        var before = await SnapshotAsync(s);
        using (var resp = await PostAsync(s.Kit.Client,
                   Request(s, Line(valid, "Refund"), Line(waiting, "Damaged", refund: false))))
            await ExpectConflictAsync(resp, ReturnService.CodeBackupUnresolved);
        (await SnapshotAsync(s)).Should().BeEquivalentTo(before, "ürün bağı doğrulanmadan hiçbir şey yazılmaz");

        // Asıl gelir: bağ ve satış aynı işlemde.
        await PushV2Async(s, parent);
        var linked = await s.Kit.OrderAsync(backup.Id);
        (linked.ProductId, linked.ProductVariantId).Should().Be((s.Product, s.Source));
        (await s.Kit.MovementsAsync(backup.Id)).Select(m => (m.Quantity, m.Reason))
            .Should().Equal((-1, StockMovementReason.Sale));
        await ExpectConflictAsync(await PostAsync(s.Kit.Client, Request(s, Line(waiting, "Damaged", refund: false))),
            ReturnService.CodeStale);

        await DamagedOnceAsync(s, linked, resend: () => PushV2Async(s, parent, backup));

        // Yarış: asılın gelişi ile iade iki bağlantıda.
        var (raceParent, raceBackup) = Pair(s);
        await PushV2Async(s, raceBackup);
        await LinkShipmentAsync(s, raceBackup.Id);
        var raceRow = await s.Kit.OrderAsync(raceBackup.Id);
        var raceRequest = Request(s, Line(raceRow, "Damaged", refund: false));
        var raced = await Task.WhenAll(
            PushV2ResponseAsync(s, raceParent),
            PostAsync(s.Kit.Client, raceRequest));
        raced[0].StatusCode.Should().Be(HttpStatusCode.OK, await raced[0].Content.ReadAsStringAsync());
        await AtomicBackupReturnAsync(s, raceBackup.Id, raceRequest.BatchId, raced[1]);
    }

    /// <summary>
    /// Güncel <c>CatalogAware=true</c> v1 kesin yedeği <c>ParentOrderId</c> ve <c>ProductId</c> olmadan kaydeder;
    /// <c>sales/backfill</c> yalnız mevcut Shipped dosyasının etiket bağını gönderir. Yedek listelenmez; bağdan sonraki
    /// sürümle doğrudan hasarlı POST 409 ve sıfır etki. Ardından ebeveyn kimliği ve asıl aynı geri doldurma partisinde
    /// gelir (iki satır sırası ayrı): <c>OrderBackfillRule</c> ebeveyni doldurur, S02 bağı ve satışı aynı işlemde yazar.
    /// Eski sürüm 409; yenilenen listede yedek görünür, hasarlı teslim tek 0 Waste ve (0, 1, 0) ile kesinleşir. Yanıt
    /// kaybolur, GET aynı özeti verir; geri doldurma tekrarı ve ikinci POST hiçbir şeyi değiştirmez.
    /// </summary>
    [Fact]
    public async Task KesinV1Yedek_YalnizKargoBagi_SonraEbeveyn()
    {
        foreach (var parentFirst in new[] { true, false })
        {
            var s = await SeedAsync(SalesSyncMode.Off);
            var (parent, backup) = Pair(s);
            var v1Backup = backup with { ParentOrderId = null };
            using (var push = await s.Kit.SendToAsync($"/api/v1/licenses/{s.Kit.LicenseId}/orders/sync",
                       new { orders = new[] { v1Backup with { ShipmentId = null } }, catalogAware = true }))
                push.StatusCode.Should().Be(HttpStatusCode.OK, await push.Content.ReadAsStringAsync());
            await BackfillAsync(s, [], [new LinkItem(s.Shipment, [backup.Id])]);
            var waiting = await s.Kit.OrderAsync(backup.Id);
            (waiting.ParentOrderId, waiting.ProductId, waiting.ShipmentId).Should().Be((null, null, s.Shipment));
            (await OptionIdsAsync(s)).Should().NotContain(backup.Id, "aslı doğrulanmamış yedek listelenmez");

            var before = await SnapshotAsync(s);
            await ExpectConflictAsync(await PostAsync(s.Kit.Client, Request(s, Line(waiting, "Damaged", refund: false))),
                ReturnService.CodeBackupUnresolved);
            (await SnapshotAsync(s)).Should().BeEquivalentTo(before, "bağsız yedek sıfır etki");

            // Ebeveyn kimliği ve asıl aynı partide.
            Item[] batch = parentFirst ? [parent, backup] : [backup, parent];
            await BackfillAsync(s, batch, []);
            var linked = await s.Kit.OrderAsync(backup.Id);
            (linked.ParentOrderId, linked.ProductId, linked.ProductVariantId)
                .Should().Be((parent.Id, s.Product, s.Source), $"asıl önce: {parentFirst}");
            (await s.Kit.MovementsAsync(backup.Id)).Select(m => (m.Quantity, m.Reason))
                .Should().Equal((-1, StockMovementReason.Sale));
            await ExpectConflictAsync(await PostAsync(s.Kit.Client, Request(s, Line(waiting, "Damaged", refund: false))),
                ReturnService.CodeStale);
            (await OptionIdsAsync(s)).Should().Contain(backup.Id, "doğrulanmış yedek listelenir");

            await DamagedOnceAsync(s, linked, resend: () => BackfillAsync(s, batch, [new LinkItem(s.Shipment, [backup.Id])]));
        }
    }

    // ── Sayım sürümü ──────────────────────────────────────────────────────────

    /// <summary>
    /// Eksenli üründe gerçek <c>count-context</c> GET'inden sonra her olay ayrı kurulur. +1 iade, kargo öncesi +1 iptal,
    /// geri almada −1, 0 ve −1 fire ve hareketsiz bilinmeyen satışın iptali eski <c>expectedVersion</c>'ı bayatlatır:
    /// tekil ve tam sayım 409, ek fark yok. Hareketsiz Shipped iptali ve yalnız not kapanışı sürümü değiştirmez. Tekrar
    /// sürümü ikinci kez değiştirmez. Kargo adetleri satırda ve toplamda tutarlı; bekleyen iptal yokken güncel hedeflerle
    /// etkisiz sayım kabul edilir.
    /// </summary>
    [Fact]
    public async Task IadeIptalFire_SayimSurumu()
    {
        var s = await SeedAsync(SalesSyncMode.Off);

        // Bayatlatan olaylar: her biri kendi görüntüsüyle; tekrar sürümü değiştirmez.
        var refund = await SaleAsync(s);
        var refundRequest = Request(s, Line(refund, "Refund"));
        await StaleAfterAsync(s, "+1 iade", () => SaveOkAsync(s.Kit.Client, refundRequest),
            repeat: async () => await ExpectConflictAsync(await PostAsync(s.Kit.Client, refundRequest), null));

        var sold = Sold(s) with { ProductVariantId = s.Source };
        await PushV2Async(s, sold);
        var cancelledSale = sold with { CancelledAt = Kit.StartedAt.AddHours(1), CancelReason = "customer" };
        await StaleAfterAsync(s, "kargo öncesi +1 iptal", () => PushV2Async(s, cancelledSale),
            repeat: () => PushV2Async(s, cancelledSale));
        (await s.Kit.OrderAsync(sold.Id)).StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        var restored = cancelledSale with { CancelledAt = null, CancelReason = null };
        await StaleAfterAsync(s, "geri almada −1", () => PushV2Async(s, restored), repeat: () => PushV2Async(s, restored));

        var zero = Request(s, Line(await SaleAsync(s), "Damaged", refund: false));
        await StaleAfterAsync(s, "0 fire", () => SaveOkAsync(s.Kit.Client, zero),
            repeat: async () => await ExpectConflictAsync(await PostAsync(s.Kit.Client, zero), null));
        var minus = Request(s, Line(await CompensatedAsync(s), "Damaged", refund: false));
        await StaleAfterAsync(s, "−1 fire", () => SaveOkAsync(s.Kit.Client, minus),
            repeat: async () => await ExpectConflictAsync(await PostAsync(s.Kit.Client, minus), null));

        // Hareketsiz bilinmeyen satış (kaynaksız, bağsız): iptali ikinci bağlantıda.
        var unknown = await SaleAsync(s, o =>
        {
            o.ShipmentId = null;
            o.OriginReplicaId = null;
        }, sale: false);
        await StaleAfterAsync(s, "hareketsiz bilinmeyen iptal", () => SetCancelledAsync(s, unknown.Id, null),
            repeat: () => SetCancelledAsync(s, unknown.Id, null));

        // Sürümü değiştirmeyenler: hareketsiz Shipped iptali ve yalnız not kapanışı.
        var shipped = await SaleAsync(s);
        await SameAfterAsync(s, "hareketsiz Shipped iptali",
            () => SetCancelledAsync(s, shipped.Id, StockCancellation.AfterShipment));
        var note = (await SaveOkAsync(s.Kit.Client, Request(s, Line(await SaleAsync(s), "Exchange", target: s.Target))))
            .ExchangeNoteIds.Single();
        await SameAfterAsync(s, "yalnız not kapanışı", async () =>
        {
            using var closed = await s.Kit.Client.PostAsJsonAsync($"{ReturnsPath}/pending-exchanges/{note}/close",
                new { status = "Dispatched" });
            closed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        });

        // Kargo adetleri satırda ve toplamda; bekleyen iptal yok: güncel hedeflerle etkisiz sayım kabul.
        var image = await ImageAsync(s.Kit, s.Product);
        image.UnshippedCount.Should().Be(image.Rows.Sum(r => r.UnshippedCount));
        image.UnknownShipmentCount.Should().Be(image.Rows.Sum(r => r.UnknownShipmentCount));
        var adjustments = await AdjustmentsAsync(s.Kit, s.Product);
        var target = image.Rows.Single(r => r.ProductVariantId == s.Target);
        using (var count = await CountAsync(s.Kit, s.Product, s.Target, target.Quantity, image.Version))
            count.StatusCode.Should().Be(HttpStatusCode.OK, await count.Content.ReadAsStringAsync());
        (await AdjustmentsAsync(s.Kit, s.Product)).Should().Be(adjustments, "etkisiz sayım fark yazmaz");
    }

    /// <summary>
    /// Kargo kararı bekleyen iptal sayımı durdurur, kanıt üç yoldan gelir. Katalog bilen satışla 5 → 4. v2'de kargo kimliği
    /// dolu, dosya eksik: iptal → <c>AwaitingShipment</c> → yeni görüntü → 5 sayımı 409 → ilk Pending dosyası. v1'de kargo
    /// bağı bilinmez: iptal → <c>AwaitingLink</c> → 409 → bağsızlığı doğrulayan <c>sales/backfill</c>. Üçüncüde yeni push
    /// olmadan <c>sales-sync adopt-orders</c>: kuru koşuda bekleme sürer, <c>--apply</c> kaynağı, kargo öncesi kararı,
    /// sürümü ve tek +1'i birlikte yazar. Her birinde kanıt öncesi 4, sonrası tek +1 <c>CancelReturn</c> ve 5; eski görüntü
    /// reddedilir, güncel görüntüyle 5 kabul edilir, kanıtın tekrarı sabittir. İlk dosyası Shipped olan beklemede +1
    /// yoktur ama sürüm değişir; geri alma beklemeyi kaldırır. Kısa okuma ile kararın kesinleşmesi iki sırada yarışır.
    /// Diğer ürün ve lisansın sayımı etkilenmez.
    /// </summary>
    [Fact]
    public async Task KargoKarari_SayimYarisi()
    {
        var s = await SeedAsync(SalesSyncMode.Off);
        var kit = s.Kit;
        var replica = Guid.NewGuid();
        await kit.SeedReplicaAsync(replica, DateTimeOffset.UtcNow);
        var customer = Guid.NewGuid().ToString("N");
        var shipmentId = Guid.NewGuid();
        var other = await SeedAsync(SalesSyncMode.Off, await kit.SecondLicenseAsync(SalesSyncMode.Off));
        using var otherStock = await OperatorAsync(other.Kit.LicenseId, PanelSection.Stock);
        var otherVersion = await CountVersionAsync(otherStock, other.Product);

        var flows = new List<(string Name, Guid Product, Guid Variant, Item Cancelled, Func<Task> Evidence)>();
        foreach (var name in new[] { "Pending dosya", "geri doldurma", "adopt-orders" })
        {
            var (product, variant) = await SeedVariantStockAsync(kit, 5);
            var sold = Sold(s) with { ProductId = product, ProductVariantId = variant };
            if (name == "Pending dosya")
            {
                sold = sold with { CustomerId = customer, ShipmentId = shipmentId };
                await PushV2Async(s, sold, replica);
            }
            else
            {
                await PushV1Async(s, sold);
            }
            var cancelled = sold with { CancelledAt = Kit.StartedAt.AddHours(1), CancelReason = "customer" };
            Func<Task> evidence = name switch
            {
                "Pending dosya" => () => ShipmentsSyncAsync(s, replica, shipmentId, customer, "pending"),
                "geri doldurma" => async () => await BackfillAsync(s, [cancelled], [], replica),
                _ => () => AdoptAsync(s, sold.Id, replica, apply: true),
            };
            flows.Add((name, product, variant, cancelled, evidence));
        }
        var adopted = flows[2];

        foreach (var (name, product, variant, cancelled, _) in flows)
        {
            (await BalanceAsync(kit, product)).Should().Be(4, $"{name}: ön koşul");
            if (name == "Pending dosya") await PushV2Async(s, cancelled, replica);
            else await PushV1Async(s, cancelled);
            (await kit.OrderAsync(cancelled.Id)).StockCancellation.Should().Be(
                name == "Pending dosya" ? StockCancellation.AwaitingShipment : StockCancellation.AwaitingLink, name);
        }

        var waitingVersions = new Dictionary<Guid, string>();
        foreach (var (name, product, variant, _, _) in flows)
        {
            var version = waitingVersions[product] = await CountVersionAsync(kit, product);
            await ShouldBeCountStaleAsync(await CountAsync(kit, product, variant, 5, version), name);
            await ShouldBeCountStaleAsync(await FullCountAsync(kit, product, variant, 5, version), name);
            (await BalanceAsync(kit, product)).Should().Be(4, $"{name}: beklerken güncel sürümle de sayım kesinleşmez");
            (await AdjustmentsAsync(kit, product)).Should().Be(0, name);
        }

        // adopt-orders kuru koşusu bekleme sürer.
        await AdoptAsync(s, adopted.Cancelled.Id, replica, apply: false);
        (await kit.OrderAsync(adopted.Cancelled.Id)).StockCancellation.Should().Be(StockCancellation.AwaitingLink);
        (await CountVersionAsync(kit, adopted.Product)).Should().Be(waitingVersions[adopted.Product], "kuru koşu yazmaz");

        for (var round = 0; round < 2; round++)
        {
            foreach (var (name, product, _, cancelled, evidence) in flows)
            {
                var versionBefore = (await kit.OrderAsync(cancelled.Id)).SyncVersion;
                await evidence();
                var row = await kit.OrderAsync(cancelled.Id);
                row.StockCancellation.Should().Be(StockCancellation.BeforeShipment, name);
                if (name == "adopt-orders")
                {
                    row.OriginReplicaId.Should().Be(replica);
                    row.SyncVersion.Should().Be(round == 0 ? versionBefore + 1 : versionBefore, "sürüm bir kez artar");
                }
                (await kit.MovementsAsync(cancelled.Id)).Select(m => (m.Quantity, m.Reason)).Should()
                    .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
                (await BalanceAsync(kit, product)).Should().Be(5, name);
            }
        }

        foreach (var (name, product, variant, _, _) in flows)
        {
            await ShouldBeCountStaleAsync(await CountAsync(kit, product, variant, 5, waitingVersions[product]), name);
            await ShouldBeCountStaleAsync(await FullCountAsync(kit, product, variant, 5, waitingVersions[product]), name);
            var fresh = await CountVersionAsync(kit, product);
            fresh.Should().NotBe(waitingVersions[product], $"{name}: bekleme bitince sürüm değişir");
            for (var round = 0; round < 2; round++)
            {
                using (var single = await CountAsync(kit, product, variant, 5, fresh))
                    single.IsSuccessStatusCode.Should().BeTrue(await single.Content.ReadAsStringAsync());
                (await BalanceAsync(kit, product)).Should().Be(5, name);
                (await AdjustmentsAsync(kit, product)).Should().Be(0, name);
            }
        }

        // İlk dosyası Shipped olan bekleme: +1 yok, bakiye 4; hareket yazılmasa da sürüm değişir.
        var (shippedProduct, shippedVariant) = await SeedVariantStockAsync(kit, 5);
        var shippedCustomer = Guid.NewGuid().ToString("N");
        var shippedFile = Guid.NewGuid();
        var shippedSold = Sold(s) with
        {
            ProductId = shippedProduct, ProductVariantId = shippedVariant, CustomerId = shippedCustomer,
            ShipmentId = shippedFile,
        };
        await PushV2Async(s, shippedSold, replica);
        await PushV2Async(s, shippedSold with { CancelledAt = Kit.StartedAt.AddHours(1), CancelReason = "customer" }, replica);
        var shippedWaiting = await CountVersionAsync(kit, shippedProduct);
        await ShipmentsSyncAsync(s, replica, shippedFile, shippedCustomer, "shipped");
        (await kit.OrderAsync(shippedSold.Id)).StockCancellation.Should().Be(StockCancellation.AfterShipment);
        (await BalanceAsync(kit, shippedProduct)).Should().Be(4, "ürün müşteride");
        (await CountVersionAsync(kit, shippedProduct)).Should().NotBe(shippedWaiting, "bekleme bitti, hareket yok");

        // Geri alma beklemeyi kaldırır.
        var (undoProduct, undoVariant) = await SeedVariantStockAsync(kit, 5);
        var undoSold = Sold(s) with { ProductId = undoProduct, ProductVariantId = undoVariant };
        await PushV1Async(s, undoSold);
        await PushV1Async(s, undoSold with { CancelledAt = Kit.StartedAt.AddHours(1), CancelReason = "customer" });
        var undoWaiting = await CountVersionAsync(kit, undoProduct);
        await ShouldBeCountStaleAsync(await CountAsync(kit, undoProduct, undoVariant, 4, undoWaiting), "geri alma öncesi");
        await PushV1Async(s, undoSold with { BaseVersion = (await kit.OrderAsync(undoSold.Id)).SyncVersion });
        var undone = await kit.OrderAsync(undoSold.Id);
        undone.CancelledAt.Should().BeNull();
        var undoFresh = await CountVersionAsync(kit, undoProduct);
        undoFresh.Should().NotBe(undoWaiting, "geri alma beklemeyi kaldırır");
        using (var undoCount = await CountAsync(kit, undoProduct, undoVariant, 4, undoFresh))
            undoCount.IsSuccessStatusCode.Should().BeTrue(await undoCount.Content.ReadAsStringAsync());

        // Kısa okuma bitti, fark yazılmak üzere: bekleme başlatan iptal kargo kararı kilidinde düşer.
        var (raceProduct, raceVariant) = await SeedVariantStockAsync(kit, 5);
        var raceSold = Sold(s) with { ProductId = raceProduct, ProductVariantId = raceVariant };
        await PushV1Async(s, raceSold);
        var raceCancelled = raceSold with { CancelledAt = Kit.StartedAt.AddHours(1), CancelReason = "customer" };
        HttpResponseMessage? blocked = null;
        _factory.Saves.Arm(db => db.ChangeTracker.Entries<StockMovement>()
                .Any(e => e.State == EntityState.Added && e.Entity.Reason == StockMovementReason.CountAdjustment),
            async () => blocked = await SendV1Async(s, raceCancelled));
        using (var counted = await CountAsync(kit, raceProduct, raceVariant, 5, await CountVersionAsync(kit, raceProduct)))
            counted.StatusCode.Should().Be(HttpStatusCode.Created, await counted.Content.ReadAsStringAsync());
        blocked.Should().NotBeNull("kanca iptali sayımın kaydından önce koşturmalı");
        blocked!.StatusCode.Should().Be(HttpStatusCode.Conflict, await blocked.Content.ReadAsStringAsync());
        (await kit.OrderAsync(raceSold.Id)).CancelledAt.Should().BeNull("düşen iptal hiçbir şey yazmaz");
        (await BalanceAsync(kit, raceProduct)).Should().Be(5);

        // Ters sıra: iptal bekleme kararını kaydederken sayım kargo kararı kilidini alamaz.
        HttpResponseMessage? refused = null;
        var raceVersion = await CountVersionAsync(kit, raceProduct);
        _factory.Saves.Arm(db => db.ChangeTracker.Entries<Order>().Any(e =>
                e.State == EntityState.Modified && e.Entity.StockCancellation == StockCancellation.AwaitingLink),
            async () => refused = await CountAsync(kit, raceProduct, raceVariant, 7, raceVersion));
        await PushV1Async(s, raceCancelled);
        refused.Should().NotBeNull("kanca sayımı iptalin kaydından önce koşturmalı");
        refused!.StatusCode.Should().Be(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        (await kit.OrderAsync(raceSold.Id)).StockCancellation.Should().Be(StockCancellation.AwaitingLink);
        (await BalanceAsync(kit, raceProduct)).Should().Be(5, "sayım farkı yazılmadı, bekleyen iptal +1 yazmaz");
        (await AdjustmentsAsync(kit, raceProduct)).Should().Be(1, "yalnız ilk sayımın farkı");
        blocked.Dispose();
        refused.Dispose();

        // Diğer ürün ve lisans etkilenmez.
        (await CountVersionAsync(kit, s.Product)).Should().NotBeNullOrEmpty();
        (await CountVersionAsync(otherStock, other.Product)).Should().Be(otherVersion, "başka lisansın sayımı etkilenmez");
    }

    /// <summary>
    /// Sayımın kısa okuması tamamlanınca fark yazımı durdurulur; arada iade kesinleşir. Görüntüde 5, hedef 7: +1 iade ile
    /// sayım yalnız +2 ekler, sonuç 8. Aynı düzenekte 0 fireyle sonuç 7 ve tek fire. Eksensiz üründe genel ile otomatik
    /// anahtar birleşir: tekil genel sayım otomatik varyanttaki satışın iadesiyle aynı sonucu verir.
    /// </summary>
    [Fact]
    public async Task SayimOkundu_SonraIade()
    {
        foreach (var (why, kind, refund, expected, axisless) in new[]
                 {
                     ("+1 iade", "Refund", (bool?)null, 8, false),
                     ("0 fire", "Damaged", (bool?)false, 7, false),
                     ("eksensiz +1 iade", "Refund", (bool?)null, 8, true),
                 })
        {
            var s = await SeedAsync(SalesSyncMode.Off);
            Guid product = s.Product, variant = s.Source;
            Guid? counted = s.Source;
            if (axisless)
            {
                product = await s.Kit.SeedProductAsync();
                variant = Guid.NewGuid();
                counted = null;
                await s.Kit.WithDbAsync(db =>
                {
                    db.ProductVariants.Add(new ProductVariant
                    {
                        Id = variant, LicenseId = s.Kit.LicenseId, ProductId = product,
                        Barcode = Guid.NewGuid().ToString("N"), CreatedAt = Kit.StartedAt, UpdatedAt = Kit.StartedAt,
                    });
                    return Task.CompletedTask;
                });
            }
            await s.Kit.WithDbAsync(db =>
            {
                db.StockMovements.Add(new StockMovement
                {
                    Id = Guid.NewGuid(), LicenseId = s.Kit.LicenseId, ProductId = product,
                    ProductVariantId = axisless ? null : variant, Quantity = 6, Reason = StockMovementReason.Entry,
                    OccurredAt = Kit.StartedAt, CreatedAt = Kit.StartedAt,
                });
                return Task.CompletedTask;
            });
            var order = await SaleAsync(s, o =>
            {
                o.ProductId = product;
                o.ProductVariantId = variant;
            });
            Task<int> CountedAsync() => s.Kit.ReadDbAsync(db => db.StockMovements
                .Where(m => m.LicenseId == s.Kit.LicenseId && m.ProductId == product
                            && (axisless || m.ProductVariantId == variant))
                .SumAsync(m => m.Quantity));
            (await CountedAsync()).Should().Be(5, why);
            var image = await ImageAsync(s.Kit, product);
            image.Rows.Where(r => r.ProductVariantId == counted).Sum(r => r.Quantity).Should().Be(5, why);

            ReturnResultDto? between = null;
            _factory.Saves.Arm(db => db.ChangeTracker.Entries<StockMovement>()
                    .Any(e => e.State == EntityState.Added && e.Entity.Reason == StockMovementReason.CountAdjustment),
                async () => between = await SaveOkAsync(s.Kit.Client, Request(s, Line(order, kind, refund: refund))));
            using (var count = await s.Kit.Client.PostAsJsonAsync("/api/panel/stock/counts", new
                   {
                       productId = product, productVariantId = counted, countedQuantity = 7, expectedVersion = image.Version,
                   }))
                count.StatusCode.Should().Be(HttpStatusCode.Created, $"{why}: {await count.Content.ReadAsStringAsync()}");
            between.Should().NotBeNull($"{why}: iade sayımın kaydından önce kesinleşmeli");

            var adjustments = await s.Kit.ReadDbAsync(db => db.StockMovements.AsNoTracking()
                .Where(m => m.LicenseId == s.Kit.LicenseId && m.ProductId == product
                            && m.Reason == StockMovementReason.CountAdjustment)
                .Select(m => m.Quantity).ToListAsync());
            adjustments.Should().Equal([2], $"{why}: sayım yalnız görüntüden hesaplanan farkı ekler");
            (await CountedAsync()).Should().Be(expected, why);
            (await s.Kit.MovementsAsync(order.Id)).Count(m => m.Reason == StockMovementReason.Waste)
                .Should().Be(kind == "Damaged" ? 1 : 0, why);
        }
    }

    // ── Yardımcılar: kurulum ──────────────────────────────────────────────────

    private sealed record Setup(
        Kit Kit, Guid Session, Guid Customer, Guid Product, Guid Source, Guid Target, Guid Shipment, int SettingsVersion);

    /// <summary>
    /// Lisans (iade kuralı açık), "Beden" eksenli ürün, M (kaynak) ve L (hedef) varyantları, kargo ayarı (ücret 150),
    /// devredilmiş yayın, müşterinin kargolanmış dosyası ve hedefte mal kabulüyle 5 adet. Lisans verilmezse yeni sahip.
    /// </summary>
    private async Task<Setup> SeedAsync(SalesSyncMode mode, Kit? existing = null)
    {
        var kit = existing ?? await Kit.CreateAsync(_factory, mode);
        var (product, source) = await kit.SeedVariantAsync();
        var target = Guid.NewGuid();
        var version = 0;
        await kit.WithDbAsync(async db =>
        {
            db.ProductVariants.Add(new ProductVariant
            {
                Id = target, LicenseId = kit.LicenseId, ProductId = product, Axis1Value = TargetSize,
                Barcode = Guid.NewGuid().ToString("N"), CreatedAt = Kit.StartedAt, UpdatedAt = Kit.StartedAt,
            });
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, ProductId = product, ProductVariantId = target,
                Quantity = 5, Reason = StockMovementReason.Entry, OccurredAt = Kit.StartedAt, CreatedAt = Kit.StartedAt,
            });
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt =
                DateTimeOffset.UtcNow.AddHours(-1);
        });
        await kit.WithDbAsync(async db =>
        {
            var written = await LicenseShippingSettingsStore.WriteAsync(db, kit.LicenseId, 0, 2000m, Fee,
                LicenseShippingSettings.UpdatedByCli, DateTimeOffset.UtcNow, CancellationToken.None);
            version = written.Current.Version;
        });

        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = Guid.NewGuid();
        await kit.SeedProjectionAsync(customer);
        var shipment = await kit.SeedShipmentAsync(customer.ToString("N"), ShipmentStatus.Shipped, 5000m, false);
        return new Setup(kit, session, customer, product, source, target, shipment.Id, version);
    }

    /// <summary>Müşterinin kargolanmış dosyasında 1000 ₺'lik satış ve (istenirse) satış düşümü.</summary>
    private static async Task<Order> SaleAsync(
        Setup s, Action<Order>? shape = null, bool sale = true, Guid? session = null)
    {
        var order = await s.Kit.SeedOrderAsync(session ?? s.Session, o =>
        {
            o.CustomerId = s.Customer.ToString("N");
            o.ProductId = s.Product;
            o.ProductVariantId = s.Source;
            o.ShipmentId = s.Shipment;
            o.Price = Price;
            shape?.Invoke(o);
        });
        if (sale && order.ProductId is not null) await s.Kit.SeedSaleMovementAsync(order);
        return order;
    }

    private static Action<Order> Cancelled(StockCancellation? decision) => o =>
    {
        o.CancelledAt = Kit.StartedAt.AddHours(5);
        o.CancelReason = "customer";
        o.StockCancellation = decision;
    };

    /// <summary>Damga öncesi kargolu iptal: satış −1 ve eski kuraldaki +1 telafi (net 0), sınıf boş.</summary>
    private static async Task<Order> CompensatedAsync(Setup s)
    {
        var order = await SaleAsync(s, Cancelled(null));
        await s.Kit.WithDbAsync(db =>
        {
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = s.Kit.LicenseId, ProductId = s.Product, ProductVariantId = s.Source,
                Quantity = 1, Reason = StockMovementReason.CancelReturn, OrderId = order.Id,
                OccurredAt = order.AddedAt.AddHours(5), CreatedAt = order.AddedAt.AddHours(5),
            });
            return Task.CompletedTask;
        });
        return order;
    }

    private static async Task<Guid> AddVariantAsync(Setup s, string size, bool active)
    {
        var id = Guid.NewGuid();
        await s.Kit.WithDbAsync(db =>
        {
            db.ProductVariants.Add(new ProductVariant
            {
                Id = id, LicenseId = s.Kit.LicenseId, ProductId = s.Product, Axis1Value = size, IsActive = active,
                Barcode = Guid.NewGuid().ToString("N"), CreatedAt = Kit.StartedAt, UpdatedAt = Kit.StartedAt,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private static Task SetStampAsync(Setup s, DateTimeOffset? stamp) =>
        s.Kit.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == s.Kit.LicenseId)).StockCancellationEnabledAt = stamp);

    /// <summary>Lisansı Mod Off'a geçirir (yalnız mod alanları).</summary>
    private static Task SwitchOffAsync(Setup s) =>
        s.Kit.WithDbAsync(async db =>
        {
            var license = await db.Licenses.SingleAsync(l => l.Id == s.Kit.LicenseId);
            license.SalesSyncMode = SalesSyncMode.Off;
            license.SalesSyncModeChangedAt = DateTimeOffset.UtcNow;
        });

    /// <summary>Lisansın kutucuklarını açar ve verilen bölümle eleman girişi yapar (güncel panel başlığıyla).</summary>
    private async Task<HttpClient> OperatorAsync(Guid licenseId, PanelSection sections)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var phrase = $"t-{Guid.NewGuid():N}";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            (await db.Licenses.SingleAsync(l => l.Id == licenseId)).OperatorSectionsEnabledAt = DateTimeOffset.UtcNow;
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, Email = email, Name = Guid.NewGuid().ToString("N"),
                PasswordHash = hasher.Hash(phrase), Role = OperatorRoles.Staff, SectionMask = (int)sections,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var client = _factory.CreateClient().WithCurrentPanel();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = phrase });
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>Siparişin masaüstündeki biçimi (v1 eşitleme).</summary>
    private static Item ItemOf(Order o) => new(
        o.Id, o.SessionId, o.CustomerId, o.Platform, o.Username, o.DisplayName, o.MessageText, o.Code, o.Price,
        o.AddedAt, o.PrintedAt, o.CancelledAt, o.CancelReason, o.IsShippingFee, o.IsBackupPromoted, o.IsTentativeBackup,
        o.ProductId, o.ProductVariantId, BaseVersion: o.SyncVersion, ParentOrderId: o.ParentOrderId,
        ShipmentId: o.ShipmentId);

    /// <summary>Ödenmiş satışın iptali: komut (Mod On) ya da v1/v2 push (Mod Off); siparişin okunan sürümüyle.</summary>
    private static Task<HttpResponseMessage> CancelAsync(Setup s, string path, Order order)
    {
        if (path == "komut") return s.Kit.SendAsync(s.Kit.Cancel(Guid.NewGuid(), "customer", order));
        var cancelled = ItemOf(order) with { CancelledAt = Kit.StartedAt.AddDays(3), CancelReason = "customer" };
        var url = $"/api/v1/licenses/{s.Kit.LicenseId}/orders/sync";
        return path == "v1"
            ? s.Kit.SendToAsync(url, new { orders = new[] { cancelled }, catalogAware = true })
            : s.Kit.SendToAsync(url, new
            {
                orders = new[] { cancelled }, catalogAware = true, format = 2, replicaId = s.Kit.ReplicaId, protocol = 2,
                seenMode = 0,
            });
    }

    /// <summary>Katalog bilen satış (oturumsuz, Mod Off), kaynak varyantta.</summary>
    private static Item Sold(Setup s) =>
        OrderSyncV2Tests.NewItem(null) with
        {
            ProductId = s.Product, ProductVariantId = s.Source, Price = Price,
            AddedAt = Kit.StartedAt.AddMinutes(10), PrintedAt = Kit.StartedAt.AddMinutes(11),
        };

    /// <summary>
    /// Aynı devredilmiş yayında kargodan önce iptal edilmiş asıl satış ve ona bağlı kesin (onaylı) yedek; yedeğin ürün
    /// bağı boş, ikisi de müşterinin. Asıl gelmeden yedeğin ürünü doğrulanamaz.
    /// </summary>
    private static (Item Parent, Item Backup) Pair(Setup s)
    {
        var parent = OrderSyncV2Tests.NewItem(s.Session) with
        {
            CustomerId = s.Customer.ToString("N"), ProductId = s.Product, ProductVariantId = s.Source, Price = Price,
            CancelledAt = Kit.StartedAt.AddMinutes(30), CancelReason = "customer",
        };
        var backup = OrderSyncV2Tests.NewItem(s.Session) with
        {
            CustomerId = s.Customer.ToString("N"), Price = Price, IsBackupPromoted = true, IsTentativeBackup = false,
            ParentOrderId = parent.Id,
        };
        return (parent, backup);
    }

    private static Task<HttpResponseMessage> PushV2ResponseAsync(Setup s, Item[] items, Guid? replica = null) =>
        s.Kit.SendToAsync($"/api/v1/licenses/{s.Kit.LicenseId}/orders/sync", new
        {
            orders = items, catalogAware = true, replicaId = replica ?? s.Kit.OwnerReplicaId, protocol = 2, seenMode = 0,
            format = 2,
        });

    private static Task<HttpResponseMessage> PushV2ResponseAsync(Setup s, Item item) => PushV2ResponseAsync(s, [item]);

    /// <summary>Kopyanın v2 eşitlemesi (verilmezse yayının sahibi kopya); yalnız HTTP 200 beklenir.</summary>
    private static async Task PushV2Async(Setup s, params Item[] items)
    {
        using var resp = await PushV2ResponseAsync(s, items);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    private static async Task PushV2Async(Setup s, Item item, Guid replica)
    {
        using var resp = await PushV2ResponseAsync(s, [item], replica);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    /// <summary>Kopya kimliği göndermeyen, katalog bilen güncel v1 istemci.</summary>
    private static Task<HttpResponseMessage> SendV1Async(Setup s, params Item[] items) =>
        s.Kit.SendToAsync($"/api/v1/licenses/{s.Kit.LicenseId}/orders/sync", new { orders = items, catalogAware = true });

    private static async Task PushV1Async(Setup s, params Item[] items)
    {
        using var resp = await SendV1Async(s, items);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    /// <summary>Kopyanın geri doldurması (verilmezse yayının sahibi kopya), katalog bilen.</summary>
    private static async Task<SalesBackfillTests.BackfillResult> BackfillAsync(
        Setup s, Item[] orders, LinkItem[] links, Guid? replica = null)
    {
        using var resp = await s.Kit.SendToAsync($"/api/v1/licenses/{s.Kit.LicenseId}/sales/backfill",
            SalesBackfillTests.Body(replica ?? s.Kit.OwnerReplicaId, [], orders, links, catalogAware: true));
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<SalesBackfillTests.BackfillResult>())!;
    }

    /// <summary>Kurulumun kargolanmış dosyasının etiket bağını geri doldurmayla yazar.</summary>
    private static async Task LinkShipmentAsync(Setup s, Guid orderId)
    {
        await BackfillAsync(s, [], [new LinkItem(s.Shipment, [orderId])]);
        (await s.Kit.OrderAsync(orderId)).ShipmentId.Should().Be(s.Shipment);
    }

    /// <summary>Kopyanın dosya eşitlemesi: dosyanın ilk durumu.</summary>
    private static async Task ShipmentsSyncAsync(Setup s, Guid replica, Guid shipmentId, string customer, string status)
    {
        var at = Kit.StartedAt.AddHours(2);
        using var resp = await s.Kit.SendToAsync($"/api/v1/licenses/{s.Kit.LicenseId}/shipments/sync", new
        {
            shipments = new[]
            {
                new
                {
                    id = shipmentId, customerId = customer, status, cumulativeAmount = 100m, createdAt = at,
                    heldAt = (DateTimeOffset?)null, shippedAt = status == "shipped" ? at : (DateTimeOffset?)null,
                },
            },
            replicaId = replica, protocol = 2, seenMode = 0,
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    /// <summary>Gerçek <c>sales-sync adopt-orders</c> gövdesi, kendi bağlamında; çıkış kodu 0.</summary>
    private async Task AdoptAsync(Setup s, Guid orderId, Guid replica, bool apply)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await OrderDeck.LicenseServer.Tools.SalesSync.RunAsync(db,
            new OrderDeck.LicenseServer.Tools.SalesSync.AdoptOrdersArgs(s.Kit.LicenseId, [orderId], replica, apply),
            output, error, CancellationToken.None);
        exit.Should().Be(0, $"{output}{error}");
    }

    /// <summary>Siparişi ikinci bağlantıda hareket yazmadan iptal eder.</summary>
    private static Task SetCancelledAsync(Setup s, Guid orderId, StockCancellation? decision) =>
        s.Kit.WithDbAsync(async db =>
        {
            var order = await db.Orders.SingleAsync(o => o.LicenseId == s.Kit.LicenseId && o.Id == orderId);
            if (order.CancelledAt is not null) return;
            order.CancelledAt = Kit.StartedAt.AddHours(6);
            order.CancelReason = "customer";
            order.StockCancellation = decision;
            order.SyncVersion++;
            order.UpdatedAt = DateTimeOffset.UtcNow;
        });

    /// <summary>
    /// Yedeğin hasarlı teslimi (alacaksız): yanıt kaybolur, GET (0, 1, 0) özetini ve 0 ₺'yi verir; yedekte bir satış ve
    /// bir 0 fire (net −1). Eşitleme iki kez yinelenir ve ikinci POST 409; özet ve defter değişmez.
    /// </summary>
    private static async Task DamagedOnceAsync(Setup s, Order linked, Func<Task> resend)
    {
        var request = Request(s, Line(linked, "Damaged", refund: false));
        (await PostAsync(s.Kit.Client, request)).Dispose();
        var read = await ResultAsync(s.Kit.Client, request.BatchId);
        read.StockSummary.Should().Be(new ReturnStockSummary(0, 1, 0));
        read.Totals.Credit.Should().Be(0m);

        await resend();
        await resend();
        await ExpectConflictAsync(await PostAsync(s.Kit.Client, request), ReturnService.CodeBatchExists);
        (await ResultAsync(s.Kit.Client, request.BatchId)).Should().BeEquivalentTo(read);
        var moves = await s.Kit.MovementsAsync(linked.Id);
        moves.Select(m => (m.Quantity, m.Reason)).Should()
            .BeEquivalentTo(new[] { (-1, StockMovementReason.Sale), (0, StockMovementReason.Waste) });
        (await s.Kit.OrderAsync(linked.Id)).ReturnBatchId.Should().Be(request.BatchId);
    }

    /// <summary>Asılla yarışan iadenin sonucu bütündür: ya 200 ve doğrulanmış bağ ile tek fire, ya 409 ve hiçbir şey.</summary>
    private static async Task AtomicBackupReturnAsync(Setup s, Guid backupId, Guid batchId, HttpResponseMessage resp)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            var row = await s.Kit.OrderAsync(backupId);
            var moves = await s.Kit.MovementsAsync(backupId);
            var stored = await s.Kit.ReadDbAsync(db => db.ReturnBatches.CountAsync(b =>
                b.LicenseId == s.Kit.LicenseId && b.Id == batchId));
            if (resp.StatusCode == HttpStatusCode.OK)
            {
                row.ReturnBatchId.Should().Be(batchId, raw);
                row.ProductId.Should().Be(s.Product, "bağ doğrulanmış");
                moves.Should().ContainSingle(m => m.Reason == StockMovementReason.Waste, raw);
                stored.Should().Be(1);
            }
            else
            {
                resp.StatusCode.Should().Be(HttpStatusCode.Conflict, raw);
                row.ReturnBatchId.Should().BeNull(raw);
                moves.Should().NotContain(m => m.Reason == StockMovementReason.Waste, raw);
                stored.Should().Be(0);
            }
        }
    }

    // ── Yardımcılar: sayım ────────────────────────────────────────────────────

    private sealed record CountRow(Guid? ProductVariantId, int Quantity, int UnshippedCount, int UnknownShipmentCount);

    private sealed record CountImage(
        Guid ProductId, string Version, int UnshippedCount, int UnknownShipmentCount, CountRow[] Rows);

    private static async Task<CountImage> ImageAsync(HttpClient client, Guid product)
    {
        using var resp = await client.GetAsync($"/api/panel/stock/count-context?productId={product}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<CountImage>(Web))!;
    }

    private static Task<CountImage> ImageAsync(Kit kit, Guid product) => ImageAsync(kit.Client, product);

    private static async Task<string> CountVersionAsync(HttpClient client, Guid product) =>
        (await ImageAsync(client, product)).Version;

    private static Task<string> CountVersionAsync(Kit kit, Guid product) => CountVersionAsync(kit.Client, product);

    private static Task<HttpResponseMessage> CountAsync(Kit kit, Guid product, Guid variant, int counted, string version) =>
        kit.Client.PostAsJsonAsync("/api/panel/stock/counts", new
        {
            productId = product, productVariantId = variant, countedQuantity = counted, expectedVersion = version,
        });

    /// <summary>Tam sayım: verilen varyant <paramref name="counted"/>, ürünün diğer varyantları güncel miktarlarıyla.</summary>
    private static async Task<HttpResponseMessage> FullCountAsync(
        Kit kit, Guid product, Guid variant, int counted, string version)
    {
        var rows = (await ImageAsync(kit, product)).Rows.Where(r => r.ProductVariantId is not null).ToList();
        var lines = rows.Select(r => new
        {
            productVariantId = r.ProductVariantId!.Value,
            countedQuantity = r.ProductVariantId == variant ? counted : r.Quantity,
        }).ToArray();
        return await kit.Client.PostAsJsonAsync("/api/panel/stock/full-counts",
            new { productId = product, lines, expectedVersion = version });
    }

    private static async Task ShouldBeCountStaleAsync(HttpResponseMessage response, string because)
    {
        using (response)
        {
            var raw = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{because}: {raw}");
            JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be("stock-count-stale", because);
        }
    }

    private static Task<int> AdjustmentsAsync(Kit kit, Guid product) => kit.ReadDbAsync(db => db.StockMovements
        .CountAsync(m => m.LicenseId == kit.LicenseId && m.ProductId == product
            && m.Reason == StockMovementReason.CountAdjustment));

    private static Task<int> BalanceAsync(Kit kit, Guid product) => kit.ReadDbAsync(db => db.StockMovements
        .Where(m => m.LicenseId == kit.LicenseId && m.ProductId == product).SumAsync(m => m.Quantity));

    /// <summary>Eksenli ürün, tek varyantı ve varyanta mal kabulüyle <paramref name="quantity"/> adet.</summary>
    private static async Task<(Guid Product, Guid Variant)> SeedVariantStockAsync(Kit kit, int quantity)
    {
        var (product, variant) = await kit.SeedVariantAsync();
        await kit.WithDbAsync(db =>
        {
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, ProductId = product, ProductVariantId = variant,
                Quantity = quantity, Reason = StockMovementReason.Entry, OccurredAt = Kit.StartedAt,
                CreatedAt = Kit.StartedAt,
            });
            return Task.CompletedTask;
        });
        return (product, variant);
    }

    /// <summary>Olaydan önceki görüntünün sürümüyle tekil ve tam sayım 409, fark yok; sürüm değişir, tekrar değiştirmez.</summary>
    private static async Task StaleAfterAsync(Setup s, string why, Func<Task> act, Func<Task> repeat)
    {
        var before = await CountVersionAsync(s.Kit, s.Product);
        var adjustments = await AdjustmentsAsync(s.Kit, s.Product);
        await act();
        await ShouldBeCountStaleAsync(await CountAsync(s.Kit, s.Product, s.Source, 10, before), $"{why}: tekil");
        await ShouldBeCountStaleAsync(await FullCountAsync(s.Kit, s.Product, s.Source, 10, before), $"{why}: tam");
        (await AdjustmentsAsync(s.Kit, s.Product)).Should().Be(adjustments, $"{why}: fark yazılmaz");
        var after = await CountVersionAsync(s.Kit, s.Product);
        after.Should().NotBe(before, why);
        await repeat();
        (await CountVersionAsync(s.Kit, s.Product)).Should().Be(after, $"{why}: tekrar sürümü değiştirmez");
    }

    /// <summary>Olay sürümü değiştirmez.</summary>
    private static async Task SameAfterAsync(Setup s, string why, Func<Task> act)
    {
        var before = await CountVersionAsync(s.Kit, s.Product);
        await act();
        (await CountVersionAsync(s.Kit, s.Product)).Should().Be(before, why);
    }

    /// <summary>Müşterinin iade edilebilir satırları (liste).</summary>
    private static async Task<List<Guid>> OptionIdsAsync(Setup s)
    {
        using var resp = await s.Kit.Client.GetAsync($"{ReturnsPath}/customers/{s.Customer}/orders");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        using var json = JsonDocument.Parse(raw);
        return json.RootElement.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("orderId").GetGuid())
            .ToList();
    }

    // ── Yardımcılar: istek ────────────────────────────────────────────────────

    private sealed record LineBody(Guid OrderId, int Version, string Kind, bool? RefundDamaged, Guid? NewVariantId);

    private sealed record RequestBody(
        Guid BatchId, Guid CustomerId, LineBody[] Lines, bool? OurFault, decimal? ShippingFee, int SettingsVersion);

    private static LineBody Line(Order order, string kind, bool? refund = null, Guid? target = null, int? version = null) =>
        new(order.Id, version ?? order.SyncVersion, kind, refund, target);

    private static RequestBody Request(Setup s, params LineBody[] lines) =>
        new(Guid.NewGuid(), s.Customer, lines, OurFault: false, ShippingFee: Fee, s.SettingsVersion);

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, RequestBody body) =>
        client.PostAsJsonAsync(ReturnsPath, body);

    private static async Task<ReturnResultDto> SaveOkAsync(HttpClient client, RequestBody body)
    {
        using var resp = await PostAsync(client, body);
        var result = await ExpectOkAsync(resp);
        result.BatchId.Should().Be(body.BatchId);
        return result;
    }

    private static async Task<ReturnResultDto> ExpectOkAsync(HttpResponseMessage resp)
    {
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<ReturnResultDto>(raw, Web)!;
    }

    private static async Task<ReturnResultDto> ResultAsync(HttpClient client, Guid batchId)
    {
        using var resp = await client.GetAsync($"{ReturnsPath}/{batchId}");
        return await ExpectOkAsync(resp);
    }

    private static async Task ExpectConflictAsync(HttpResponseMessage resp, string? title)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Conflict, raw);
            if (title is not null) JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be(title);
        }
    }

    /// <summary>Ret: verilen durum ve başlık, hiçbir şey yazılmaz.</summary>
    private static async Task RefusedAsync(Setup s, RequestBody body, HttpStatusCode status, string title, string because)
    {
        var before = await SnapshotAsync(s);
        using (var resp = await PostAsync(s.Kit.Client, body))
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(status, $"{because}: {raw}");
            JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be(title, because);
        }
        (await SnapshotAsync(s)).Should().BeEquivalentTo(before, $"{because}: ret hiçbir şey yazmaz");
    }

    /// <summary>Değişim notu açar: hedef 5, açık sayı bir artar, +850 ₺.</summary>
    private static async Task<Guid> ExchangeAsync(Setup s, string because)
    {
        var reserved = await ReservedAsync(s);
        var saved = await SaveOkAsync(s.Kit.Client, Request(s, Line(await SaleAsync(s), "Exchange", target: s.Target)));
        saved.Totals.Credit.Should().Be(850m, because);
        (await QuantityAsync(s, s.Target)).Should().Be(5, $"{because}: not hedefi düşmez");
        (await ReservedAsync(s)).Should().Be(reserved + 1, because);
        return saved.ExchangeNoteIds.Should().ContainSingle().Subject;
    }

    /// <summary>Notu iki kez aynı kararla kapatır: 204, açık sayı 0, hedef miktarı ve alacak, defter, mesaj aynı.</summary>
    private static async Task CloseTwiceAsync(Setup s, Guid note, string decision, int target, string because)
    {
        var before = await SnapshotAsync(s);
        for (var round = 0; round < 2; round++)
        {
            using var resp = await s.Kit.Client.PostAsJsonAsync($"{ReturnsPath}/pending-exchanges/{note}/close",
                new { status = decision });
            resp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
            (await QuantityAsync(s, s.Target)).Should().Be(target, $"{because}: {decision}");
            (await ReservedAsync(s)).Should().Be(0, $"{because}: {decision}");
        }
        (await SnapshotAsync(s)).Should().BeEquivalentTo(before, o => o.Excluding(x => x.OpenNotes),
            $"{because}: kapatma alacak, defter ve mesaj yazmaz");
    }

    // ── Yardımcılar: okuma ────────────────────────────────────────────────────

    private sealed record OrderRow(
        Guid Id, int SyncVersion, Guid? ReturnBatchId, ReturnKind? ReturnedAs, Guid? ProductId, Guid? ProductVariantId,
        DateTimeOffset? CancelledAt, StockCancellation? StockCancellation, decimal Price);

    private sealed record Snapshot(
        int Batches, int Notes, int OpenNotes, int Movements, int Transactions, List<decimal> Balances, int Messages,
        List<OrderRow> Orders);

    private static Task<Snapshot> SnapshotAsync(Setup s) =>
        s.Kit.ReadDbAsync(async db =>
        {
            var id = s.Kit.LicenseId;
            return new Snapshot(
                await db.ReturnBatches.CountAsync(b => b.LicenseId == id),
                await db.PendingExchanges.CountAsync(p => p.LicenseId == id),
                await db.PendingExchanges.CountAsync(p => p.LicenseId == id && p.Status == PendingExchangeStatus.Open),
                await db.StockMovements.CountAsync(m => m.LicenseId == id),
                await db.CustomerBalanceTransactions.CountAsync(t => t.LicenseId == id),
                await db.CustomerBalances.Where(b => b.LicenseId == id).OrderBy(b => b.Id).Select(b => b.Balance)
                    .ToListAsync(),
                await db.ReturnBatches.CountAsync(b => b.LicenseId == id && b.MessageText != null),
                await db.Orders.AsNoTracking().Where(o => o.LicenseId == id).OrderBy(o => o.Id)
                    .Select(o => new OrderRow(o.Id, o.SyncVersion, o.ReturnBatchId, o.ReturnedAs, o.ProductId,
                        o.ProductVariantId, o.CancelledAt, o.StockCancellation, o.Price))
                    .ToListAsync());
        });

    /// <summary>Kesişen paketlerde tek kazanan: kazananın bütün satırları pakete bağlı, kaybedenin özgün satırı
    /// dokunulmamış; alacak, not ve mesaj sayıları beklenen; hedefte hareket yok.</summary>
    private static async Task SingleWinnerAsync(
        Setup s, RequestBody winner, Order loserOwn, int targetMoves, int credits, int notes)
    {
        foreach (var line in winner.Lines)
            (await s.Kit.OrderAsync(line.OrderId)).ReturnBatchId.Should().Be(winner.BatchId);
        var own = await s.Kit.OrderAsync(loserOwn.Id);
        (own.ReturnBatchId, own.SyncVersion, own.UpdatedAt).Should().Be((null, loserOwn.SyncVersion, loserOwn.UpdatedAt),
            "kaybedenin özgün satırı geri alındı");
        (await s.Kit.MovementsAsync(loserOwn.Id)).Select(m => m.Quantity).Should().Equal([-1], "yalnız satış düşümü");
        var snapshot = await SnapshotAsync(s);
        (snapshot.Batches, snapshot.Transactions, snapshot.Notes, snapshot.Messages)
            .Should().Be((credits, credits, notes, credits));
        (await MovementCountAsync(s, s.Target)).Should().Be(targetMoves, "not hedefte hareket yazmaz");
    }

    private static Task<ReturnBatch> StoredBatchAsync(Setup s, Guid id) =>
        s.Kit.ReadDbAsync(db => db.ReturnBatches.AsNoTracking()
            .SingleAsync(b => b.LicenseId == s.Kit.LicenseId && b.Id == id));

    private static Task<int> BatchMessagesAsync(Setup s) =>
        s.Kit.ReadDbAsync(db => db.ReturnBatches.CountAsync(b =>
            b.LicenseId == s.Kit.LicenseId && (b.MessageText != null || b.MessageStatus != null)));

    private static Task<List<CustomerBalanceTransaction>> TransactionsAsync(Setup s) =>
        s.Kit.ReadDbAsync(db => db.CustomerBalanceTransactions.AsNoTracking()
            .Where(t => t.LicenseId == s.Kit.LicenseId).OrderBy(t => t.CreatedAt).ToListAsync());

    /// <summary>Varyantın defter toplamı.</summary>
    private static Task<int> QuantityAsync(Setup s, Guid variant) =>
        s.Kit.ReadDbAsync(db => db.StockMovements.AsNoTracking()
            .Where(m => m.LicenseId == s.Kit.LicenseId && m.ProductId == s.Product && m.ProductVariantId == variant)
            .SumAsync(m => m.Quantity));

    private static Task<int> MovementCountAsync(Setup s, Guid variant) =>
        s.Kit.ReadDbAsync(db => db.StockMovements.CountAsync(m =>
            m.LicenseId == s.Kit.LicenseId && m.ProductVariantId == variant));

    private sealed record BalanceRow(Guid ProductId, Guid? ProductVariantId, int Quantity, int? ReservedCount);

    /// <summary>Hedefin panelde sahibe görünen açık not sayısı (G26); satır yoksa 0.</summary>
    private static async Task<int> ReservedAsync(Setup s)
    {
        var rows = await s.Kit.Client.GetFromJsonAsync<List<BalanceRow>>(
            $"/api/panel/stock/balances?productId={s.Product}");
        return rows!.SingleOrDefault(r => r.ProductVariantId == s.Target)?.ReservedCount ?? 0;
    }

    // ── Fabrika ve kanca ──────────────────────────────────────────────────────

    /// <summary>Gerçek SQL Server, masaüstü ve iade sürüm kapıları ile panel eşiği bağlı; kayıt öncesi kanca.</summary>
    private sealed class RaceFactory(string connection) : RelationalApiFactory(connection)
    {
        public BeforeSaveHook Saves { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            [OrderReturnsConfiguredApiFactory.ConfigKey] = SalesSyncConfiguredApiFactory.MinClientVersion,
            [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Saves);
    }

    /// <summary>Koşulu tutan ilk kaydın hemen öncesinde gövdeyi bir kez koşturur; yeniden girmez.</summary>
    private sealed class BeforeSaveHook : SaveChangesInterceptor
    {
        private Func<DbContext, bool>? _when;
        private Func<Task>? _before;
        private int _running;

        public void Arm(Func<DbContext, bool> when, Func<Task> before)
        {
            _when = when;
            Volatile.Write(ref _before, before);
        }

        public void Disarm() => Volatile.Write(ref _before, null);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _before) is not null && _when is { } when && when(eventData.Context!)
                && Interlocked.CompareExchange(ref _running, 1, 0) == 0)
            {
                try
                {
                    if (Interlocked.Exchange(ref _before, null) is { } before) await before();
                }
                finally
                {
                    Volatile.Write(ref _running, 0);
                }
            }
            return result;
        }
    }
}
