using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.Data;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.LicenseServer.Tools;
using Xunit;
using Item = OrderDeck.LicenseServer.Tests.Controllers.Licenses.OrderSyncV2Tests.Item;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Tools;

/// <summary>
/// G38 · İki aşamalı açılışın geri dönüş provası, aynı genişletilmiş SQL Server veritabanında sırayla başlatılan gerçek
/// sunucularla. X: iade kuralını tanımayan, bölüm yetkilerini uygulayan geri dönüş hedefi (PM kararı: yayın dışı satış
/// sürümü), <c>ReturnRollbackHosts.proj</c> ile git'ten derlenmiş ayrı süreç. A: ilk iade sunucusu (güncel ağaç), süreç
/// içinde. İkinci iade sürümü (B) henüz yok: B → A dönüşü aynı ağacın yeniden başlatılmasıyla sınanır (damga, cihaz kanıtı,
/// not kararları ve stok yeniden başlatmada korunur). Hiçbir aşamada iki sunucu aynı anda istek almaz; durum ayrı SQL
/// bağlantısıyla okunur. Giriş bilgileri, kimlikler ve müşteri verisi koşumda üretilir.
/// </summary>
public sealed partial class ReturnRollbackRelationalTests
{
    private const string HostsProj = "OrderDeck.LicenseServer.Tests/TestHelpers/ReturnRollbackHosts.proj";
    private const string BuildCommand = $"dotnet build {HostsProj} -m:1";
    private const decimal Price = 1000m;
    private const decimal Fee = 150m;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Sürüm imajına giren yollar (<c>ReturnRollbackHosts.proj</c>'taki <c>Files</c>).</summary>
    private static readonly string[] ImagePaths =
    [
        "OrderDeck.LicenseServer", "OrderDeck.PdfParsing", "OrderDeck.Shared",
        "Directory.Build.targets", "Directory.Packages.props", "global.json",
    ];

    /// <summary>X'in sabit commit'i; tek kaynak <c>ReturnRollbackHosts.proj</c>'taki <c>Version</c> satırı.</summary>
    private static readonly Lazy<string> XSha = new(() =>
        System.Xml.Linq.XDocument.Load(OperatorScopePreflight.FindRepoFile(HostsProj)).Descendants("Version")
            .Single(v => (string)v.Attribute("Include")! == "X").Attribute("Sha")!.Value);

    // Prodda sürümler aynı JWT anahtarını paylaşır.
    private readonly string _signingKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    // ================================================================================================================
    // X → A → X → A (açılış) → A
    // ================================================================================================================

    /// <summary>
    /// X dolu yetki şemasını kurar, sahip satış yazar, kapalı bölüm 403. A göçü (G10) ekler; damga boş. Damga boşken
    /// X'e dönülür: sahip oturumu v1 ve v2 yazar, kargo sonrası iptal eski kuralla +1 olur (eski Shipped iptali, 0 ve 2),
    /// kapalı bölüm hâlâ 403, maskeler aynı; X'in doğrulaması cihaz kanıtı değildir. A'ya geçince doğrulama yenilenir ve
    /// komut açar. Açık sürümden uyumlu sürüme (A) dönüş: <c>/ready</c> başarılı, damga ve kanıt aynı; satış, kargo sonrası
    /// iptal ve geri alması, kargo öncesi iptal ve geri alması güncel sürümden <c>CatalogAware=true</c> ile v2 ve v1'de
    /// ikişer kez, her adımda net stok ve hareket sayısı ayrı bağlantıyla; fiziksel iade (0, 2), hasarlı (−1, 2, sıfır
    /// fire) ve eski Shipped iptalinin hasarlı dönüşü (−1, 3, −1 fire); ikinci POST reddedilir; eski sürüm 409. Karşı
    /// örnek ayrı veritabanında: kural açıldıktan sonra X kargo sonrası iptali yeniden işlerken yanlış +1 yazar.
    /// </summary>
    [ReturnRollbackVersionsFact]
    public async Task GeriDonus_OnceUyum_SonraEtkin_GuncelOrdersSync()
    {
        AssertPinsCurrent();
        var connection = await sql.CreateDatabaseAsync();
        Seed seed;
        Guid soldOnX;
        int[] masks;

        // X: iade öncesi yetki sunucusu, dolu yetki şeması.
        await using (var x = await StartAsync("X", connection))
        {
            (await MigrationsAsync(connection)).Should().NotContain(m => m.EndsWith("_OrderReturns", StringComparison.Ordinal));
            seed = await SeedAsync(connection);
            using var owner = await OwnerAsync(x, seed);
            await LicenseCallOnAsync(owner, "activate", seed, CurrentAgent);
            soldOnX = await ProductAsync(connection, seed.License);
            await PushAsync(owner, seed, v2: true, Sale(soldOnX));
            await PairAsync(connection, seed, soldOnX, (-1, 1), "X satış");
            await StaffChecksAsync(x, seed, "X");
            masks = await MasksAsync(connection, seed.License);
        }

        // A: genişletme; damga boş.
        await using (var a = await StartAsync("A", connection))
        {
            await ReadyAsync(a, "A ilk");
            (await MigrationsAsync(connection)).Should().Contain(m => m.EndsWith("_OrderReturns", StringComparison.Ordinal));
            (await MasksAsync(connection, seed.License)).Should().Equal(masks, "genişletme maskeleri değiştirmez");
            (await StampOnAsync(connection, seed.License)).Should().BeNull("göç damgayı boş bırakır");
            await StaffChecksAsync(a, seed, "A ilk");
            using var owner = await OwnerAsync(a, seed);
            await LicenseCallOnAsync(owner, "validate", seed, CurrentAgent);
        }

        // Damga boşken geri dönüş hedefi X: sahip yazar, kapalı bölüm 403.
        Guid oldShipped, oldShippedOrder;
        Guid customer;
        await using (var x = await StartAsync("X", connection))
        {
            using var owner = await OwnerAsync(x, seed);
            var v1 = await ProductAsync(connection, seed.License);
            await PushAsync(owner, seed, v2: false, Sale(v1));
            await PairAsync(connection, seed, v1, (-1, 1), "X'e dönüş v1 satış");
            var v2 = await ProductAsync(connection, seed.License);
            await PushAsync(owner, seed, v2: true, Sale(v2));
            await PairAsync(connection, seed, v2, (-1, 1), "X'e dönüş v2 satış");

            customer = Guid.NewGuid();
            await ProjectionAsync(connection, seed.License, customer);
            var shipped = await ShipmentAsync(connection, seed.License, customer, ShipmentStatus.Shipped);
            oldShipped = await ProductAsync(connection, seed.License);
            var sale = Sale(oldShipped) with { CustomerId = customer.ToString("N"), ShipmentId = shipped };
            oldShippedOrder = sale.Id;
            await PushAsync(owner, seed, v2: true, sale);
            await PushAsync(owner, seed, v2: true, Cancel(sale));
            await PairAsync(connection, seed, oldShipped, (0, 2), "X'te eski Shipped iptali (damga boş, eski kural)");

            await LicenseCallOnAsync(owner, "validate", seed, CurrentAgent);
            await StaffChecksAsync(x, seed, "X geri");
            (await MasksAsync(connection, seed.License)).Should().Equal(masks, "X'e dönüş maskeleri değiştirmez");
        }

        // A: X'in doğrulaması kanıt değil; A'da yenilenince açılır.
        DateTimeOffset stamp;
        await using (var a = await StartAsync("A", connection))
        {
            var (exit, text) = await EnableOnAsync(connection, seed.License);
            exit.Should().Be(1, $"X'teki doğrulama kanıt yazmaz, cihaz A'da yeniden doğrulanmalı: {text}");
            using var owner = await OwnerAsync(a, seed);
            await LicenseCallOnAsync(owner, "validate", seed, CurrentAgent);
            (exit, text) = await EnableOnAsync(connection, seed.License);
            exit.Should().Be(0, text);
            stamp = (await StampOnAsync(connection, seed.License))!.Value;
        }

        // Açık sürümden (B) uyumlu sürüme (A) dönüş: aynı ağaç yeniden başlar.
        await using (var a = await StartAsync("A", connection))
        {
            await ReadyAsync(a, "B → A");
            (await StampOnAsync(connection, seed.License)).Should().Be(stamp, "damga geri dönüşte korunur");
            (await EvidenceAsync(connection, seed.License)).Should().BeTrue("cihaz kanıtı geri dönüşte korunur");
            await StaffChecksAsync(a, seed, "B → A");
            (await MasksAsync(connection, seed.License)).Should().Equal(masks);
            using var owner = await OwnerAsync(a, seed);

            // Satış (−1, 1).
            var sold = await ProductAsync(connection, seed.License);
            var sale = Sale(sold);
            await TwiceBothAsync(owner, seed, connection, sale, sold, (-1, 1), "satış");

            // Kargo sonrası iptal (−1, 1) ve geri alması (−1, 1).
            var shipped = await ShipmentAsync(connection, seed.License, customer, ShipmentStatus.Shipped);
            var late = await ProductAsync(connection, seed.License);
            var lateSale = Sale(late) with { CustomerId = customer.ToString("N"), ShipmentId = shipped };
            await PushAsync(owner, seed, v2: true, lateSale);
            await TwiceBothAsync(owner, seed, connection, Cancel(lateSale), late, (-1, 1), "kargo sonrası iptal");
            (await DecisionAsync(connection, lateSale.Id)).Should().Be(StockCancellation.AfterShipment);
            await TwiceBothAsync(owner, seed, connection, lateSale, late, (-1, 1), "kargo sonrası iptalin geri alması");

            // Kargo öncesi iptal (0, 2) ve geri alması (−1, 3).
            var pending = await ShipmentAsync(connection, seed.License, customer, ShipmentStatus.Pending);
            var early = await ProductAsync(connection, seed.License);
            var earlySale = Sale(early) with { CustomerId = customer.ToString("N"), ShipmentId = pending };
            await PushAsync(owner, seed, v2: true, earlySale);
            await TwiceBothAsync(owner, seed, connection, Cancel(earlySale), early, (0, 2), "kargo öncesi iptal");
            (await DecisionAsync(connection, earlySale.Id)).Should().Be(StockCancellation.BeforeShipment);
            await TwiceBothAsync(owner, seed, connection, earlySale, early, (-1, 3), "kargo öncesi iptalin geri alması");

            // Fiziksel iade (0, 2), hasarlı (−1, 2, sıfır fire), eski Shipped iptalinin hasarlısı (−1, 3, −1 fire).
            var settings = await ShippingSettingsAsync(connection, seed.License);
            var refunded = await ProductAsync(connection, seed.License);
            var refundSale = Sale(refunded) with { CustomerId = customer.ToString("N"), ShipmentId = shipped };
            var damaged = await ProductAsync(connection, seed.License);
            var damagedSale = Sale(damaged) with { CustomerId = customer.ToString("N"), ShipmentId = shipped };
            await PushAsync(owner, seed, v2: true, refundSale);
            await PushAsync(owner, seed, v2: true, damagedSale);

            await ReturnTwiceAsync(owner, connection, seed, customer, settings, refunded, (0, 2), "fiziksel iade",
                await LineAsync(connection, refundSale.Id, "Refund", null));
            await ReturnTwiceAsync(owner, connection, seed, customer, settings, damaged, (-1, 2), "hasarlı",
                await LineAsync(connection, damagedSale.Id, "Damaged", false));
            (await MovementsOfAsync(connection, damagedSale.Id)).Should()
                .Equal((-1, StockMovementReason.Sale), (0, StockMovementReason.Waste));
            await ReturnTwiceAsync(owner, connection, seed, customer, settings, oldShipped, (-1, 3),
                "eski Shipped iptalinin hasarlı dönüşü", await LineAsync(connection, oldShippedOrder, "Damaged", false));
            (await MovementsOfAsync(connection, oldShippedOrder)).Should()
                .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn), (-1, StockMovementReason.Waste));
            (await RequestIdsAsync(connection, seed.License)).Should().Be(0, "RequestId yalnız kimlikli mal kabulünde dolu");

            // İlk satırlar değişmez.
            await PairAsync(connection, seed, soldOnX, (-1, 1), "X'teki ilk satış");

            // Eski sürüm yazamaz (G15).
            foreach (var v2 in new[] { false, true })
            {
                using var refused = await SendPushAsync(owner, seed, v2, OldAgent, Sale(sold));
                refused.StatusCode.Should().Be(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
                (await JsonDocument.ParseAsync(await refused.Content.ReadAsStreamAsync())).RootElement
                    .GetProperty("title").GetString().Should().Be("client-update-required");
            }
        }

        await RedShippedCancelOnXAsync();
    }

