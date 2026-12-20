using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.LicenseServer.Tools;
using Xunit;
using Xunit.Abstractions;
using Item = OrderDeck.LicenseServer.Tests.Controllers.Licenses.OrderSyncV2Tests.Item;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Tools;

public sealed class EnableOrderReturnsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task SatisKuyrugu_DoluVeyaBilinmiyor_IseAcilmaz(bool? empty)
    {
        // Ret, SQL Server'a özgü damga yazımından önce gelmeli. Kilit ve başarılı açılış aşağıda gerçek SQL ile sınanır.
        await using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        var license = Guid.NewGuid();
        db.Licenses.Add(new License { Id = license });
        var now = DateTimeOffset.UtcNow;
        foreach (var state in new bool?[] { true, empty })
            db.Activations.Add(new Activation
            {
                Id = Guid.NewGuid(), LicenseId = license, HardwareFingerprint = Guid.NewGuid().ToString("N"),
                LastSeenAt = now, OrderReturnsVersionAt = now, AppVersion = "0.9.16", SalesSyncQueueEmpty = state,
            });
        await db.SaveChangesAsync();

        using var output = new StringWriter();
        (await EnableOrderReturns.RunAsync(db, license, "0.9.16", output, default)).Should().Be(1);
        output.ToString().Should().Contain("Denetlenen etkin cihaz: 2").And.Contain("kuyruğu boşalmamış cihaz: 1");
        (await db.Licenses.SingleAsync()).StockCancellationEnabledAt.Should().BeNull();
    }
}

