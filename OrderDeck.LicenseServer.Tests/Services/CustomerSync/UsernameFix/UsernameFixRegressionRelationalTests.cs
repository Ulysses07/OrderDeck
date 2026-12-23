using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.Shoppers;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixFormsSeed;
using static OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix.UsernameFixTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmesinin S6 gerilemeleri gerçek SQL Server'da (spec 2026-12-22 §7 "Siparişler ve kargo dosyaları (S6)", §9,
/// §11–§13, §18; plan Görev 19). T'nin siparişleri, kargo dosyaları, alacağı ve bağları R'ye taşınır; taşınmayanlar (iade paketi,
/// değişim notu) T'de kalır ve okuyucuları kopya zincirini çözer. Her test düzeltmeyi uçtan (<c>POST username-fixes</c>) yapar,
/// sonra okuyucuları ve düzeltmeden sonra gelen yazımları sınar: iade ekranı, değişim notu, iade bildirimi, bakiye kartı, kargo
/// kararı, yayın dışı satış hesabı, stok defteri, T'nin Id'siyle gelen geç yazımlar, eski yazımla gelen sohbet satırı, Kaldır'ın
/// kapsamı ve Shopper'ın Siparişlerim'i. Kapatma anahtarı açıktır. Testcontainers kullandığı için canlı yayın sırasında
/// ÇALIŞTIRILMAZ. Kişisel veri yoktur: adlar ve metinler kimliklerden, telefonlar <see cref="TestPhone"/>'dan üretilir.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class UsernameFixRegressionRelationalTests : IAsyncLifetime
{
    private const string EnabledKey = $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}";

    /// <summary>İade edilen satışın fiyatı ve dönüş ücreti (G07): alacak 850.</summary>
    private const decimal Price = 1000m;
    private const decimal Fee = 150m;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly SqlServerContainerFixture _sql;
    private EnabledRelationalFactory _factory = null!;
    private UsernameFixTestKit _kit = null!;

    public UsernameFixRegressionRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _factory = new EnabledRelationalFactory(await _sql.CreateDatabaseAsync());
        _kit = await CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Kapatma anahtarı açık <see cref="RelationalApiFactory"/>. Satış senkronunun sürüm kapısı kitin WPF başlığını kabul
    /// eder (<c>shipment-decision</c> masaüstü komutudur).</summary>
    private sealed class EnabledRelationalFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            [EnabledKey] = "true",
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };
    }

    // ── İade (spec §7 "İadeler", §21 "Paket T'de, alacak R'de") ───────────────

    /// <summary>
    /// "Paket T'de, siparişleri R'de" (spec §7, §18): T'nin satışı düzeltmeden önce değişimle iade alındı (paket, değişim notu
    /// ve alacak T'ye çapalı), sonra düzeltme siparişleri R'ye taşır; paket ve not T'de kalır. R'nin iade ekranı kişiyi R ile
    /// tanır (T'nin eski bağlantısından da), T'nin iade edilmemiş kargolu satışını sunar, iade edilmişi paket bağını taşıdığı için
    /// yeniden sunmaz. Değişim notu R'nin kişisinden bulunur, müşterisi R'dir. İade bildirimi paketin çapasını (T) R'ye çözer ve
    /// mesaj R'nin, T'den geçen telefonuna gider.
    /// </summary>
    [Fact]
    public async Task Paket_T_de_siparisleri_R_de_iade_ekrani_degisim_notu_ve_bildirim_bulur()
    {
        var r = await ReturnedOnWrongThenFixedAsync();

        var (exchanged, kept) = (await _kit.Sales.OrderAsync(r.Exchanged.Id), await _kit.Sales.OrderAsync(r.Kept.Id));
        (exchanged.CustomerId, exchanged.ReturnBatchId).Should().Be((Hex(r.Real), (Guid?)r.BatchId),
            "iade edilen sipariş R'ye geçti, paket bağı onunla gitti");
        kept.CustomerId.Should().Be(Hex(r.Real));
        var batch = await BatchAsync(r.BatchId);
        var note = await _kit.Sales.ReadDbAsync(db => db.PendingExchanges.AsNoTracking().SingleAsync(p => p.Id == r.NoteId));
        (batch.WpfCustomerId, note.WpfCustomerId).Should().Be((r.Wrong.Id, r.Wrong.Id),
            "paket ve değişim notu taşınmaz, T'de kalır (karışık hâl)");

        foreach (var opened in new[] { r.Real.Id, r.Wrong.Id })
        {
            var options = await ReturnOptionsAsync(opened);
            options.CustomerId.Should().Be(r.Real.Id, "iade ekranı kişiyi R ile tanır");
            options.Orders.Select(o => o.OrderId).Should().Equal(new[] { r.Kept.Id },
                "T'nin iade edilmemiş satışı sunulur; iade edilmiş satış paketini taşıdığı için yeniden sunulmaz");
        }

        var listed = (await ExchangesAsync(r.Real.Id)).Items.Should().ContainSingle().Subject;
        (listed.Id, listed.CustomerId, listed.Handle, listed.Code).Should().Be(
            (r.NoteId, r.Real.Id, r.Real.Username, r.Exchanged.Code),
            "T'ye yazılmış not R'nin kişisinden bulunur; müşterisi ve tanıtıcısı R'nin, kodu kaynak siparişin");

        var sent = await NotifyAsync();

        sent.Should().ContainSingle("paketin bildirimi bir kez gider");
        (sent[0].To, sent[0].Template.Name).Should().Be(("90" + r.National, ReturnMessage.ExchangeTemplate),
            "paketin çapası T, R'ye çözülür; telefon ve izin R'nin (düzeltmede T'den geçti)");
        (await BatchAsync(r.BatchId)).MessageStatus.Should().Be(ReturnMessageStatus.Sent);
    }

    /// <summary>
    /// "Paket T'de, alacak hareketi R'de" (spec §21): paketin alacak hareketi (<see cref="ReturnBatch.CreditTransactionId"/>)
    /// düzeltmeyle R'ye taşınır, paket T'de kalır; ikisini müşteriyle eşitleyerek birleştiren bir okuyucu bu karışık hâlde bozulurdu.
    /// T'nin bakiyesi R'ninkine eklenir. Panelin bakiye kartı R'den de T'nin eski bağlantısından da R'nin bakiyesini ve paketin
    /// alacak hareketini gösterir.
    /// </summary>
    [Fact]
    public async Task Paket_T_de_alacak_hareketi_R_de_bakiye_R_de_gorunur()
    {
        const decimal realBefore = 30m;
        var r = await ReturnedOnWrongThenFixedAsync(realBefore);

        var batch = await BatchAsync(r.BatchId);
        batch.WpfCustomerId.Should().Be(r.Wrong.Id, "paket T'de kalır");
        batch.CreditTransactionId.Should().NotBeNull("ön koşul: paketin alacağı var");
        var credit = await _kit.Sales.ReadDbAsync(db => db.CustomerBalanceTransactions.AsNoTracking()
            .SingleAsync(t => t.Id == batch.CreditTransactionId));
        (credit.WpfCustomerId, credit.Amount, credit.Kind).Should().Be(
            (r.Real.Id, Price - Fee, ReturnBalanceWriter.KindRefundNet), "paketin alacak hareketi R'ye taşındı");
        (await BalancesAsync(r.Wrong, r.Real)).Should().Be((0m, realBefore + Price - Fee), "T'nin bakiyesi R'ye eklendi");

        foreach (var opened in new[] { r.Real.Id, r.Wrong.Id })
        {
            var card = await BalanceCardAsync(opened);
            card.GetProperty("balance").GetProperty("balance").GetDecimal().Should().Be(realBefore + Price - Fee,
                "bakiye kartı R'nin bakiyesini gösterir");
            var row = card.GetProperty("transactions").EnumerateArray()
                .Should().ContainSingle(t => t.GetProperty("id").GetGuid() == credit.Id,
                    "paketin alacak hareketi R'nin kartında").Subject;
            (row.GetProperty("amount").GetDecimal(), row.GetProperty("kind").GetString())
                .Should().Be((Price - Fee, ReturnBalanceWriter.KindRefundNet));
        }
    }

    // ── Kargo dosyaları (spec §7 "Kargo dosyaları") ───────────────────────────

    /// <summary>
    /// İki açık dosya (spec §7, §18): T'nin ve R'nin açık (Pending) dosyası var. Önizleme düzeltmeden sonra R'nin iki açık dosyası
    /// olacağını söyler. Dosyalar R'ye olduğu gibi geçer, birleşmez; siparişlerin dosya bağı değişmez. Sonraki
    /// <c>shipment-decision</c> (satır kapsamlı eski masaüstü bile) R'nin bütün açık dosyalarına birlikte uygulanır: ikisi de
    /// kargoya verilir.
    /// </summary>
    [Fact]
    public async Task Iki_acik_dosya_birlesmez_sonraki_shipment_decision_ikisini_kapatir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var ofWrong = await kit.OrderAsync(wrong);
        var ofReal = await kit.OrderAsync(real);
        var wrongFile = await kit.FileAsync(wrong, ShipmentStatus.Pending, ofWrong);
        var realFile = await kit.FileAsync(real, ShipmentStatus.Pending, ofReal);
        (await kit.PreviewAsync(wrong, real)).OpenShipmentFilesAfter.Should().Be(2,
            "ön koşul: önizleme R'nin iki açık dosyası olacağını söyler");

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

        (await kit.Sales.ShipmentsOfAsync(Hex(real))).Select(f => (f.Id, f.Status)).Should().BeEquivalentTo(
            new[] { (wrongFile.Id, ShipmentStatus.Pending), (realFile.Id, ShipmentStatus.Pending) },
            "T'nin dosyası R'ye olduğu gibi geçer, dosyalar birleşmez");
        (await kit.Sales.OrderAsync(ofWrong.Id)).ShipmentId.Should().Be(wrongFile.Id, "siparişin dosya bağı değişmez");
        (await kit.Sales.OrderAsync(ofReal.Id)).ShipmentId.Should().Be(realFile.Id);

        var version = (await kit.Sales.ShipmentAsync(realFile.Id)).Version;
        using (var decided = await kit.Sales.SendAsync(kit.Sales.ShipmentDecision(
                   Guid.NewGuid(), realFile.Id, ShipmentDecisionCommandHandler.ShipNow, version)))
            decided.StatusCode.Should().Be(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());

        (await kit.Sales.ShipmentsOfAsync(Hex(real))).Should().HaveCount(2)
            .And.OnlyContain(f => f.Status == ShipmentStatus.Shipped && f.ShippedAt != null,
                "karar R'nin bütün açık dosyalarına birlikte uygulanır");
    }

    // ── Yayın dışı satış (spec §7 "Yayın dışı satışlar") ──────────────────────

    /// <summary>
    /// Yayın dışı satışlar öbür siparişlerle taşınır (spec §7): PR #603'ün hâli, T ile R aynı grupta, son siparişi T'nin yayın dışı
    /// satışı; kişinin satış hesabı (<c>sales-actions</c>'ın <c>saleCustomerId</c>'si, <see cref="Services.CustomerSync.SaleAccountRule"/>)
    /// T'dir. Düzeltmeden sonra yayın dışı siparişler R'de ve R'nin satış işlemlerinde yayın dışı diye listelenir; satış hesabı
    /// R'den de T'nin eski bağlantısından da R'dir: panelin "Ürün ekle"si yeni satışı R'ye yazar.
    /// </summary>
    [Fact]
    public async Task Yayin_disi_siparisler_tasinir_satis_hesabi_R_olur()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var group = NewGroup();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), group);
        var real = await kit.RowAsync(realName, group: group);
        var offBroadcast = await kit.SessionAsync(DateOnly.FromDateTime(DateTime.UtcNow));
        var later = SalesCommandTestKit.StartedAt.AddDays(1);
        var offSales = new[]
        {
            await kit.OrderAsync(wrong, offBroadcast, o => o.AddedAt = later),
            await kit.OrderAsync(wrong, offBroadcast, o => o.AddedAt = later.AddMinutes(1)),
        };
        await kit.OrderAsync(real);
        (await SalesActionsAsync(real.Id)).GetProperty("saleCustomerId").GetString().Should().Be(Hex(wrong),
            "ön koşul: son siparişi T'nin, kişinin satış hesabı T");

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

        var offIds = offSales.Select(o => o.Id).ToList();
        (await kit.Sales.ReadDbAsync(db => db.Orders.AsNoTracking().Where(o => offIds.Contains(o.Id)).ToListAsync()))
            .Should().HaveCount(2).And.OnlyContain(o => o.CustomerId == Hex(real) && o.SessionId == offBroadcast,
                "yayın dışı siparişler oturumlarıyla birlikte R'ye taşındı");
        foreach (var opened in new[] { real.Id, wrong.Id })
        {
            var actions = await SalesActionsAsync(opened);
            actions.GetProperty("saleCustomerId").GetString().Should().Be(Hex(real), "satış hesabı R");
            actions.GetProperty("orders").EnumerateArray()
                .Where(o => o.GetProperty("offBroadcast").GetBoolean())
                .Select(o => o.GetProperty("id").GetGuid())
                .Should().BeEquivalentTo(offIds, "R'nin satış işlemleri taşınan yayın dışı satışları listeler");
        }
    }

    // ── Stok (spec §7 "Stok") ──────────────────────────────────────────────

    /// <summary>
    /// Stok defteri (spec §7, §18): <see cref="StockMovement"/> ürün ve <c>OrderId</c> ile bağlıdır, müşteri alanı yoktur; taşıma
    /// siparişin <c>SyncVersion</c>'ını artırmadığı için defter yazıcısı tetiklenmez. Düzeltme ve beş dakika sonraki süpürme (taşımayı
    /// yeniden koşar) ne hareket ekler ne var olanı değiştirir: satırların anlık görüntüsü, sayısı ve ürün başına toplamları birebir
    /// aynı. Defterde T'nin satışları ve biri iptalin telafisi, R'nin satışı ve elle giriş var.
    /// </summary>
    [Fact]
    public async Task Stok_hareketleri_ne_artar_ne_degisir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var (product, variant) = await kit.Sales.SeedVariantAsync();
        var sold = await kit.OrderAsync(wrong, shape: o => (o.ProductId, o.ProductVariantId) = (product, variant));
        var cancelled = await kit.OrderAsync(wrong, shape: o =>
        {
            (o.ProductId, o.ProductVariantId) = (product, variant);
            o.CancelledAt = SalesCommandTestKit.StartedAt.AddMinutes(30);
        });
        var ofReal = await kit.OrderAsync(real, shape: o => (o.ProductId, o.ProductVariantId) = (product, variant));
        foreach (var order in new[] { sold, cancelled, ofReal }) await kit.Sales.SeedSaleMovementAsync(order);
        await MovementAsync(product, variant, +1, StockMovementReason.CancelReturn, cancelled.Id);
        await MovementAsync(product, null, +5, StockMovementReason.Entry, orderId: null);
        var before = await LedgerAsync();
        before.Should().HaveCount(5, "ön koşul: üç satış, bir iptal telafisi, bir elle giriş");

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        await SweepAsync(wrong);

        var moved = await kit.Sales.ReadDbAsync(db => db.Orders.AsNoTracking()
            .Where(o => o.Id == sold.Id || o.Id == cancelled.Id).ToListAsync());
        moved.Should().HaveCount(2).And.OnlyContain(o => o.CustomerId == Hex(real) && o.SyncVersion == 1,
            "ön koşul: T'nin siparişleri R'ye taşındı, SyncVersion artmadı (defter tetiklenmez)");
        var after = await LedgerAsync();
        after.Should().Equal(before, "taşıma hiçbir hareket yazmaz ve var olanları değiştirmez");
        Totals(after).Should().Equal(Totals(before), "ürün başına stok toplamı aynı");
    }

    // ── Geç yazımlar (spec §7 "Düzeltmeden sonra T'nin Id'siyle gelen sipariş", §9, §11) ──

    /// <summary>
    /// Düzeltmeden sonra yönlendirmeyi henüz çekmemiş bilgisayar T'nin Id'siyle yazar (spec §9 "Kimliğe göre gelen yollar", §11):
    /// oturum denetleyicisinin <c>orders/sync</c>'i, satış denetleyicisinin <c>sales/backfill</c>'i ve <c>shipments/sync</c>.
    /// Yeni sipariş ve yeni dosya R'nin Id'siyle yazılır; taşınmış dosyanın güncellemesi onu kopyaya geri götürmez, taşınmış
    /// siparişin güncellemesi müşteriyi hiç yazmaz. Lisans mod Off'tadır: masaüstü siparişin ve dosyanın yazıcısıdır.
    /// </summary>
    [Fact]
    public async Task Duzeltmeden_sonra_T_Idsiyle_gelen_siparis_dosya_ve_oturum_R_ye_yazilir()
    {
        var kit = _kit;
        await ModeOffAsync();
        var (wrongName, realName) = NewSpellings();
        var wrong = await kit.RowAsync(wrongName, NewPhone());
        var real = await kit.RowAsync(realName);
        var session = await kit.SessionAsync();
        var movedOrder = await kit.OrderAsync(wrong, session);
        var movedFile = await kit.FileAsync(wrong, ShipmentStatus.Pending, movedOrder);

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        (await kit.Sales.OrderAsync(movedOrder.Id)).CustomerId.Should().Be(Hex(real), "ön koşul: sipariş taşındı");

        var (viaSessions, viaBackfill, newFile) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await PushOkAsync(PostAsync("orders/sync", new
        {
            orders = new[]
            {
                OrderItem(viaSessions, session, wrong, 200m),
                OrderItem(movedOrder.Id, session, wrong, movedOrder.Price),
            },
        }));
        await PushOkAsync(PostAsync("sales/backfill", new
        {
            sessions = Array.Empty<object>(), orders = new[] { OrderItem(viaBackfill, session, wrong, 300m) },
            shipments = Array.Empty<object>(), catalogAware = false, replicaId = Guid.NewGuid(), protocol = 2, seenMode = 0,
        }));
        await PushOkAsync(PostAsync("shipments/sync", new
        {
            shipments = new[]
            {
                FileItem(newFile, wrong, ShipmentStatus.Pending, 200m),
                FileItem(movedFile.Id, wrong, ShipmentStatus.Held, movedFile.CumulativeAmount),
            },
        }));

        var orderIds = new[] { viaSessions, viaBackfill, movedOrder.Id };
        var fileIds = new[] { newFile, movedFile.Id };
        var stored = await kit.Sales.ReadDbAsync(async db => new
        {
            Orders = await db.Orders.AsNoTracking().Where(o => orderIds.Contains(o.Id))
                .ToDictionaryAsync(o => o.Id, o => o.CustomerId),
            Files = await db.Shipments.AsNoTracking().Where(s => fileIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => new { s.CustomerId, s.Status }),
        });
        stored.Orders.Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [viaSessions] = Hex(real), [viaBackfill] = Hex(real), [movedOrder.Id] = Hex(real),
        }, "T'nin Id'siyle gelen siparişler R'ye yazılır; taşınmış siparişin güncellemesi müşteriyi yazmaz");
        stored.Files.Should().BeEquivalentTo(new Dictionary<Guid, object>
        {
            [newFile] = new { CustomerId = Hex(real), Status = ShipmentStatus.Pending },
            [movedFile.Id] = new { CustomerId = Hex(real), Status = ShipmentStatus.Held },
        }, "yeni dosya R'ye yazılır; taşınmış dosyanın güncellemesi onu kopyaya geri götürmez");
    }

    // ── Sohbet (spec §9 S5 kural 1, §11) ──────────────────────────────────

    /// <summary>
    /// Eski yazımla telefonsuz sohbet satırı (S5 kural 1, spec §11): PR #603'ün hâli, telefonlu T ile R aynı grupta ve kişinin temsil
    /// satırı T. Düzeltmeden sonra temsil satırı R'dir. Bir bilgisayar eski yazımla, telefonsuz (sohbetten açılmış) yeni bir satır
    /// iter: takma ada bakılmaz, satır gerçekten başka bir hesaptır; yeni asıl kayıt açılır, yönlendirme dönmez, R'ye hiçbir şey
    /// yazılmaz. R'nin kişisine girmez ve temsil satırı olmaz: R'nin kartı R'yi temsil satırı ve tek hesap gösterir, yeni satırın
    /// kartı ayrı bir kişidir.
    /// </summary>
    [Fact]
    public async Task Eski_yazimla_telefonsuz_sohbet_itisi_ayri_asil_kayit_acar_temsil_satiri_olmaz()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var group = NewGroup();
        var wrong = await kit.RowAsync(wrongName, NewPhone(), group);
        var real = await kit.RowAsync(realName, group: group);
        await kit.OrderAsync(real);
        (await CardAsync(real.Id)).GetProperty("customerId").GetString().Should().Be(Hex(wrong),
            "ön koşul (PR #603): telefonlu T kişinin temsil satırı");

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        (await CardAsync(real.Id)).GetProperty("customerId").GetString().Should().Be(Hex(real),
            "ön koşul: düzeltmeden sonra temsil satırı R");
        var realAfterFix = await kit.ReloadAsync(real);

        var chat = Guid.NewGuid();
        var body = await PushCustomerAsync(new
        {
            id = chat, platform = wrong.Platform, username = wrongName, updatedAt = DateTimeOffset.UtcNow, format = 2,
        });

        body.GetProperty("redirects").EnumerateArray().Should().BeEmpty("takma ad sohbet satırına uygulanmaz");
        var opened = await ProjectionAsync(chat);
        (opened.MergedIntoId, opened.Username, opened.Phone, opened.GroupId).Should().Be(
            ((Guid?)null, wrongName, (string?)null, (string?)null), "eski yazımla yeni asıl kayıt açıldı");
        (await kit.ReloadAsync(real)).Should().BeEquivalentTo(realAfterFix, "R'ye hiçbir şey yazılmadı");

        var card = await CardAsync(real.Id);
        (card.GetProperty("customerId").GetString(), card.GetProperty("wpfCustomerProjectionId").GetGuid())
            .Should().Be((Hex(real), real.Id), "R'nin kişisinin temsil satırı R kalır");
        card.GetProperty("identities").EnumerateArray().Select(i => i.GetProperty("customerId").GetString())
            .Should().Equal(new[] { Hex(real) }, "yeni satır R'nin kişisine girmez");
        (await CardAsync(chat)).GetProperty("customerId").GetString().Should().Be(chat.ToString("N"),
            "yeni satır ayrı bir kişidir");
    }

    // ── Kaldır (spec §9, §13, §18 "Kaldır kapsamı") ───────────────────────

    /// <summary>
    /// Kaldır'ın kapsamı uçtan uca (S4, S5 kural 6–7; spec §9 #6–#8, §13). T'nin kendi formu düzeltmede gönderim listesine girer
    /// ve akışta R'nin adıyla iner. Kaldır'dan sonra eski yazımla gelen yeni formlar (biri R'den farklı telefonla, biri R'nin
    /// telefonuyla) listeye girmez, takma ad işaret almaz, akışta eski yazımla iner; masaüstünün o yazımla açtığı müşteri itilince
    /// (R'nin telefonunu taşısa da) ayrı asıl kayıt olur. Listedeki form Kaldır'dan sonra da R'ye akar. R KVKK ile silinince 3b'nin
    /// yazım düzeltmesi işareti düzeltme kaydından okunur, takma adın Kaldır'ından değil: düzeltmeden önce yazılmış, kimseye bağlı
    /// olmayan ve T'nin yazımını kanıtında taşıyan banka eşleşmesi boşaltılır; liste, takma ad satırı ve akıştaki yeniden yazım
    /// silmeden sonra da sürer. Yazım çifti alt çizgi değil bir harf farkıdır: banka anahtarları
    /// (<see cref="BankTextNormalizer.UsernameKey"/>) farklı olsun ki 3b'yi bugünkü arama değil düzeltme kaydının işareti kapsasın.
    /// </summary>
    [Fact]
    public async Task Kaldir_kapsami_uctan_uca()
    {
        var kit = _kit;
        var (wrongName, realName) = TypoSpellings();
        BankTextNormalizer.UsernameKey(wrongName).Should().NotBe(BankTextNormalizer.UsernameKey(realName),
            "ön koşul: 3b'yi düzeltme kaydının işareti kapsar, bugünkü arama değil");
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName);
        var listed = await SettledFormAsync(kit, phone, f => f.InstagramUsername = wrongName);
        var (bankTx, preFix) = await PreFixMatchAsync(wrongName);

        var fixedWith = await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        var aliasId = fixedWith.GetProperty("aliasId").GetGuid();
        var recordId = await RecordIdAsync(wrong);
        (await ListedAsync(kit, recordId)).Should().Equal(new[] { listed.Id }, "ön koşul: T'nin formu listede");

        // 1) Listedeki form R'ye akar.
        (await FlowAsync(kit)).Single(i => i.Id == listed.Id).InstagramUsername.Should().Be(realName);

        using (var removed = await kit.Sales.Client.DeleteAsync(
                   $"/api/panel/customers/{real.Id:N}/username-aliases/{aliasId:N}"))
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent, await removed.Content.ReadAsStringAsync());
        (await AliasRowAsync(kit, aliasId)).RemovedAt.Should().NotBeNull("ön koşul: takma ad Kaldır'ıldı");

        // 2) Kaldır'dan sonra eski yazımla gelen yeni formlar ve onlardan açılan müşteri.
        var otherPhone = await SubmitAsync(_factory, kit, NewPhone(phone), instagram: wrongName);
        var samePhone = await SubmitAsync(_factory, kit, phone, instagram: wrongName);
        (await ListedAsync(kit, recordId)).Should().Equal(new[] { listed.Id }, "Kaldır'dan sonra liste büyümez");
        var alias = await AliasRowAsync(kit, aliasId);
        (alias.ConflictSeenAt, alias.ConflictSubmissionId).Should().Be(NoMark,
            "Kaldır'dan sonra farklı telefonlu form takma adı işaretlemez");
        await SettleAsync(kit, otherPhone.Id, samePhone.Id);
        var flow = await FlowAsync(kit);
        flow.Where(i => i.Id == otherPhone.Id || i.Id == samePhone.Id).Select(i => i.InstagramUsername)
            .Should().Equal(new[] { wrongName, wrongName }, "yeni formlar akışta eski yazımla iner");
        flow.Single(i => i.Id == listed.Id).InstagramUsername.Should().Be(realName, "listedeki form Kaldır'dan sonra da R'ye akar");

        var desk = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var pushed = await PushCustomerAsync(new
        {
            id = desk, platform = wrong.Platform, username = wrongName, phone, phoneChangedAt = now, updatedAt = now,
            format = 2,
        });
        pushed.GetProperty("redirects").EnumerateArray().Should().BeEmpty("Kaldır'dan sonra takma ad yedeği yok");
        var separate = await ProjectionAsync(desk);
        (separate.MergedIntoId, separate.Username).Should().Be(((Guid?)null, wrongName),
            "R'nin telefonunu taşısa da ayrı asıl kayıt");

        // 3) R KVKK ile silinir: 3b'nin işareti düzeltme kaydından, Kaldır'dan bağımsız.
        var shopper = await kit.ShopperAsync(phone);
        await kit.LinkAsync(shopper, real.Platform, realName, real.Id);
        using (var di = _factory.Services.CreateScope())
            (await di.ServiceProvider.GetRequiredService<ShopperPurgeService>().PurgeAsync(shopper, CancellationToken.None))
                .Should().NotBeNull();

        (await kit.ReloadAsync(real)).PurgedAt.Should().NotBeNull("R silindi");
        var scrubbed = await kit.Sales.ReadDbAsync(async db => new
        {
            Evidence = await db.PaymentMatches.AsNoTracking().Where(m => m.Id == preFix).Select(m => m.Evidence).SingleAsync(),
            Description = await db.BankTransactions.AsNoTracking().Where(t => t.Id == bankTx).Select(t => t.Description)
                .SingleAsync(),
        });
        scrubbed.Should().BeEquivalentTo(new { Evidence = (string?)null, Description = (string?)null },
            "düzeltmeden önceki eski yazımlı kanıt T'nindir; işaret Kaldır'dan sonra da düzeltme kaydından gelir");
        (await ListedAsync(kit, recordId)).Should().Equal(new[] { listed.Id }, "liste silmeden sonra da kalır");
        (await AliasRowAsync(kit, aliasId)).Should().NotBeNull("takma ad satırı silmeden sonra da kalır");
        (await FlowAsync(kit)).Single(i => i.Id == listed.Id).InstagramUsername.Should().Be(realName,
            "R silindikten sonra da listedeki form R'nin adıyla iner (mezar taşına çarpar)");
    }

    // ── Shopper (spec §12) ───────────────────────────────────────────────

    /// <summary>
    /// Siparişlerim (spec §12): Shopper'ın bağı T'de (telefonu T'ninkini kanıtlıyor) ve Siparişlerim bağın müşterisinin
    /// siparişlerini okur (<c>ShopperBroadcastersController.GetOrders</c>, <c>WpfCustomerId</c>). Düzeltme bağı R'ye taşır (R'nin
    /// T'den geçen telefonunu kanıtlıyor) ve siparişleri de: Siparişlerim R'nin kendi siparişlerini ve taşınanları birlikte gösterir.
    /// </summary>
    [Fact]
    public async Task Siparislerim_R_nin_ve_tasinan_siparisleri_birlikte_gosterir()
    {
        var kit = _kit;
        var (wrongName, realName) = NewSpellings();
        var phone = NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone);
        var real = await kit.RowAsync(realName);
        var ofWrong = new[] { await kit.OrderAsync(wrong), await kit.OrderAsync(wrong) };
        var ofReal = await kit.OrderAsync(real);
        var shopper = await kit.ShopperAsync(phone);
        var link = await kit.LinkAsync(shopper, wrong.Platform, wrongName, wrong.Id);
        using var app = ShopperClient(shopper, phone);
        (await MyOrdersAsync(app)).Should().BeEquivalentTo(ofWrong.Select(o => o.Id),
            "ön koşul: bağ T'de, Siparişlerim yalnız T'nin siparişlerini gösterir");

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));

        (await kit.LinkTargetsAsync(link)).Should().BeEquivalentTo(new Dictionary<Guid, Guid?> { [link] = real.Id },
            "bağ R'ye taşındı ve R'nin telefonunu kanıtlıyor");
        (await MyOrdersAsync(app)).Should().BeEquivalentTo(ofWrong.Select(o => o.Id).Append(ofReal.Id),
            "Siparişlerim R'nin ve taşınan siparişleri birlikte gösterir");
    }

    // ── Kurulum ────────────────────────────────────────────────────────────

    /// <summary>Düzeltmeden önce T'de iade alınmış, sonra düzeltilmiş çift (<see cref="ReturnedOnWrongThenFixedAsync"/>).</summary>
    private sealed record Returned(
        WpfCustomerProjection Wrong, WpfCustomerProjection Real, Order Exchanged, Order Kept, Guid BatchId, Guid NoteId,
        string National);

    /// <summary>
    /// İade kuralı ve WhatsApp hattı açık lisansta T (telefonlu, WhatsApp izinli, adı damgalı) ve R (telefonsuz; istenirse bakiyeli).
    /// T'nin iki kargolanmış 1000'lik satışı var; ürünlüsü düzeltmeden önce panelin iade kaydıyla (<see cref="ReturnService"/>)
    /// değişimle iade alınır: paket, değişim notu ve 850'lik alacak T'ye çapalanır, bildirim kayıttaki hattan bekler. Öbür satış
    /// iade edilmez. Sonra T → R düzeltmesi uçtan yapılır.
    /// </summary>
    private async Task<Returned> ReturnedOnWrongThenFixedAsync(decimal realBalance = 0m)
    {
        var kit = _kit;
        await ReturnsOnAsync();
        await ConnectLineAsync();
        var (wrongName, realName) = NewSpellings();
        var national = TestPhone.NewNational();
        var stamp = DateTimeOffset.UtcNow.AddDays(-1);
        var wrong = await kit.RowAsync(wrongName, "+90" + national, shape: w =>
        {
            w.PhoneChangedAt = stamp;
            (w.FullName, w.FullNameChangedAt) = ($"ad-{Guid.NewGuid():N}", stamp);
            (w.WhatsAppConsent, w.WhatsAppConsentChangedAt) = (true, stamp);
        });
        var real = await kit.RowAsync(realName);
        if (realBalance != 0m) await kit.BalanceAsync(real, realBalance);
        var (product, source) = await kit.Sales.SeedVariantAsync();
        var target = await TargetVariantAsync(product);
        var exchanged = await ShippedSaleAsync(wrong, o => (o.ProductId, o.ProductVariantId) = (product, source));
        await kit.Sales.SeedSaleMovementAsync(exchanged);
        var kept = await ShippedSaleAsync(wrong);

        var saved = await SaveReturnAsync(new SaveReturnRequest(Guid.NewGuid(), wrong.Id,
            [new ReturnLineRequest(exchanged.Id, exchanged.SyncVersion, ReturnKind.Exchange, null, target)],
            OurFault: false, ShippingFee: Fee, SettingsVersion: 0));
        saved.Totals.Should().Be(new ReturnTotals(Price, Fee, Price - Fee), "ön koşul: 1000'lik değişim, 150 dönüş ücreti");
        saved.MessageStatus.Should().Be(nameof(ReturnMessageStatus.Pending), "ön koşul: bildirim kayıttaki hattan bekliyor");
        var noteId = saved.ExchangeNoteIds.Should().ContainSingle("ön koşul: değişim notu açıldı").Subject;
        (await BatchAsync(saved.BatchId)).WpfCustomerId.Should().Be(wrong.Id, "ön koşul: paketin çapası düzeltmeden önce T");

        await OkAsync(await kit.PostFixAsync(wrong.Id, await kit.FixBodyAsync(wrong, real)));
        return new Returned(wrong, real, exchanged, kept, saved.BatchId, noteId, national);
    }

    /// <summary>Satırın kargolanmış (Shipped) dosyasında 1000'lik satış, devredilmiş bir yayında.</summary>
    private async Task<Order> ShippedSaleAsync(WpfCustomerProjection row, Action<Order>? shape = null)
    {
        var file = await _kit.Sales.SeedShipmentAsync(Hex(row), ShipmentStatus.Shipped, Price, derived: false);
        return await _kit.OrderAsync(row, shape: o =>
        {
            o.Price = Price;
            o.ShipmentId = file.Id;
            o.ShipmentSetAt = SalesCommandTestKit.StartedAt.AddHours(3);
            shape?.Invoke(o);
        });
    }

    /// <summary>Ürünün değişim hedefi: aynı eksende (beden) başka, etkin bir varyant.</summary>
    private async Task<Guid> TargetVariantAsync(Guid product)
    {
        var id = Guid.NewGuid();
        await _kit.Sales.WithDbAsync(db =>
        {
            db.ProductVariants.Add(new ProductVariant
            {
                Id = id, LicenseId = _kit.LicenseId, ProductId = product, Axis1Value = "L",
                Barcode = Guid.NewGuid().ToString("N"), CreatedAt = SalesCommandTestKit.StartedAt,
                UpdatedAt = SalesCommandTestKit.StartedAt,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    /// <summary>Lisansın iade kuralını açar (<see cref="License.StockCancellationEnabledAt"/>).</summary>
    private Task ReturnsOnAsync() =>
        _kit.Sales.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == _kit.LicenseId)).StockCancellationEnabledAt =
                DateTimeOffset.UtcNow.AddHours(-1));

    /// <summary>Lisansı mod Off'a geçirir (yalnız kip alanları): masaüstünün push'u siparişi ve dosyayı yazar.</summary>
    private Task ModeOffAsync() =>
        _kit.Sales.WithDbAsync(async db =>
        {
            var license = await db.Licenses.SingleAsync(l => l.Id == _kit.LicenseId);
            (license.SalesSyncMode, license.SalesSyncModeChangedAt) = (SalesSyncMode.Off, DateTimeOffset.UtcNow);
        });

    /// <summary>Lisansın etkin WhatsApp hattı (<see cref="WhatsAppAccountService.UpsertAsync"/>); kimlikler üretilir.</summary>
    private async Task ConnectLineAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<WhatsAppAccountService>().UpsertAsync(
            _kit.LicenseId,
            new WhatsAppAccountUpsert($"waba-{Guid.NewGuid():N}", $"pn-{Guid.NewGuid():N}", TestPhone.NewE164(),
                $"wa-{Guid.NewGuid():N}", null, null),
            CancellationToken.None);
        result.Ok.Should().BeTrue("ön koşul: hat bağlandı");
    }

    /// <summary>Lisansın bir stok hareketi; iş ve yazım anı yayının başından.</summary>
    private Task MovementAsync(Guid product, Guid? variant, int quantity, StockMovementReason reason, Guid? orderId) =>
        _kit.Sales.WithDbAsync(db =>
        {
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = _kit.LicenseId, ProductId = product, ProductVariantId = variant,
                Quantity = quantity, Reason = reason, OrderId = orderId,
                OccurredAt = SalesCommandTestKit.StartedAt.AddMinutes(40), CreatedAt = SalesCommandTestKit.StartedAt.AddMinutes(40),
            });
            return Task.CompletedTask;
        });

    /// <summary>
    /// Düzeltmeden önce yazılmış, kimseye bağlı olmayan banka eşleşmesi: açıklaması eski yazımı taşır, kanıtı eşleştiricinin
    /// önerisiz biçimiyle T'nin banka anahtarını (<c>conflict:username={anahtar},iban-memory</c>). Hareketin ve eşleşmenin Id'si.
    /// </summary>
    private async Task<(Guid Transaction, Guid Match)> PreFixMatchAsync(string wrongName)
    {
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = _kit.LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000),
            ObifinAccountId = 6, BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 250m,
            Currency = "TL", OccurredAt = at, FetchedAt = at, Description = $"HAVALE {wrongName}",
            RawJson = $$"""{"Aciklama":"HAVALE {{wrongName}}"}""",
        };
        var match = new PaymentMatch
        {
            Id = Guid.NewGuid(), LicenseId = _kit.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
            Layer = PaymentMatchLayer.None, Confidence = 0m,
            Evidence = $"conflict:username={BankTextNormalizer.UsernameKey(wrongName)},iban-memory",
            CreatedAt = at, UpdatedAt = at,
        };
        await _kit.Sales.WithDbAsync(db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(match);
            return Task.CompletedTask;
        });
        return (tx.Id, match.Id);
    }

    /// <summary>
    /// Bir harf farkıyla yazım çifti (eksik "e"): yanlış "ornekhsap…" ve gerçek "ornek_hesap…", aynı üretilmiş sonekle. Kimlik
    /// anahtarları da banka anahtarları da farklıdır (alt çizgi farkında banka anahtarı aynı olurdu).
    /// </summary>
    private static (string Wrong, string Real) TypoSpellings()
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        return ($"ornekhsap{suffix}", $"ornek_hesap{suffix}");
    }

    // ── Okuma ve istek ───────────────────────────────────────────────────

    private async Task<ReturnResultDto> SaveReturnAsync(SaveReturnRequest request)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReturnService>()
            .SaveAsync(_kit.LicenseId, _kit.TenantId, null, request, CancellationToken.None);
    }

    /// <summary>İade ekranının seçenek okuması (<c>GET returns/customers/{id}/orders</c>'ın servisi).</summary>
    private async Task<ReturnOptionsDto> ReturnOptionsAsync(Guid customer)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReturnQueries>()
            .OptionsAsync(_kit.LicenseId, customer, CancellationToken.None);
    }

    /// <summary>Kişinin açık değişim notları (<c>GET returns/pending-exchanges?customerId=</c>'nin servisi).</summary>
    private async Task<PendingExchangePage> ExchangesAsync(Guid customer)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReturnQueries>().PendingExchangesAsync(
            _kit.LicenseId, customer, null, null, ReturnQueries.DefaultExchangePage, CancellationToken.None);
    }

    private Task<ReturnBatch> BatchAsync(Guid id) =>
        _kit.Sales.ReadDbAsync(db => db.ReturnBatches.AsNoTracking().SingleAsync(b => b.LicenseId == _kit.LicenseId && b.Id == id));

    /// <summary>
    /// İade bildirim işinin bir koşusu (Hangfire'ın yapacağı gibi kendi kapsamında), Graph'a gitmeyen göndericiyle ve G09'un
    /// şablonları onaylı katalogla; gönderilen şablonlar.
    /// </summary>
    private async Task<IReadOnlyList<SentTemplate>> NotifyAsync()
    {
        var sender = new RecordingSender();
        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<LicenseDbContext>();
        var accounts = new WhatsAppAccountService(
            db, services.GetRequiredService<IDataProtectionProvider>(), Options.Create(new WhatsAppOptions()));
        var messaging = new WhatsAppMessagingService(db, sender, accounts, NullLogger<WhatsAppMessagingService>.Instance);
        var job = ActivatorUtilities.CreateInstance<ReturnNotificationJob>(
            services, accounts, (IWhatsAppTemplateCatalog)new ApprovedCatalog(), messaging, TimeProvider.System);
        await job.RunAsync(CancellationToken.None);
        return sender.Templates;
    }

    /// <summary>T'nin ve R'nin bakiye tutarları (satırı yoksa 0).</summary>
    private Task<(decimal Wrong, decimal Real)> BalancesAsync(WpfCustomerProjection wrong, WpfCustomerProjection real) =>
        _kit.Sales.ReadDbAsync(async db =>
        {
            var balances = await db.CustomerBalances.AsNoTracking()
                .Where(b => b.LicenseId == _kit.LicenseId && (b.WpfCustomerId == wrong.Id || b.WpfCustomerId == real.Id))
                .ToDictionaryAsync(b => b.WpfCustomerId, b => b.Balance);
            return (balances.GetValueOrDefault(wrong.Id), balances.GetValueOrDefault(real.Id));
        });

    /// <summary>Panelin bakiye kartı (<c>GET api/panel/customers/{id}/balance</c>), kiracının istemcisiyle.</summary>
    private Task<JsonElement> BalanceCardAsync(Guid customer) => GetOkAsync($"/api/panel/customers/{customer:N}/balance");

    /// <summary>Müşteri kartı (<c>GET api/panel/customers/{id}</c>).</summary>
    private Task<JsonElement> CardAsync(Guid customer) => GetOkAsync($"/api/panel/customers/{customer:N}");

    /// <summary>Kartın satış işlemleri (<c>GET api/panel/customers/{id}/sales-actions</c>).</summary>
    private Task<JsonElement> SalesActionsAsync(Guid customer) =>
        GetOkAsync($"/api/panel/customers/{customer:N}/sales-actions");

    private async Task<JsonElement> GetOkAsync(string path)
    {
        using var resp = await _kit.Sales.Client.GetAsync(path);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<JsonElement>(raw, Web);
    }

    /// <summary>Yayıncı bilgisayarının tek satırlık müşteri itişi (<c>wpf-customers/sync</c>); yanıt gövdesi.</summary>
    private async Task<JsonElement> PushCustomerAsync(object item)
    {
        using var resp = await _kit.Sales.Client.PostAsJsonAsync(
            $"/api/v1/licenses/{_kit.LicenseId}/wpf-customers/sync", new { customers = new[] { item } });
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<JsonElement>(raw, Web);
    }

    private Task<HttpResponseMessage> PostAsync(string path, object body) =>
        _kit.Sales.Client.PostAsJsonAsync($"/api/v1/licenses/{_kit.LicenseId}/{path}", body);

    private static async Task PushOkAsync(Task<HttpResponseMessage> request)
    {
        using var resp = await request;
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    /// <summary>Masaüstünün sipariş öğesi (v1 biçimi; geri doldurmada da aynı alanlar), müşterisi verilen satırın Id'si.</summary>
    private static object OrderItem(Guid id, Guid session, WpfCustomerProjection customer, decimal price) => new
    {
        id, sessionId = session, customerId = Hex(customer), platform = customer.Platform, username = customer.Username,
        displayName = (string?)null, messageText = $"yorum-{Guid.NewGuid():N}", code = "A1", price,
        addedAt = SalesCommandTestKit.StartedAt.AddMinutes(20), printedAt = (DateTimeOffset?)SalesCommandTestKit.StartedAt.AddMinutes(21),
        cancelledAt = (DateTimeOffset?)null, cancelReason = (string?)null, isShippingFee = false, isBackupPromoted = false,
        isTentativeBackup = false,
    };

    /// <summary>Masaüstünün dosya öğesi (v1), müşterisi verilen satırın Id'si.</summary>
    private static object FileItem(Guid id, WpfCustomerProjection customer, ShipmentStatus status, decimal amount) => new
    {
        id, customerId = Hex(customer), status = status.ToString(), cumulativeAmount = amount,
        createdAt = SalesCommandTestKit.StartedAt.AddHours(3),
        heldAt = status == ShipmentStatus.Held ? SalesCommandTestKit.StartedAt.AddHours(4) : (DateTimeOffset?)null,
        shippedAt = (DateTimeOffset?)null,
    };

    /// <summary>Satırın kaydedilmiş hâli, izlenmeden (kopyalar dahil).</summary>
    private Task<WpfCustomerProjection> ProjectionAsync(Guid id) =>
        _kit.Sales.ReadDbAsync(db => db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == id));

    /// <summary>T'nin düzeltme kaydının Id'si.</summary>
    private Task<Guid> RecordIdAsync(WpfCustomerProjection wrong) =>
        _kit.Sales.ReadDbAsync(db => db.CustomerUsernameFixRecords.AsNoTracking()
            .Where(r => r.LicenseId == _kit.LicenseId && r.WrongCustomerId == wrong.Id).Select(r => r.Id).SingleAsync());

    /// <summary>Zamanlanmış süpürmenin koşusu (Hangfire'ın yapacağı gibi kendi kapsamında).</summary>
    private async Task SweepAsync(WpfCustomerProjection wrong)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<UsernameFixSweepJob>()
            .RunAsync(_kit.LicenseId, wrong.Id, CancellationToken.None);
    }

    /// <summary>Stok defterinin bir satırı (bütün kolonlar).</summary>
    private sealed record LedgerRow(
        Guid Id, Guid ProductId, Guid? ProductVariantId, int Quantity, StockMovementReason Reason, Guid? OrderId,
        Guid? RequestId, string? Note, DateTimeOffset OccurredAt, DateTimeOffset CreatedAt, Guid? CreatedByOperatorId);

    /// <summary>Lisansın stok defteri, Id sırasıyla.</summary>
    private Task<List<LedgerRow>> LedgerAsync() =>
        _kit.Sales.ReadDbAsync(db => db.StockMovements.AsNoTracking()
            .Where(m => m.LicenseId == _kit.LicenseId)
            .OrderBy(m => m.Id)
            .Select(m => new LedgerRow(m.Id, m.ProductId, m.ProductVariantId, m.Quantity, m.Reason, m.OrderId, m.RequestId,
                m.Note, m.OccurredAt, m.CreatedAt, m.CreatedByOperatorId))
            .ToListAsync());

    /// <summary>Defterin ürün ve varyant başına işaretli toplamı (bakiye saklanmaz, toplamdır).</summary>
    private static List<(Guid Product, Guid? Variant, int Total)> Totals(IEnumerable<LedgerRow> rows) =>
        rows.GroupBy(r => (r.ProductId, r.ProductVariantId))
            .Select(g => (g.Key.ProductId, g.Key.ProductVariantId, g.Sum(r => r.Quantity)))
            .OrderBy(t => t.ProductId).ThenBy(t => t.ProductVariantId)
            .ToList();

    /// <summary>Telefonu doğrulanmış Shopper'ın uygulama istemcisi: doğrudan imzalanmış erişim jetonuyla.</summary>
    private HttpClient ShopperClient(Guid shopperId, string phone)
    {
        string bearer;
        using (var scope = _factory.Services.CreateScope())
            (bearer, _) = scope.ServiceProvider.GetRequiredService<JwtTokenService>().IssueShopperToken(shopperId, phone, 0);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client;
    }

    /// <summary>Shopper'ın bu lisanstaki Siparişlerim'i (<c>GET shopper/broadcasters/{licenseId}/orders</c>): sipariş Id'leri.</summary>
    private async Task<List<Guid>> MyOrdersAsync(HttpClient app)
    {
        using var resp = await app.GetAsync($"/api/v1/shopper/broadcasters/{_kit.LicenseId}/orders?limit=100");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<JsonElement>(raw, Web).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("id").GetGuid()).ToList();
    }

    private static async Task<JsonElement> OkAsync(HttpResponseMessage resp)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            return JsonSerializer.Deserialize<JsonElement>(raw, Web);
        }
    }

    // ── Sahte WhatsApp sağlayıcısı ───────────────────────────────────────

    private sealed record SentTemplate(string PhoneNumberId, string To, WhatsAppTemplate Template);

    /// <summary>Graph'a gitmeyen sağlayıcı: şablon çağrılarını kaydeder, her birini kabul eder.</summary>
    private sealed class RecordingSender : IWhatsAppSender
    {
        private readonly List<SentTemplate> _templates = new();

        public IReadOnlyList<SentTemplate> Templates
        {
            get
            {
                lock (_templates) return _templates.ToList();
            }
        }

        public Task<WhatsAppSendResult> SendTextAsync(
            WhatsAppSendContext ctx, string toPhoneE164, string text, CancellationToken ct = default) =>
            throw new InvalidOperationException("İade bildirimi serbest metin göndermez.");

        public Task<WhatsAppSendResult> SendTemplateAsync(
            WhatsAppSendContext ctx, string toPhoneE164, WhatsAppTemplate template, CancellationToken ct = default)
        {
            lock (_templates) _templates.Add(new SentTemplate(ctx.PhoneNumberId, toPhoneE164, template));
            return Task.FromResult(WhatsAppSendResult.Success($"wamid.{Guid.NewGuid():N}"));
        }
    }

    /// <summary>Meta'nın onaylı şablon listesi: G09'un sahip onaylı üç şablonu.</summary>
    private sealed class ApprovedCatalog : IWhatsAppTemplateCatalog
    {
        public Task<GraphResult<IReadOnlyList<WabaTemplate>>> ListApprovedAsync(
            string wabaId, string access, CancellationToken ct) =>
            Task.FromResult(GraphResult<IReadOnlyList<WabaTemplate>>.Success(new[]
            {
                Approved(ReturnMessage.ExchangeTemplate, ReturnMessage.ExchangeBody),
                Approved(ReturnMessage.RefundTemplate, ReturnMessage.RefundBody),
                Approved(ReturnMessage.DamagedTemplate, ReturnMessage.DamagedBody),
            }));

        public Task<GraphResult<IReadOnlyList<WabaTemplate>>> ListAllAsync(
            string wabaId, string access, CancellationToken ct) => throw new NotSupportedException();

        public Task<GraphResult<WhatsAppTemplateCreated>> CreateAsync(
            string wabaId, string access, string name, string category, string language,
            WhatsAppTemplateDraft draft, CancellationToken ct) => throw new NotSupportedException();

        public Task<GraphResult<bool>> UpdateAsync(
            string templateId, string access, WhatsAppTemplateDraft draft, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<GraphResult<bool>> DeleteAsync(
            string wabaId, string access, string templateId, string name, CancellationToken ct) =>
            throw new NotSupportedException();

        private static WabaTemplate Approved(string name, string body) => new(
            Id: Guid.NewGuid().ToString("N"), Name: name, Language: ReturnMessage.LanguageCode, Category: "UTILITY",
            Status: "APPROVED", HeaderText: null, BodyText: body, FooterText: null, Buttons: [],
            ParameterCount: WhatsAppTemplateShape.CountBodyParams(body).Count, ParameterExamples: [],
            UnsupportedReason: null, RejectedReason: null);
    }
}