    /// <summary>
    /// Karşı örnek (ayrı veritabanı, yeşil provada kullanılmaz): kural A'da açıldıktan sonra X'e dönülürse X kargo sonrası
    /// iptali yeniden işlerken kuralı tanımaz ve +1 yazar (doğrusu −1 kalmaktı). Bu yüzden açılıştan sonra en eski güvenli
    /// hedef A'dır.
    /// </summary>
    private async Task RedShippedCancelOnXAsync()
    {
        var connection = await sql.CreateDatabaseAsync();
        Seed seed;
        await using (await StartAsync("X", connection))
            seed = await SeedAsync(connection);

        Item sale;
        Guid product;
        await using (var a = await StartAsync("A", connection))
        {
            using var owner = await OwnerAsync(a, seed);
            await LicenseCallOnAsync(owner, "activate", seed, CurrentAgent);
            await LicenseCallOnAsync(owner, "validate", seed, CurrentAgent);
            (await EnableOnAsync(connection, seed.License)).Exit.Should().Be(0);
            var customer = Guid.NewGuid();
            var shipped = await ShipmentAsync(connection, seed.License, customer, ShipmentStatus.Shipped);
            product = await ProductAsync(connection, seed.License);
            sale = Sale(product) with { CustomerId = customer.ToString("N"), ShipmentId = shipped };
            await PushAsync(owner, seed, v2: true, sale);
            await PairAsync(connection, seed, product, (-1, 1), "karşı örnek: A'da satış");
        }

        await using (var x = await StartAsync("X", connection))
        {
            using var owner = await OwnerAsync(x, seed);
            await PushAsync(owner, seed, v2: true, Cancel(sale));
            await PairAsync(connection, seed, product, (0, 2),
                "karşı örnek: X iade kuralını tanımaz, açılıştan sonra kargo sonrası iptali yanlışlıkla +1 sayar");
            output.WriteLine("Karşı örnek: açılıştan sonra X'te kargo sonrası iptal (−1, 1) yerine (0, 2) yazdı.");
        }
    }

