using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Iys;
using OrderDeck.LicenseServer.Services.Sms;

namespace OrderDeck.LicenseServer.Controllers.Licenses;

/// <summary>
/// Yayıncının bildirdiği SMS reddi. Müşteri yayıncıya "SMS istemiyorum" dedi (sohbet,
/// WhatsApp, telefon), yayıncı bunu masaüstünde müşteri kartından girdi. Ticari İletişim
/// Yönetmeliği'ne göre hizmet sağlayıcıya iletilen ret üç iş günü içinde İYS'ye aktarılır:
/// ret <see cref="IysConsentCollector"/> ile lisansın İYS markasına yazılır, push işi İYS'ye
/// bildirir. Kitle (<c>LicensesSmsCampaignsController.SendablePhones</c>) ve gönderim kapısı
/// <c>Status == Ret</c>'i İYS'nin cevabını beklemeden eler.
///
/// <para><b>Yalnız RET.</b> İstekte onay alanı yok ve olmayacak: onay yalnız toplama noktasında,
/// kişinin kendi eylemiyle verilir (spec §5.2b — kayıt formu, uygulamaya kayıt). Yayıncının
/// "izni geri aç" demesi kişinin onayı değildir.</para>
///
/// <para><b>Tekrar güvenli.</b> Masaüstü reddi çevrimdışıyken kuyruğa alır ve yanıtı kaybolan
/// isteği aynı <see cref="RevocationRequest.RequestId"/> ile yeniden gönderir. İkinci gelişte
/// yeni olay yazılmaz; ilk istek hâlâ sürerken gelen tekrarı olay tablosundaki filtreli tekil
/// indeks yakalar (<c>IX_IysConsentEvents_DesktopSmsRevocation</c>).</para>
///
/// <para><b>Kanıt en az alanla.</b> Olay telefon, marka, lisans, beyan anı ve istek kimliğini
/// taşır; IP ve tarayıcı bilgisi YAZILMAZ — beyan yayıncının, o bilgiler alıcının cihazına değil
/// yayıncının bilgisayarına ait olurdu.</para>
/// </summary>
[ApiController]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
[Route("api/v1/licenses/{licenseId:guid}/sms-revocations")]
public sealed class LicensesSmsRevocationsController : ControllerBase
{
    private const string SourceTable = IysConsentEvent.DesktopRevocationSource;

    /// <summary>Tekil ihlalde ilk deneme + BİR yeniden deneme (taze okumayla).</summary>
    private const int MaxAttempts = 2;

    private readonly LicenseDbContext _db;
    private readonly IysConsentCollector _iys;
    private readonly NetgsmAccountService _accounts;
    private readonly ILogger<LicensesSmsRevocationsController> _log;

    public LicensesSmsRevocationsController(
        LicenseDbContext db, IysConsentCollector iys, NetgsmAccountService accounts,
        ILogger<LicensesSmsRevocationsController> log)
    {
        _db = db;
        _iys = iys;
        _accounts = accounts;
        _log = log;
    }

    /// <param name="RequestId">Masaüstünün ürettiği istek kimliği — tekrarın anahtarı.</param>
    /// <param name="Phone">Kartta görünen numara; sunucu E.164'e çevirir.</param>
    /// <param name="RecordedAt">Yayıncının reddi girdiği an. Boşsa ya da sunucu saatinin
    /// ilerisindeyse sunucu saati kullanılır.</param>
    public sealed record RevocationRequest(Guid RequestId, string? Phone, DateTimeOffset? RecordedAt);

    /// <param name="Outcome"><c>recorded</c>, <c>already-recorded</c>, <c>no-brand</c> (hesap
    /// doğrulanınca uygulanır) ya da <c>invalid-phone</c> (İYS'ye yazılamaz). Dördü de kesin
    /// sonuçtur — yeniden gönderme gerekmez.</param>
    public sealed record RevocationResponse(string Outcome);

