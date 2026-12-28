using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Services;
using OrderDeck.Licensing.Storage;
using OrderDeck.Licensing.Tests.TestHelpers;
using OrderDeck.Licensing.Trial;
using Polly.Timeout;
using Xunit;

namespace OrderDeck.Licensing.Tests.Services;

/// <summary>
/// Soğuk açılış: kayıtlı oturum ve önbellekte lisans varken lisans sunucusu cevap vermiyor. Çalışan
/// uygulamada ağ hatası son başarılı doğrulamadan itibaren <see cref="LicensingOptions.OfflineGraceDays"/>
/// gün <see cref="LicenseStatus.OfflineGrace"/> verir; açılış da aynı kuralı uygulamalı. Uygulamayı yalnız
/// sunucunun gerçek kararı (401, iptal, süre dolumu) ya da grace penceresinin bitmesi kısıtlar; oturumu
/// kayıtlı kullanıcı deneme yoluna girmez.
/// <para>Erişim belirteci 15 dakikada dolduğu için uygulama kapalıyken hemen her zaman dolmuş olur:
/// bu testlerdeki "süresi geçmiş belirteç + yenileme sunucuya ulaşamadı" yolu, sunucu çökükken yapılan
/// sıradan bir açılıştır.</para>
/// </summary>
public sealed class LicenseServiceColdStartOfflineTests : IDisposable
{
    private readonly string _dir;
    private readonly string _licensePath;
    private readonly AuthStore _authStore;
    private readonly LicenseStateStore _licenseStore;
    private readonly FakeHardwareIdProvider _hwId = new();
    private readonly RecordingTrialStorage _trialStorage = new();
    private readonly IOptions<LicensingOptions> _opts =
        Options.Create(new LicensingOptions { OfflineGraceDays = 14, TrialDurationDays = 14 });

    public LicenseServiceColdStartOfflineTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "OrderDeck.Licensing.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _licensePath = Path.Combine(_dir, "license.dat");
        var enc = new EncryptedStore();
        _authStore = new AuthStore(enc, Path.Combine(_dir, "auth.dat"));
        _licenseStore = new LicenseStateStore(enc, _licensePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    public enum TrialSeed { None, Active, Expired }

    // ─── Süresi geçmiş erişim belirteci + yenileme sunucuya ulaşamıyor ─────

    [Theory]
    [InlineData(TrialSeed.None)]     // hiç deneme yok: eskiden burada yeni deneme başlatılıyordu
    [InlineData(TrialSeed.Active)]
    [InlineData(TrialSeed.Expired)]  // lisans almadan önce denemiş yayıncı: eskiden TrialExpired = kilit
    public async Task Unreachable_server_keeps_licensed_session_in_OfflineGrace_and_out_of_trial(TrialSeed trial)
    {
        SeedSession(accessExpired: true);
        SeedLicense(lastSuccessfulOnlineAt: DateTimeOffset.UtcNow.AddDays(-3));
        var seededTrial = SeedTrial(trial);
        var svc = Build(_ => throw new HttpRequestException("sunucuya ulaşılamıyor"));

        await svc.InitializeAsync();

        svc.CurrentStatus.Should().Be(LicenseStatus.OfflineGrace);
        _trialStorage.Stored.Should().Be(seededTrial, "kayıtlı oturumda deneme ne başlatılır ne değişir");
        svc.JustStartedTrial.Should().BeFalse();
        svc.CurrentTrial.Should().BeNull();
    }

    [Fact]
    public async Task Unreachable_server_after_grace_window_restricts_as_OfflineExpired()
    {
        SeedSession(accessExpired: true);
        SeedLicense(lastSuccessfulOnlineAt: DateTimeOffset.UtcNow.AddDays(-15));
        var svc = Build(_ => throw new HttpRequestException("sunucuya ulaşılamıyor"));

        await svc.InitializeAsync();

        svc.CurrentStatus.Should().Be(LicenseStatus.OfflineExpired);
        _trialStorage.Stored.Should().BeNull();
    }

    [Theory]
    [InlineData("revoked", LicenseStatus.Revoked)]
    [InlineData("expired", LicenseStatus.ExpiredOnline)]
    public async Task Unreachable_server_does_not_lift_the_last_server_verdict(string lastKnownStatus, LicenseStatus expected)
    {
        // İptal ve süre dolumu son başarılı doğrulamanın tarihini taşır: tarih yeni olsa da grace verilmez.
        SeedSession(accessExpired: true);
        SeedLicense(lastSuccessfulOnlineAt: DateTimeOffset.UtcNow.AddDays(-1), lastKnownStatus);
        var svc = Build(_ => throw new HttpRequestException("sunucuya ulaşılamıyor"));

        await svc.InitializeAsync();

        svc.CurrentStatus.Should().Be(expected);
    }

    [Fact]
    public async Task Unreachable_server_with_unreadable_license_file_grants_no_grace_and_starts_no_trial()
    {
        SeedSession(accessExpired: true);
        File.WriteAllBytes(_licensePath, RandomNumberGenerator.GetBytes(64));
        var svc = Build(_ => throw new HttpRequestException("sunucuya ulaşılamıyor"));

        await svc.InitializeAsync();

        svc.CurrentStatus.Should().Be(LicenseStatus.NoLicense);
        _trialStorage.Stored.Should().BeNull();
        _authStore.IsPresent.Should().BeTrue("oturum bir sonraki açılışta yeniden denenir");
    }

    [Fact]
    public async Task Session_kept_through_cold_start_outage_still_counts_at_the_next_heartbeat()
    {
        // Eskiden oturum bellekte yayınlanmıyordu: bir saat sonraki heartbeat oturumu yok sayıp NoLicense yazıyordu.
        SeedSession(accessExpired: true);
        SeedLicense(lastSuccessfulOnlineAt: DateTimeOffset.UtcNow.AddDays(-3));
        var svc = Build(_ => throw new HttpRequestException("sunucuya ulaşılamıyor"));
        await svc.InitializeAsync();

        await svc.RefreshAsync();

        svc.CurrentStatus.Should().Be(LicenseStatus.OfflineGrace);
    }

    [Fact]
    public async Task Session_kept_through_cold_start_outage_becomes_Active_when_server_returns()
    {
        var stored = SeedSession(accessExpired: true);
        SeedLicense(lastSuccessfulOnlineAt: DateTimeOffset.UtcNow.AddDays(-3));
        var yeniErisim = NewValue("erisim");
        var sunucuAcik = false;
        var svc = Build(req =>
        {
            if (!sunucuAcik) throw new HttpRequestException("sunucuya ulaşılamıyor");
            return req.RequestUri!.AbsolutePath switch
            {
                "/api/v1/auth/refresh" => JsonOf(new LoginResponse(
                    yeniErisim, DateTimeOffset.UtcNow.AddMinutes(15),
                    NewValue("yenileme"), DateTimeOffset.UtcNow.AddDays(30), stored.CustomerId)),
                // Süresi geçmiş belirteç reddedilir; yenilenen belirteçle doğrulama geçer.
                "/api/v1/licenses/validate" => req.Headers.Authorization?.Parameter == yeniErisim
                    ? JsonOf(ActiveResponse())
                    : FakeHttpMessageHandler.Problem(401, "token-expired"),
                var path => throw new InvalidOperationException("beklenmeyen istek: " + path),
            };
        }, withRefresher: true);
        await svc.InitializeAsync();

        sunucuAcik = true;
        await svc.RefreshAsync();

        svc.CurrentStatus.Should().Be(LicenseStatus.Active);
        _authStore.Load()!.Token.Should().Be(yeniErisim);
    }

    // ─── Sunucu karar vermeden düşen diğer hatalar ──────────────────────────

    [Theory]
    [InlineData("timeout")]
    [InlineData("502")]            // Caddy ayakta, lisans kapsayıcısı kapalı
    [InlineData("503")]
    [InlineData("polly-timeout")]  // dayanıklılık katmanının reddi
    public async Task Cold_refresh_failure_without_a_server_verdict_keeps_OfflineGrace(string failure)
    {
        SeedSession(accessExpired: true);
        SeedLicense(lastSuccessfulOnlineAt: DateTimeOffset.UtcNow.AddDays(-3));
        var svc = Build(Failing(failure));

        await svc.InitializeAsync();

        svc.CurrentStatus.Should().Be(LicenseStatus.OfflineGrace);
        _trialStorage.Stored.Should().BeNull();
    }

    [Theory]
    [InlineData("502")]
    [InlineData("503")]
    [InlineData("polly-timeout")]
    public async Task Validate_failure_without_a_server_verdict_at_cold_start_keeps_OfflineGrace(string failure)
    {
        // Belirteç henüz geçerli (ör. yayın ortasında çöküp hemen yeniden açılan uygulama): eskiden hata
        // InitializeAsync'ten kaçıyor, durum Initializing kalıyordu — yazma kapalı.
        SeedSession(accessExpired: false);
        SeedLicense(lastSuccessfulOnlineAt: DateTimeOffset.UtcNow.AddDays(-3));
        var svc = Build(Failing(failure));

        await svc.InitializeAsync();

        svc.CurrentStatus.Should().Be(LicenseStatus.OfflineGrace);
    }

    [Fact]
    public async Task Client_error_answer_on_cold_refresh_is_not_mistaken_for_an_outage()
    {
        SeedSession(accessExpired: true);
        SeedLicense(lastSuccessfulOnlineAt: DateTimeOffset.UtcNow.AddDays(-3));
        var svc = Build(_ => FakeHttpMessageHandler.Problem(403, "forbidden"));

        try { await svc.InitializeAsync(); }
        catch (LicenseApiException) { /* açılış akışı günlüğe yazıp devam eder */ }

        svc.CurrentStatus.IsWritable().Should().BeFalse();
    }

    // ─── Yardımcılar ────────────────────────────────────────────────────────

    private LicenseService Build(Func<HttpRequestMessage, HttpResponseMessage> responder, bool withRefresher = false)
    {
        var http = new HttpClient(new FakeHttpMessageHandler(responder)) { BaseAddress = new Uri("https://test.local") };
        var api = new LicenseApiClient(http, new LicenseTokenStore());
        var trial = new TrialService(_trialStorage, _hwId, _opts, () => DateTimeOffset.UtcNow, NullLogger<TrialService>.Instance);
        var svc = new LicenseService(api, _authStore, _licenseStore, _hwId, _opts, trial, NullLogger<LicenseService>.Instance);
        if (withRefresher)
        {
            // AppHost'taki kablolama: çalışan uygulamada 401 → yenileme → yeniden deneme.
            var refresher = new TokenRefresher(api, svc, NullLogger<TokenRefresher>.Instance, _opts);
            api.OnUnauthorized = refresher.TryRefreshAsync;
            api.OnSessionUnauthorized = refresher.TryRefreshSessionAsync;
        }
        return svc;
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Failing(string failure) => failure switch
    {
        "timeout" => _ => throw new TaskCanceledException("zaman aşımı"),
        "502" => _ => FakeHttpMessageHandler.Empty(502),
        "503" => _ => FakeHttpMessageHandler.Problem(503, "unavailable"),
        "polly-timeout" => _ => throw new TimeoutRejectedException(),
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
    };

    // Kimlik değerleri çalışma anında üretilir (repo herkese açık; CLAUDE.md).
    private static string NewValue(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private AuthRecord SeedSession(bool accessExpired)
    {
        var record = new AuthRecord(
            CustomerId: Guid.NewGuid(),
            Email: "yayinci@example.test",
            Name: "Örnek Yayıncı",
            Token: NewValue("erisim"),
            TokenExpiresAt: accessExpired ? DateTimeOffset.UtcNow.AddHours(-2) : DateTimeOffset.UtcNow.AddMinutes(10),
            RefreshToken: NewValue("yenileme"),
            RefreshExpiresAt: DateTimeOffset.UtcNow.AddDays(20));
        _authStore.Save(record);
        return record;
    }

    private void SeedLicense(DateTimeOffset lastSuccessfulOnlineAt, string lastKnownStatus = "active") =>
        _licenseStore.Save(new LicenseRecord(
            LicenseKey: NewValue("lisans"),
            SkuCode: "STD",
            ExpiresAt: DateTimeOffset.UtcNow.AddDays(200),
            RemainingDaysAtLastCheck: 200,
            LastValidatedAt: lastSuccessfulOnlineAt,
            LastSuccessfulOnlineAt: lastSuccessfulOnlineAt,
            LastKnownStatus: lastKnownStatus));

    private TrialRecord? SeedTrial(TrialSeed seed)
    {
        var now = DateTimeOffset.UtcNow;
        _trialStorage.Stored = seed switch
        {
            TrialSeed.Active => new TrialRecord(now.AddDays(-9), now.AddDays(5), _hwId.Id, 1),
            TrialSeed.Expired => new TrialRecord(now.AddDays(-60), now.AddDays(-46), _hwId.Id, 1),
            _ => null,
        };
        return _trialStorage.Stored;
    }

    private static ValidateResponse ActiveResponse() =>
        new("active", DateTimeOffset.UtcNow.AddDays(200), 200, "STD", new SlotInfoDto(1, 1, true));

    private static HttpResponseMessage JsonOf(object body) =>
        FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(body));

    private sealed class RecordingTrialStorage : ITrialStorage
    {
        public string Name => "kayit";
        public TrialRecord? Stored { get; set; }
        public TrialRecord? TryRead() => Stored;
        public void Write(TrialRecord r) => Stored = r;
        public void Clear() => Stored = null;
    }
}
