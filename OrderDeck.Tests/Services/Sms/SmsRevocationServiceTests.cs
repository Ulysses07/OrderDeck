using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services.Sms;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Services.Sms;

/// <summary>
/// Masaüstünde girilen SMS reddinin gönderimi: ret önce yerel kuyruğa yazılır (çevrimdışı da
/// kaybolmaz), sunucu kabul edince silinir. Yeniden deneme aynı istek kimliğiyle gider — sunucu
/// tekrarı tanır, ispat geçmişi çoğalmaz.
/// </summary>
public sealed class SmsRevocationServiceTests : IDisposable
{
    private const long Now = 1_800_000_000;

    private sealed class FakeLicense : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey { get; set; }
    }

    private sealed class TestClock : IClock
    {
        public long Value { get; set; } = Now;
        public long UnixNow() => Value;
    }

    private readonly InMemorySqlite _db = new();
    private readonly FakeSmsRevocationServer _server = new();
    private readonly FakeLicense _license = new();
    private readonly TestClock _clock = new();
    private readonly SmsRevocationQueueRepository _queue;
    private readonly SmsRevocationService _svc;

    public SmsRevocationServiceTests()
    {
        new MigrationRunner(_db).Run();
        _queue = new SmsRevocationQueueRepository(_db);
        _license.CurrentLicenseKey = _server.LicenseKey;
        _svc = new SmsRevocationService(_server.Client(), _queue, _license, _clock,
            NullLogger<SmsRevocationService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    /// <summary>Çalışan uygulamada lisans kimliği bağlantı varken bir kez çözülür ve saklanır;
    /// bağlantı sonra kopar. Bağlantısız açılışta kimlik hiç çözülmez — o turda reddi gönderme
    /// denemesi de olmaz (ayrı test).</summary>
    private Task WarmLicenseAsync() => _svc.GetStateAsync(TestPhone.NewE164(), CancellationToken.None);

    [Fact]
    public void Enqueue_cep_olmayan_numarayi_kuyruga_almaz()
    {
        _svc.Enqueue(TestPhone.Digits(7)).Should().BeNull();

        _queue.GetDue(_server.LicenseKey, Now + 1_000_000, limit: 10).Should().BeEmpty();
    }

    [Fact]
    public async Task PushDue_reddi_istek_kimligi_ve_girildigi_anla_gonderir_kabulde_kuyruktan_siler()
    {
        var national = TestPhone.NewNational();
        var item = _svc.Enqueue("0" + national)!;
        _clock.Value = Now + 5; // gönderim girişten sonra: beyanın anı girişin anıdır

        var accepted = await _svc.PushDueAsync(CancellationToken.None);

        accepted.Should().Be(1);
        var body = _server.RecordAttempts.Should().ContainSingle().Subject;
        body.GetProperty("requestId").GetGuid().Should().Be(item.RequestId);
        body.GetProperty("phone").GetString().Should().Be("+90" + national);
        body.GetProperty("recordedAt").GetDateTimeOffset().Should().Be(DateTimeOffset.FromUnixTimeSeconds(Now));
        _queue.FindByPhone(_server.LicenseKey,"+90" + national).Should().BeNull("kabul edilen ret yerelde tutulmaz; durumun kaynağı sunucu");
    }

    [Fact]
    public async Task PushDue_cevrimdisiyken_reddi_saklar_ve_ertelenen_zamanda_yeniden_dener()
    {
        await WarmLicenseAsync();
        var item = _svc.Enqueue(TestPhone.NewE164())!;
        _server.Offline = true;

        (await _svc.PushDueAsync(CancellationToken.None)).Should().Be(0);

        var waiting = _queue.FindByPhone(_server.LicenseKey,item.Phone)!;
        waiting.Attempts.Should().Be(1);
        waiting.NextAttemptAt.Should().BeGreaterThan(Now);

        _server.Offline = false;
        _clock.Value = waiting.NextAttemptAt!.Value - 1;
        (await _svc.PushDueAsync(CancellationToken.None)).Should().Be(0);
        _server.RecordAttempts.Should().BeEmpty("zamanı gelmemiş kalem gönderilmez");

        _clock.Value = waiting.NextAttemptAt.Value;
        (await _svc.PushDueAsync(CancellationToken.None)).Should().Be(1);
        _server.Recorded.Should().ContainKey(item.RequestId);
        _queue.FindByPhone(_server.LicenseKey,item.Phone).Should().BeNull();
    }

    [Fact]
    public async Task PushDue_yaniti_kaybolan_reddi_ayni_istek_kimligiyle_yeniden_gonderir()
    {
        var item = _svc.Enqueue(TestPhone.NewE164())!;
        _server.LoseNextRecordResponse = true;

        (await _svc.PushDueAsync(CancellationToken.None)).Should().Be(0);
        _clock.Value = _queue.FindByPhone(_server.LicenseKey,item.Phone)!.NextAttemptAt!.Value;
        (await _svc.PushDueAsync(CancellationToken.None)).Should().Be(1);

        _server.RecordAttempts.Select(b => b.GetProperty("requestId").GetGuid())
            .Should().Equal(item.RequestId, item.RequestId);
        _server.Recorded.Should().ContainSingle("sunucu tekrarı tanıdı: tek beyan");
        _queue.FindByPhone(_server.LicenseKey,item.Phone).Should().BeNull();
    }

    [Theory]
    [InlineData(409)]
    [InlineData(500)]
    public async Task PushDue_sunucu_reddi_kabul_etmeyince_kalem_kuyrukta_kalir(int status)
    {
        var item = _svc.Enqueue(TestPhone.NewE164())!;
        _server.FailNextRecordWith = status;

        (await _svc.PushDueAsync(CancellationToken.None)).Should().Be(0);

        _queue.FindByPhone(_server.LicenseKey,item.Phone)!.Attempts.Should().Be(1);
        _server.Recorded.Should().BeEmpty();
    }

    [Fact]
    public async Task PushDue_baglanti_yokken_turu_ilk_denemede_keser()
    {
        await WarmLicenseAsync();
        var first = _svc.Enqueue(TestPhone.NewE164())!;
        _clock.Value = Now + 1;
        var second = _svc.Enqueue(TestPhone.NewE164())!;
        _server.Offline = true;

        await _svc.PushDueAsync(CancellationToken.None);

        _queue.FindByPhone(_server.LicenseKey,first.Phone)!.Attempts.Should().Be(1);
        _queue.FindByPhone(_server.LicenseKey,second.Phone)!.Attempts.Should().Be(0,
            "bağlantı yokken sıradaki kalemi de denemek boşuna; sonraki tur hepsini alır");
    }

    [Fact]
    public async Task PushDue_baglantisiz_acilista_lisans_cozulemeyince_kalemi_yipratmaz()
    {
        var item = _svc.Enqueue(TestPhone.NewE164())!;
        _server.Offline = true;

        (await _svc.PushDueAsync(CancellationToken.None)).Should().Be(0);

        _queue.FindByPhone(_server.LicenseKey,item.Phone)!.Attempts.Should().Be(0);
        _queue.FindByPhone(_server.LicenseKey,item.Phone)!.NextAttemptAt.Should().BeNull("ilk bağlantıda beklemeden gitmeli");
    }

    [Fact]
    public async Task PushDue_lisans_secili_degilken_gondermez_ve_kuyrugu_korur()
    {
        var item = _svc.Enqueue(TestPhone.NewE164())!;
        _license.CurrentLicenseKey = null;

        (await _svc.PushDueAsync(CancellationToken.None)).Should().Be(0);

        _server.RecordAttempts.Should().BeEmpty();
        _queue.FindByPhone(_server.LicenseKey,item.Phone)!.Attempts.Should().Be(0, "lisans yokluğu reddin hatası değil");
    }

    /// <summary>Aynı bilgisayarda (aynı yerel veritabanı) başka hesabın lisansına geçiş.</summary>
    private (Guid Id, string Key) SwitchToOtherAccount()
    {
        var other = _server.NewLicense();
        _server.AccountLicenses.Clear();
        _server.AccountLicenses.Add(other);
        _license.CurrentLicenseKey = other.Key;
        return other;
    }

    private void SwitchBackToFirstAccount()
    {
        _server.AccountLicenses.Clear();
        _server.AccountLicenses.Add((_server.LicenseId, _server.LicenseKey));
        _license.CurrentLicenseKey = _server.LicenseKey;
    }

    [Fact]
    public async Task PushDue_baska_lisansa_gecilince_onceki_lisansin_reddini_gondermez_ve_kaybetmez()
    {
        var item = _svc.Enqueue(TestPhone.NewE164())!;
        SwitchToOtherAccount();

        (await _svc.PushDueAsync(CancellationToken.None)).Should().Be(0);

        _server.RecordAttempts.Should().BeEmpty("A'da girilen ret B'nin markasına yazılmamalı");
        _queue.FindByPhone(_server.LicenseKey, item.Phone).Should().NotBeNull("A'nın reddi kaybolmamalı");

        SwitchBackToFirstAccount();
        (await _svc.PushDueAsync(CancellationToken.None)).Should().Be(1);
        _server.Recorded[item.RequestId].LicenseId.Should().Be(_server.LicenseId);
    }

    [Fact]
    public async Task GetState_baska_lisansta_bekleyen_ret_bu_lisansin_kartinda_gorunmez()
    {
        var phone = TestPhone.NewE164();
        _server.Offline = true;
        _svc.Enqueue(phone);
        _server.Offline = false;
        SwitchToOtherAccount();

        (await _svc.GetStateAsync(phone, CancellationToken.None)).Status
            .Should().Be(SmsRevocationCardStatus.NotRevoked, "ret marka başınadır; B'nin markasında ret yok");
    }

    [Fact]
    public void Enqueue_lisans_secili_degilken_kuyruga_almaz()
    {
        _license.CurrentLicenseKey = null;

        _svc.Enqueue(TestPhone.NewE164()).Should().BeNull("ret sahibi markası bilinmeden kuyruğa giremez");

        using var conn = _db.Open();
        Dapper.SqlMapper.ExecuteScalar<long>(conn, "SELECT COUNT(*) FROM Settings WHERE Key LIKE 'sms-revocation:%'")
            .Should().Be(0);
    }

    [Fact]
    public async Task GetState_bekleyen_ret_varsa_sunucuya_sormadan_bekliyor_der()
    {
        var phone = TestPhone.NewE164();
        _server.Offline = true;
        _svc.Enqueue(phone);

        var state = await _svc.GetStateAsync(phone, CancellationToken.None);

        state.Status.Should().Be(SmsRevocationCardStatus.Pending);
        state.At.Should().Be(DateTimeOffset.FromUnixTimeSeconds(Now));
        _server.StatusCalls.Should().Be(0);
    }

    [Fact]
    public async Task GetState_baska_kaynaktan_gelen_reddi_sunucudan_okur()
    {
        // Ret başka bir bilgisayardan ya da müşterinin uygulamasından gelmiş olabilir.
        var phone = TestPhone.NewE164();
        var at = DateTimeOffset.FromUnixTimeSeconds(Now - 3_600);
        _server.Revoked[phone] = at;

        var state = await _svc.GetStateAsync(phone, CancellationToken.None);

        state.Should().Be(new SmsRevocationCardState(SmsRevocationCardStatus.Revoked, at));
    }

    [Fact]
    public async Task GetState_retsiz_numarada_ret_yok_der()
    {
        (await _svc.GetStateAsync(TestPhone.NewE164(), CancellationToken.None)).Status
            .Should().Be(SmsRevocationCardStatus.NotRevoked);
    }

    [Fact]
    public async Task GetState_sunucuya_ulasilamazsa_bilinmiyor_der()
    {
        _server.Offline = true;

        (await _svc.GetStateAsync(TestPhone.NewE164(), CancellationToken.None)).Status
            .Should().Be(SmsRevocationCardStatus.Unknown);
    }

    [Fact]
    public async Task GetState_cep_olmayan_numarada_gecersiz_der_ve_sunucuya_sormaz()
    {
        (await _svc.GetStateAsync(TestPhone.Digits(7), CancellationToken.None)).Status
            .Should().Be(SmsRevocationCardStatus.InvalidPhone);
        _server.StatusCalls.Should().Be(0);
    }
}
