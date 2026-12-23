using System.Security.Claims;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Returns;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Mobile Panel global arama. Tek query üç kategoriye bakar:
///   - Müşteriler (Order.Username + Order.DisplayName + Order.CustomerId distinct)
///   - Sipariş kodu (Order.Code)
///   - Dekont referans no (Payment.ReferansNo)
///
/// Her kategori en fazla 10 sonuç. Toplam &lt;=30 satır → mobile UI'da tek
/// liste, kategori başlığıyla gruplanır.
///
/// Sorgu min 2 char — daha kısa input early-out. Case-insensitive contains.
/// Tenant izolasyonu: auth customer'ın License.Id seti üzerinden.
///
/// <para><b>Handle (ortak sözleşme 2026-12-19).</b> Sorgunun başındaki <c>@</c> kırpılır: "@ad" yazan, kullanıcı adı ya da
/// takma adı <c>@</c>'siz saklanan müşteriyi de bulur (<c>@</c>'li saklanan ad zaten "ad"ı içerir); en kısa sorgu kırpılmış
/// hâle bakar. YouTube kanal kimliğiyle kayıtlı müşteri takma adıyla (<c>@handle</c>) bulunur: arama sipariş satırının
/// kullanıcı adına ve takma adına ayrı ayrı bakar. Müşteri ve sipariş isabetleri <c>username</c>'in yanında gösterilecek
/// tanıtıcıyı da verir (<c>handle</c>; <see cref="CustomerHandle.For"/>, satırlar okunduktan sonra bellekte): kanal kimliği
/// yerine takma ad. <c>username</c> ve <c>displayName</c> aynen kalır.</para>
///
/// <para><b>Bölüm sınırı (Y13):</b> uç <c>customers</c> ister; müşteri satırları her zaman döner. Sipariş grubu
/// <c>orders</c>, dekont grubu <c>payments</c> da açıksa aranır; kapalıysa sorgu çalışmaz, dizi boş döner. Sahip
/// üç grubu alır. Kapsam bölümden bağımsızdır: hesabın bütün lisansları.</para>
///
/// <para><b>Kimlik kuralı (spec 2026-12-22 §7; plan Görev 14).</b> Müşteri isabetinin kimliği isabetin en yeni siparişinden
/// okunur; o sipariş müşterinin asıl kaydına hedeflenen bir takma adın yazımını taşıyorsa (düzeltmenin R'ye taşıdığı T
/// siparişi) kimlik asıl kaydınkidir (<see cref="UsernameIdentityRule"/>; istek başına tek takma ad sorgusu). Tanıtıcı o zaman
/// liste ve kartın kuralıyla hesaplanır (<see cref="CustomerIdentity.HandleOf"/>, girdileri asıl kaydın görünen adı ve ad
/// soyadı; <see cref="UsernameIdentityMap.CanonicalNamesOf"/>): YouTube kanal kimlikli R üç ekranda aynı <c>@handle</c>'la
/// görünür. Eski yazımla arama taşınan siparişten R'yi bulur ve R'yi gösterir (spec §4, yan etki). Sipariş isabeti tarihî
/// adını korur.</para>
/// </summary>
[ApiController]
[Route("api/panel/search")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelSearchController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly UsernameIdentityRule _identityRule;

    public PanelSearchController(LicenseDbContext db, UsernameIdentityRule identityRule)
    {
        _db = db;
        _identityRule = identityRule;
    }

    public sealed record SearchResultDto(
        List<CustomerHitDto> Customers,
        List<OrderHitDto> Orders,
        List<PaymentHitDto> Payments);

    public sealed record CustomerHitDto(
        string CustomerId,
        string Username,
        string? DisplayName,
        string Platform,
        // Gösterilecek tanıtıcı (sınıf özeti, "Handle"). Sona eklendi: eski panel görmezden gelir.
        string? Handle);

    public sealed record OrderHitDto(
        Guid Id,
        Guid? SessionId,
        string? Code,
        string MessageText,
        string Username,
        string? DisplayName,
        decimal Price,
        DateTimeOffset AddedAt,
        // Gösterilecek tanıtıcı (sınıf özeti, "Handle"). Sona eklendi: eski panel görmezden gelir.
        string? Handle);

    public sealed record PaymentHitDto(
        Guid Id,
        string ReferansNo,
        string PayerName,
        decimal Amount,
        string Status,
        DateTimeOffset CreatedAt);

    [HttpGet]
    [PanelAccess(PanelSection.Customers)]
    public async Task<IActionResult> Search([FromQuery] string? q, CancellationToken ct)
    {
        // Baştaki @ kırpılır (sınıf özeti, "Handle"); en kısa sorgu kırpılmış hâle bakar ("@a" tek harftir).
        var term = (q ?? "").Trim().TrimStart('@').TrimStart();
        if (term.Length < 2)
            return Ok(new SearchResultDto(new(), new(), new()));

        // Bu istekte veritabanından okunan erişim; okunamadıysa iki grup da kapalı.
        var access = PanelAccess.Current(HttpContext);
        var showOrders = access?.Allows(PanelSection.Orders) == true;
        var showPayments = access?.Allows(PanelSection.Payments) == true;

        var customerId = User.GetTenantCustomerId();
        var licenseIds = await _db.Licenses
            .Where(l => l.CustomerId == customerId)
            .Select(l => l.Id)
            .ToListAsync(ct);

        if (licenseIds.Count == 0)
            return Ok(new SearchResultDto(new(), new(), new()));

        // ─── Customers (Order'lardan distinct) ─────────────────────────
        // EF.Functions.Like case-insensitive provider'a göre değişir.
        // SQL Server collation default _CI_ → contains zaten case-insensitive.
        // In-memory provider tests için string.Contains kullanılır (server-
        // tarafı translation in-memory'de aynı semantik).
        // Müşteri koşulu iade aramasıyla ortak (ReturnQueries.MatchCustomer); lisans süzgeci burada.
        // Tanıtıcı sorguda hesaplanmaz (GroupBy içinden çıkan satırlar): okunur, kural bellekte uygulanır. Kimlik
        // kuralı (sınıf özeti) da bellekte, isabetin müşteri kimliğiyle; tanıtıcı kuralın sonucundan: kural uygulandıysa
        // liste ve kartın kuralıyla, asıl kaydın görünen adı ve ad soyadından.
        var customerHits = await _db.Orders
            .Where(o => licenseIds.Contains(o.LicenseId))
            .Where(ReturnQueries.MatchCustomer(term))
            .GroupBy(o => new { o.CustomerId, o.Platform })
            .Select(g => new CustomerHitDto(
                g.Key.CustomerId,
                g.OrderByDescending(o => o.UpdatedAt).First().Username,
                g.OrderByDescending(o => o.UpdatedAt).First().DisplayName,
                g.Key.Platform,
                null))
            .Take(10)
            .ToListAsync(ct);
        var identityRule = await _identityRule.LoadAsync(
            licenseIds, customerHits.Select(c => c.CustomerId).ToList(), ct);
        var customers = customerHits
            .Select(c =>
            {
                var (platform, username, displayName) =
                    identityRule.Resolve(c.CustomerId, c.Platform, c.Username, c.DisplayName);
                var handle = identityRule.CanonicalNamesOf(c.CustomerId, c.Platform, c.Username) is { } canonical
                    ? CustomerIdentity.HandleOf(platform, username, displayName, canonical.DisplayName, canonical.FullName)
                    : CustomerHandle.For(platform, username, displayName);
                return c with
                {
                    Username = username,
                    DisplayName = displayName,
                    Platform = platform,
                    Handle = handle,
                };
            })
            .ToList();

        // ─── Orders by code or message ────────────────────────────────
        // Sipariş isabeti platform taşımaz: kural için yanında okunur, tele yazılmaz.
        var orders = showOrders
            ? (await _db.Orders
                    .Where(o => licenseIds.Contains(o.LicenseId)
                        && ((o.Code != null && o.Code.Contains(term))
                            || o.MessageText.Contains(term)))
                    .OrderByDescending(o => o.AddedAt)
                    .Take(10)
                    .Select(o => new
                    {
                        Hit = new OrderHitDto(
                            o.Id, o.SessionId, o.Code, o.MessageText,
                            o.Username, o.DisplayName, o.Price, o.AddedAt, null),
                        o.Platform,
                    })
                    .ToListAsync(ct))
                .Select(o => o.Hit with { Handle = CustomerHandle.For(o.Platform, o.Hit.Username, o.Hit.DisplayName) })
                .ToList()
            : new List<OrderHitDto>();

        // ─── Payments by ReferansNo or PayerName ──────────────────────
        // Yalnız dekont (tasarım §2.3, S2b; banka satırını "Evet" yazar, karar servisi): banka satırının "bank:{hareket}:{n}"
        // referansı kısa aramaya vurur, adsız satırlar dekontları 10'luk listeden düşürürdü.
        var payments = showPayments
            ? await _db.Payments
                .Where(p => licenseIds.Contains(p.LicenseId) && p.Source == PaymentSource.Receipt
                    && (p.ReferansNo.Contains(term) || p.PayerName.Contains(term)))
                .OrderByDescending(p => p.CreatedAt)
                .Take(10)
                .Select(p => new PaymentHitDto(
                    p.Id, p.ReferansNo, p.PayerName, p.Amount,
                    p.Status.ToString().ToLowerInvariant(), p.CreatedAt))
                .ToListAsync(ct)
            : new List<PaymentHitDto>();

        return Ok(new SearchResultDto(customers, orders, payments));
    }

}