/// <summary>
/// G38 (iade planı 2026-12-16): iade kuralını açan komut (<see cref="EnableOrderReturns"/>), cihaz başına sürüm kanıtı
/// (<see cref="Activation.OrderReturnsVersionAt"/>) ve iki aşamalı açılışın geri dönüşü, gerçek SQL Server'da.
/// <para>Komut lisansın iade kaynağını (<see cref="SalesCommandLock.OrderReturnsResource"/>) özel alır, bütün etkin
/// cihazları son görülme tarihine bakmadan <c>Serializable</c> okur ve yalnız her cihazın son bildirimi güncel sürümü
/// kanıtlıyorsa boş damgayı bir kez yazar. Kanıt yalnız aynı cihazın sürümlü ve başarıyla kaydedilmiş
/// <c>validate</c>/<c>heartbeat</c> bildirimidir: önceki şemadan kalan <c>AppVersion</c>, yenilenen <c>LastSeenAt</c>,
/// başarısız telemetriye rağmen dönen 200 ya da başka bilgisayarın bildirimi kanıt değildir.</para>
/// <para>Neden gerçek SQL Server: uygulama kilidi, <c>Serializable</c> aralık kilidi, satır sürümü ve iki bağlantılı
/// yarışlar InMemory'de görünmez. Test verisi koşumda üretilir; parmak izi, makine adı ve giriş bilgisi yok.</para>
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed partial class ReturnRollbackRelationalTests(SqlServerContainerFixture sql, ITestOutputHelper output) : IAsyncLifetime
{
    /// <summary>İade kuralının masaüstü alt sınırı (testte); satış senkronu alt sınırının üstünde.</summary>
    private const string Min = "0.9.16";

    private const string CurrentAgent = "OrderDeck-WPF/0.9.16";
    private const string OldAgent = "OrderDeck-WPF/0.9.15";
    private const string BrokenAgent = "OrderDeck-WPF/x.y";
    private const string CurrentVersion = "0.9.16";
    private const string OldVersion = "0.9.15";

    private static readonly DateTimeOffset SoldAt = Kit.StartedAt.AddMinutes(10);
    private static readonly DateTimeOffset CancelledAt = Kit.StartedAt.AddHours(1);

    private RollbackFactory _factory = null!;
    private string _connection = null!;

    public async Task InitializeAsync()
    {
        _connection = await sql.CreateDatabaseAsync();
        _factory = new RollbackFactory(_connection, $"{Guid.NewGuid():N}{Guid.NewGuid():N}");
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer()
            .Should().BeTrue("uygulama kilidi, aralık kilidi ve satır sürümü gerçek SQL Server ister");
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    // ================================================================================================================
    // Cihaz başına kanıt
    // ================================================================================================================

    /// <summary>
    /// Önceki şemadan kalma güncel <c>AppVersion</c> açmaz. Güncel <c>validate</c> kanıt yazar (aynı an, kanıt =
    /// <c>LastSeenAt</c>); ardından ayrı ayrı sürümsüz <c>validate</c>, sürümsüz ve bozuk sürümlü <c>heartbeat</c>, eski
    /// sürümle ve sürümsüz yeniden <c>activate</c>, eski sürümlü <c>validate</c> ve sürüm yazımı başarısız
    /// <c>validate</c> (200 döner, ilk geçersizleştirme geri alınmaz) kanıtı düşürür; başka bilgisayarın doğrulaması
    /// eksiği kapatmaz. Her koşuda damga boş. Aynı cihazın yeni geçerli bildirimiyle açılır. Ayrı lisansta: geciken sürümlü
    /// yazım, ondan sonra kaydedilmiş sürümsüz bildirimi iki bağlantıda geçersiz kılamaz.
    /// </summary>
    [Fact]
    public async Task CihazKaniti_SonBildirimGecerli()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await SlotsAsync(kit, 4);
        var key = await KeyAsync(kit);
        var device = NewFingerprint();
        await DeviceAsync(kit, CurrentVersion, DateTimeOffset.UtcNow, evidence: false, fingerprint: device);
        await RefusedAsync(kit, "önceki şemadan kalma güncel AppVersion kanıt değildir");

        await LicenseCallAsync(kit, "validate", key, device, CurrentAgent);
        var proven = await DeviceRowAsync(kit, device);
        proven.AppVersion.Should().Be(CurrentVersion);
        proven.OrderReturnsVersionAt.Should().NotBeNull().And.Be(proven.LastSeenAt, "kanıt ile son görülme aynı an");

        var spoilers = new (string Name, Func<Task> Act)[]
        {
            ("sürümsüz validate", () => LicenseCallAsync(kit, "validate", key, device, null)),
            ("sürümsüz heartbeat", () => LicenseCallAsync(kit, "heartbeat", key, device, null)),
            ("bozuk sürümlü heartbeat", () => LicenseCallAsync(kit, "heartbeat", key, device, BrokenAgent)),
            ("eski sürümle yeniden activate", () => LicenseCallAsync(kit, "activate", key, device, OldAgent)),
            ("sürümsüz yeniden activate", () => LicenseCallAsync(kit, "activate", key, device, null)),
            ("eski sürümlü validate", () => LicenseCallAsync(kit, "validate", key, device, OldAgent)),
        };
        foreach (var (name, act) in spoilers)
        {
            await LicenseCallAsync(kit, "validate", key, device, CurrentAgent);
            (await DeviceRowAsync(kit, device)).OrderReturnsVersionAt.Should().NotBeNull($"{name}: ön koşul kanıt");
            await act();
            await RefusedAsync(kit, name);
        }

        // Sürüm yazımı başarısız: 200 döner, ilk geçersizleştirme kalır.
        await LicenseCallAsync(kit, "validate", key, device, CurrentAgent);
        _factory.VersionWrite.Arm(() => throw new DbUpdateException("G38 testi: sürüm yazımı bilerek düşürüldü"));
        await LicenseCallAsync(kit, "validate", key, device, CurrentAgent);
        _factory.VersionWrite.Fired.Should().BeTrue("kanca sürüm yazımında koşmalı");
        (await DeviceRowAsync(kit, device)).OrderReturnsVersionAt.Should().BeNull("eski kanıt yazımdan önce temizlendi");
        (await DeviceRowAsync(kit, device)).SalesSyncQueueEmpty.Should().BeNull();
        await RefusedAsync(kit, "telemetri hatasında 200 dönse bile eski kanıt açılışa yetmez");

        // Başka bilgisayarın doğrulaması eksiği kapatmaz.
        var other = NewFingerprint();
        await LicenseCallAsync(kit, "activate", key, other, CurrentAgent);
        await LicenseCallAsync(kit, "validate", key, other, CurrentAgent);
        await RefusedAsync(kit, "başka bilgisayarın doğrulaması");

        // Aynı cihazın yeni ve geçerli bildirimi.
        await LicenseCallAsync(kit, "validate", key, device, CurrentAgent);
        var (exit, text) = await EnableAsync(kit.LicenseId);
        exit.Should().Be(0, text);
        (await StampAsync(kit)).Should().NotBeNull();

        // Geciken sürümlü yazım, ondan sonra kaydedilen sürümsüz bildirimi geçersiz kılamaz (iki bağlantı).
        var late = await kit.SecondLicenseAsync(SalesSyncMode.Off);
        var lateKey = await KeyAsync(late);
        var lateDevice = NewFingerprint();
        await LicenseCallAsync(late, "activate", lateKey, lateDevice, CurrentAgent);
        _factory.VersionWrite.Arm(() => LicenseCallAsync(late, "validate", lateKey, lateDevice, null));
        await LicenseCallAsync(late, "validate", lateKey, lateDevice, CurrentAgent);
        _factory.VersionWrite.Fired.Should().BeTrue();
        (await DeviceRowAsync(late, lateDevice)).OrderReturnsVersionAt
            .Should().BeNull("daha yeni sürümsüz bildirim satır sürümünü ilerletti; geciken yazım kanıtı canlandıramaz");
        await RefusedAsync(late, "geciken eski yazım");

        await LicenseCallAsync(late, "validate", lateKey, lateDevice, CurrentAgent);
        _factory.VersionWrite.Arm(() => LicenseCallAsync(late, "validate", lateKey, lateDevice, null), clearing: true);
        await LicenseCallAsync(late, "validate", lateKey, lateDevice, CurrentAgent);
        _factory.VersionWrite.Fired.Should().BeTrue();
        (await DeviceRowAsync(late, lateDevice)).OrderReturnsVersionAt.Should().BeNull(
            "ilk temizleme sırasında daha yeni bildirim tamamlandı");
        await RefusedAsync(late, "geciken ilk temizleme");
    }

    /// <summary>
    /// Eski parmak izi göçü de kanıtı düşürür: kanıtlı cihaz yeni parmak iziyle ve eskisini vererek yeniden
    /// <c>activate</c> olunca ya da sürümsüz <c>validate</c> ile göçünce satır göçer, kanıt boşalır ve açılış reddedilir.
    /// Güncel sürümlü <c>heartbeat</c> ile göçte satır göçer, kanıt yeni bildirimle aynı anda yeniden yazılır. Göç yeni
    /// satır açmaz, eski parmak iziyle etkin satır kalmaz.
    /// </summary>
    [Fact]
    public async Task CihazKaniti_EskiParmakIziGocu()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await SlotsAsync(kit, 4);
        var key = await KeyAsync(kit);
        var from = NewFingerprint();
        await LicenseCallAsync(kit, "activate", key, from, CurrentAgent);

        foreach (var (name, action, agent, proven) in new (string, string, string?, bool)[]
                 {
                     ("eski izle activate", "activate", CurrentAgent, false),
                     ("eski izle sürümsüz validate", "validate", null, false),
                     ("eski izle güncel heartbeat", "heartbeat", CurrentAgent, true),
                 })
        {
            await LicenseCallAsync(kit, "validate", key, from, CurrentAgent);
            (await DeviceRowAsync(kit, from)).OrderReturnsVersionAt.Should().NotBeNull($"{name}: ön koşul kanıt");

            var to = NewFingerprint();
            await LicenseCallAsync(kit, action, key, to, agent, legacy: from);
            var rows = await kit.ReadDbAsync(db => db.Activations.AsNoTracking()
                .Where(a => a.LicenseId == kit.LicenseId && a.DeactivatedAt == null).ToListAsync());
            var row = rows.Should().ContainSingle($"{name}: göç yeni satır açmaz").Which;
            row.HardwareFingerprint.Should().Be(to, $"{name}: parmak izi göçtü");
            if (proven)
            {
                row.OrderReturnsVersionAt.Should().NotBeNull(name).And.Be(row.LastSeenAt, name);
            }
            else
            {
                row.OrderReturnsVersionAt.Should().BeNull(name);
                await RefusedAsync(kit, name);
            }
            from = to;
        }
    }

    // ================================================================================================================
    // Bütün etkin masaüstleri
    // ================================================================================================================

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task IlkTemizlemeCakisirsa_SonBildirimBosDegilseAcilmaz(bool? empty)
    {
        var kit = await Kit.CreateAsync(_factory);
        var licenseKey = await KeyAsync(kit);
        var hardwareFingerprint = NewFingerprint();
        await LicenseCallAsync(kit, "activate", licenseKey, hardwareFingerprint, CurrentAgent);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<HttpResponseMessage>? second = null;
        _factory.VersionWrite.Arm(async () =>
        {
            // Birinci bildirim temizledi. İkincisi bu sürümü okusun, yazımı birincinin kanıtından sonra denesin.
            _factory.VersionWrite.Arm(() =>
            {
                read.SetResult();
                return written.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }, clearing: true);
            object body = empty.HasValue ? new { licenseKey, hardwareFingerprint, salesSyncQueueEmpty = empty }
                : new { licenseKey, hardwareFingerprint };
            second = OrderReturnsClientGateTests.SendAsync(kit.Client, "/api/v1/licenses/heartbeat", body, CurrentAgent);
            await read.Task.WaitAsync(TimeSpan.FromSeconds(30));
        });
        try
        {
            await LicenseCallAsync(kit, "validate", licenseKey, hardwareFingerprint, CurrentAgent);
            read.Task.IsCompletedSuccessfully.Should().BeTrue();
            (await DeviceRowAsync(kit, hardwareFingerprint)).SalesSyncQueueEmpty.Should().BeTrue();
        }
        finally { written.TrySetResult(); }

        using var response = await second!;
        response.EnsureSuccessStatusCode();
        var row = await DeviceRowAsync(kit, hardwareFingerprint);
        row.OrderReturnsVersionAt.Should().BeNull();
        row.SalesSyncQueueEmpty.Should().BeNull();
        await RefusedAsync(kit, "son bildirim boş kuyruk kanıtlamadı");
    }

    [Theory]
    [InlineData(SalesSyncMode.Off)]
    [InlineData(SalesSyncMode.On)]
    public async Task SatisKuyrugu_TumCihazlarAyniBildirimdeBosOlmadanAcilmaz(SalesSyncMode mode)
    {
        var kit = await Kit.CreateAsync(_factory, mode);
        var licenseKey = await KeyAsync(kit);
        var hardwareFingerprint = NewFingerprint();
        await DeviceAsync(kit, CurrentVersion, DateTimeOffset.UtcNow, evidence: true);
        await LicenseCallAsync(kit, "activate", licenseKey, hardwareFingerprint, CurrentAgent);

        foreach (var empty in new bool?[] { false, true, null, true })
        {
            object body = empty.HasValue ? new { licenseKey, hardwareFingerprint, salesSyncQueueEmpty = empty }
                : new { licenseKey, hardwareFingerprint };
            using var response = await OrderReturnsClientGateTests.SendAsync(
                kit.Client, "/api/v1/licenses/validate", body, CurrentAgent);
            response.EnsureSuccessStatusCode();
            var row = await DeviceRowAsync(kit, hardwareFingerprint);
            row.OrderReturnsVersionAt.Should().Be(row.LastSeenAt);
            row.SalesSyncQueueEmpty.Should().Be(empty);
            if (empty == true) continue;

            var denied = await EnableAsync(kit.LicenseId);
            denied.Exit.Should().Be(1, denied.Text);
            denied.Text.Should().Contain("Denetlenen etkin cihaz: 2").And.Contain("eski: 0")
                .And.Contain("doğrulanamayan: 0").And.Contain("kuyruğu boşalmamış cihaz: 1");
            (await StampAsync(kit)).Should().BeNull();
        }

        var allowed = await EnableAsync(kit.LicenseId);
        allowed.Exit.Should().Be(0, allowed.Text);
        allowed.Text.Should().Contain("kuyruğu boşalmamış cihaz: 0");
        (await StampAsync(kit)).Should().NotBeNull();
    }

    /// <summary>
    /// İki satış kipinde: güncel bilgisayarın yanında 14 günden uzun süredir çevrimdışı eski bilgisayar, kanıtlı ama boş
    /// ya da bozuk sürüm, tanımsız, boş ve bozuk alt sınır ayrı ayrı açılışı reddeder; damga boş kalır. Devre dışı kayıt ile
    /// başka lisansın eski sürümü engellemez. Eski bilgisayar güncel sürümle doğrulanınca açılır. Son denetimle damga yazımı
    /// arasında başka bağlantıdan eklenen etkinleştirme denetimden kaçıp damgadan önce kesinleşemez.
    /// </summary>
    [Fact]
    public async Task TumMasaustleriGuncel_OlmadanAcilmaz()
    {
        foreach (var mode in new[] { SalesSyncMode.Off, SalesSyncMode.On })
        {
            var kit = await Kit.CreateAsync(_factory, mode);
            await SlotsAsync(kit, 8);
            var now = DateTimeOffset.UtcNow;
            await DeviceAsync(kit, CurrentVersion, now, evidence: true);
            await DeviceAsync(kit, OldVersion, now, evidence: true, deactivated: true);
            var otherLicense = await kit.SecondLicenseAsync(mode);
            await DeviceAsync(otherLicense, OldVersion, now, evidence: true);

            foreach (var (name, version, seen) in new (string, string?, DateTimeOffset)[]
                     {
                         ("14 günden uzun çevrimdışı eski bilgisayar", OldVersion, now.AddDays(-20)),
                         ("kanıtlı boş sürüm", null, now),
                         ("kanıtlı bozuk sürüm", "x.y", now),
                     })
            {
                var id = await DeviceAsync(kit, version, seen, evidence: true);
                await RefusedAsync(kit, $"{mode}: {name}");
                await kit.WithDbAsync(async db => db.Activations.Remove(await db.Activations.SingleAsync(a => a.Id == id)));
            }
            foreach (var min in new[] { null, "", "bozuk" })
                await RefusedAsync(kit, $"{mode}: alt sınır '{min ?? "tanımsız"}'", min);

            // Eski bilgisayar güncellenip sürümünü kaydedince açılır; son denetimle damga arasında eklenen kayıt bekler.
            var key = await KeyAsync(kit);
            var stale = NewFingerprint();
            await DeviceAsync(kit, OldVersion, now.AddDays(-20), evidence: true, fingerprint: stale);
            await RefusedAsync(kit, $"{mode}: güncellenmeden önce");
            await LicenseCallAsync(kit, "validate", key, stale, CurrentAgent);

            bool? inserted = null;
            var hook = new StampWriteHook(before: true, async () =>
                inserted = await TryInsertActivationAsync(kit.LicenseId, OldVersion, lockTimeoutMs: 500));
            var (exit, text) = await EnableAsync(kit.LicenseId, Min, hook);
            exit.Should().Be(0, text);
            hook.Fired.Should().BeTrue("kanca son denetimden sonra, damgadan önce koşmalı");
            inserted.Should().BeFalse($"{mode}: eşzamanlı eski etkinleştirme denetimden kaçıp damgadan önce kesinleşemez");
            (await StampAsync(kit)).Should().NotBeNull();
            (await TryInsertActivationAsync(kit.LicenseId, OldVersion, lockTimeoutMs: 5000))
                .Should().BeTrue("komut kesinleşince kilit kalkar; sonradan gelen eskiyi beş yolda G15 reddeder");
            (await StampAsync(otherLicense)).Should().BeNull("başka lisans etkilenmez");
        }
    }

    /// <summary>
    /// Etkin cihazı olmayan lisans denetimden boşuna geçer (0 eski, 0 doğrulanamayan) ve kural açılır; çıktı hiçbir
    /// cihazın denetlenmediğini ayrıca söyler. Devre dışı kayıt cihaz sayılmaz. Etkin cihazı olan lisansta bu satır
    /// yoktur. Sonradan etkinleşen eski masaüstünü beş yolda G15 reddeder.
    /// </summary>
    [Fact]
    public async Task EtkinCihazYok_AcilirVeSoylenir()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await DeviceAsync(kit, OldVersion, DateTimeOffset.UtcNow, evidence: true, deactivated: true);
        var (exit, text) = await EnableAsync(kit.LicenseId);
        exit.Should().Be(0, text);
        text.Should().Contain("Denetlenen etkin cihaz: 0").And.Contain("etkin cihaz yok");
        (await StampAsync(kit)).Should().NotBeNull();

        var other = await kit.SecondLicenseAsync(SalesSyncMode.Off);
        await DeviceAsync(other, CurrentVersion, DateTimeOffset.UtcNow, evidence: true);
        (exit, text) = await EnableAsync(other.LicenseId);
        exit.Should().Be(0, text);
        text.Should().NotContain("etkin cihaz yok");
    }

    // ================================================================================================================
    // Açılış ve iptal yarışı
    // ================================================================================================================

    /// <summary>
    /// G17'nin iki bağlantısı gerçek komutla. (1) İptal boş damgayı okudu: komut aynı lisansın kaynağında bekler, damga
    /// yazılamaz; iptal eski kuralla (+1, sınıfsız) önce kesinleşir, sonra komut açar. (2) Ters sıra: komut damgayı yazdı,
    /// commit etmedi; güncel istemcinin kargodan sonraki iptali kaynakta bekler, komut kesinleşince
    /// <see cref="StockCancellation.AfterShipment"/> olur ve +1 yazmaz; tekrarda aynı sonuç.
    /// </summary>
    [Fact]
    public async Task Etkinlestirme_Iptal_IkiSira()
    {
        // (1) İptal önce.
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        await DeviceAsync(kit, CurrentVersion, DateTimeOffset.UtcNow, evidence: true);
        var (product, first, replica) = await ShippedSaleAsync(kit);

        Task<(int Exit, string Text)>? enabling = null;
        bool? waited = null;
        DateTimeOffset? stampDuringCancel = DateTimeOffset.MinValue;
        _factory.StampRead.Arm(async () =>
        {
            enabling = Task.Run(() => EnableAsync(kit.LicenseId));
            waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connection, TimeSpan.FromSeconds(10), default);
            stampDuringCancel = await StampAsync(kit);
        });
        await PushV2Async(kit, replica, CurrentAgent, first with { CancelledAt = CancelledAt, CancelReason = "customer" });
        enabling.Should().NotBeNull("kanca damga okunduktan sonra koşmalı");
        var (exit, text) = await enabling!;
        exit.Should().Be(0, text);
        waited.Should().BeTrue("komut iptalin paylaşımlı kilidinde bekler");
        stampDuringCancel.Should().BeNull("iptal kesinleşmeden damga yazılamaz");
        (await kit.OrderAsync(first.Id)).StockCancellation.Should().BeNull("damga boşken okunan eski kural");
        (await kit.MovementsAsync(first.Id)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
        (await StampAsync(kit)).Should().NotBeNull("iptalden sonra komut açar");

        // (2) Komut önce.
        var second = await kit.SecondLicenseAsync(SalesSyncMode.Off);
        await DeviceAsync(second, CurrentVersion, DateTimeOffset.UtcNow, evidence: true);
        var (product2, sale, replica2) = await ShippedSaleAsync(second);
        var cancelled = sale with { CancelledAt = CancelledAt, CancelReason = "customer" };
        Task? cancelling = null;
        bool? cancelWaited = null;
        var hook = new StampWriteHook(before: false, async () =>
        {
            cancelling = Task.Run(() => PushV2Async(second, replica2, CurrentAgent, cancelled));
            cancelWaited = await AppLockWaiterProbe.WaitForWaiterAsync(_connection, TimeSpan.FromSeconds(10), default);
        });
        (exit, text) = await EnableAsync(second.LicenseId, Min, hook);
        exit.Should().Be(0, text);
        cancelling.Should().NotBeNull("kanca damga yazımından sonra koşmalı");
        await cancelling!;
        cancelWaited.Should().BeTrue("iptal komutun özel kilidinde bekler");
        for (var round = 0; round < 2; round++)
        {
            if (round == 1) await PushV2Async(second, replica2, CurrentAgent, cancelled);
            (await second.OrderAsync(sale.Id)).StockCancellation.Should().Be(StockCancellation.AfterShipment);
            (await second.MovementsAsync(sale.Id)).Should().ContainSingle("kargodan sonra +1 yok");
            (await BalanceAsync(second, product2)).Should().Be(4);
        }
        (await BalanceAsync(kit, product)).Should().Be(5);
    }

    /// <summary>
    /// İki eşzamanlı komutta tek yazım: ikinci, birincinin kilidinde bekler ve dolu damgayı görür, yazmaz; ilk zaman
    /// değişmez, tekrar da değiştirmez. Damga yazıldıktan sonra geri alınan komut damgayı boş, kilidi serbest bırakır.
    /// Açılışla yarışan eski istemci: komut damgayı yazmışken beş satış yolunun (v1 ve v2) istekleri kaynakta bekler,
    /// açılış kazanınca hepsi onaysız 409 <c>client-update-required</c> alır, hiçbir şey yazılmaz.
    /// </summary>
    [Fact]
    public async Task IkiEtkinlestirme_TekDamga()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.On);
        await DeviceAsync(kit, CurrentVersion, DateTimeOffset.UtcNow, evidence: true);

        // Geri alma: damga yazıldı, komut düştü.
        var failing = new StampWriteHook(before: false,
            () => throw new InvalidOperationException("G38 testi: damgadan sonra bilerek düşürüldü"));
        var thrown = async () => await EnableAsync(kit.LicenseId, Min, failing);
        await thrown.Should().ThrowAsync<InvalidOperationException>();
        (await StampAsync(kit)).Should().BeNull("geri alınan komut damgayı yazmaz");
        (await TryActivationLockAsync(kit.LicenseId)).Should().BeGreaterThanOrEqualTo(0, "kilit serbest");

        // Eski istemci beş yolda açılışla yarışır; iki komut tek yazım.
        var probes = await OrderReturnsClientGateTests.ProbesAsync(kit, SalesSyncMode.On);
        var bodies = new List<(OrderReturnsClientGateTests.Probe Probe, object Body)>();
        foreach (var probe in probes)
            bodies.Add((probe, await probe.Body(probe.Catalog == OrderReturnsClientGateTests.CatalogRule.Required ? true : null)));
        var before = await OrderReturnsClientGateTests.FingerprintAsync(kit);

        Task<(int Exit, string Text)>? rival = null;
        List<Task<HttpResponseMessage>>? stale = null;
        var waiters = 0;
        var hook = new StampWriteHook(before: false, async () =>
        {
            rival = Task.Run(() => EnableAsync(kit.LicenseId));
            stale = bodies.Select(b => Task.Run(() =>
                OrderReturnsClientGateTests.SendAsync(kit.Client, b.Probe.Url, b.Body, OldAgent))).ToList();
            waiters = await WaitForWaitersAsync(bodies.Count + 1, TimeSpan.FromSeconds(4));
        });
        var (exit, text) = await EnableAsync(kit.LicenseId, Min, hook);
        exit.Should().Be(0, text);
        var stamp = await StampAsync(kit);
        stamp.Should().NotBeNull();
        var (rivalExit, rivalText) = await rival!;
        rivalExit.Should().Be(0, rivalText);
        rivalText.Should().Contain("zaten açık", "ikinci komut dolu damgayı görür ve yazmaz");
        waiters.Should().Be(bodies.Count + 1, "ikinci komut ve beş yolun istekleri kaynakta bekler");
        for (var i = 0; i < bodies.Count; i++)
        {
            using var response = await stale![i];
            var because = $"{bodies[i].Probe.Name}: {await response.Content.ReadAsStringAsync()}";
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, because);
            (await Kit.ProblemAsync(response)).GetProperty("title").GetString().Should().Be("client-update-required", because);
        }
        (await OrderReturnsClientGateTests.FingerprintAsync(kit)).Should().Be(before, "hiçbir satır onaylanmaz");

        (exit, text) = await EnableAsync(kit.LicenseId);
        exit.Should().Be(0, text);
        (await StampAsync(kit)).Should().Be(stamp, "damga bir kez yazılır, tekrar ilk zamanı değiştirmez");
    }

    // ================================================================================================================
    // Yardımcılar: komut
    // ================================================================================================================

    /// <summary>Komutu kendi SQL bağlantısında koşturur (CLI gibi); çıktı test günlüğüne yazılır.</summary>
    private async Task<(int Exit, string Text)> EnableAsync(Guid licenseId, string? min = Min, params IInterceptor[] hooks)
    {
        await using var db = StockFixDatabase.Open(_connection, hooks);
        await using var writer = new StringWriter();
        var exit = await EnableOrderReturns.RunAsync(db, licenseId, min, writer, CancellationToken.None);
        var text = writer.ToString();
        output.WriteLine($"enable-order-returns → {exit}\n{text}");
        return (exit, text);
    }

    /// <summary>Açılış reddedilir (çıkış 1) ve damga boş kalır.</summary>
    private async Task RefusedAsync(Kit kit, string because, string? min = Min)
    {
        var (exit, text) = await EnableAsync(kit.LicenseId, min);
        exit.Should().Be(1, $"{because}: {text}");
        (await StampAsync(kit)).Should().BeNull(because);
    }

    private static Task<DateTimeOffset?> StampAsync(Kit kit) => kit.ReadDbAsync(db => db.Licenses.AsNoTracking()
        .Where(l => l.Id == kit.LicenseId).Select(l => l.StockCancellationEnabledAt).SingleAsync());

    /// <summary>Başka bağlantıdan, verilen kilit süresiyle eski sürümlü etkin bir cihaz eklemeyi dener.</summary>
    private async Task<bool> TryInsertActivationAsync(Guid licenseId, string version, int lockTimeoutMs)
    {
        await using var conn = new SqlConnection(_connection);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SET LOCK_TIMEOUT {lockTimeoutMs};
            INSERT INTO dbo.Activations (Id, LicenseId, HardwareFingerprint, ActivatedAt, LastSeenAt, AppVersion)
            VALUES (@id, @license, @fp, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), @version);
            """;
        cmd.Parameters.AddWithValue("@id", Guid.NewGuid());
        cmd.Parameters.AddWithValue("@license", licenseId);
        cmd.Parameters.AddWithValue("@fp", NewFingerprint());
        cmd.Parameters.AddWithValue("@version", version);
        try
        {
            await cmd.ExecuteNonQueryAsync();
            return true;
        }
        catch (SqlException e) when (e.Number == 1222)
        {
            return false;
        }
    }

    /// <summary>Ayrı bağlantıda aynı lisansın iade kaynağını bekleme süresi 0 ile özel almayı dener (-1 = tutuluyor).</summary>
    private async Task<int> TryActivationLockAsync(Guid licenseId)
    {
        await using var conn = new SqlConnection(_connection);
        await conn.OpenAsync();
        await using var transaction = (SqlTransaction)await conn.BeginTransactionAsync();
        await using var command = conn.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = 0;
            SELECT @result;
            """;
        command.Parameters.AddWithValue("@resource", SalesCommandLock.OrderReturnsResource(licenseId));
        var result = (int)(await command.ExecuteScalarAsync())!;
        await transaction.RollbackAsync();
        return result;
    }

    /// <summary>Bu veritabanında uygulama kilidinde bekleyen istek sayısı <paramref name="count"/>'a ulaşana ya da süre
    /// dolana dek bekler; son görülen sayıyı döner.</summary>
    private async Task<int> WaitForWaitersAsync(int count, TimeSpan max)
    {
        var deadline = DateTimeOffset.UtcNow + max;
        await using var conn = new SqlConnection(_connection);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM sys.dm_tran_locks
            WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID()
            """;
        while (true)
        {
            var seen = (int)(await cmd.ExecuteScalarAsync())!;
            if (seen >= count || DateTimeOffset.UtcNow >= deadline) return seen;
            await Task.Delay(25);
        }
    }

    // ================================================================================================================
    // Yardımcılar: cihaz
    // ================================================================================================================

    private static string NewFingerprint() => $"fp-{Guid.NewGuid():N}";

    private static Task SlotsAsync(Kit kit, int slots) => kit.WithDbAsync(async db =>
        (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).ActivationSlots = slots);

    private static Task<string> KeyAsync(Kit kit) => kit.ReadDbAsync(db => db.Licenses.AsNoTracking()
        .Where(l => l.Id == kit.LicenseId).Select(l => l.LicenseKey).SingleAsync());

    /// <summary>Doğrudan yazılmış etkin cihaz; <paramref name="evidence"/> ise kanıt son görülmeyle aynı andır.</summary>
    private static async Task<Guid> DeviceAsync(
        Kit kit, string? version, DateTimeOffset lastSeen, bool evidence, bool deactivated = false, string? fingerprint = null)
    {
        var id = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            db.Activations.Add(new Activation
            {
                Id = id, LicenseId = kit.LicenseId, HardwareFingerprint = fingerprint ?? NewFingerprint(),
                ActivatedAt = lastSeen.AddDays(-30), LastSeenAt = lastSeen, AppVersion = version,
                OrderReturnsVersionAt = evidence ? lastSeen : null,
                SalesSyncQueueEmpty = evidence ? true : null,
                DeactivatedAt = deactivated ? lastSeen : null,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private static Task<Activation> DeviceRowAsync(Kit kit, string fingerprint) => kit.ReadDbAsync(db => db.Activations
        .AsNoTracking().SingleAsync(a => a.LicenseId == kit.LicenseId && a.HardwareFingerprint == fingerprint
            && a.DeactivatedAt == null));

    /// <summary>Masaüstünün lisans çağrısı (<c>validate</c>, <c>heartbeat</c>, <c>activate</c>); başarı beklenir.</summary>
    private static async Task LicenseCallAsync(
        Kit kit, string action, string key, string fingerprint, string? agent, string? legacy = null)
    {
        object body = (action, legacy) switch
        {
            ("activate", null) => new { licenseKey = key, hardwareFingerprint = fingerprint, machineName = (string?)null },
            ("activate", _) => new
            {
                licenseKey = key, hardwareFingerprint = fingerprint, machineName = (string?)null,
                legacyHardwareFingerprint = legacy,
            },
            (_, null) when agent == CurrentAgent => new { licenseKey = key, hardwareFingerprint = fingerprint, salesSyncQueueEmpty = true },
            (_, null) => new { licenseKey = key, hardwareFingerprint = fingerprint },
            _ when agent == CurrentAgent => new
            {
                licenseKey = key, hardwareFingerprint = fingerprint, legacyHardwareFingerprint = legacy, salesSyncQueueEmpty = true,
            },
            _ => new { licenseKey = key, hardwareFingerprint = fingerprint, legacyHardwareFingerprint = legacy },
        };
        using var response = await OrderReturnsClientGateTests.SendAsync(
            kit.Client, $"/api/v1/licenses/{action}", body, agent);
        response.IsSuccessStatusCode.Should().BeTrue($"{action}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    // ================================================================================================================
    // Yardımcılar: satış
    // ================================================================================================================

    /// <summary>5 adet stoklu ürün, müşterinin Shipped dosyasına bağlı katalog bilen v2 satışı (stok 4).</summary>
    private static async Task<(Guid Product, Item Sale, Guid Replica)> ShippedSaleAsync(Kit kit)
    {
        var product = await kit.SeedProductAsync();
        await kit.WithDbAsync(db =>
        {
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, ProductId = product, Quantity = 5,
                Reason = StockMovementReason.Entry, OccurredAt = Kit.StartedAt, CreatedAt = Kit.StartedAt,
            });
            return Task.CompletedTask;
        });
        var customer = Guid.NewGuid().ToString("N");
        var file = await kit.SeedShipmentAsync(customer, ShipmentStatus.Shipped, 100m, derived: false);
        var sale = OrderSyncV2Tests.NewItem(null) with
        {
            ProductId = product, AddedAt = SoldAt, PrintedAt = SoldAt.AddMinutes(1), CustomerId = customer,
            ShipmentId = file.Id,
        };
        var replica = Guid.NewGuid();
        await PushV2Async(kit, replica, CurrentAgent, sale);
        (await BalanceAsync(kit, product)).Should().Be(4, "ön koşul: satış düştü");
        return (product, sale, replica);
    }

    private static async Task PushV2Async(Kit kit, Guid replica, string agent, params Item[] orders)
    {
        using var response = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/orders/sync",
            new { orders, catalogAware = true, replicaId = replica, protocol = 2, seenMode = 0, format = 2 }, agent);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<List<OrderSyncV2Tests.V2Result>>())!
            .Should().OnlyContain(r => r.Status == "applied");
    }

    private static Task<int> BalanceAsync(Kit kit, Guid product) => kit.ReadDbAsync(db => db.StockMovements
        .Where(m => m.LicenseId == kit.LicenseId && m.ProductId == product).SumAsync(m => m.Quantity));

    // ================================================================================================================
    // Fabrika ve kancalar
    // ================================================================================================================

    /// <summary>Gerçek SQL Server; satış senkronu alt sınırı kitin sürümü, iade kuralı alt sınırı <see cref="Min"/>, panel
    /// eşiği ve sürümler arasında ortak JWT anahtarı.</summary>
    private sealed class RollbackFactory(string connection, string signingKey) : RelationalApiFactory(connection)
    {
        /// <summary>Damga okumasından hemen sonra bir kez koşan kanca (G17).</summary>
        public StampReadHook StampRead { get; } = new();

        /// <summary>Cihazın sürüm kanıtını yazan kayıttan hemen önce bir kez koşan kanca.</summary>
        public VersionWriteHook VersionWrite { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["Jwt:SecretKey"] = signingKey,
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            [OrderReturnsConfiguredApiFactory.ConfigKey] = Min,
            [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) =>
            opt.AddInterceptors(StampRead, VersionWrite);
    }

    /// <summary>Lisansın iade damgasını okuyan ilk sorgu yürüdükten hemen sonra gövdeyi bir kez koşturur.</summary>
    private sealed class StampReadHook : DbCommandInterceptor
    {
        private Func<Task>? _after;

        public void Arm(Func<Task> after) => Volatile.Write(ref _after, after);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[StockCancellationEnabledAt]", StringComparison.Ordinal)
                && command.CommandText.Contains("FROM [Licenses]", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _after, null) is { } after)
                await after();
            return result;
        }
    }

    /// <summary>Etkin cihazın kanıtını (<see cref="Activation.OrderReturnsVersionAt"/> dolu) yazan kayıttan hemen önce
    /// gövdeyi bir kez koşturur; gövde atarsa kayıt düşer.</summary>
    private sealed class VersionWriteHook : SaveChangesInterceptor
    {
        private Func<Task>? _before;

        public bool Fired { get; private set; }

        private bool _clearing;

        public void Arm(Func<Task> before, bool clearing = false)
        {
            _clearing = clearing;
            Fired = false;
            Volatile.Write(ref _before, before);
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } context
                && context.ChangeTracker.Entries<Activation>().Any(e =>
                    e.State == EntityState.Modified && (e.Entity.OrderReturnsVersionAt is null) == _clearing)
                && Interlocked.Exchange(ref _before, null) is { } before)
            {
                Fired = true;
                await before();
            }
            return result;
        }
    }

    /// <summary>Komutun damga yazımının (<c>UPDATE</c> … <c>StockCancellationEnabledAt</c>) hemen öncesinde ya da
    /// sonrasında (commit'ten önce) gövdeyi bir kez koşturur.</summary>
    private sealed class StampWriteHook(bool before, Func<Task> body) : DbCommandInterceptor
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        private bool Matches(DbCommand command) =>
            command.CommandText.Contains("UPDATE", StringComparison.Ordinal)
            && command.CommandText.Contains("[StockCancellationEnabledAt]", StringComparison.Ordinal)
            && Interlocked.CompareExchange(ref _fired, 1, 0) == 0;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (before && Matches(command)) await body();
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (!before && Matches(command)) await body();
            return result;
        }
    }
}
