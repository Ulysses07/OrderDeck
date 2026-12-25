using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Iys;
using OrderDeck.LicenseServer.Services.Sms;

namespace OrderDeck.LicenseServer.Pages.Public;

/// <summary>
/// Kampanya SMS'indeki ret bağlantısının sayfası: <c>/ret/{kod}</c>
/// (spec docs/superpowers/specs/2026-12-25-sms-ret-baglantisi-design.md §6.3–6.4).
///
/// <para><b>GET hiçbir şey yazmaz.</b> Bağlantı önizlemeleri ve tarayıcı ön
/// yüklemesi GET'i kişi dokunmadan tetikler; ret yalnız düğmenin POST'unda
/// yazılır.</para>
///
/// <para><b>Kim reddediyor:</b> kodun tek sahibi o SMS'i alan kişi; giriş ya
/// da doğrulama kodu istenmez (m.9/3: "kolay ve ücretsiz"). Ret yalnız o
/// kampanyanın yayıncısının markasına yazılır (Model A) — kişi başka bir
/// yayıncıdaki onayını kaybetmez.</para>
///
/// <para>Kod (ve onun bulduğu satır) hiçbir günlüğe yazılmaz: URL'deki tek
/// sır o.</para>
/// </summary>
[EnableRateLimiting("sms-ret")]
public sealed class SmsOptOutModel : PageModel
{
    public enum PageState { Invalid, Ready, AlreadyOptedOut, OptedOut, OptedOutNoBrand }

    /// <summary>Kampanyada başlık yoksa (bu sütundan önce açılmış kampanya).</summary>
    public const string UnknownSender = "Gönderici";

    private readonly LicenseDbContext _db;
    private readonly IysConsentCollector _iys;
    private readonly NetgsmAccountService _accounts;

    public SmsOptOutModel(LicenseDbContext db, IysConsentCollector iys, NetgsmAccountService accounts)
    {
        _db = db;
        _iys = iys;
        _accounts = accounts;
    }

    public PageState State { get; private set; } = PageState.Invalid;

    /// <summary>Kişinin SMS'te gördüğü gönderici adı.</summary>
    public string Sender { get; private set; } = UnknownSender;

    public async Task OnGetAsync(string? code, CancellationToken ct)
    {
        var recipient = await FindAsync(code, ct);
        if (recipient is null) return;

        Sender = SenderOf(recipient);
        State = recipient.OptedOutAt is null ? PageState.Ready : PageState.AlreadyOptedOut;
    }

    public async Task<IActionResult> OnPostAsync(string? code, CancellationToken ct)
    {
        var recipient = await FindAsync(code, ct);
        if (recipient is null) return Page();

        Sender = SenderOf(recipient);
        if (recipient.OptedOutAt is not null)
        {
            // Yenileme ya da çift basış: ispat olayı çoğaltılmaz.
            State = PageState.AlreadyOptedOut;
            return Page();
        }

        var now = DateTimeOffset.UtcNow;
        var licenseId = recipient.Campaign.LicenseId;
        // Yalnız sonuç metni için: doğrulanmış hesap yoksa collector "no-brand"
        // olayı yazar ve ret İYS'ye itilemez — sayfa o zaman İYS sözü vermez,
        // kişiyi reddi İYS'den de vermeye yönlendirir.
        var brandResolved = await _accounts.GetBrandCodeAsync(licenseId, ct) is not null;

        await _iys.RecordAsync(
            licenseId, recipient.Phone, consented: false, occurredAt: now,
            sourceTable: nameof(SmsCampaignRecipient), sourceId: recipient.Id,
            ip: HttpContext.Connection.RemoteIpAddress?.ToString(),
            userAgent: Request.Headers.UserAgent.ToString(), ct: ct);
        recipient.OptedOutAt = now;
        // Collector kaydetmez: olay, onay satırı ve OptedOutAt tek yazımda.
        await _db.SaveChangesAsync(ct);

        State = brandResolved ? PageState.OptedOut : PageState.OptedOutNoBrand;
        return Page();
    }

    private async Task<SmsCampaignRecipient?> FindAsync(string? code, CancellationToken ct)
    {
        if (!SmsOptOutLinks.TryParseCode(code, out var parsed)) return null;

        return await _db.SmsCampaignRecipients
            .Include(r => r.Campaign)
            .FirstOrDefaultAsync(r => r.OptOutCode == parsed, ct);
    }

    private static string SenderOf(SmsCampaignRecipient recipient)
        => string.IsNullOrWhiteSpace(recipient.Campaign.SenderHeader)
            ? UnknownSender
            : recipient.Campaign.SenderHeader;
}
