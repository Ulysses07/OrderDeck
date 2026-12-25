using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Sms;

namespace OrderDeck.LicenseServer.Controllers.Licenses;

/// <summary>
/// Yayıncı toplu SMS kampanyaları. Alıcılar server-side çözülür (yayıncının
/// markasında İYS'de gönderilebilir onayı olanlar). Gönderim Hangfire job'ında arka
/// planda, yayıncının kendi Netgsm kimlikleriyle yapılır (§1.2).
///
/// <para>Kredi sistemi emekli (Plan 3). Kampanya kapısı: doğrulanmış
/// <see cref="NetgsmAccount"/>. Kredi/bakiye alanları eski WPF istemcileri
/// için JSON'da sabit değerle yaşar — kaldırma koşulu: saha WPF sürümleri bu
/// plandaki istemciye geçtiğinde.</para>
/// </summary>
[ApiController]
[Route("api/v1/licenses/{licenseId:guid}/sms-campaigns")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class LicensesSmsCampaignsController : ControllerBase
{
    private const int MaxMessageLength = 2000;

    private readonly LicenseDbContext _db;
    private readonly IBackgroundJobClient _jobs;
    private readonly SmsOptOutLinks _links;

    public LicensesSmsCampaignsController(
        LicenseDbContext db, IBackgroundJobClient jobs, SmsOptOutLinks links)
    {
        _db = db;
        _jobs = jobs;
        _links = links;
    }

    private async Task<bool> OwnsLicenseAsync(Guid licenseId, CancellationToken ct)
    {
        var callerId = User.GetTenantCustomerId();
        return await _db.Licenses.AnyAsync(l => l.Id == licenseId && l.CustomerId == callerId, ct);
    }

    // Lisansın doğrulanmış Netgsm hesabının markası ve gönderici başlığı.
    // Doğrulanmış hesap yoksa null: kampanya kapısı kapalı ve alıcı kitlesi de
    // çözülemez. Başlık kampanyaya kopyalanır (SmsCampaign.SenderHeader): ret
    // sayfası kişiye SMS'te gördüğü adı oradan gösterir.
    private sealed record VerifiedSender(string BrandCode, string Header);

    private Task<VerifiedSender?> VerifiedSenderAsync(Guid licenseId, CancellationToken ct) =>
        _db.NetgsmAccounts
            .Where(a => a.LicenseId == licenseId && a.Status == NetgsmAccountStatus.Verified)
            .Select(a => new VerifiedSender(a.BrandCode, a.Header))
            .FirstOrDefaultAsync(ct);

    // Alıcılar = yayıncının markasında İYS'de gönderilebilir onayı olan herkes:
    // kayıt formu, mobil uygulama ve İYS aynasından gelenler birlikte. Koşul
    // IysConsentGate.CanSend ile aynı (yerel Onay + İYS doğrulaması Onay) —
    // job gönderim anında kapıyı yine uygular. Eskiden kitle yalnız mobil
    // uygulamaya kayıtlı + SmsConsent'li müşterilerdi; 21.12.2026'da bu 620
    // onaylı kişiden 1'ine denk geliyordu. Uygulamada izni kapatan müşteri
    // İYS'ye RET olarak yazıldığı için burada da elenir.
    // (BrandCode, ChannelType, RecipientType, Recipient) tekil: telefon tekrarı yok.
    private IQueryable<string> SendablePhones(string brandCode) =>
        _db.IysConsents
            .Where(c => c.BrandCode == brandCode
                && c.ChannelType == "MESAJ"
                && c.RecipientType == "BIREYSEL"
                && c.Status == IysConsentStatus.Onay
                && c.LastVerifiedStatus == IysConsentStatus.Onay)
            .Select(c => c.Recipient);

    public sealed record PreviewRequest(string MessageBody);
    public sealed record PreviewResponse(
        int RecipientCount, int SegmentsPerMessage, int TotalCredits,
        int CreditsRemaining, bool Sufficient);

    [HttpPost("preview")]
    public async Task<IActionResult> Preview(
        Guid licenseId, [FromBody] PreviewRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.MessageBody) || req.MessageBody.Length > MaxMessageLength)
            return Problem(title: "invalid-message", statusCode: 400);
        if (!await OwnsLicenseAsync(licenseId, ct)) return NotFound();

        // Sufficient artık "kurulum hazır mı" demek. Eski WPF CanSend()'i bu
        // alana bağlı (BulkSmsViewModel.cs:182) — alan false'ken düğme kapalı,
        // yani doğrulanmamış kurulumda eski istemci de doğru şekilde bloklanır.
        // CreditsRemaining=0 sabit: eski istemcide yalnız kozmetik rozet.
        // Kitle markadan çözülür: doğrulanmış hesap yoksa alıcı da 0.
        // Bkz. SmsCampaignPreviewRelationalTests — sayım gerçek SQL Server'da
        // çevrilebilmeli (21.12.2026'da eski sorgu orada çöküp 500 dönüyordu).
        var sender = await VerifiedSenderAsync(licenseId, ct);
        var recipientCount = sender is null
            ? 0
            : await SendablePhones(sender.BrandCode).CountAsync(ct);
        // Gönderimde eklenecek ret satırı dahil: yayıncı gerçek maliyeti görür.
        var segments = _links.SegmentsFor(req.MessageBody);
        var totalCredits = recipientCount * segments;

        return Ok(new PreviewResponse(
            recipientCount, segments, totalCredits,
            CreditsRemaining: 0, Sufficient: sender is not null));
    }

    public sealed record CreateRequest(string MessageBody, Guid? ClientRequestId = null);
    public sealed record CreateResponse(Guid CampaignId, int RecipientCount, int TotalCredits);

    [HttpPost]
    public async Task<IActionResult> Create(
        Guid licenseId, [FromBody] CreateRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.MessageBody) || req.MessageBody.Length > MaxMessageLength)
            return Problem(title: "invalid-message", statusCode: 400);
        if (!await OwnsLicenseAsync(licenseId, ct)) return NotFound();

        // F09: aynı istemci eyleminin tekrarı (resilience retry / çift tık)
        // yeni kampanya AÇMAZ — var olanın yanıtı döner. Asıl güvence aşağıda
        // DB'deki filtreli unique index; bu ön kontrol yalnız ucuz yol.
        if (req.ClientRequestId is Guid key)
        {
            var existing = await _db.SmsCampaigns.FirstOrDefaultAsync(
                c => c.LicenseId == licenseId && c.ClientRequestId == key, ct);
            if (existing is not null)
                return Ok(new CreateResponse(
                    existing.Id, existing.RecipientCount,
                    // Kredi emekli: rezervasyon alanı silindi, yanıt alanı
                    // bilgi amaçlı hesaplanır (alıcı × segment).
                    existing.RecipientCount * existing.SegmentsPerMessage));
        }

        // §3.2 kapısı burada DA: kampanyayı yaratıp hemen duraklatmak yerine
        // hiç açmamak — yayıncı hatayı anında görür. Job'daki kapı yine kalır
        // (yarış: create ile job arasında hesap kapatılabilir). Kitle markadan
        // çözüldüğü için kapı artık alıcı listesinden ÖNCE.
        var sender = await VerifiedSenderAsync(licenseId, ct);
        if (sender is null)
            return Problem(title: "netgsm-account-missing", statusCode: 409,
                detail: "Netgsm kurulumu doğrulanmamış; kampanya açılamaz. Panelden Netgsm bilgilerini girin.");

        // Unique index telefon tekrarını zaten önler; Distinct defansif.
        var recipients = (await SendablePhones(sender.BrandCode).ToListAsync(ct))
            .Distinct()
            .ToList();
        if (recipients.Count == 0)
            return Problem(title: "no-recipients", statusCode: 409,
                detail: "Markanızda İYS'de onaylı alıcı yok.");

        // Ret satırı dahil (gönderim işi her mesaja ekliyor).
        var segments = _links.SegmentsFor(req.MessageBody);
        var totalCredits = recipients.Count * segments;

        var customerId = User.GetTenantCustomerId();
        var now = DateTimeOffset.UtcNow;
        var campaignId = Guid.NewGuid();

        var campaign = new SmsCampaign
        {
            Id = campaignId,
            LicenseId = licenseId,
            MessageBody = req.MessageBody,
            SegmentsPerMessage = segments,
            RecipientCount = recipients.Count,
            Status = "pending",
            SenderHeader = sender.Header,
            ClientRequestId = req.ClientRequestId,
            CreatedByCustomerId = customerId,
            CreatedAt = now,
        };
        _db.SmsCampaigns.Add(campaign);

        foreach (var phone in recipients)
        {
            // WpfCustomerId yok: İYS kaydı müşteri kartına bağlı değil (form
            // ve İYS aynası kayıtlarının kartı olmayabilir). Alan nullable ve
            // gönderimde okunmuyor.
            _db.SmsCampaignRecipients.Add(new SmsCampaignRecipient
            {
                Id = Guid.NewGuid(),
                CampaignId = campaignId,
                Phone = phone,
                Status = "pending",
            });
        }

        // Sözleşme 17: kampanya + alıcı satırları enqueue'dan ÖNCE tek
        // SaveChanges ile yazılır. Eskiden bu yazımın taşıyıcısı kredi
        // servisiydi; kredi öldü, SaveChanges artık burada. F09 unique
        // index yakalaması aynı kaldı: iki eş istek ön
        // kontrolü aynı anda geçerse kaybeden (LicenseId, ClientRequestId)
        // index'ine çarpar ve kazananın yanıtını döndürür.
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (req.ClientRequestId is not null)
        {
            var winner = await _db.SmsCampaigns.FirstOrDefaultAsync(
                c => c.LicenseId == licenseId && c.ClientRequestId == req.ClientRequestId, ct);
            if (winner is null) throw;
            return Ok(new CreateResponse(
                winner.Id, winner.RecipientCount,
                winner.RecipientCount * winner.SegmentsPerMessage));
        }

        _jobs.Enqueue<SmsCampaignSendJob>(j => j.RunAsync(campaignId, CancellationToken.None));

        return Ok(new CreateResponse(campaignId, recipients.Count, totalCredits));
    }

    public sealed record StatusResponse(
        Guid CampaignId, string Status, int RecipientCount,
        int Sent, int Failed, int Skipped, int CreditsRefunded,
        DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

    [HttpGet("{campaignId:guid}")]
    public async Task<IActionResult> Status(
        Guid licenseId, Guid campaignId, CancellationToken ct)
    {
        if (!await OwnsLicenseAsync(licenseId, ct)) return NotFound();

        var campaign = await _db.SmsCampaigns
            .FirstOrDefaultAsync(c => c.Id == campaignId && c.LicenseId == licenseId, ct);
        if (campaign is null) return NotFound();

        var counts = await _db.SmsCampaignRecipients
            .Where(r => r.CampaignId == campaignId)
            .GroupBy(r => r.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        int Count(string s) => counts.FirstOrDefault(c => c.Status == s)?.Count ?? 0;

        return Ok(new StatusResponse(
            campaign.Id, campaign.Status, campaign.RecipientCount,
            Sent: Count("sent"), Failed: Count("failed"), Skipped: Count("skipped"),
            // Eski WPF istemcisi bu alanı parse ediyor; kredi emekli, sabit 0.
            CreditsRefunded: 0,
            campaign.CreatedAt, campaign.CompletedAt));
    }

    public sealed record CampaignListItem(
        Guid CampaignId, string Status, string MessagePreview, int RecipientCount,
        int Sent, int Failed, int Skipped, int CreditsRefunded,
        DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

    /// <summary>Yayıncının kampanya geçmişi (en yeni önce). WPF "Toplu SMS"
    /// ekranındaki geçmiş listesi. Alıcı durum sayıları tek grouped query ile
    /// çözülür (N+1 yok).</summary>
    [HttpGet]
    public async Task<IActionResult> List(
        Guid licenseId, [FromQuery] int take = 20, CancellationToken ct = default)
    {
        if (!await OwnsLicenseAsync(licenseId, ct)) return NotFound();

        take = Math.Clamp(take, 1, 100);

        var campaigns = await _db.SmsCampaigns
            .Where(c => c.LicenseId == licenseId)
            .OrderByDescending(c => c.CreatedAt)
            .Take(take)
            .ToListAsync(ct);

        if (campaigns.Count == 0)
            return Ok(Array.Empty<CampaignListItem>());

        var ids = campaigns.Select(c => c.Id).ToList();
        var counts = await _db.SmsCampaignRecipients
            .Where(r => ids.Contains(r.CampaignId))
            .GroupBy(r => new { r.CampaignId, r.Status })
            .Select(g => new { g.Key.CampaignId, g.Key.Status, Count = g.Count() })
            .ToListAsync(ct);

        var byCampaign = counts
            .GroupBy(c => c.CampaignId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(x => x.Status, x => x.Count));

        var items = campaigns.Select(c =>
        {
            var map = byCampaign.TryGetValue(c.Id, out var m) ? m : null;
            int Count(string s) => map is not null && map.TryGetValue(s, out var n) ? n : 0;
            return new CampaignListItem(
                c.Id, c.Status,
                MessagePreview: c.MessageBody.Length > 60 ? c.MessageBody[..60] : c.MessageBody,
                c.RecipientCount,
                Sent: Count("sent"), Failed: Count("failed"), Skipped: Count("skipped"),
                // Eski WPF istemcisi bu alanı parse ediyor; kredi emekli, sabit 0.
                CreditsRefunded: 0,
                c.CreatedAt, c.CompletedAt);
        }).ToList();

        return Ok(items);
    }
}
