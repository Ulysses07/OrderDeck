using System.Security.Claims;
using System.Text.RegularExpressions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.IntakeForm;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace OrderDeck.LicenseServer.Controllers;

[ApiController]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class IntakeFormController : ControllerBase
{
    private static readonly Regex E164 = new(@"^\+[1-9]\d{6,14}$", RegexOptions.Compiled);

    private readonly IntakeFormService _service;
    private readonly LicenseDbContext _db;
    private readonly string _publicBaseUrl;
    private readonly Services.Privacy.TcknProtector _tckn;
    private readonly UsernameFixForms _usernameFixForms;

    public IntakeFormController(
        IntakeFormService service, LicenseDbContext db, IConfiguration config,
        Services.Privacy.TcknProtector tckn, UsernameFixForms usernameFixForms)
    {
        _service = service;
        _db = db;
        _publicBaseUrl = config["App:PublicBaseUrl"]?.TrimEnd('/') ?? "https://localhost:5001";
        _tckn = tckn;
        _usernameFixForms = usernameFixForms;
    }

    public sealed record IntakeFormBody(
        string Slug, string WhatsAppPhone, string? CustomTitle, bool IsActive, string FormUrl,
        bool InstagramDmBotEnabled);

    public sealed record UpdateRequest(
        string Slug, string WhatsAppPhone, string? CustomTitle, bool? IsActive,
        bool? InstagramDmBotEnabled);

    /// <summary>Akışın satırı; istemci tipi <c>OrderDeck.Licensing.Api.Models.IntakeFormSubmissionDto</c> aynı alanları
    /// aynı sırayla taşır (eşlik testi <c>IntakeFormSubmissionDtoParityTests</c>). Yeni alan sona eklenir: eski masaüstü
    /// bilmediği alanı atar. Son sekiz alan şirket adına fatura bloğu (spec 2026-12-23 §7); vergi no TCKN gibi çözülmüş
    /// gider. Blok bütün gider ya da hiç gitmez: vergi no boşsa (gönderimde şirket bilgisi yok) ya da çözülemezse (anahtar
    /// kaybı, bozuk yük) sekiz alanın hepsi null; karışık blok yoktur.</summary>
    public sealed record SubmissionBody(
        Guid Id, string Username, string FullName, string Address, string? Phone, DateTimeOffset SubmittedAt,
        string? YouTubeUsername, string? InstagramUsername, string? FacebookUsername, string? TikTokUsername,
        string? Email, string? Tckn, bool WhatsAppConsent, bool SmsConsent, string? YouTubeChannelId,
        string? City, string? District,
        string? InvoiceTitle, string? InvoiceTaxNumber, string? InvoiceTaxOffice, bool? InvoiceEInvoiceDeclared,
        bool? InvoiceAddressSameAsShipping, string? InvoiceCity, string? InvoiceDistrict, string? InvoiceAddress);

    [HttpGet("api/v1/me/intake-form")]
    public async Task<IActionResult> GetMine(CancellationToken ct)
    {
        var customerId = GetCustomerId();
        var cfg = await _service.GetByCustomerAsync(customerId, ct);
        if (cfg is null) return NotFound();
        return Ok(new IntakeFormBody(cfg.Slug, cfg.WhatsAppPhone, cfg.CustomTitle, cfg.IsActive,
            $"{_publicBaseUrl}/musteri-kayit/{cfg.Slug}", cfg.InstagramDmBotEnabled));
    }

    [HttpPut("api/v1/me/intake-form")]
    public async Task<IActionResult> Upsert([FromBody] UpdateRequest req, CancellationToken ct)
    {
        var slug = req.Slug?.Trim().ToLowerInvariant() ?? "";
        var slugResult = SlugValidator.Validate(slug);
        if (slugResult != SlugValidationResult.Valid)
            return Problem(title: $"invalid-slug-{slugResult.ToString().ToLowerInvariant()}", statusCode: 400);

        var phone = req.WhatsAppPhone?.Trim() ?? "";
        if (!E164.IsMatch(phone))
            return Problem(title: "invalid-phone-format", statusCode: 400);

        var customerId = GetCustomerId();
        try
        {
            // Bayrak bilerek varsayılansız: gövdede yoksa null kalır ve servis
            // mevcut değeri korur (WPF bu alanı yollamaz).
            var cfg = await _service.UpsertConfigAsync(
                customerId, slug, phone, req.CustomTitle?.Trim(),
                req.IsActive ?? true, req.InstagramDmBotEnabled, ct);
            return Ok(new IntakeFormBody(cfg.Slug, cfg.WhatsAppPhone, cfg.CustomTitle, cfg.IsActive,
                $"{_publicBaseUrl}/musteri-kayit/{cfg.Slug}", cfg.InstagramDmBotEnabled));
        }
        catch (IntakeFormService.SlugAlreadyTakenException)
        {
            return Conflict(new { error = "slug-already-taken" });
        }
    }

    /// <summary>
    /// Artımlı kayıt akışı. İmleç <b>bileşik</b> — WPF bir sonrakini yanıtın son
    /// satırından okur, sıra <c>(SubmittedAt, Id)</c>. <c>sinceId</c> isteğe
    /// bağlı; gerekçesi <see cref="IntakeFormService.GetSubmissionsSinceAsync"/>'de.
    ///
    /// <para>Yazım düzeltmesi (spec 2026-12-22 §9 #6): düzeltme kaydının gönderim
    /// listesindeki gönderimin yanlış yazılmış platform adı yanıtta gerçek hesabın
    /// güncel adıyla gelir (<see cref="UsernameFixForms.NamesOf"/>); yeni bilgisayar
    /// formu oynatınca yanlış yazım geri doğmaz. Kayıtlı gönderim değişmez, okuma
    /// hiçbir şey yazmaz; sayfa başına tek ek sorgu (seyrek kalıntı zincirde
    /// çözücünün adımları eklenir, <see cref="UsernameFixForms.RewritesAsync"/>).</para>
    /// </summary>
    [HttpGet("api/v1/me/form-submissions")]
    public async Task<IActionResult> GetSubmissions(
        [FromQuery] DateTimeOffset? since,
        [FromQuery] Guid sinceId,
        [FromQuery] int limit,
        CancellationToken ct)
    {
        if (limit < 1 || limit > 200) limit = 50;
        var customerId = GetCustomerId();
        var rows = await _service.GetSubmissionsSinceAsync(
            customerId, since ?? DateTimeOffset.MinValue, sinceId, limit, ct);
        var rewrites = await _usernameFixForms.RewritesAsync(rows.Select(s => s.Id).ToList(), ct);
        return Ok(rows.Select(s =>
        {
            var names = UsernameFixForms.NamesOf(s, rewrites[s.Id]);
            // Fatura bloğu bütün gider ya da hiç gitmez (karışık blok yok): vergi no bir kez çözülür; boşsa ya da
            // çözülemezse (anahtar kaybı, bozuk yük: Unprotect null döner) sekiz alanın hepsi null.
            var invoiceTaxNumber = _tckn.Unprotect(s.InvoiceTaxNumberProtected);
            var invoiceRow = invoiceTaxNumber is null ? null : s;
            return new SubmissionBody(
                s.Id, names.Username, s.FullName, s.Address, s.Phone, s.SubmittedAt,
                names.YouTubeUsername, names.InstagramUsername, names.FacebookUsername, names.TikTokUsername,
                s.Email, _tckn.Unprotect(s.TcknProtected), s.WhatsAppConsent, s.SmsConsent, names.YouTubeChannelId,
                s.City, s.District,
                invoiceRow?.InvoiceTitle, invoiceTaxNumber, invoiceRow?.InvoiceTaxOffice, invoiceRow?.InvoiceEInvoiceDeclared,
                invoiceRow?.InvoiceAddressSameAsShipping, invoiceRow?.InvoiceCity, invoiceRow?.InvoiceDistrict,
                invoiceRow?.InvoiceAddress);
        }));
    }

    private Guid GetCustomerId()
    {
        var sub = User.FindFirst("sub")?.Value
            ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? throw new InvalidOperationException("sub claim missing");
        return Guid.Parse(sub);
    }
}
