using Microsoft.Extensions.Logging;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.Services.Sms;

/// <summary>Müşteri kartındaki SMS reddi satırının durumu.</summary>
public enum SmsRevocationCardStatus
{
    /// <summary>Sunucuya sorulamadı (bağlantı yok, lisans çözülemedi). Ret yine girilebilir: kuyruk bekletir.</summary>
    Unknown,
    /// <summary>Lisansın markasında bu numara için ret yok.</summary>
    NotRevoked,
    /// <summary>Bu bilgisayarda girildi, sunucuya henüz ulaşmadı.</summary>
    Pending,
    /// <summary>Markada geçerli bir ret var (bu karttan, başka bilgisayardan ya da müşterinin uygulamasından).</summary>
    Revoked,
    /// <summary>Numara cep telefonu değil; İYS'ye ret yazılamaz.</summary>
    InvalidPhone,
}

/// <param name="At">Bekleyen için girildiği an, ret için beyan anı.</param>
public sealed record SmsRevocationCardState(SmsRevocationCardStatus Status, DateTimeOffset? At = null);

/// <summary>
/// Yayıncının müşteri kartından girdiği SMS reddi: müşteri yayıncıya SMS istemediğini söyledi (sohbet, WhatsApp,
/// telefon). Ret önce yerel kuyruğa yazılır (<see cref="SmsRevocationQueueRepository"/>) — bağlantı yokken
/// kaybolmasın — sonra sunucuya gönderilir; sunucu lisansın İYS markasına RET yazar ve numara toplu SMS
/// kitlesinden hemen çıkar.
///
/// <para><b>Yalnız ret yönü.</b> Bu serviste ve sunucu ucunda izni açan bir yol yok: onay yalnız kişinin kendi
/// eylemiyle (kayıt formu, uygulamaya kayıt) verilir (spec §5.2b).</para>
///
/// <para><b>Yeniden deneme aynı istek kimliğiyle</b>: yanıtı kaybolan istek tekrar gittiğinde sunucu onu tanır,
/// ispat geçmişi çoğalmaz. Bağlantı yokken tur ilk denemede kesilir; kalem artan aralıklarla yeniden denenir
/// (<see cref="RetryDelaySeconds"/>). Lisans kimliği çözülemediği turda hiç deneme yapılmaz — kalem
/// yıpranmaz, bağlantı gelince beklemeden gider.</para>
///
/// <para><b>Kartın durumu sunucudan</b>: reddin kalıcı kaynağı orası; başka bilgisayarın ya da müşterinin
/// uygulamasının yazdığı ret de böyle görünür. Yalnız bu bilgisayarda bekleyen ret yerelden okunur.</para>
/// </summary>
public sealed class SmsRevocationService
{
    /// <summary>Bir turda gönderilen en çok kalem; kalan sonraki tura.</summary>
    public const int BatchSize = 20;

    private readonly LicenseApiClient _api;
    private readonly SmsRevocationQueueRepository _queue;
    private readonly ICurrentLicenseProvider _license;
    private readonly IClock _clock;
    private readonly ILogger<SmsRevocationService> _log;

    /// <summary>Tek tur kuralı: zamanlayıcı ile kartın "hemen gönder" çağrısı aynı kalemi iki kez göndermesin.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Guid? _cachedLicenseId;
    private string? _cachedLicenseKey;

    public SmsRevocationService(
        LicenseApiClient api, SmsRevocationQueueRepository queue, ICurrentLicenseProvider license,
        IClock clock, ILogger<SmsRevocationService> log)
    {
        _api = api;
        _queue = queue;
        _license = license;
        _clock = clock;
        _log = log;
    }

    /// <summary>
    /// Reddi kuyruğa yazar (gönderim <see cref="PushDueAsync"/>'te). Aynı numara için bekleyen ret varsa o döner.
    /// </summary>
    /// <returns>Kuyruktaki kalem; numara cep telefonu değilse null (İYS'ye yazılamaz).</returns>
    public PendingSmsRevocation? Enqueue(string? rawPhone)
    {
        var phone = PhoneNormalizer.NormalizeTr(rawPhone);
        if (phone is null) return null;
        var item = _queue.Enqueue(phone, recordedAt: _clock.UnixNow());
        _log.LogInformation("SMS reddi kuyruğa alındı (istek {RequestId})", item.RequestId);
        return item;
    }

