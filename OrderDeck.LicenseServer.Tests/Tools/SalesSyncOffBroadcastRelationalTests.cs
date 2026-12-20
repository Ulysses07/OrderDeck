using System.Data.Common;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Licensing;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.LicenseServer.Tools;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Tools;

/// <summary>
/// <c>sales-sync off-broadcast status|enable</c> (plan 2026-12-18 D15, tasarım §6 "Eski masaüstü uyumu") gerçek SQL
/// Server'da. "Ürün ekle" bir lisansta ancak son 14 günde görülmüş her kopyanın <c>ClientVersion</c>'ı
/// <c>OffBroadcast:MinClientVersion</c>'ı karşılayınca açılır: <c>enable --apply</c> açılış damgasını
/// (<see cref="License.OffBroadcastSalesEnabledAt"/>) yalnız boşken, koşullu yazar. Eski, boş ya da bozuk sürümlü bir
/// kopya, mod Off ve tanımsız alt sürüm 1 döndürür ve hiçbir şey yazmaz; kuru koşu ve <c>status</c> hiç yazmaz. Pencere
/// dışındaki kopyalar yalnız sayılır. Bilgisayarı iptal edildiği kesin bilinen kopya (<see cref="ReplicaVersions"/>)
/// koşulda sayılmaz ve listelenmez, yalnız sayısı basılır; kuralın her dalı (klon izi dahil) ayrı senaryoda. Çıktıda
/// kopya kimliği ve sürümü var, makine adı ve parmak izi yok. Her senaryo ayrı veritabanında; ayrıştırma
/// <see cref="SalesSyncTests"/>'te.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class SalesSyncOffBroadcastRelationalTests : IAsyncLifetime
{
    private const string OffBroadcastMin = "0.9.20";

    /// <summary>Alt sınırın altında, ayrıştırılabilir bir sürüm.</summary>
    private const string OldVersion = "0.9.5";

    /// <summary>İptal senaryolarında eklenen parmak izleri ve makine adları: hiçbiri çıktıda geçmemeli.</summary>
    private readonly List<string> _deviceIdentity = [];

    private readonly SqlServerContainerFixture _sql;
    private string _cs = null!;
    private RelationalApiFactory _factory = null!;

    public SalesSyncOffBroadcastRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _cs = await _sql.CreateDatabaseAsync();
        _factory = new RelationalApiFactory(_cs);
        _ = _factory.Services; // göçleri şimdi kur
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Son 14 günde görülmüş bir kopyanın sürümü alt sınırın altında (ön sürüm eki dahil), boş ya da ayrıştırılamıyorsa
    /// <c>enable --apply</c> 1 döner, damga boş kalır, hiçbir tablo değişmez. Çıktı o kopyanın kimliğini ve sürümünü
    /// verir; güncel kopyalar da kimlikleriyle listelenir. 14 günden eski (kendisi de eski sürümlü) kopya engel değildir
    /// ve yalnız sayılır; başka lisansın kopyası görünmez; makine adı hiç yok.
    /// </summary>
    [Theory]
    [InlineData("0.9.19", "0.9.19", "ESKİ (alt sınırın altında)")]
    [InlineData("0.9.20-rc1", "0.9.20-rc1", "ESKİ (alt sınırın altında)")]
    [InlineData(null, "boş", "ESKİ (sürüm boş)")]
    [InlineData("  ", "boş", "ESKİ (sürüm boş)")]
    [InlineData("0.9.x", "0.9.x", "ESKİ (sürüm ayrıştırılamıyor)")]
    public async Task Acilis_EskiKopyaVarkenYazmaz(string? version, string shown, string verdict)
    {
        var seed = await SeedAsync(SalesSyncMode.On, addOdd: true, oddVersion: version);
        var before = await TableFingerprintsAsync();

        var (exit, output, error) = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: true, Apply: true));

        exit.Should().Be(1, output + error);
        (await StampAsync(seed.LicenseId)).Should().BeNull("eski kopya varken damga yazılmaz");
        (await TableFingerprintsAsync()).Should().Equal(before, "hiçbir satır, rowversion dahil, değişmez");
        (await GateAsync(seed.LicenseId)).Should().BeFalse();

        output.Should().Contain($"lisans {seed.LicenseId}").And.Contain("Açılış damgası (OffBroadcastSalesEnabledAt): yok");
        output.Should().Contain("Kopyalar (son 14 gün): 3; eski, boş ya da bozuk sürümlü: 1");
        Line(output, seed.Odd!.Value).Should().Contain($"sürüm={shown}, {verdict}");
        Line(output, seed.Current).Should().Contain($"sürüm={OffBroadcastMin}, güncel");
        Line(output, seed.Newer).Should().Contain("sürüm=0.9.21+build.7, güncel");
        output.Should().Contain("14 günden eski kopya: 1 (yalnız sayılır, karşılaştırılmaz)");
        output.Should().NotContain(seed.Stale.ToString(), "pencere dışındaki kopya yalnız sayılır");
        output.Should().NotContain(seed.Foreign.ToString(), "başka lisansın kopyası görünmez");
        error.Should().Contain("1 kopyanın sürümü eski, boş ya da bozuk").And.Contain("hiçbir şey yazılmadı");
        foreach (var machine in seed.MachineNames)
            (output + error).Should().NotContain(machine, "çıktıda makine adı yok");
    }

    /// <summary>
    /// Koşullar tutunca: <c>status</c> ve <c>enable</c> kuru koşusu hiç yazmaz; <c>enable --apply</c> damgayı yazar ve
    /// kapı açılır; ikinci <c>--apply</c> hiçbir şey yazmadan 0 döner ve ilk damgayı korur.
    /// </summary>
    [Fact]
    public async Task Acilis_HepsiGuncel_DamgaBirKez()
    {
        var seed = await SeedAsync(SalesSyncMode.On);
        var before = await TableFingerprintsAsync();

        var status = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: false, Apply: false));
        status.Exit.Should().Be(0, status.Error);
        status.Output.Should().Contain("DURUM (salt okunur) — sales-sync off-broadcast status")
            .And.Contain("Mod: On")
            .And.Contain($"OffBroadcast:MinClientVersion: {OffBroadcastMin}{Environment.NewLine}")
            .And.Contain("Kopyalar (son 14 gün): 2; eski, boş ya da bozuk sürümlü: 0")
            .And.Contain("Açılış koşulları tutuyor.")
            .And.Contain("Ürün ekle: kapalı");
        var dry = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: true, Apply: false));
        dry.Exit.Should().Be(0, dry.Error);
        dry.Output.Should().Contain("KURU ÇALIŞTIRMA — sales-sync off-broadcast enable")
            .And.Contain("Açılış koşulları tutuyor.")
            .And.Contain("Kuru çalıştırma: hiçbir şey yazılmadı.");
        (await TableFingerprintsAsync()).Should().Equal(before, "status ve kuru koşu hiç yazmaz");
        (await StampAsync(seed.LicenseId)).Should().BeNull();

        var startedAt = DateTimeOffset.UtcNow;
        var apply = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: true, Apply: true));

        apply.Exit.Should().Be(0, apply.Error);
        apply.Output.Should().Contain("UYGULAMA — sales-sync off-broadcast enable").And.Contain("UYGULANDI");
        var stamp = await StampAsync(seed.LicenseId);
        stamp.Should().NotBeNull().And.BeOnOrAfter(startedAt.AddSeconds(-1)).And.BeOnOrBefore(DateTimeOffset.UtcNow);
        (await GateAsync(seed.LicenseId)).Should().BeTrue("mod On, damga dolu, alt sürüm ayrıştırılabilir");
        (await StampAsync(seed.Other)).Should().BeNull("başka lisansın damgası yazılmaz");

        var afterFirst = await TableFingerprintsAsync();
        var again = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: true, Apply: true));

        again.Exit.Should().Be(0, again.Error);
        again.Output.Should().Contain("Damga zaten yazılı").And.Contain("hiçbir şey yazılmadı");
        (await StampAsync(seed.LicenseId)).Should().Be(stamp, "ikinci çalıştırma eski damgayı korur");
        (await TableFingerprintsAsync()).Should().Equal(afterFirst);

        var opened = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: false, Apply: false));
        opened.Output.Should().Contain("Ürün ekle: açık");
        (await TableFingerprintsAsync()).Should().Equal(afterFirst, "status hiç yazmaz");
    }

    /// <summary>
    /// Mod Off ve tanımsız (boş ya da ayrıştırılamayan) alt sürüm: <c>enable --apply</c> 1 döner; kuru koşu 0 döner ve
    /// hiçbir şey yazmaz. Bilinmeyen lisans 2.
    /// </summary>
    [Fact]
    public async Task Acilis_ModOffVeTanimsizAltSurum_1Doner()
    {
        var seed = await SeedAsync(SalesSyncMode.Off);
        var before = await TableFingerprintsAsync();

        var dry = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: true, Apply: false));
        dry.Exit.Should().Be(0, dry.Error);
        dry.Output.Should().Contain("Mod: Off").And.Contain("Açılış koşulu tutmuyor: satış senkronu On değil");
        var off = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: true, Apply: true));
        off.Exit.Should().Be(1, off.Output);
        off.Error.Should().Contain("satış senkronu On değil").And.Contain("hiçbir şey yazılmadı");
        (await TableFingerprintsAsync()).Should().Equal(before);

        await SetModeAsync(seed.LicenseId, SalesSyncMode.On);
        before = await TableFingerprintsAsync();
        foreach (var (min, shown) in new[]
                 {
                     ((string?)null, "tanımsız"),
                     ("  ", "tanımsız"),
                     ("0.9.x", "tanımsız (yazılı değer ayrıştırılamıyor)"),
                 })
        {
            dry = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: true, Apply: false), min);
            dry.Exit.Should().Be(0, dry.Error);
            dry.Output.Should().Contain($"OffBroadcast:MinClientVersion: {shown}{Environment.NewLine}")
                .And.Contain("Kopyalar (son 14 gün): 2; eski, boş ya da bozuk sürümlü: karşılaştırılmadı (alt sınır tanımsız)")
                .And.Contain("Açılış koşulu tutmuyor: OffBroadcast:MinClientVersion tanımsız");

            var apply = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: true, Apply: true), min);
            apply.Exit.Should().Be(1, apply.Output);
            apply.Error.Should().Contain("OffBroadcast:MinClientVersion tanımsız").And.Contain("hiçbir şey yazılmadı");
        }
        (await TableFingerprintsAsync()).Should().Equal(before, "tanımsız alt sürümle hiçbir şey yazılmaz");
        (await StampAsync(seed.LicenseId)).Should().BeNull();

        var unknown = await RunAsync(new SalesSync.OffBroadcastArgs(Guid.NewGuid(), Enable: true, Apply: true));
        unknown.Exit.Should().Be(2);
        unknown.Error.Should().Contain("Lisans bulunamadı");
        unknown.Output.Should().BeEmpty();
        (await TableFingerprintsAsync()).Should().Equal(before);
    }

    /// <summary>
    /// Damga koşullu yazılır: değerlendirme ile yazım arasında başka bir yazım damgayı doldurursa komut onun üzerine
    /// yazmaz, 1 döner. Sıra, CLI'ın kendi bağlamına takılı kancayla kurulur.
    /// </summary>
    [Fact]
    public async Task Acilis_EszamanliDamga_UzerineYazmaz()
    {
        var seed = await SeedAsync(SalesSyncMode.On);
        var earlier = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var hook = new BeforeNonQueryHook(
            sql => sql.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("OffBroadcastSalesEnabledAt", StringComparison.Ordinal),
            async () =>
            {
                await using var scope = _factory.Services.CreateAsyncScope();
                var other = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
                await other.Licenses.Where(l => l.Id == seed.LicenseId)
                    .ExecuteUpdateAsync(s => s.SetProperty(l => l.OffBroadcastSalesEnabledAt, earlier));
            });
        await using var db = new LicenseDbContext(
            new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_cs).AddInterceptors(hook).Options);
        db.Database.IsSqlServer().Should().BeTrue();
        var output = new StringWriter();
        var error = new StringWriter();

        var exit = await SalesSync.RunAsync(
            db, new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: true, Apply: true), Options(OffBroadcastMin),
            output, error, default);

        hook.Ran.Should().BeTrue("kanca damga yazımından önce koşmalı");
        exit.Should().Be(1, output.ToString());
        error.ToString().Should().Contain("bu arada değişti").And.Contain("yeniden çalıştır");
        (await StampAsync(seed.LicenseId)).Should().Be(earlier, "dolu damganın üzerine yazılmaz");
    }

    // ── İptal edilmiş bilgisayarın kopyası ────────────────────────────────────

    /// <summary>
    /// Kullanılmayan bilgisayarın eski sürümlü kopyası, etkinleştirmesi etkinken koşulda sayılır ve açılışı bekletir.
    /// Sahip onu yönetim panelindeki yoldan (<see cref="ActivationManager.ForceDeactivateAsync"/>) iptal edince, kopya
    /// iptalden beri görülmediği için sayılmaz ve listelenmez: <c>status</c> yalnız sayısını basar, hiç yazmaz;
    /// <c>enable --apply</c> damgayı yazar. Pencere dışındaki kopya, bilgisayarı iptal edilmiş olsa da "14 günden eski"
    /// sayılır. Sahibin çalışan başka bir bilgisayarının (farklı parmak izi) etkin etkinleştirmesi ve aynı parmak izinin
    /// başka lisanstaki etkin etkinleştirmesi hükmü değiştirmez. Çıktıda parmak izi ve makine adı yok.
    /// </summary>
    [Fact]
    public async Task Acilis_IptalEdilmisBilgisayarinGorulmeyenKopyasi_Sayilmaz()
    {
        var seed = await SeedAsync(SalesSyncMode.On);
        var now = DateTimeOffset.UtcNow;
        var fingerprint = NewFingerprint();
        var unused = await AddOldReplicaAsync(seed.LicenseId, fingerprint, now.AddDays(-2));
        var activation = await AddActivationAsync(seed.LicenseId, fingerprint, deactivatedAt: null);
        await AddActivationAsync(seed.LicenseId, NewFingerprint(), deactivatedAt: null);
        await AddActivationAsync(seed.Other, fingerprint, deactivatedAt: null);
        var staleFingerprint = NewFingerprint();
        var stale = await AddOldReplicaAsync(seed.LicenseId, staleFingerprint, now.AddDays(-20));
        await AddActivationAsync(seed.LicenseId, staleFingerprint, deactivatedAt: now.AddDays(-19));

        await AssertCountedAsync(seed, unused, outside: 2);

        await using (var scope = _factory.Services.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<ActivationManager>().ForceDeactivateAsync(activation))
                .Should().BeTrue();
        var before = await TableFingerprintsAsync();

        var status = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: false, Apply: false));
        status.Exit.Should().Be(0, status.Error);
        status.Output.Should().Contain("Kopyalar (son 14 gün): 2; eski, boş ya da bozuk sürümlü: 0")
            .And.Contain("İptal edilmiş bilgisayarın kopyası (son 14 gün): 1 (sayılmaz)")
            .And.Contain("14 günden eski kopya: 2 (yalnız sayılır, karşılaştırılmaz)")
            .And.Contain("Açılış koşulları tutuyor.");
        status.Output.Should().NotContain(unused.ToString(), "bilgisayarı iptal edilmiş kopya listelenmez")
            .And.NotContain(stale.ToString(), "pencere dışındaki kopya yalnız sayılır");
        (await TableFingerprintsAsync()).Should().Equal(before, "status hiç yazmaz");

        var apply = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: true, Apply: true));

        apply.Exit.Should().Be(0, apply.Output + apply.Error);
        apply.Output.Should().Contain("İptal edilmiş bilgisayarın kopyası (son 14 gün): 1 (sayılmaz)")
            .And.Contain("UYGULANDI");
        (await StampAsync(seed.LicenseId)).Should().NotBeNull("sayılan bütün kopyalar güncel");
        (await GateAsync(seed.LicenseId)).Should().BeTrue();
        AssertNoDeviceIdentity(status.Output + status.Error + apply.Output + apply.Error);
    }

    /// <summary>Kopya iptalden SONRA yine görülmüşse (<c>LastSeenAt &gt; DeactivatedAt</c>) bilgisayar hâlâ çalışıyordur:
    /// sayılır, <c>enable --apply</c> 1 döner, damga yazılmaz.</summary>
    [Fact]
    public async Task Acilis_KopyaIptaldenSonraGorulmusse_Sayilir()
    {
        var seed = await SeedAsync(SalesSyncMode.On);
        var now = DateTimeOffset.UtcNow;
        var fingerprint = NewFingerprint();
        var replica = await AddOldReplicaAsync(seed.LicenseId, fingerprint, now.AddDays(-1));
        await AddActivationAsync(seed.LicenseId, fingerprint, deactivatedAt: now.AddDays(-2));

        await AssertCountedAsync(seed, replica);
    }

    /// <summary>Aynı parmak izinde hem iptal edilmiş hem etkin etkinleştirme (bilgisayar yeniden etkinleştirilmiş):
    /// kopya iptalden beri görülmemiş olsa da sayılır.</summary>
    [Fact]
    public async Task Acilis_AyniParmakIziYenidenEtkinlestirilmisse_KopyaSayilir()
    {
        var seed = await SeedAsync(SalesSyncMode.On);
        var now = DateTimeOffset.UtcNow;
        var fingerprint = NewFingerprint();
        var replica = await AddOldReplicaAsync(seed.LicenseId, fingerprint, now.AddDays(-2));
        await AddActivationAsync(seed.LicenseId, fingerprint, deactivatedAt: now.AddDays(-1));
        await AddActivationAsync(seed.LicenseId, fingerprint, deactivatedAt: null);

        await AssertCountedAsync(seed, replica);
    }

    /// <summary>Parmak izi boş (hiç bildirilmemiş ya da boş metin) kopya hiçbir iptalle eşleştirilmez, sayılır — boş
    /// parmak izli iptal satırı olsa bile.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Acilis_ParmakIziBosKopya_Sayilir(string? fingerprint)
    {
        var seed = await SeedAsync(SalesSyncMode.On);
        var now = DateTimeOffset.UtcNow;
        var replica = await AddOldReplicaAsync(seed.LicenseId, fingerprint, now.AddDays(-2));
        await AddActivationAsync(seed.LicenseId, "", deactivatedAt: now.AddDays(-1));

        await AssertCountedAsync(seed, replica);
    }

    /// <summary>Kopyanın parmak izi lisansın hiçbir etkinleştirmesiyle eşleşmiyorsa (iptal başka bir bilgisayarın)
    /// sayılır.</summary>
    [Fact]
    public async Task Acilis_ParmakIziHicbirEtkinlestirmeyleEslesmiyorsa_KopyaSayilir()
    {
        var seed = await SeedAsync(SalesSyncMode.On);
        var now = DateTimeOffset.UtcNow;
        var replica = await AddOldReplicaAsync(seed.LicenseId, NewFingerprint(), now.AddDays(-2));
        await AddActivationAsync(seed.LicenseId, NewFingerprint(), deactivatedAt: now.AddDays(-1));

        await AssertCountedAsync(seed, replica);
    }

    /// <summary>Başka lisansın aynı parmak izli iptal satırı bu lisansın kopyasını dışlamaz.</summary>
    [Fact]
    public async Task Acilis_BaskaLisansinIptalSatiri_KopyayiDislamaz()
    {
        var seed = await SeedAsync(SalesSyncMode.On);
        var now = DateTimeOffset.UtcNow;
        var fingerprint = NewFingerprint();
        var replica = await AddOldReplicaAsync(seed.LicenseId, fingerprint, now.AddDays(-2));
        await AddActivationAsync(seed.Other, fingerprint, deactivatedAt: now.AddDays(-1));

        await AssertCountedAsync(seed, replica);
    }

    /// <summary>
    /// Klon izi (aynı veritabanı iki makinede), gerçek yoldan: kopya önce A'dan, sonra A'nın veritabanı kopyalanmış
    /// B'den <c>sales/hello</c> ile görülür. Parmak izinde ilk yazan kazanır, satırda A'nınki kalır ve
    /// <see cref="WpfReplica.HardwareFingerprintConflictAt"/> yazılır. Sahip A'yı iptal eder; B henüz yeniden
    /// görülmemiştir, yani iptal anı son görülmeden önce değildir. Satırı B de ilerlettiği için iptal edilenin hangi
    /// makine olduğu bilinemez: kopya sayılır, <c>enable --apply</c> 1 döner, damga yazılmaz.
    /// </summary>
    [Fact]
    public async Task Acilis_KlonIziOlanKopya_BilgisayariIptalEdilseDeSayilir()
    {
        var seed = await SeedAsync(SalesSyncMode.On);
        var replicaId = Guid.NewGuid();
        var (firstPrint, secondPrint) = (NewFingerprint(), NewFingerprint());
        await HelloAsync(seed.LicenseId, replicaId, firstPrint);
        var firstActivation = await AddActivationAsync(seed.LicenseId, firstPrint, deactivatedAt: null);
        await HelloAsync(seed.LicenseId, replicaId, secondPrint);
        await AddActivationAsync(seed.LicenseId, secondPrint, deactivatedAt: null);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<ActivationManager>().ForceDeactivateAsync(firstActivation))
                .Should().BeTrue();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var row = await db.WpfReplicas.AsNoTracking()
                .SingleAsync(r => r.LicenseId == seed.LicenseId && r.ReplicaId == replicaId);
            var cancelledAt = await db.Activations.AsNoTracking()
                .Where(a => a.Id == firstActivation).Select(a => a.DeactivatedAt).SingleAsync();
            row.HardwareFingerprint.Should().Be(firstPrint, "ilk yazan kazanır");
            row.HardwareFingerprintConflictAt.Should().NotBeNull("ikinci makine klon izi bırakır");
            cancelledAt.Should().NotBeNull().And.BeOnOrAfter(row.LastSeenAt,
                "kopya iptalden sonra görülmedi: klon izi olmasa sayılmazdı");
        }

        await AssertCountedAsync(seed, replicaId);
    }

    /// <summary>Sınır, gerçek SQL'de: iptal anı son görülmeye eşitse kopya iptalden sonra görülmemiştir (sayılmaz); son
    /// görülme bir tık sonraysa görülmüştür (sayılır). Hüküm pencereden bağımsızdır; lisansın başka bir bilgisayarının
    /// (farklı parmak izi) etkin etkinleştirmesi onu değiştirmez.</summary>
    [Fact]
    public async Task Kural_IptalAniSonGorulmeyeEsitse_Sayilmaz_BirTikSonraysa_Sayilir()
    {
        var seed = await SeedAsync(SalesSyncMode.On);
        var cancelledAt = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero).AddTicks(1234567);
        var (equalPrint, laterPrint, earlierPrint) = (NewFingerprint(), NewFingerprint(), NewFingerprint());
        var equal = await AddOldReplicaAsync(seed.LicenseId, equalPrint, cancelledAt);
        var later = await AddOldReplicaAsync(seed.LicenseId, laterPrint, cancelledAt.AddTicks(1));
        var earlier = await AddOldReplicaAsync(seed.LicenseId, earlierPrint, cancelledAt.AddTicks(-1));
        foreach (var print in new[] { equalPrint, laterPrint, earlierPrint })
            await AddActivationAsync(seed.LicenseId, print, deactivatedAt: cancelledAt);
        await AddActivationAsync(seed.LicenseId, NewFingerprint(), deactivatedAt: null);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var rows = await ReplicaVersions.ListAsync(db, seed.LicenseId, default);

        rows.Should().HaveCount(6, "tohumun bu lisanstaki üç kopyası ve eklenen üçü; başka lisansın kopyası yok");
        var verdict = rows.ToDictionary(r => r.ReplicaId, r => r.DeviceCancelled);
        verdict[equal].Should().BeTrue("iptal anı son görülmeye eşit");
        verdict[earlier].Should().BeTrue("iptalden önce görülmüş");
        verdict[later].Should().BeFalse("iptalden bir tık sonra görülmüş");
        verdict[seed.Current].Should().BeFalse();
        verdict[seed.Newer].Should().BeFalse();
        verdict[seed.Stale].Should().BeFalse();
        rows.Single(r => r.ReplicaId == equal).Should().Be(new ReplicaVersions.Row(equal, OldVersion, cancelledAt, true));
    }

    // ── Tohum ve yardımcılar ──────────────────────────────────────────────────

    /// <param name="Odd">Eklendiyse son 14 günde görülmüş, sürümü verilen kopya.</param>
    /// <param name="Other">Aynı yayıncının başka lisansı (mod On, damga boş).</param>
    private sealed record Seed(
        Guid LicenseId, Guid Other, Guid Current, Guid Newer, Guid? Odd, Guid Stale, Guid Foreign,
        IReadOnlyList<string> MachineNames);

    /// <summary>
    /// Bir lisans (verilen kipte, damga boş) ve kopyaları: ikisi son 14 günde görülmüş ve güncel (alt sınırın kendisi ve
    /// derleme ekli bir üstü), biri 20 gün önce görülmüş ve eski (pencere dışı), biri başka lisansta ve eski.
    /// <paramref name="addOdd"/> ise son 14 günde görülmüş bir kopya daha <paramref name="oddVersion"/> ile eklenir.
    /// </summary>
    private async Task<Seed> SeedAsync(SalesSyncMode mode, bool addOdd = false, string? oddVersion = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var now = DateTimeOffset.UtcNow;
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"musteri-{Guid.NewGuid():N}@example.test", Name = "Açılış Testi",
            PasswordHash = $"h-{Guid.NewGuid():N}", CreatedAt = now,
        };
        var license = NewLicense(customer.Id, now, mode);
        var other = NewLicense(customer.Id, now, SalesSyncMode.On);
        db.Customers.Add(customer);
        db.Licenses.AddRange(license, other);

        var machineNames = new List<string>();
        Guid Replica(Guid licenseId, string? version, DateTimeOffset lastSeenAt)
        {
            var machine = $"PC-{Guid.NewGuid():N}"[..12];
            machineNames.Add(machine);
            var replica = new WpfReplica
            {
                LicenseId = licenseId, ReplicaId = Guid.NewGuid(), MachineName = machine, ClientVersion = version,
                Protocol = 2, FeatureLevel = 3, FirstSeenAt = lastSeenAt.AddDays(-30), LastSeenAt = lastSeenAt,
            };
            db.WpfReplicas.Add(replica);
            return replica.ReplicaId;
        }

        var current = Replica(license.Id, OffBroadcastMin, now.AddHours(-1));
        var newer = Replica(license.Id, "0.9.21+build.7", now.AddDays(-13));
        Guid? odd = addOdd ? Replica(license.Id, oddVersion, now.AddDays(-2)) : null;
        var stale = Replica(license.Id, "0.9.5", now.AddDays(-20));
        var foreign = Replica(other.Id, "0.9.5", now.AddHours(-1));
        await db.SaveChangesAsync();

        return new Seed(license.Id, other.Id, current, newer, odd, stale, foreign, machineNames);
    }

    private static License NewLicense(Guid customerId, DateTimeOffset now, SalesSyncMode mode) => new()
    {
        Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = "obs-" + Guid.NewGuid().ToString("N")[..12],
        SkuCode = "STD", ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddYears(1),
        SalesSyncMode = mode, SalesSyncModeChangedAt = mode == SalesSyncMode.On ? now.AddDays(-40) : null,
    };

    /// <summary>İstemcinin parmak izi biçiminde (64 küçük onaltılık hane) üretilmiş değer.</summary>
    private static string NewFingerprint() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Lisansa, verilen anda son görülmüş ve alt sınırın altında sürümlü (<see cref="OldVersion"/>) bir kopya
    /// ekler; parmak izi ve makine adı çıktıda aranmak üzere kaydedilir.</summary>
    private async Task<Guid> AddOldReplicaAsync(Guid licenseId, string? fingerprint, DateTimeOffset lastSeenAt)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var replica = new WpfReplica
        {
            LicenseId = licenseId, ReplicaId = Guid.NewGuid(), MachineName = NewMachineName(),
            HardwareFingerprint = fingerprint, ClientVersion = OldVersion, Protocol = 2, FeatureLevel = 3,
            FirstSeenAt = lastSeenAt.AddDays(-30), LastSeenAt = lastSeenAt,
        };
        _deviceIdentity.Add(replica.MachineName!);
        if (!string.IsNullOrEmpty(fingerprint)) _deviceIdentity.Add(fingerprint);
        db.WpfReplicas.Add(replica);
        await db.SaveChangesAsync();
        return replica.ReplicaId;
    }

    /// <summary>Lisansa bir etkinleştirme ekler: <paramref name="deactivatedAt"/> boşsa etkin, doluysa o anda iptal
    /// edilmiş.</summary>
    private async Task<Guid> AddActivationAsync(Guid licenseId, string fingerprint, DateTimeOffset? deactivatedAt)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var lastSeenAt = deactivatedAt ?? DateTimeOffset.UtcNow;
        var activation = new Activation
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, HardwareFingerprint = fingerprint,
            MachineName = NewMachineName(), ActivatedAt = lastSeenAt.AddDays(-30), LastSeenAt = lastSeenAt,
            DeactivatedAt = deactivatedAt,
        };
        _deviceIdentity.Add(activation.MachineName!);
        if (fingerprint.Length > 0) _deviceIdentity.Add(fingerprint);
        db.Activations.Add(activation);
        await db.SaveChangesAsync();
        return activation.Id;
    }

    /// <summary>Bir makinenin <c>sales/hello</c>'su, sunucunun kendi yolundan
    /// (<see cref="SalesReplicaService.HelloAsync"/>): kopya satırını ekler ya da ilerletir. Sürüm User-Agent'tan gelir
    /// (<see cref="OldVersion"/>); parmak izi ve makine adı çıktıda aranmak üzere kaydedilir.</summary>
    private async Task HelloAsync(Guid licenseId, Guid replicaId, string fingerprint)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var replicas = scope.ServiceProvider.GetRequiredService<SalesReplicaService>();
        var machine = NewMachineName();
        _deviceIdentity.Add(machine);
        _deviceIdentity.Add(fingerprint);
        await replicas.HelloAsync(
            licenseId,
            new ReplicaHello(
                new SalesEnvelope(SalesEnvelope.V2, replicaId, SalesSyncMode.On), PreviousReplicaId: null,
                MachineName: machine, HardwareFingerprint: fingerprint, FeatureLevel: 3, ReportsShipping: false,
                ReportedThreshold: null, ReportedFee: null, BackfillCompleted: true, PaymentHistoryCompleted: true),
            $"OrderDeck-WPF/{OldVersion}", default);
    }

    private static string NewMachineName() => $"PC-{Guid.NewGuid():N}"[..12];

    /// <summary>Tohumun üstüne eklenen tek eski sürümlü kopya koşulda sayılıyor: listede ESKİ, iptal sayısı 0;
    /// <c>enable --apply</c> 1 döner ve hiçbir şey yazmaz.</summary>
    private async Task AssertCountedAsync(Seed seed, Guid replicaId, int outside = 1)
    {
        var before = await TableFingerprintsAsync();

        var (exit, output, error) = await RunAsync(new SalesSync.OffBroadcastArgs(seed.LicenseId, Enable: true, Apply: true));

        exit.Should().Be(1, output + error);
        output.Should().Contain("Kopyalar (son 14 gün): 3; eski, boş ya da bozuk sürümlü: 1")
            .And.Contain("İptal edilmiş bilgisayarın kopyası (son 14 gün): 0 (sayılmaz)")
            .And.Contain($"14 günden eski kopya: {outside} (yalnız sayılır, karşılaştırılmaz)");
        Line(output, replicaId).Should().Contain($"sürüm={OldVersion}, ESKİ (alt sınırın altında)");
        error.Should().Contain("1 kopyanın sürümü eski, boş ya da bozuk").And.Contain("hiçbir şey yazılmadı");
        (await StampAsync(seed.LicenseId)).Should().BeNull("sayılan eski kopya varken damga yazılmaz");
        (await TableFingerprintsAsync()).Should().Equal(before, "hiçbir satır, rowversion dahil, değişmez");
        AssertNoDeviceIdentity(output + error);
    }

    /// <summary>Eklenen kopya ve etkinleştirmelerin parmak izi ile makine adı çıktıda hiç geçmez.</summary>
    private void AssertNoDeviceIdentity(string text)
    {
        _deviceIdentity.Should().NotBeEmpty();
        foreach (var value in _deviceIdentity)
            text.Should().NotContain(value, "çıktıda parmak izi ve makine adı yok");
    }

    private static OffBroadcastOptions Options(string? min) => new() { MinClientVersion = min };

    private async Task<(int Exit, string Output, string Error)> RunAsync(
        SalesSync.OffBroadcastArgs args, string? min = OffBroadcastMin)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await SalesSync.RunAsync(db, args, Options(min), output, error, default);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task SetModeAsync(Guid licenseId, SalesSyncMode mode)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        await db.Licenses.Where(l => l.Id == licenseId)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.SalesSyncMode, mode));
    }

    private async Task<DateTimeOffset?> StampAsync(Guid licenseId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => l.OffBroadcastSalesEnabledAt)
            .SingleAsync();
    }

    private async Task<bool> GateAsync(Guid licenseId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await OffBroadcastGate.IsReadyAsync(db, licenseId, Options(OffBroadcastMin), default);
    }

    /// <summary>Kopyanın satırı: kimliği tam bir satırda geçmeli.</summary>
    private static string Line(string output, Guid replicaId)
    {
        var lines = output.Split(Environment.NewLine).Where(l => l.Contains(replicaId.ToString())).ToList();
        lines.Should().ContainSingle($"kopya {replicaId} tek satırda listelenmeli:{Environment.NewLine}{output}");
        return lines[0];
    }

    /// <summary>
    /// Veritabanındaki her kullanıcı tablosunun satır sayısı ve satır sağlama toplamı (<see cref="SalesSyncRelationalTests"/>
    /// ile aynı). rowversion kolonları da toplama girer: bir UPDATE değeri aynı yazsa bile toplam değişir.
    /// </summary>
    private async Task<Dictionary<string, (long Rows, int Checksum)>> TableFingerprintsAsync()
    {
        await using var conn = new SqlConnection(_cs);
        await conn.OpenAsync();
        var tables = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sys.tables WHERE is_ms_shipped = 0 ORDER BY name";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        }

        var result = new Dictionary<string, (long, int)>();
        foreach (var table in tables)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT_BIG(*), ISNULL(CHECKSUM_AGG(BINARY_CHECKSUM(*)), 0) FROM [{table}]";
            await using var reader = await cmd.ExecuteReaderAsync();
            await reader.ReadAsync();
            result[table] = (reader.GetInt64(0), reader.GetInt32(1));
        }
        return result;
    }

    /// <summary>Okuyucusuz komut kancası: <c>when</c>'i tutan ilk komutun hemen öncesinde <c>before</c>'u bir kez
    /// koşturur.</summary>
    private sealed class BeforeNonQueryHook(Func<string, bool> when, Func<Task> before) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Ran && when(command.CommandText))
            {
                Ran = true;
                await before();
            }
            return result;
        }
    }
}
