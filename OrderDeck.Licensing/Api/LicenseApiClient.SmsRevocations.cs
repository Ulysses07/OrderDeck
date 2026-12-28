using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.Licensing.Api;

public sealed partial class LicenseApiClient
{
    // ─── Yayıncının girdiği SMS reddi (Bearer-Customer) ───────────────────

    /// <summary>
    /// Reddi lisansın İYS markasına yazdırır. Aynı <see cref="SmsRevocationRequest.RequestId"/> ile tekrar
    /// güvenli: sunucu ikinci gelişte yeni olay yazmaz (<c>already-recorded</c>).
    /// <para>Bozuk gövde (200 + <c>null</c>, çözümlenemeyen JSON) başarı SAYILMAZ ve fırlatılır: kuyruk 200'ü
    /// "kabul edildi" sayıp kalemi siler — sessizce yutulan bir gövde reddi hiçbir yere yazılmadan
    /// kaybettirirdi.</para>
    /// </summary>
    public async Task<SmsRevocationResponse> RecordSmsRevocationAsync(
        Guid licenseId, SmsRevocationRequest req, CancellationToken ct = default)
        => await PostJsonExpectingJsonOrUnknownAsync<SmsRevocationRequest, SmsRevocationResponse>(
               $"/api/v1/licenses/{licenseId}/sms-revocations", req, ct)
           ?? throw new LicenseApiUnknownException(200,
               "SMS reddi yanıtı bozuk geldi (gövde null). Bu 'kaydedildi' demek değildir.");

    /// <summary>Müşteri kartının ret durumu: lisansın markasında bu numara için ret var mı.</summary>
    public async Task<SmsRevocationStatusResponse> GetSmsRevocationStatusAsync(
        Guid licenseId, string phone, CancellationToken ct = default)
        => await PostJsonExpectingJsonOrUnknownAsync<SmsRevocationStatusRequest, SmsRevocationStatusResponse>(
               $"/api/v1/licenses/{licenseId}/sms-revocations/status", new SmsRevocationStatusRequest(phone), ct)
           ?? throw new LicenseApiUnknownException(200, "SMS reddi durum yanıtı bozuk geldi (gövde null).");
}
