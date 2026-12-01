using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Havale sorularının üç hâli tek yerde hesaplanır (spec 2026-10-10 §2.7, §15 "üç hâlin uç tablosu"; S3a planı Karar 1):
/// <see cref="BankQuestionGate.ReadAsync"/> lisans başına, <see cref="BankQuestionGate.EnabledLicenses"/> küme olarak, ikisi
/// aynı kuralla. <c>enabled</c> = bayrak, eşleştirmeye açık bağlantı (<see cref="ObifinConnectionService.MatchingActive"/>) ve
/// geçerli banka anahtarı; <c>stopped</c> = bayrak açık, öbür ikisinden biri yok; <c>off</c> = bayrak kapalı ya da lisans satırı
/// yok. <c>Since</c> lisansın ilk açılış anıdır, hâlden bağımsız. InMemory: saf hâl tablosu.
/// </summary>
public sealed class BankQuestionGateTests
{
    private static LicenseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase($"bank-gate-{Guid.NewGuid():N}").Options);

    /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
    private static BankOptions ValidKey() => new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

    /// <summary>Geçersiz anahtarın iki biçimi: boş ve <see cref="BankHasher.MinKeyBytes"/>'tan kısa (üretilir).</summary>
    private static BankOptions[] InvalidKeys() =>
        [new() { HashKey = "" }, new() { HashKey = Guid.NewGuid().ToString("N")[..16] }];

    /// <summary>(bayrak, bağlantı, geçerli anahtar ⇒ hâl). Bayrak kapalıyken bağlantı açık olsa da <c>off</c>; anahtar boş ya da
    /// kısaysa bağlantı açık olsa da <c>stopped</c>. Küme aynı hâli verir: lisans yalnız <c>enabled</c>'da kümededir.</summary>
    [Theory]
    [InlineData(false, ObifinConnectionStatus.Verified, true, BankQuestionState.Off)]
    [InlineData(true, ObifinConnectionStatus.Verified, true, BankQuestionState.Enabled)]
    [InlineData(true, ObifinConnectionStatus.Disabled, true, BankQuestionState.Stopped)]
    [InlineData(true, ObifinConnectionStatus.Verified, false, BankQuestionState.Stopped)]
    public async Task Hal_tek_yerde_hesaplanir(bool flag, ObifinConnectionStatus status, bool validKey, BankQuestionState expected)
    {
        using var db = NewDb();
        var since = DateTimeOffset.UtcNow.AddDays(-3);
        var license = AddLicense(db, flag, since);
        AddConnection(db, license, status);
        await db.SaveChangesAsync();

        foreach (var bank in validKey ? new[] { ValidKey() } : InvalidKeys())
        {
            (await BankQuestionGate.ReadAsync(db, license, bank, CancellationToken.None))
                .Should().Be(new BankQuestionStatus(expected, since));
            (await BankQuestionGate.EnabledLicenses(db, bank).Select(l => l.Id).ToListAsync())
                .Should().Equal(expected == BankQuestionState.Enabled ? new[] { license } : Array.Empty<Guid>());
        }
    }

    /// <summary>
    /// Bağlantısız lisans ve yerel banka verisi silinmiş bağlantının lisansı bayrak açıkken <c>stopped</c>'tır (Karar 1:
    /// <c>MatchingStateAsync</c>'in <c>null</c>'ı ve <c>false</c>'u). Silinmiş veri durumdan ayrı sınanır: bağlantı
    /// <c>Verified</c> ama <c>BankDataPurgedAt</c> dolu (elle düzeltilmiş satırda da kapı tutar). Lisans satırı yoksa
    /// <c>off</c> ve <c>Since</c> boş (var olan sink ve tarama testleri lisans tohumlamaz). Kümede yalnız <c>enabled</c> lisans
    /// vardır.
    /// </summary>
    [Fact]
    public async Task Baglantisiz_ve_verisi_silinmis_lisans_Stopped_EnabledLicenses_yalniz_enabled()
    {
        using var db = NewDb();
        var since = DateTimeOffset.UtcNow.AddDays(-3);
        var noConnection = AddLicense(db, flag: true, since);
        var purged = AddLicense(db, flag: true, since);
        AddConnection(db, purged, ObifinConnectionStatus.Verified, purgedAt: DateTimeOffset.UtcNow.AddDays(-1));
        var enabled = AddLicense(db, flag: true, since);
        AddConnection(db, enabled, ObifinConnectionStatus.Verified);
        var off = AddLicense(db, flag: false, since: null);
        AddConnection(db, off, ObifinConnectionStatus.Verified);
        await db.SaveChangesAsync();
        var bank = ValidKey();

        (await BankQuestionGate.ReadAsync(db, noConnection, bank, CancellationToken.None))
            .Should().Be(new BankQuestionStatus(BankQuestionState.Stopped, since), "bağlantısız lisansta eşleştirme durumu null");
        (await BankQuestionGate.ReadAsync(db, purged, bank, CancellationToken.None))
            .Should().Be(new BankQuestionStatus(BankQuestionState.Stopped, since), "yerel verisi silinmiş bağlantı eşleştirmeye kapalı");
        (await BankQuestionGate.ReadAsync(db, enabled, bank, CancellationToken.None))
            .Should().Be(new BankQuestionStatus(BankQuestionState.Enabled, since));
        (await BankQuestionGate.ReadAsync(db, Guid.NewGuid(), bank, CancellationToken.None))
            .Should().Be(new BankQuestionStatus(BankQuestionState.Off, null), "lisans satırı yoksa off, Since boş");
        (await BankQuestionGate.EnabledLicenses(db, bank).Select(l => l.Id).ToListAsync()).Should().Equal(enabled);
    }

    /// <summary>Lisans (kaydetmez). InMemory ilişki bütünlüğü denetlemez: müşteri ve SKU satırı gerekmez. Kimlik üretilir.</summary>
    private static Guid AddLicense(LicenseDbContext db, bool flag, DateTimeOffset? since)
    {
        var id = Guid.NewGuid();
        db.Licenses.Add(new License
        {
            Id = id, CustomerId = Guid.NewGuid(), LicenseKey = $"bq-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            BankQuestionsEnabled = flag, BankQuestionsSince = since,
        });
        return id;
    }

    /// <summary>Lisansın Obifin bağlantısı (kaydetmez); kimlik alanı üretilir, korunan alanlar boş.</summary>
    private static void AddConnection(LicenseDbContext db, Guid licenseId, ObifinConnectionStatus status,
        DateTimeOffset? purgedAt = null) =>
        db.ObifinConnections.Add(new ObifinConnection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
            Status = status, BankDataPurgedAt = purgedAt, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
}