    // ================================================================================================================
    // Notlar ve mesaj geri dönüşte
    // ================================================================================================================

    /// <summary>
    /// Açık lisansta (B) iki değişim notu açılır: toplam +1850 ₺ tek alacak (iki 1000 ₺ satır, ücret bir kez düşer),
    /// tek mesaj. A'ya dönülür: <c>/ready</c> başarılı, notlardan birinin hedefinde olağan satış yazılır (5 → 4), iki not
    /// açık kalır; panelden biri “Gönderildi”, diğeri “İptal” ile kapanır. B'ye dönülüp kararlar yinelenir: açık sayı 0, hedefte yalnız tek satış −1, ilk alacaklar ve
    /// mesaj sabit; aynı pakete ikinci POST reddedilir, bakiye ve bildirim artmaz. B ile A aynı ağaçtır (yeniden başlatma).
    /// </summary>
    [Fact]
    public async Task NotDurumuVeMesaj_GeriDonusteKorunur()
    {
        var connection = await sql.CreateDatabaseAsync();
        Seed seed;
        Guid product, target, customer, batch, shipped;
        Guid[] notes;
        Snapshot reference;
        object request;
        var receiptId = Guid.NewGuid();

        // B: açılış ve iki not.
        await using (var b = await StartAsync("A", connection))
        {
            await ReadyAsync(b, "B");
            seed = await SeedAsync(connection);
            using var owner = await OwnerAsync(b, seed);
            await LicenseCallOnAsync(owner, "activate", seed, CurrentAgent);
            await LicenseCallOnAsync(owner, "validate", seed, CurrentAgent);
            (await EnableOnAsync(connection, seed.License)).Exit.Should().Be(0);

            (product, var source, target) = await SizedProductAsync(connection, seed.License);
            await ReceiveAsync(owner, product, target, receiptId, HttpStatusCode.Created);
            await CheckSalesPathsAsync(owner, seed, connection);
            customer = Guid.NewGuid();
            await ProjectionAsync(connection, seed.License, customer);
            shipped = await ShipmentAsync(connection, seed.License, customer, ShipmentStatus.Shipped);
            var settings = await ShippingSettingsAsync(connection, seed.License);
            var first = Sale(product) with { ProductVariantId = source, CustomerId = customer.ToString("N"), ShipmentId = shipped };
            var second = Sale(product) with { ProductVariantId = source, CustomerId = customer.ToString("N"), ShipmentId = shipped };
            await PushAsync(owner, seed, v2: true, first);
            await PushAsync(owner, seed, v2: true, second);

            batch = Guid.NewGuid();
            request = new
            {
                batchId = batch, customerId = customer,
                lines = new[]
                {
                    await LineAsync(connection, first.Id, "Exchange", null, target),
                    await LineAsync(connection, second.Id, "Exchange", null, target),
                },
                ourFault = false, shippingFee = Fee, settingsVersion = settings,
            };
            using var saved = await owner.PostAsJsonAsync("/api/panel/returns", request);
            var raw = await saved.Content.ReadAsStringAsync();
            saved.StatusCode.Should().Be(HttpStatusCode.OK, raw);
            var result = JsonSerializer.Deserialize<ReturnResultDto>(raw, Web)!;
            notes = result.ExchangeNoteIds;
            notes.Should().HaveCount(2);
            result.Totals.Credit.Should().Be(2 * Price - Fee);
            reference = await SnapshotAsync(connection, seed.License, target);
            reference.Open.Should().Be(2);
            reference.Target.Should().Be((5, 1), "not hedefi düşmez");
            reference.Messages.Should().ContainSingle();
        }

        // A: olağan satış ve elle kapatma.
        await using (var a = await StartAsync("A", connection))
        {
            await ReadyAsync(a, "B → A");
            using var owner = await OwnerAsync(a, seed);
            await ReceiveAsync(owner, product, target, receiptId, HttpStatusCode.OK);
            await CheckSalesPathsAsync(owner, seed, connection);
            (await SnapshotAsync(connection, seed.License, target)).Target.Should().Be((5, 1));
            await PushAsync(owner, seed, v2: true, Sale(product) with { ProductVariantId = target });
            var afterSale = await SnapshotAsync(connection, seed.License, target);
            afterSale.Target.Should().Be((4, 2), "olağan satış hedefi düşer");
            afterSale.Open.Should().Be(2, "satış notu aramaz");
            await CloseAsync(owner, notes[0], "Dispatched");
            await CloseAsync(owner, notes[1], "Cancelled");
        }

        // B: kararlar yinelenir.
        await using (var b = await StartAsync("A", connection))
        {
            await ReadyAsync(b, "A → B");
            using var owner = await OwnerAsync(b, seed);
            await ReceiveAsync(owner, product, target, receiptId, HttpStatusCode.OK);
            (await RequestIdsAsync(connection, seed.License)).Should().Be(1);
            await CheckSalesPathsAsync(owner, seed, connection);
            await CloseAsync(owner, notes[0], "Dispatched");
            await CloseAsync(owner, notes[1], "Cancelled");
            using (var again = await owner.PostAsJsonAsync("/api/panel/returns", request))
                again.StatusCode.Should().Be(HttpStatusCode.Conflict, await again.Content.ReadAsStringAsync());

            var final = await SnapshotAsync(connection, seed.License, target);
            final.Open.Should().Be(0);
            final.Target.Should().Be((4, 2), "hedefte yalnız tek satış −1");
            final.Credits.Should().Equal(reference.Credits, "ilk alacaklar sabit");
            final.Balances.Should().Equal(reference.Balances, "bakiye artmaz");
            final.Messages.Should().Equal(reference.Messages, "mesaj sabit, bildirim artmaz");
            final.Batches.Should().Be(1);
        }
    }