    [HttpPost]
    public async Task<IActionResult> Record(
        Guid licenseId, [FromBody] RevocationRequest? req, CancellationToken ct)
    {
        if (req is null || req.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(req.Phone))
            return Problem(title: "invalid-request", statusCode: 400,
                detail: "requestId ve phone zorunlu.");
        if (!await OwnsLicenseAsync(licenseId, ct)) return NotFound();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (await AlreadyRecordedAsync(licenseId, req.RequestId, ct))
                    return Ok(new RevocationResponse("already-recorded"));

                // İleri saatli bilgisayarın damgası satıra geçseydi, o saat gelene kadar
                // kişinin kendi verdiği yeni onay "daha eski" sayılıp yok sayılırdı (kural 1).
                // Geçmiş damga olduğu gibi kalır: çevrimdışı kuyrukta beklemiş ret, arada
                // kişinin yeniden verdiği onayı ezmemeli.
                var now = DateTimeOffset.UtcNow;
                var occurredAt = req.RecordedAt is { } at && at != default && at <= now ? at : now;

                var outcome = await _iys.RecordAsync(
                    licenseId, req.Phone, consented: false, occurredAt: occurredAt,
                    sourceTable: SourceTable, sourceId: req.RequestId,
                    ip: null, userAgent: null, ct: ct);
                await _db.SaveChangesAsync(ct);

                return Ok(new RevocationResponse(outcome switch
                {
                    IysRecordOutcome.NoBrand => "no-brand",
                    IysRecordOutcome.InvalidPhone => "invalid-phone",
                    _ => "recorded",
                }));
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex) && attempt < MaxAttempts)
            {
                // Ya aynı istek ilkini beklemeden tekrar geldi (olay indeksi), ya da aynı yeni
                // numaraya başka bir bilgisayarın reddi aynı anda satır açtı (durum satırının
                // tekil indeksi). Taze okumada ilki "already-recorded" olur, ikincisi var olan
                // satıra yazar.
                _log.LogInformation(
                    "SMS reddi eşzamanlı bir yazımla çakıştı (lisans {LicenseId}); taze okumayla yeniden deneniyor",
                    licenseId);
                _db.ChangeTracker.Clear();
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                _db.ChangeTracker.Clear();
                _log.LogWarning(
                    "SMS reddi yeniden denemede de çakıştı (lisans {LicenseId}); 409 dönülüyor", licenseId);
                return Problem(title: "revocation-conflict", statusCode: 409,
                    detail: "Aynı anda başka bir yazım geldi; istek yeniden gönderilmeli.");
            }
        }
    }

    public sealed record StatusRequest(string? Phone);

    /// <param name="Revoked">Bu lisansın markasında numara için geçerli bir ret var mı — kaynağı ne
    /// olursa olsun (bu uç, uygulamadaki geri çekme, hesap silme).</param>
    /// <param name="RevokedAt">Reddin beyan anı.</param>
    public sealed record StatusResponse(bool Revoked, DateTimeOffset? RevokedAt);

    /// <summary>Müşteri kartının durumu. Telefon adreste değil gövdede: adres istek günlüklerine
    /// düşer. Durum her bilgisayarda aynı görünsün diye kaynak sunucudur.</summary>
    [HttpPost("status")]
    public async Task<IActionResult> Status(
        Guid licenseId, [FromBody] StatusRequest? req, CancellationToken ct)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Phone))
            return Problem(title: "invalid-request", statusCode: 400, detail: "phone zorunlu.");
        if (!await OwnsLicenseAsync(licenseId, ct)) return NotFound();
        if (!PhoneNormalizer.TryNormalize(req.Phone, out var phone))
            return Problem(title: "invalid-phone", statusCode: 400,
                detail: "Numara geçerli bir cep telefonu değil.");

        var brand = await _accounts.GetBrandCodeAsync(licenseId, ct);
        if (brand is not null)
        {
            var row = await _db.IysConsents.AsNoTracking()
                .Where(c => c.BrandCode == brand
                            && c.ChannelType == "MESAJ"
                            && c.RecipientType == "BIREYSEL"
                            && c.Recipient == phone)
                .Select(c => new { c.Status, c.LastLocalEventAt })
                .FirstOrDefaultAsync(ct);
            return Ok(row is { Status: IysConsentStatus.Ret }
                ? new StatusResponse(true, row.LastLocalEventAt)
                : new StatusResponse(false, null));
        }

        // Markası henüz doğrulanmamış lisans: ret satıra değil olaya yazıldı (no-brand) ve hesap
        // doğrulanınca oynatılacak. Kart bunu da göstermeli, yoksa yayıncı reddi yeniden girer.
        // Numaranın en yeni yerel olayı belirler; aynı anda ONAY ve RET varsa RET (oynatmanın kuralı).
        var events = await _db.IysConsentEvents.AsNoTracking()
            .Where(e => e.LicenseId == licenseId
                        && e.Recipient == phone
                        && e.ErrorCode == "no-brand"
                        && (e.EventType == IysConsentEventType.LocalConsent
                            || e.EventType == IysConsentEventType.LocalRevoke))
            .Select(e => new { e.EventType, e.OccurredAt })
            .ToListAsync(ct);
        var latest = events
            .OrderByDescending(e => e.OccurredAt)
            .ThenByDescending(e => e.EventType == IysConsentEventType.LocalRevoke)
            .FirstOrDefault();
        return Ok(latest is { EventType: IysConsentEventType.LocalRevoke }
            ? new StatusResponse(true, latest.OccurredAt)
            : new StatusResponse(false, null));
    }

    private async Task<bool> OwnsLicenseAsync(Guid licenseId, CancellationToken ct)
    {
        var callerId = User.GetTenantCustomerId();
        return await _db.Licenses.AnyAsync(l => l.Id == licenseId && l.CustomerId == callerId, ct);
    }

    private Task<bool> AlreadyRecordedAsync(Guid licenseId, Guid requestId, CancellationToken ct)
        => _db.IysConsentEvents.AnyAsync(
            e => e.LicenseId == licenseId && e.SourceTable == SourceTable && e.SourceId == requestId, ct);

    /// <summary>2601/2627 = tekil indeks/kısıt ihlali. InMemory bu hatayı hiç üretmez.</summary>
    private static bool IsUniqueViolation(DbUpdateException ex)
        => ex.InnerException is SqlException { Number: 2601 or 2627 };
}
