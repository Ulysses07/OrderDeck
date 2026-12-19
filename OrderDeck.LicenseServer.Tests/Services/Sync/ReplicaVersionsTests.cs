using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sync;

/// <summary>
/// <see cref="ReplicaVersions"/>: "bilgisayarı iptal edilmiş kopya" kuralının doğruluk tablosu (InMemory, hızlı). Kopya
/// ancak parmak izi doluyken, klon izi yokken, aynı lisansta o parmak iziyle etkin etkinleştirme yokken ve iptal anı son
/// görülmeden önce değilken dışlanır; her koşulun TEK BAŞINA bozulması kopyayı yeniden saydırır (kapalı-hata). SQL
/// çevirisi ve komutun çıktısı gerçek SQL Server'da: <c>SalesSyncOffBroadcastRelationalTests</c>.
/// </summary>
public sealed class ReplicaVersionsTests
{
    private static readonly DateTimeOffset SeenAt = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly Guid _license = Guid.NewGuid();
    private readonly Guid _otherLicense = Guid.NewGuid();

    private LicenseDbContext Db() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(_dbName).Options);

    private static string NewFingerprint() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Lisansın çalışan başka bir bilgisayarı (farklı parmak iziyle etkin etkinleştirme) hükmü değiştirmez:
    /// etkin etkinleştirme yalnız kopyanın kendi parmak izinde aranır.</summary>
    [Fact]
    public async Task Iptalden_beri_gorulmeyen_kopya_iptal_edilmis_sayilir()
    {
        var after = NewFingerprint();
        var equal = NewFingerprint();
        var afterReplica = await AddReplicaAsync(after);
        var equalReplica = await AddReplicaAsync(equal);
        await AddActivationAsync(after, SeenAt.AddDays(1));
        await AddActivationAsync(equal, SeenAt);
        await AddActivationAsync(NewFingerprint(), deactivatedAt: null);

        var verdict = await VerdictsAsync();

        verdict[afterReplica].Should().BeTrue();
        verdict[equalReplica].Should().BeTrue("sınır: iptal anı son görülmeye eşitse kopya iptalden sonra görülmemiştir");
    }

    [Fact]
    public async Task Iptalden_sonra_gorulen_kopya_sayilir()
    {
        var fingerprint = NewFingerprint();
        var replica = await AddReplicaAsync(fingerprint);
        await AddActivationAsync(fingerprint, SeenAt.AddTicks(-1));

        (await VerdictsAsync())[replica].Should().BeFalse("son görülme iptalden bir tık sonra");
    }

    /// <summary>Etkin etkinleştirme, yanında iptal edilmiş satır olsa da olmasa da kopyayı saydırır.</summary>
    [Fact]
    public async Task Ayni_parmak_iziyle_etkin_etkinlestirme_varsa_kopya_sayilir()
    {
        var onlyActive = NewFingerprint();
        var reactivated = NewFingerprint();
        var onlyActiveReplica = await AddReplicaAsync(onlyActive);
        var reactivatedReplica = await AddReplicaAsync(reactivated);
        await AddActivationAsync(onlyActive, deactivatedAt: null);
        await AddActivationAsync(reactivated, SeenAt.AddDays(1));
        await AddActivationAsync(reactivated, deactivatedAt: null);

        var verdict = await VerdictsAsync();

        verdict[onlyActiveReplica].Should().BeFalse();
        verdict[reactivatedReplica].Should().BeFalse("bilgisayar yeniden etkinleştirilmiş");
    }

    /// <summary>Boş parmak izli iptal satırı olsa bile boş parmak izi hiçbir şeyle eşleştirilmez.</summary>
    [Fact]
    public async Task Parmak_izi_bos_kopya_sayilir()
    {
        var missing = await AddReplicaAsync(null);
        var empty = await AddReplicaAsync("");
        await AddActivationAsync("", SeenAt.AddDays(1));

        var verdict = await VerdictsAsync();

        verdict[missing].Should().BeFalse();
        verdict[empty].Should().BeFalse();
    }

    /// <summary>Klon izi (kopya ikinci bir parmak iziyle görülmüş): satırı birden çok makine ilerletir, iptal edilenin
    /// hangisi olduğu bilinemez. Parmak izinin etkinleştirmesi iptal edilmiş ve kopya o andan beri görülmemiş olsa da
    /// sayılır; aynı durumdaki klon izsiz kopya sayılmaz.</summary>
    [Fact]
    public async Task Klon_izi_olan_kopya_bilgisayari_iptal_edilse_de_sayilir()
    {
        var cloned = NewFingerprint();
        var single = NewFingerprint();
        var clonedReplica = await AddReplicaAsync(cloned, conflictAt: SeenAt.AddDays(-3));
        var singleReplica = await AddReplicaAsync(single);
        await AddActivationAsync(cloned, SeenAt.AddDays(1));
        await AddActivationAsync(single, SeenAt.AddDays(1));

        var verdict = await VerdictsAsync();

        verdict[clonedReplica].Should().BeFalse("klon izi varsa hangi makinenin iptal edildiği bilinemez");
        verdict[singleReplica].Should().BeTrue();
    }

    [Fact]
    public async Task Eslesmeyen_ya_da_baska_lisanstaki_iptal_kopyayi_dislamaz()
    {
        var unmatched = await AddReplicaAsync(NewFingerprint());
        var elsewhere = NewFingerprint();
        var elsewhereReplica = await AddReplicaAsync(elsewhere);
        var none = await AddReplicaAsync(NewFingerprint());
        await AddActivationAsync(NewFingerprint(), SeenAt.AddDays(1));
        await AddActivationAsync(elsewhere, SeenAt.AddDays(1), _otherLicense);

        var verdict = await VerdictsAsync();

        verdict[unmatched].Should().BeFalse("iptal başka bir bilgisayarın");
        verdict[elsewhereReplica].Should().BeFalse("iptal başka lisansta");
        verdict[none].Should().BeFalse();
    }

    /// <summary>Başka lisanstaki etkin etkinleştirme bu lisanstaki iptali örtmez: kopya yine dışlanır.</summary>
    [Fact]
    public async Task Baska_lisanstaki_etkin_etkinlestirme_iptali_ortmez()
    {
        var fingerprint = NewFingerprint();
        var replica = await AddReplicaAsync(fingerprint);
        await AddActivationAsync(fingerprint, SeenAt.AddDays(1));
        await AddActivationAsync(fingerprint, deactivatedAt: null, _otherLicense);

        (await VerdictsAsync())[replica].Should().BeTrue();
    }

    /// <summary>Aynı parmak izinde birden çok iptal satırı: son görülmeden önce olmayan tek bir iptal yeter; hepsi son
    /// görülmeden önceyse kopya sayılır.</summary>
    [Fact]
    public async Task Birden_cok_iptalde_son_gorulmeden_once_olmayan_biri_yeter()
    {
        var recancelled = NewFingerprint();
        var allBefore = NewFingerprint();
        var recancelledReplica = await AddReplicaAsync(recancelled);
        var allBeforeReplica = await AddReplicaAsync(allBefore);
        await AddActivationAsync(recancelled, SeenAt.AddDays(-5));
        await AddActivationAsync(recancelled, SeenAt.AddDays(2));
        await AddActivationAsync(allBefore, SeenAt.AddDays(-5));
        await AddActivationAsync(allBefore, SeenAt.AddDays(-1));
        await AddActivationAsync(NewFingerprint(), deactivatedAt: null);

        var verdict = await VerdictsAsync();

        verdict[recancelledReplica].Should().BeTrue();
        verdict[allBeforeReplica].Should().BeFalse();
    }

    /// <summary>Satır ham alanları taşır (sürüm kırpılmaz, yorumlanmaz), pencereye göre süzülmez ve yalnız istenen
    /// lisansın kopyalarını verir.</summary>
    [Fact]
    public async Task Satirlar_ham_alanlari_tasir_ve_yalniz_lisansin_kopyalaridir()
    {
        var old = await AddReplicaAsync(null, version: " 0.9.x ", lastSeenAt: SeenAt.AddYears(-1));
        var blank = await AddReplicaAsync(null, version: null);
        await AddReplicaAsync(null, licenseId: _otherLicense);

        await using var db = Db();
        var rows = await ReplicaVersions.ListAsync(db, _license, default);

        rows.Should().BeEquivalentTo(
        [
            new ReplicaVersions.Row(old, " 0.9.x ", SeenAt.AddYears(-1), false),
            new ReplicaVersions.Row(blank, null, SeenAt, false),
        ]);
        (await ReplicaVersions.ListAsync(db, Guid.NewGuid(), default)).Should().BeEmpty();
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    private async Task<Guid> AddReplicaAsync(
        string? fingerprint, string? version = "0.9.5", DateTimeOffset? lastSeenAt = null, Guid? licenseId = null,
        DateTimeOffset? conflictAt = null)
    {
        await using var db = Db();
        var seenAt = lastSeenAt ?? SeenAt;
        var replica = new WpfReplica
        {
            LicenseId = licenseId ?? _license, ReplicaId = Guid.NewGuid(), HardwareFingerprint = fingerprint,
            HardwareFingerprintConflictAt = conflictAt, ClientVersion = version, Protocol = 2, FeatureLevel = 3,
            FirstSeenAt = seenAt.AddDays(-30), LastSeenAt = seenAt,
        };
        db.WpfReplicas.Add(replica);
        await db.SaveChangesAsync();
        return replica.ReplicaId;
    }

    private async Task AddActivationAsync(string fingerprint, DateTimeOffset? deactivatedAt, Guid? licenseId = null)
    {
        await using var db = Db();
        var lastSeenAt = deactivatedAt ?? SeenAt;
        db.Activations.Add(new Activation
        {
            Id = Guid.NewGuid(), LicenseId = licenseId ?? _license, HardwareFingerprint = fingerprint,
            ActivatedAt = lastSeenAt.AddDays(-30), LastSeenAt = lastSeenAt, DeactivatedAt = deactivatedAt,
        });
        await db.SaveChangesAsync();
    }

    private async Task<Dictionary<Guid, bool>> VerdictsAsync()
    {
        await using var db = Db();
        var rows = await ReplicaVersions.ListAsync(db, _license, default);
        return rows.ToDictionary(r => r.ReplicaId, r => r.DeviceCancelled);
    }
}