    /// <summary>Zamanı gelmiş retleri sırayla gönderir; sunucunun kabul ettiği kalem sayısını döner.</summary>
    public async Task<int> PushDueAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await PushCoreAsync(ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task<int> PushCoreAsync(CancellationToken ct)
    {
        var due = _queue.GetDue(_clock.UnixNow(), BatchSize);
        if (due.Count == 0) return 0;

        var licenseId = await ResolveLicenseIdAsync(ct).ConfigureAwait(false);
        if (licenseId is null)
        {
            _log.LogDebug("SMS reddi gönderimi atlandı — lisans çözülemedi ({Count} kalem bekliyor)", due.Count);
            return 0;
        }

        var accepted = 0;
        foreach (var item in due)
        {
            try
            {
                var resp = await _api.RecordSmsRevocationAsync(licenseId.Value,
                    new SmsRevocationRequest(item.RequestId, item.Phone,
                        DateTimeOffset.FromUnixTimeSeconds(item.RecordedAt)), ct).ConfigureAwait(false);
                _queue.Complete(item.RequestId);
                accepted++;
                if (resp.Outcome == "invalid-phone")
                    _log.LogWarning("SMS reddi sunucuda geçersiz numara sayıldı, İYS'ye yazılamadı (istek {RequestId})",
                        item.RequestId);
                else
                    _log.LogInformation("SMS reddi sunucuya ulaştı (istek {RequestId}, sonuç {Outcome})",
                        item.RequestId, resp.Outcome);
            }
            catch (LicenseApiException ex)
            {
                // Kalem aynı istek kimliğiyle kalır: istek sunucuya ulaşıp yanıtı kaybolduysa tekrar
                // "already-recorded" döner. 4xx de kalıcı sayılmaz — reddi düşürmek, yasal bildirimi
                // sessizce kaybetmek olurdu; artan aralık sıcak döngüyü önler, günlük uyarır.
                var delay = RetryDelaySeconds(item.Attempts + 1);
                var code = ex is LicenseApiUnknownException unknown ? $"http-{unknown.StatusCode}" : ex.Code;
                _queue.Defer(item.RequestId, _clock.UnixNow() + delay, code);
                if (ex is ValidationException { Code: "http-404" })
                    _cachedLicenseId = null; // lisans bu hesaptan çıkmış olabilir: sonraki tur yeniden çözer

                if (ex is LicenseApiNetworkException)
                {
                    // Bağlantı yokken sıradakileri de denemek boşuna — sonraki tur hepsini alır.
                    _log.LogInformation("SMS reddi gönderilemedi (bağlantı yok); {Delay} sn sonra yeniden denenecek", delay);
                    break;
                }
                _log.LogWarning(
                    "SMS reddi sunucuda kabul edilmedi ({Code}); {Delay} sn sonra yeniden denenecek (istek {RequestId})",
                    code, delay, item.RequestId);
            }
        }
        return accepted;
    }

    /// <summary>Kartın durumu. Bekleyen yerel kalem önce gelir; yoksa sunucu; sorulamazsa <see cref="SmsRevocationCardStatus.Unknown"/>.</summary>
    public async Task<SmsRevocationCardState> GetStateAsync(string? rawPhone, CancellationToken ct)
    {
        var phone = PhoneNormalizer.NormalizeTr(rawPhone);
        if (phone is null) return new SmsRevocationCardState(SmsRevocationCardStatus.InvalidPhone);

        if (_queue.FindByPhone(phone) is { } pending)
            return new SmsRevocationCardState(SmsRevocationCardStatus.Pending,
                DateTimeOffset.FromUnixTimeSeconds(pending.RecordedAt));

        var licenseId = await ResolveLicenseIdAsync(ct).ConfigureAwait(false);
        if (licenseId is null) return new SmsRevocationCardState(SmsRevocationCardStatus.Unknown);
        try
        {
            var status = await _api.GetSmsRevocationStatusAsync(licenseId.Value, phone, ct).ConfigureAwait(false);
            return status.Revoked
                ? new SmsRevocationCardState(SmsRevocationCardStatus.Revoked, status.RevokedAt)
                : new SmsRevocationCardState(SmsRevocationCardStatus.NotRevoked);
        }
        catch (LicenseApiException ex)
        {
            _log.LogDebug(ex, "SMS reddi durumu alınamadı");
            return new SmsRevocationCardState(SmsRevocationCardStatus.Unknown);
        }
    }

    /// <summary>Yeniden deneme aralığı (saniye): 30 sn, 1, 2, 5, 15, 30 dk, sonra saatte bir. Üç iş günlük yasal
    /// süreye göre kısa; bağlantı gelince ilk tur kalemleri zaten alır.</summary>
    internal static long RetryDelaySeconds(int attempts) => attempts switch
    {
        <= 1 => 30,
        2 => 60,
        3 => 120,
        4 => 300,
        5 => 900,
        6 => 1_800,
        _ => 3_600,
    };

    private async Task<Guid?> ResolveLicenseIdAsync(CancellationToken ct)
    {
        var key = _license.CurrentLicenseKey;
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (_cachedLicenseId is { } cached && _cachedLicenseKey == key) return cached;

        try
        {
            var licenses = await _api.GetMyLicensesAsync(ct).ConfigureAwait(false);
            var match = licenses.FirstOrDefault(l => l.LicenseKey == key);
            if (match?.Id is not { } id) return null;
            _cachedLicenseId = id;
            _cachedLicenseKey = key;
            return id;
        }
        catch (LicenseApiException ex)
        {
            _log.LogDebug(ex, "SMS reddi için lisans çözülemedi");
            return null;
        }
    }
}