    // ================================================================================================================
    // Olaylar
    // ================================================================================================================

    private static async Task ReceiveAsync(HttpClient owner, Guid productId, Guid productVariantId, Guid requestId,
        HttpStatusCode expected)
    {
        using var response = await owner.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId, productVariantId, quantity = 5, requestId });
        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync());
    }

    private static async Task CheckSalesPathsAsync(HttpClient owner, Seed seed, string connection)
    {
        var replicaId = seed.Replica;
        var product = await ProductAsync(connection, seed.License);
        var sale = Sale(product);
        var session = new
        {
            id = Guid.NewGuid(), title = "Prova", startedAt = Kit.StartedAt, endedAt = Kit.StartedAt.AddHours(2),
            platforms = "youtube", release = true, unsentLabelCount = 0,
        };
        var shipment = new
        {
            id = Guid.NewGuid(), customerId = sale.CustomerId, status = "shipped", cumulativeAmount = Price,
            createdAt = Kit.StartedAt, shippedAt = Kit.StartedAt.AddHours(3),
        };
        var paths = new (string Path, object Body)[]
        {
            ("sessions/sync", new { sessions = new[] { session }, replicaId, protocol = 2, seenMode = 0 }),
            ("orders/sync", new { orders = new[] { sale }, catalogAware = true }),
            ("shipments/sync", new { shipments = new[] { shipment }, replicaId, protocol = 2, seenMode = 0 }),
            ("sales/backfill", new
            {
                sessions = Array.Empty<object>(), orders = new[] { sale }, shipments = Array.Empty<object>(),
                catalogAware = true, replicaId, protocol = 2, seenMode = 0,
            }),
            ("sales/commands", new
            {
                commandId = Guid.NewGuid(), replicaId, protocol = 2, seenMode = 0, kind = "cancel",
                payload = new { items = new[] { sale.Id }, reason = "customer" },
                expected = new[] { new { orderId = sale.Id, version = 1 } },
            }),
        };

        foreach (var (path, body) in paths)
        {
            var url = $"/api/v1/licenses/{seed.License}/{path}";
            using var old = await OrderReturnsClientGateTests.SendAsync(owner, url, body, OldAgent);
            old.StatusCode.Should().Be(HttpStatusCode.Conflict, path);
            (await Kit.ProblemAsync(old)).GetProperty("title").GetString().Should().Be("client-update-required", path);

            using var current = await OrderReturnsClientGateTests.SendAsync(owner, url, body, CurrentAgent);
            if (path == "sales/commands")
            {
                current.StatusCode.Should().Be(HttpStatusCode.Conflict, path);
                (await Kit.ProblemAsync(current)).GetProperty("title").GetString().Should().Be("mode-off");
            }
            else
                current.StatusCode.Should().Be(HttpStatusCode.OK, $"{path} {await current.Content.ReadAsStringAsync()}");
        }
        await using var db = StockFixDatabase.Open(connection);
        var savedSession = await db.StreamSessions.SingleAsync(s => s.Id == session.id);
        savedSession.EndedAt.Should().NotBeNull();
        savedSession.ReleasedAt.Should().NotBeNull();
        (await db.Shipments.SingleAsync(s => s.Id == shipment.id)).Status.Should().Be(ShipmentStatus.Shipped);
        (await db.Orders.SingleAsync(o => o.Id == sale.Id)).OriginReplicaId.Should().Be(replicaId);
        (await MovementsOfAsync(connection, sale.Id)).Should().Equal((-1, StockMovementReason.Sale));
    }

    /// <summary>Aynı durumu v2 ve v1 biçiminde ikişer kez gönderir; her gönderimden sonra çift aynı kalır.</summary>
    private async Task TwiceBothAsync(
        HttpClient owner, Seed seed, string connection, Item item, Guid product, (int Net, int Count) expected, string step)
    {
        foreach (var v2 in new[] { true, true, false, false })
        {
            await PushAsync(owner, seed, v2, item);
            await PairAsync(connection, seed, product, expected, $"{step} ({(v2 ? "v2" : "v1")})");
        }
    }

    /// <summary>İade paketini kaydeder, aynı paketi ikinci kez gönderir (409); çift ve alacak sayısı ikinciden sonra aynı.</summary>
    private async Task ReturnTwiceAsync(
        HttpClient owner, string connection, Seed seed, Guid customer, int settings, Guid product,
        (int Net, int Count) expected, string step, object line)
    {
        var request = new
        {
            batchId = Guid.NewGuid(), customerId = customer, lines = new[] { line }, ourFault = false, shippingFee = Fee,
            settingsVersion = settings,
        };
        using (var saved = await owner.PostAsJsonAsync("/api/panel/returns", request))
            saved.StatusCode.Should().Be(HttpStatusCode.OK, $"{step}: {await saved.Content.ReadAsStringAsync()}");
        await PairAsync(connection, seed, product, expected, step);
        var credits = (await SnapshotAsync(connection, seed.License, product)).Credits;
        using (var again = await owner.PostAsJsonAsync("/api/panel/returns", request))
            again.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{step}: ikinci POST");
        await PairAsync(connection, seed, product, expected, $"{step} ikinci POST");
        (await SnapshotAsync(connection, seed.License, product)).Credits.Should().Equal(credits, $"{step}: alacak artmaz");
    }

    private static Item Sale(Guid product) => OrderSyncV2Tests.NewItem(null) with
    {
        ProductId = product, Price = Price, AddedAt = SoldAt, PrintedAt = SoldAt.AddMinutes(1),
    };

    private static Item Cancel(Item sale) => sale with { CancelledAt = CancelledAt, CancelReason = "customer" };

    // ================================================================================================================
    // HTTP
    // ================================================================================================================

    private static Task<HttpResponseMessage> SendPushAsync(HttpClient owner, Seed seed, bool v2, string agent, Item item)
    {
        object body = v2
            ? new { orders = new[] { item }, catalogAware = true, replicaId = seed.Replica, protocol = 2, seenMode = 0, format = 2 }
            : new { orders = new[] { item }, catalogAware = true };
        return OrderReturnsClientGateTests.SendAsync(owner, $"/api/v1/licenses/{seed.License}/orders/sync", body, agent);
    }

    private static async Task PushAsync(HttpClient owner, Seed seed, bool v2, Item item)
    {
        using var response = await SendPushAsync(owner, seed, v2, CurrentAgent, item);
        var raw = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        if (v2)
            JsonSerializer.Deserialize<List<OrderSyncV2Tests.V2Result>>(raw, Web)!
                .Should().OnlyContain(r => r.Status != "rejected", raw);
    }

    private static async Task LicenseCallOnAsync(HttpClient owner, string action, Seed seed, string? agent)
    {
        object body = action == "activate"
            ? new { licenseKey = seed.LicenseKey, hardwareFingerprint = seed.Device, machineName = (string?)null }
            : new { licenseKey = seed.LicenseKey, hardwareFingerprint = seed.Device, salesSyncQueueEmpty = true };
        using var response = await OrderReturnsClientGateTests.SendAsync(owner, $"/api/v1/licenses/{action}", body, agent);
        response.IsSuccessStatusCode.Should().BeTrue($"{action}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task CloseAsync(HttpClient owner, Guid note, string decision)
    {
        using var response = await owner.PostAsJsonAsync($"/api/panel/returns/pending-exchanges/{note}/close",
            new { status = decision });
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    private static async Task ReadyAsync(Server server, string stage)
    {
        using var client = server.CreateClient(null);
        using var response = await client.GetAsync("/ready");
        response.StatusCode.Should().Be(HttpStatusCode.OK, stage);
    }

    /// <summary>Sahip oturumu (masaüstü ve panel aynı jeton).</summary>
    private static async Task<HttpClient> OwnerAsync(Server server, Seed seed)
    {
        using var anonymous = server.CreateClient(null);
        using var login = await anonymous.PostAsJsonAsync("/api/v1/auth/login", new { email = seed.OwnerEmail, password = seed.Phrase });
        login.StatusCode.Should().Be(HttpStatusCode.OK, $"{server.Image}: sahip girişi");
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("token").GetString();
        return server.CreateClient(new AuthenticationHeaderValue("Bearer", token));
    }

    /// <summary>Stok bölümü kapalı eleman: stok 403, sipariş 200 (güncel panel başlığıyla).</summary>
    private static async Task StaffChecksAsync(Server server, Seed seed, string stage)
    {
        using var anonymous = server.CreateClient(null);
        anonymous.DefaultRequestHeaders.TryAddWithoutValidation(OperatorPanelVersion.Header, ReturnRollbackHostFactory.PanelMin);
        using var login = await anonymous.PostAsJsonAsync("/api/v1/auth/operator-login",
            new { email = seed.StaffEmail, password = seed.Phrase });
        login.StatusCode.Should().Be(HttpStatusCode.OK, $"{stage}: eleman girişi");
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("token").GetString();
        using var staff = server.CreateClient(new AuthenticationHeaderValue("Bearer", token));
        staff.DefaultRequestHeaders.TryAddWithoutValidation(OperatorPanelVersion.Header, ReturnRollbackHostFactory.PanelMin);
        using (var stock = await staff.GetAsync("/api/panel/products?view=stock&pageSize=1"))
            stock.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{stage}: kapalı stok bölümü");
        using (var orders = await staff.GetAsync("/api/panel/sessions?view=orders&take=1"))
            orders.StatusCode.Should().Be(HttpStatusCode.OK, $"{stage}: açık sipariş bölümü");
    }

    // ================================================================================================================
    // Tohum (yalnız X şemasının sütunları ya da G10'un dokunmadığı tablolar)
    // ================================================================================================================

    private sealed record Seed(
        Guid License, string LicenseKey, string OwnerEmail, string StaffEmail, string Phrase, string Device, Guid Replica);

    /// <summary>Sahip, Mod Off lisans (kutucuklar açık) ve stok bölümü kapalı eleman; giriş değeri koşumda üretilir.</summary>
    private static async Task<Seed> SeedAsync(string connection)
    {
        var now = DateTimeOffset.UtcNow;
        var phrase = $"t-{Guid.NewGuid():N}";
        var hash = new PasswordHasher().Hash(phrase);
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        var owner = await OperatorScopeSeed.CustomerAsync(conn, now);
        var license = await OperatorScopeSeed.LicenseAsync(conn, owner, now.AddDays(-1), now.AddYears(1), bank: false);
        var staff = await OperatorScopeSeed.OperatorAsync(conn, license, OperatorRoles.Staff, now, revoked: false);
        await ExecAsync(conn, "UPDATE dbo.Customers SET PasswordHash = @hash, EmailConfirmedAt = @now WHERE Id = @id",
            ("@hash", hash), ("@now", now), ("@id", owner));
        await ExecAsync(conn, "UPDATE dbo.OperatorUsers SET PasswordHash = @hash, SectionMask = @mask WHERE Id = @id",
            ("@hash", hash), ("@mask", (int)(PanelSection.All & ~PanelSection.Stock)), ("@id", staff));
        await ExecAsync(conn, "UPDATE dbo.Licenses SET ActivationSlots = 3, OperatorSectionsEnabledAt = @now WHERE Id = @id",
            ("@now", now), ("@id", license));
        return new Seed(license,
            await ScalarAsync<string>(conn, "SELECT LicenseKey FROM dbo.Licenses WHERE Id = @id", license),
            await ScalarAsync<string>(conn, "SELECT Email FROM dbo.Customers WHERE Id = @id", owner),
            await ScalarAsync<string>(conn, "SELECT Email FROM dbo.OperatorUsers WHERE Id = @id", staff),
            phrase, NewFingerprint(), Guid.NewGuid());
    }

    /// <summary>Stoksuz ürün: olağan örnekler bir satıştan başlar (−1, 1).</summary>
    private static async Task<Guid> ProductAsync(string connection, Guid license)
    {
        var id = Guid.NewGuid();
        await using var db = StockFixDatabase.Open(connection);
        db.Products.Add(new Product
        {
            Id = id, LicenseId = license, Code = "P" + Guid.NewGuid().ToString("N")[..8], Name = "Prova ürünü",
            NameSearch = "prova urunu", DefaultPrice = Price, CreatedAt = Kit.StartedAt, UpdatedAt = Kit.StartedAt,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>"Beden" eksenli ürün, M (kaynak) ve L (hedef) varyantı; hedefte mal kabulüyle stok.</summary>
    private static async Task<(Guid Product, Guid Source, Guid Target)> SizedProductAsync(
        string connection, Guid license)
    {
        var product = await ProductAsync(connection, license);
        var (source, target) = (Guid.NewGuid(), Guid.NewGuid());
        await using var db = StockFixDatabase.Open(connection);
        var row = await db.Products.SingleAsync(p => p.Id == product);
        row.Axis1Name = "Beden";
        row.Axis1Role = AxisRole.Viewer;
        foreach (var (id, size) in new[] { (source, "M"), (target, "L") })
            db.ProductVariants.Add(new ProductVariant
            {
                Id = id, LicenseId = license, ProductId = product, Axis1Value = size,
                Barcode = Guid.NewGuid().ToString("N"), CreatedAt = Kit.StartedAt, UpdatedAt = Kit.StartedAt,
            });
        await db.SaveChangesAsync();
        return (product, source, target);
    }

    private static async Task ProjectionAsync(string connection, Guid license, Guid customer)
    {
        await using var db = StockFixDatabase.Open(connection);
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = customer, LicenseId = license, Platform = "youtube", Username = $"p-{Guid.NewGuid():N}",
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> ShipmentAsync(string connection, Guid license, Guid customer, ShipmentStatus status)
    {
        var id = Guid.NewGuid();
        await using var db = StockFixDatabase.Open(connection);
        db.Shipments.Add(new Shipment
        {
            Id = id, LicenseId = license, CustomerId = customer.ToString("N"), Status = status, CumulativeAmount = 5000m,
            CreatedAt = Kit.StartedAt.AddHours(3), UpdatedAt = Kit.StartedAt.AddHours(3), Version = 1,
            ShippedAt = status == ShipmentStatus.Shipped ? Kit.StartedAt.AddHours(4) : null,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Lisansın dönüş ücreti (150 ₺) ayarı; dönen sürüm iade isteğine girer.</summary>
    private static async Task<int> ShippingSettingsAsync(string connection, Guid license)
    {
        await using var db = StockFixDatabase.Open(connection);
        var written = await LicenseShippingSettingsStore.WriteAsync(db, license, 0, 2000m, Fee,
            LicenseShippingSettings.UpdatedByCli, DateTimeOffset.UtcNow, CancellationToken.None);
        return written.Current.Version;
    }

    /// <summary>İade satırı: siparişin güncel sürümüyle.</summary>
    private static async Task<object> LineAsync(
        string connection, Guid order, string kind, bool? refundDamaged, Guid? target = null)
    {
        await using var db = StockFixDatabase.Open(connection);
        var version = await db.Orders.AsNoTracking().Where(o => o.Id == order).Select(o => o.SyncVersion).SingleAsync();
        return new { orderId = order, version, kind, refundDamaged, newVariantId = target };
    }

    // ================================================================================================================
    // Bağımsız SQL okuması
    // ================================================================================================================

    private async Task<(int Exit, string Text)> EnableOnAsync(string connection, Guid license)
    {
        await using var db = StockFixDatabase.Open(connection);
        await using var writer = new StringWriter();
        var exit = await EnableOrderReturns.RunAsync(db, license, ReturnRollbackHostFactory.ReturnsMin, writer,
            CancellationToken.None);
        output.WriteLine($"enable-order-returns → {exit}\n{writer}");
        return (exit, writer.ToString());
    }

    private async Task PairAsync(string connection, Seed seed, Guid product, (int Net, int Count) expected, string step)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT ISNULL(SUM(Quantity), 0), COUNT(*) FROM dbo.StockMovements WHERE LicenseId = @l AND ProductId = @p", conn);
        cmd.Parameters.AddWithValue("@l", seed.License);
        cmd.Parameters.AddWithValue("@p", product);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        (reader.GetInt32(0), reader.GetInt32(1)).Should().Be(expected, step);
        output.WriteLine($"{step}: net {expected.Net}, hareket {expected.Count}");
    }

    private static async Task<List<(int, StockMovementReason)>> MovementsOfAsync(string connection, Guid order)
    {
        await using var db = StockFixDatabase.Open(connection);
        return (await db.StockMovements.AsNoTracking().Where(m => m.OrderId == order)
                .OrderBy(m => m.CreatedAt).ThenBy(m => m.Reason)
                .Select(m => new { m.Quantity, m.Reason }).ToListAsync())
            .Select(m => (m.Quantity, m.Reason)).ToList();
    }

    private static async Task<int> RequestIdsAsync(string connection, Guid license)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        return await ScalarAsync<int>(conn,
            "SELECT COUNT(*) FROM dbo.StockMovements WHERE LicenseId = @id AND RequestId IS NOT NULL", license);
    }

    private static async Task<StockCancellation?> DecisionAsync(string connection, Guid order)
    {
        await using var db = StockFixDatabase.Open(connection);
        return await db.Orders.AsNoTracking().Where(o => o.Id == order).Select(o => o.StockCancellation).SingleAsync();
    }

    private static async Task<string[]> MigrationsAsync(string connection)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        var list = new List<string>();
        await using var cmd = new SqlCommand("SELECT MigrationId FROM dbo.__EFMigrationsHistory ORDER BY MigrationId", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) list.Add(reader.GetString(0));
        return list.ToArray();
    }

    private static async Task<int[]> MasksAsync(string connection, Guid license)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        var masks = new List<int>();
        await using var cmd = new SqlCommand(
            "SELECT SectionMask FROM dbo.OperatorUsers WHERE LicenseId = @id ORDER BY Id", conn);
        cmd.Parameters.AddWithValue("@id", license);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) masks.Add(reader.GetInt32(0));
        return masks.ToArray();
    }

    private static async Task<DateTimeOffset?> StampOnAsync(string connection, Guid license)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT StockCancellationEnabledAt FROM dbo.Licenses WHERE Id = @id", conn);
        cmd.Parameters.AddWithValue("@id", license);
        return await cmd.ExecuteScalarAsync() is DateTimeOffset at ? at : null;
    }

    /// <summary>Lisansın bütün etkin cihazlarının kanıtı son bildirimle aynı an mı.</summary>
    private static async Task<bool> EvidenceAsync(string connection, Guid license)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        return await ScalarAsync<int>(conn, """
            SELECT CASE WHEN COUNT(*) > 0 AND COUNT(*) = SUM(CASE WHEN OrderReturnsVersionAt = LastSeenAt AND SalesSyncQueueEmpty = 1 THEN 1 ELSE 0 END)
                        THEN 1 ELSE 0 END
            FROM dbo.Activations WHERE LicenseId = @id AND DeactivatedAt IS NULL
            """, license) == 1;
    }

    private sealed record Snapshot(
        int Batches, int Open, (int Net, int Count) Target, List<decimal> Credits, List<decimal> Balances,
        List<string?> Messages);

    private static async Task<Snapshot> SnapshotAsync(string connection, Guid license, Guid target)
    {
        await using var db = StockFixDatabase.Open(connection);
        var moves = await db.StockMovements.AsNoTracking()
            .Where(m => m.LicenseId == license && (m.ProductVariantId == target || m.ProductId == target))
            .Select(m => m.Quantity).ToListAsync();
        return new Snapshot(
            await db.ReturnBatches.CountAsync(b => b.LicenseId == license),
            await db.PendingExchanges.CountAsync(p => p.LicenseId == license && p.Status == PendingExchangeStatus.Open),
            (moves.Sum(), moves.Count),
            await db.CustomerBalanceTransactions.Where(t => t.LicenseId == license).OrderBy(t => t.Id)
                .Select(t => t.Amount).ToListAsync(),
            await db.CustomerBalances.Where(b => b.LicenseId == license).OrderBy(b => b.Id)
                .Select(b => b.Balance).ToListAsync(),
            await db.ReturnBatches.Where(b => b.LicenseId == license).OrderBy(b => b.Id)
                .Select(b => b.MessageText).ToListAsync());
    }

    private static async Task<T> ScalarAsync<T>(SqlConnection conn, string text, Guid id)
    {
        await using var cmd = new SqlCommand(text, conn);
        cmd.Parameters.AddWithValue("@id", id);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task ExecAsync(SqlConnection conn, string text, params (string Name, object Value)[] args)
    {
        await using var cmd = new SqlCommand(text, conn);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1, text);
    }

    // ================================================================================================================
    // Sunucular
    // ================================================================================================================

    /// <summary>Çalışan sunucu: X ayrı süreç, A (güncel ağaç) süreç içi Kestrel.</summary>
    private sealed class Server(string image, Uri address, Process? process, ReturnRollbackHostFactory? factory)
        : IAsyncDisposable
    {
        public string Image { get; } = image;

        public HttpClient CreateClient(AuthenticationHeaderValue? auth)
        {
            var client = new HttpClient { BaseAddress = address };
            client.DefaultRequestHeaders.Authorization = auth;
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            if (factory is not null) await factory.DisposeAsync();
            if (process is null) return;
            using (process)
            {
                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                process.ExitCode.Should().Be(0, $"{Image} temiz kapanmalı");
            }
        }
    }

    private async Task<Server> StartAsync(string image, string connection)
    {
        var database = new SqlConnectionStringBuilder(connection).InitialCatalog;
        if (image == "A")
        {
            var factory = new ReturnRollbackHostFactory(connection, _signingKey);
            factory.UseKestrel(0);
            using var client = factory.CreateClient();
            var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
                .InformationalVersion;
            output.WriteLine($"A (güncel ağaç) {version}, süreç içi, SQL Server {database}.");
            return new Server(image, client.BaseAddress!, null, factory);
        }

        var file = Executable(image);
        var process = Process.Start(new ProcessStartInfo(file)
        {
            WorkingDirectory = Path.GetDirectoryName(file)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
        })!;
        try
        {
            await process.StandardInput.WriteLineAsync(connection);
            await process.StandardInput.WriteLineAsync(_signingKey);
            await process.StandardInput.FlushAsync();
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(120));
            var parts = (line ?? "").Split(' ');
            parts.Should().HaveCount(3, $"{image} açılış satırı");
            parts[0].Should().Contain("+" + XSha.Value[..8], $"{image} sabit commit'ten derlenmiş olmalı");
            parts[1].Should().Be(database);
            var address = new Uri(parts[2]);
            address.IsLoopback.Should().BeTrue();
            output.WriteLine($"{image} {parts[0]}, süreç {process.Id}, SQL Server {parts[1]}.");
            return new Server(image, address, process, null);
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
    }

    private static string Executable(string version) => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../obj/G38", version, "OrderDeck.LicenseServer.Tests/bin/Debug/net10.0",
        OperatingSystem.IsWindows() ? "OrderDeck.LicenseServer.Tests.exe" : "OrderDeck.LicenseServer.Tests"));

    // ================================================================================================================
    // Sabit
    // ================================================================================================================

    /// <summary>
    /// X'in ikilisi sabit commit'ten derlenmiş olmalı ve X prodda koşan geri dönüş hedefi olmalı: iade birleşmeden önce
    /// imaj yolları origin/master'ınkilerle aynı; birleştikten sonra (origin/master G10 göçünü içerir) X origin/master'ın
    /// atası kalır.
    /// </summary>
    private static void AssertPinsCurrent()
    {
        var dll = Path.Combine(Path.GetDirectoryName(Executable("X"))!, "OrderDeck.LicenseServer.dll");
        var product = FileVersionInfo.GetVersionInfo(dll).ProductVersion ?? "";
        var plus = product.IndexOf('+');
        (plus < 0 ? "" : product[(plus + 1)..]).Should().Be(XSha.Value,
            $"X ikilisi ({dll}, ürün sürümü '{product}') {HostsProj} içindeki sabit commit'ten derlenmiş olmalı: {BuildCommand}");

        var merged = RunGit("cat-file -e origin/master:OrderDeck.LicenseServer/Data/Migrations/20261219015617_OrderReturns.cs")
            .Exit == 0;
        if (merged)
        {
            RunGit($"merge-base --is-ancestor {XSha.Value} origin/master").Exit.Should().Be(0,
                "iade birleştikten sonra X ilk kesimin hedefi olarak origin/master'ın atası kalır");
            return;
        }
        foreach (var path in ImagePaths)
            Git($"rev-parse {XSha.Value}:{path}").Should().Be(Git($"rev-parse origin/master:{path}"),
                $"X ({XSha.Value}) {path} prodda koşan origin/master ile aynı olmalı. {HostsProj} içindeki X Sha'sını " +
                $"origin/master'a sabitleyin, sonra {BuildCommand}");
    }

    private static string Git(string args)
    {
        var (exit, stdout, stderr) = RunGit(args);
        exit.Should().Be(0, $"git {args}: {stderr}");
        return stdout;
    }

    private static (int Exit, string Stdout, string Stderr) RunGit(string args)
    {
        var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(
            OperatorScopePreflight.FindRepoFile(HostsProj))))!;
        using var git = Process.Start(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        var stdout = git.StandardOutput.ReadToEnd();
        var stderr = git.StandardError.ReadToEnd();
        git.WaitForExit();
        return (git.ExitCode, stdout.Trim(), stderr.Trim());
    }

    /// <summary>X derlenmemişse (CI'da her zaman) yalnız X'i kullanan prova atlanır; neden ve düzeltme komutu söylenir.</summary>
    internal sealed class ReturnRollbackVersionsFactAttribute : FactAttribute
    {
        public ReturnRollbackVersionsFactAttribute()
        {
            if (!File.Exists(Executable("X")))
                Skip = $"G38 GERİ DÖNÜŞ PROVASI KOŞMADI: X derlenmemiş ({Executable("X")} yok). Düzeltme: {BuildCommand}";
        }
    }
}
