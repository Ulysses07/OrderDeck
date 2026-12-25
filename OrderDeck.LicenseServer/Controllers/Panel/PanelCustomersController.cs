using System.Security.Claims;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Mobile Panel "müşteri detayı" endpoint'i. Bir müşterinin tüm geçmişi:
/// toplam sipariş + toplam ciro + aktif kargo dosyaları + son N sipariş.
///
/// Customer kimliği: WPF lokal Customer entity'sinin GUID hex string'i.
/// Order ve Shipment tablolarında bu string CustomerId alanında tutuluyor.
/// LicenseServer'ın kendi Customer (Customers tablosu) entity'siyle
/// karıştırmamak gerek — bu endpoint license-customer auth altında çalışır,
/// ama "müşteri" terimini WPF'in alıcı müşterisi olarak kullanır.
///
/// <para><b>Bölüm sınırı (Y13):</b> liste ve kart <c>customers</c> ister. Kartın son siparişleri, aktif kargoları ve
/// kargo sayacı <c>orders</c> da açıksa hesaplanır; kapalıysa sorgu çalışmaz, diziler boş, sayaç null döner.
/// Müşterinin kendi özeti (sipariş sayısı, ciro, tarihler, bakiye bağı) bölümden bağımsız kalır. Kapsam X ile aynı:
/// hesabın bütün lisansları, kopya Id'si kendi lisansında asıl kayda çözülür.</para>
///
/// <para><b>Tanıtıcı (<c>handle</c>; ortak sözleşme 2026-12-19).</b> Liste ve kart, <c>username</c>'in yanında gösterilecek
/// tanıtıcıyı da verir (<see cref="CustomerHandle.For"/>): kullanıcı adı, YouTube kanal kimliğiyle (<c>UC…</c>) kayıtlı müşteride
/// ise görünen ad (<c>@handle</c>; başına <c>@</c> eklenmez). <c>username</c> saklanan kimlik olarak aynen kalır; <c>displayName</c>
/// de değişmez (kartta ad soyad olabilir, o yüzden panel handle'ı ondan türetemez). Kural satırlar okunduktan sonra bellekte
/// uygulanır; sıralama ve imleç ona bakmaz. Girdisi asıl kaydın görünen adı ve Ad Soyad'ıdır (banka ekranlarıyla aynı kaynak:
/// müşteri her ekranda aynı tanıtıcıyla görünür); asıl kaydı ya da onun görünen adı yoksa kimliğin okunduğu sipariş satırının
/// görünen adı (<see cref="HandleOf"/>).</para>
/// </summary>
[ApiController]
[Route("api/panel/customers")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelCustomersController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly CustomerIdResolver _customerIds;

    public PanelCustomersController(LicenseDbContext db, CustomerIdResolver customerIds)
    {
        _db = db;
        _customerIds = customerIds;
    }

    public sealed record CustomerSummaryDto(
        string CustomerId,
        string? DisplayName,
        string Username,
        string Platform,
        int OrderCount,
        decimal TotalRevenue,
        // Y13: yalnız orders da açıksa sayılır; kapalıysa null (sahte sıfır değil).
        int? ActiveShipmentCount,
        // Hiç siparişi olmayan kayıtlı müşteride null (sahte tarih değil).
        DateTimeOffset? FirstOrderAt,
        DateTimeOffset? LastOrderAt,
        List<CustomerRecentOrderDto> RecentOrders,
        List<CustomerShipmentDto> ActiveShipments,
        // WpfCustomerProjection.Id — çözülmüş asıl kaydın Id'si (Guid olmayan
        // eski müşteri Id'sinde Platform+Username eşleşmesi). Müşteri panel
        // balance endpoint'ine bunu geçer. Projeksiyon yoksa null — bakiye
        // özelliği bu müşteri için kullanılamaz.
        Guid? WpfCustomerProjectionId,
        // Gösterilecek tanıtıcı (sınıf özeti, "Tanıtıcı"). Sona eklendi: eski panel görmezden gelir.
        string? Handle);

    public sealed record CustomerRecentOrderDto(
        Guid Id,
        Guid? SessionId,
        string? SessionTitle,
        string MessageText,
        string? Code,
        decimal Price,
        DateTimeOffset AddedAt,
        DateTimeOffset? PrintedAt,
        DateTimeOffset? CancelledAt,
        bool IsShippingFee);

    public sealed record CustomerShipmentDto(
        Guid Id,
        string Status,
        decimal CumulativeAmount,
        DateTimeOffset CreatedAt,
        DateTimeOffset? HeldAt);

    public sealed record CustomerListItem(
        string Id,
        string? DisplayName,
        string Username,
        string Platform,
        decimal TotalSpent,
        int OrderCount,
        DateTimeOffset LastOrderAt,
        bool IsActive,
        // Gösterilecek tanıtıcı (sınıf özeti, "Tanıtıcı"). Sona eklendi: eski panel görmezden gelir.
        string? Handle);

    public sealed record CustomerListResponse(
        List<CustomerListItem> Customers,
        string? NextCursor);

    // Internal client-side aggregate row built from the in-memory GroupBy.
    // (The EF projection uses an anonymous type; we re-shape into this record
    // after the materialize step so the sort/cursor helpers have a stable type.)
    private sealed record CustomerAggRow(
        string CustomerId,
        decimal TotalSpent,
        int OrderCount,
        DateTimeOffset LastOrderAt,
        string? DisplayName,
        string Username,
        string Platform);

    [HttpGet]
    [PanelAccess(PanelSection.Customers)]
    public async Task<IActionResult> List(
        [FromQuery] string? cursor,
        [FromQuery] string? sort,
        [FromQuery] int? activeWithinDays,
        [FromQuery] string? platforms,
        [FromQuery] decimal? minSpent,
        [FromQuery] decimal? maxSpent,
        [FromQuery] int? minOrders,
        [FromQuery] int? maxOrders,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        if (limit < 1 || limit > 100) limit = 50;

        var sortMode = sort?.ToLowerInvariant() switch
        {
            null or "" or "lastorder" => "lastOrder",
            "totalspent" => "totalSpent",
            "ordercount" => "orderCount",
            "name" => "name",
            _ => null
        };
        if (sortMode is null)
            return Problem(title: "invalid-sort", statusCode: 400);

        var authCustomerId = User.GetTenantCustomerId();
        var licenseIds = await _db.Licenses
            .Where(l => l.CustomerId == authCustomerId)
            .Select(l => l.Id)
            .ToListAsync(ct);

        if (licenseIds.Count == 0)
            return Ok(new CustomerListResponse(new List<CustomerListItem>(), null));

        var platformList = platforms?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant())
            .ToList();

        // ─── Pass 1: server-side aggregate over real sales ────────────────
        // Real-sale: printed + not cancelled + not shipping fee + not tentative.
        // Aggregate'i tek round-trip'te DB'de GroupBy ile çıkar. Ghost customer'lar
        // (sadece iptal/kargo/tentative satırı olanlar) zaten Where filtresinin
        // dışında kaldığı için elenir — eski "OrderCount > 0" guard'a gerek yok.
        var realSalesQuery = _db.Orders.Where(o =>
            licenseIds.Contains(o.LicenseId)
            && o.PrintedAt != null
            && o.CancelledAt == null
            && !o.IsShippingFee
            && !o.IsTentativeBackup);

        if (platformList is { Count: > 0 })
            realSalesQuery = realSalesQuery.Where(o => platformList.Contains(o.Platform.ToLower()));

        var aggregates = await realSalesQuery
            .GroupBy(o => o.CustomerId)
            .Select(g => new
            {
                CustomerId = g.Key,
                OrderCount = g.Count(),
                TotalSpent = g.Sum(o => o.Price),
                LastOrderAt = g.Max(o => o.AddedAt)
            })
            .ToListAsync(ct);

        // Identity (DisplayName / Username / Platform) Pass 2'de doldurulur.
        // Numeric sortlar için: filter + sort + cursor + limit → shortlist → identity.
        // Name sort için: identity'i tüm filtered aggregate'lar için yükle (sıralama
        // adından önce isim gerekli) → sort + cursor + limit.
        var aggregateRows = aggregates
            .Select(a => new CustomerAggRow(
                a.CustomerId,
                a.TotalSpent,
                a.OrderCount,
                a.LastOrderAt,
                DisplayName: null,
                Username: string.Empty,
                Platform: string.Empty))
            .ToList();

        // ─── Siparişsiz kayıtlı shopper'ları ekle ─────────────────────────
        // Shopper app'ten kayıt olunca server otomatik WpfCustomerProjection
        // oluşturuyor (ShopperAuthController register step 8a). Henüz sipariş
        // vermemiş bu müşteriler Orders'ta olmadığı için yukarıdaki agregada
        // çıkmaz → yayıncı yeni müşterisini göremez. Onları zero-order satır
        // olarak merge ediyoruz. LastOrderAt = MinValue sentinel'i: lastOrder
        // sort'ta en alta düşer, activeWithinDays/minSpent/minOrders filtreleri
        // doğal olarak eler. Identity projeksiyondan dolu geldiği için Pass-2
        // bunlara dokunmaz.
        var orderedCustomerIds = aggregateRows
            .Select(a => a.CustomerId)
            .ToHashSet(StringComparer.Ordinal);

        var projectionsQuery = _db.WpfCustomerProjections
            .Where(p => licenseIds.Contains(p.LicenseId));
        if (platformList is { Count: > 0 })
            projectionsQuery = projectionsQuery.Where(p => platformList.Contains(p.Platform.ToLower()));

        var projections = await projectionsQuery
            .Select(p => new { p.Id, p.FullName, p.DisplayName, p.Username, p.Platform, p.UpdatedAt })
            .ToListAsync(ct);

        foreach (var p in projections)
        {
            var idHex = p.Id.ToString("N");
            if (orderedCustomerIds.Contains(idHex)) continue;   // siparişi var → zaten listede
            orderedCustomerIds.Add(idHex);                       // aynı projeksiyon iki kez gelmesin
            aggregateRows.Add(new CustomerAggRow(
                idHex,
                TotalSpent: 0m,
                OrderCount: 0,
                LastOrderAt: DateTimeOffset.MinValue,
                DisplayName: ResolveDisplayName(p.FullName, p.DisplayName),
                Username: p.Username,
                Platform: p.Platform));
        }

        // Filters mirror the same predicates that would run server-side.
        IEnumerable<CustomerAggRow> filtered = aggregateRows;
        if (activeWithinDays.HasValue)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-activeWithinDays.Value);
            filtered = filtered.Where(c => c.LastOrderAt > cutoff);
        }
        if (minSpent.HasValue)
            filtered = filtered.Where(c => c.TotalSpent >= minSpent.Value);
        if (maxSpent.HasValue)
            filtered = filtered.Where(c => c.TotalSpent <= maxSpent.Value);
        if (minOrders.HasValue)
            filtered = filtered.Where(c => c.OrderCount >= minOrders.Value);
        if (maxOrders.HasValue)
            filtered = filtered.Where(c => c.OrderCount <= maxOrders.Value);

        var filteredList = filtered.ToList();

        var (cursorSortRaw, cursorCustomerId) = ParseCursor(cursor);

        List<CustomerAggRow> rows;
        if (sortMode == "name")
        {
            // ─── Pass 2 (name sort): identity for all filtered customers ──
            var allIds = filteredList.Select(r => r.CustomerId).ToList();
            var identities = await LoadLatestIdentitiesAsync(licenseIds, allIds, ct);
            var withIdentity = filteredList.Select(r =>
                identities.TryGetValue(r.CustomerId, out var id)
                    ? r with { DisplayName = id.DisplayName, Username = id.Username, Platform = id.Platform }
                    : r).ToList();
            rows = ApplySortAndCursorClient(withIdentity, sortMode, cursorSortRaw, cursorCustomerId, limit);
        }
        else
        {
            // ─── Numeric sort: shortlist first, identity for shortlist only ──
            var shortlisted = ApplySortAndCursorClient(filteredList, sortMode, cursorSortRaw, cursorCustomerId, limit);
            var shortlistIds = shortlisted.Select(r => r.CustomerId).ToList();
            var identities = await LoadLatestIdentitiesAsync(licenseIds, shortlistIds, ct);
            rows = shortlisted.Select(r =>
                identities.TryGetValue(r.CustomerId, out var id)
                    ? r with { DisplayName = id.DisplayName, Username = id.Username, Platform = id.Platform }
                    : r).ToList();
        }

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            var last = rows[limit - 1];
            var lastSortValue = sortMode switch
            {
                "lastOrder" => last.LastOrderAt.ToString("O"),
                "totalSpent" => last.TotalSpent.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "orderCount" => last.OrderCount.ToString(),
                "name" => last.DisplayName ?? last.Username ?? "",
                _ => throw new InvalidOperationException()
            };
            nextCursor = $"{lastSortValue}|{last.CustomerId}";
            rows = rows.Take(limit).ToList();
        }

        // Tanıtıcı (sınıf özeti): asıl kayıtlar yukarıda zaten okundu, ek sorgu yok. Sıra ve imleç kesildikten sonra, bellekte.
        var canonical = projections.ToDictionary(p => p.Id.ToString("N"), p => (p.DisplayName, p.FullName), StringComparer.Ordinal);

        var activeCutoff = DateTimeOffset.UtcNow.AddDays(-30);
        var items = rows.Select(r =>
        {
            canonical.TryGetValue(r.CustomerId, out var known);
            return new CustomerListItem(
                r.CustomerId,
                r.DisplayName,
                r.Username,
                r.Platform,
                r.TotalSpent,
                r.OrderCount,
                r.LastOrderAt,
                r.LastOrderAt > activeCutoff,
                HandleOf(r.Platform, r.Username, r.DisplayName, known.DisplayName, known.FullName));
        }).ToList();

        return Ok(new CustomerListResponse(items, nextCursor));
    }

    /// <summary>
    /// Gösterilecek tanıtıcı (sınıf özeti, "Tanıtıcı"): <see cref="CustomerHandle.For"/>, görünen ad olarak asıl kaydınki
    /// (<paramref name="canonicalDisplayName"/>), o boşsa ya da kanal kimliği biçimindeyse (<see cref="CustomerHandle.ReadableName"/>)
    /// yanıtta gösterilen (<paramref name="shownDisplayName"/>: sipariş satırının takma adı; siparişsiz müşteride ad soyada düşmüş
    /// olabilir, o zaman kuralın Ad Soyad basamağıyla aynı sonuç). Kullanıcı adı yoksa (kimliği okunamayan satır) null.
    /// </summary>
    internal static string? HandleOf(string platform, string username, string? shownDisplayName,
        string? canonicalDisplayName, string? fullName)
        => string.IsNullOrEmpty(username)
            ? null
            : CustomerHandle.For(platform, username,
                CustomerHandle.ReadableName(canonicalDisplayName) ?? shownDisplayName, fullName);

    /// <summary>
    /// Pass 2: Verilen müşteri ID listesi için identity bilgisi
    /// (DisplayName / Username / Platform) yükler. Her müşteri için en güncel
    /// UpdatedAt'li sipariş satırını "kimlik kaynağı" olarak seçer. Tek SQL
    /// round-trip; in-memory grouplama ile her müşteri için tek kayıt çıkar.
    /// </summary>
    private async Task<Dictionary<string, (string? DisplayName, string Username, string Platform)>>
        LoadLatestIdentitiesAsync(List<Guid> licenseIds, List<string> customerIds, CancellationToken ct)
    {
        if (customerIds.Count == 0)
            return new Dictionary<string, (string?, string, string)>();

        var rows = await _db.Orders
            .Where(o => licenseIds.Contains(o.LicenseId) && customerIds.Contains(o.CustomerId))
            .Select(o => new { o.CustomerId, o.UpdatedAt, o.DisplayName, o.Username, o.Platform })
            .ToListAsync(ct);

        return rows
            .GroupBy(r => r.CustomerId)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var latest = g.OrderByDescending(r => r.UpdatedAt).First();
                    return ((string?)latest.DisplayName, latest.Username, latest.Platform);
                });
    }

    /// <summary>
    /// Görüntülenecek ad: FullName boş/boşluksa DisplayName'e (platform takma
    /// adı) düşer. Masaüstünün eski "R3-02" yedeği (form adı yoksa FullName'e
    /// takma adı yazma) PR-3 ile kalkıyor — yeni istemciden gelen, form adı
    /// girilmemiş müşteride FullName gerçekten boş olacak ve DisplayName ayrı
    /// alanda gelecek. Bu düşüş olmasa panel o müşteriyi @kullanıcı adıyla
    /// gösterirdi. Eski satırlarda FullName zaten takma adı taşıdığı için
    /// davranış değişmez.
    ///
    /// <para>Panelin kargo listesi de (<see cref="PanelShipmentsController"/>)
    /// aynı adı göstermek için bu kuralı kullanır.</para>
    /// </summary>
    internal static string? ResolveDisplayName(string? fullName, string? displayName)
        => string.IsNullOrWhiteSpace(fullName) ? displayName : fullName;

    private static (string? sortValue, string? customerId) ParseCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return (null, null);
        var parts = cursor.Split('|', 2);
        if (parts.Length != 2) return (null, null);
        return (parts[0], parts[1]);
    }

    private static List<CustomerAggRow> ApplySortAndCursorClient(
        List<CustomerAggRow> rows, string sortMode, string? cursorSortRaw,
        string? cursorCustomerId, int limit)
    {
        IEnumerable<CustomerAggRow> seq = rows;
        switch (sortMode)
        {
            case "lastOrder":
                if (cursorSortRaw != null && cursorCustomerId != null
                    && DateTimeOffset.TryParse(cursorSortRaw, out var lvCv))
                {
                    seq = seq.Where(c =>
                        c.LastOrderAt < lvCv ||
                        (c.LastOrderAt == lvCv && string.Compare(c.CustomerId, cursorCustomerId, StringComparison.Ordinal) < 0));
                }
                return seq
                    .OrderByDescending(c => c.LastOrderAt)
                    .ThenByDescending(c => c.CustomerId, StringComparer.Ordinal)
                    .Take(limit + 1)
                    .ToList();
            case "totalSpent":
                if (cursorSortRaw != null && cursorCustomerId != null
                    && decimal.TryParse(cursorSortRaw, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var tsCv))
                {
                    seq = seq.Where(c =>
                        c.TotalSpent < tsCv ||
                        (c.TotalSpent == tsCv && string.Compare(c.CustomerId, cursorCustomerId, StringComparison.Ordinal) < 0));
                }
                return seq
                    .OrderByDescending(c => c.TotalSpent)
                    .ThenByDescending(c => c.CustomerId, StringComparer.Ordinal)
                    .Take(limit + 1)
                    .ToList();
            case "orderCount":
                if (cursorSortRaw != null && cursorCustomerId != null
                    && int.TryParse(cursorSortRaw, out var ocCv))
                {
                    seq = seq.Where(c =>
                        c.OrderCount < ocCv ||
                        (c.OrderCount == ocCv && string.Compare(c.CustomerId, cursorCustomerId, StringComparison.Ordinal) < 0));
                }
                return seq
                    .OrderByDescending(c => c.OrderCount)
                    .ThenByDescending(c => c.CustomerId, StringComparer.Ordinal)
                    .Take(limit + 1)
                    .ToList();
            case "name":
                if (cursorSortRaw != null && cursorCustomerId != null)
                {
                    var cv = cursorSortRaw;
                    seq = seq.Where(c =>
                        string.Compare(c.DisplayName ?? c.Username ?? "", cv, StringComparison.Ordinal) > 0 ||
                        (string.Compare(c.DisplayName ?? c.Username ?? "", cv, StringComparison.Ordinal) == 0
                            && string.Compare(c.CustomerId, cursorCustomerId, StringComparison.Ordinal) > 0));
                }
                return seq
                    .OrderBy(c => c.DisplayName ?? c.Username ?? "", StringComparer.Ordinal)
                    .ThenBy(c => c.CustomerId, StringComparer.Ordinal)
                    .Take(limit + 1)
                    .ToList();
            default:
                throw new InvalidOperationException($"Unsupported sortMode: {sortMode}");
        }
    }

    [HttpGet("{customerId}")]
    [PanelAccess(PanelSection.Customers)]
    public async Task<IActionResult> Get(string customerId, CancellationToken ct)
    {
        var authCustomerId = User.GetTenantCustomerId();

        // Bu istekte veritabanından okunan erişim; okunamadıysa sipariş ve kargo kapalı.
        var showOrders = PanelAccess.Current(HttpContext)?.Allows(PanelSection.Orders) == true;

        // Tenant filter: customer's licenses (1+).
        var licenseIds = await _db.Licenses
            .Where(l => l.CustomerId == authCustomerId)
            .Select(l => l.Id)
            .ToListAsync(ct);

        if (licenseIds.Count == 0) return NotFound();

        // Eski yer imi/sekme kopya Id'si taşıyabilir (A5b): Id ÖNCE asıl kayda
        // çözülür, sipariş/kargo ve sıfır siparişli yol asıl kayıtla çalışır.
        // Yalnız sıfır siparişli yolda çözülseydi, siparişi olan bir asıl kayıt
        // kopya Id'siyle "0 sipariş" diye görünürdü. Yanıttaki CustomerId de
        // asıl kaydınki.
        if (Guid.TryParseExact(customerId, "N", out var requestedId)
            && await _customerIds.LocateForTenantAsync(authCustomerId, requestedId, ct) is { } located
            && located.CanonicalId != requestedId)
            customerId = located.CanonicalId.ToString("N");

        // Müşteri için tüm order'ları — display info için ilkini almaya yetecek
        // kadar projeksiyon.
        var ordersQuery = _db.Orders
            .Where(o => licenseIds.Contains(o.LicenseId) && o.CustomerId == customerId);

        var any = await ordersQuery.AnyAsync(ct);
        if (!any)
        {
            // Siparişsiz kayıtlı shopper — Orders'ta yok ama projeksiyonu olabilir
            // (shopper app register). Projeksiyondan zero-order özet kur ki listede
            // görünen müşteriye tıklayınca 404 olmasın. Sipariş tarihi yok: ikisi de
            // null (projeksiyonun UpdatedAt'i kaydın yazıldığı an, sipariş değil).
            if (!Guid.TryParseExact(customerId, "N", out var pid))
                return NotFound();
            var proj = await _db.WpfCustomerProjections
                .Where(p => p.Id == pid && licenseIds.Contains(p.LicenseId))
                .Select(p => new { p.Id, p.FullName, p.DisplayName, p.Username, p.Platform })
                .FirstOrDefaultAsync(ct);
            if (proj is null) return NotFound();

            return Ok(new CustomerSummaryDto(
                customerId,
                ResolveDisplayName(proj.FullName, proj.DisplayName),
                proj.Username,
                proj.Platform,
                OrderCount: 0,
                TotalRevenue: 0m,
                ActiveShipmentCount: showOrders ? 0 : null,
                FirstOrderAt: null,
                LastOrderAt: null,
                RecentOrders: new List<CustomerRecentOrderDto>(),
                ActiveShipments: new List<CustomerShipmentDto>(),
                WpfCustomerProjectionId: proj.Id,
                Handle: HandleOf(proj.Platform, proj.Username, null, proj.DisplayName, proj.FullName)));
        }

        // Display identity — order satırlarından en güncel (UpdatedAt en yeni)
        // DisplayName + Username + Platform al.
        var identity = await ordersQuery
            .OrderByDescending(o => o.UpdatedAt)
            .Select(o => new { o.DisplayName, o.Username, o.Platform })
            .FirstAsync(ct);

        // Aggregate counts/totals — basılmış, iptal değil, kargo ücreti değil,
        // tentative değil olanları gerçek satış say.
        var stats = await ordersQuery
            .Where(o => o.PrintedAt != null
                && o.CancelledAt == null
                && !o.IsShippingFee
                && !o.IsTentativeBackup)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.Count(),
                Total = g.Sum(o => o.Price)
            })
            .FirstOrDefaultAsync(ct);

        var firstLast = await ordersQuery
            .GroupBy(_ => 1)
            .Select(g => new
            {
                First = g.Min(o => o.AddedAt),
                Last = g.Max(o => o.AddedAt)
            })
            .FirstAsync(ct);

        // Son 20 sipariş (tüm satırlar — UI iptal/kargo badge'lerini gösterir). Yalnız orders açıksa.
        var recent = showOrders
            ? await ordersQuery
                .OrderByDescending(o => o.AddedAt)
                .Take(20)
                .Select(o => new CustomerRecentOrderDto(
                    o.Id,
                    o.SessionId,
                    o.Session != null ? o.Session.Title : null,
                    o.MessageText,
                    o.Code,
                    o.Price,
                    o.AddedAt,
                    o.PrintedAt,
                    o.CancelledAt,
                    o.IsShippingFee))
                .ToListAsync(ct)
            : new List<CustomerRecentOrderDto>();

        // Aktif kargo dosyaları (held + recipientpays). Yalnız orders açıksa.
        var activeShipments = showOrders
            ? await _db.Shipments
                .Where(s => licenseIds.Contains(s.LicenseId)
                    && s.CustomerId == customerId
                    && (s.Status == Domain.ShipmentStatus.Held
                        || s.Status == Domain.ShipmentStatus.RecipientPays))
                .OrderByDescending(s => s.CreatedAt)
                .Select(s => new CustomerShipmentDto(
                    s.Id,
                    s.Status.ToString().ToLowerInvariant(),
                    s.CumulativeAmount,
                    s.CreatedAt,
                    s.HeldAt))
                .ToListAsync(ct)
            : new List<CustomerShipmentDto>();

        // WpfCustomerProjection Id'si — bakiye uçlarının anahtarı. Sipariş
        // müşteri Id'si yukarıda asıl kayda ÇÖZÜLDÜ; projeksiyon o Id'yle
        // aranır, kullanıcı adıyla değil: Bölüm B'nin tekil indeksinden önce
        // aynı platform + kullanıcı adında birden çok asıl kayıt olabilir ve
        // arama başka birinin kaydını seçerdi. O Id'nin projeksiyonu yoksa
        // (müşteri senkronu siparişlerin gerisinde) null — bakiye açılmaz.
        // Guid olmayan eski müşteri Id'si için eski platform + kullanıcı adı
        // araması kalır. Aynı okuma tanıtıcının girdisini de getirir (asıl
        // kaydın görünen adı ve Ad Soyad'ı; sınıf özeti, "Tanıtıcı").
        CanonicalNames? canonical;
        if (Guid.TryParseExact(customerId, "N", out var resolvedId))
        {
            canonical = await _db.WpfCustomerProjections
                .Where(p => p.Id == resolvedId && licenseIds.Contains(p.LicenseId))
                .Select(p => new CanonicalNames(p.Id, p.DisplayName, p.FullName))
                .FirstOrDefaultAsync(ct);
        }
        else
        {
            var platformLower = identity.Platform.ToLowerInvariant();
            canonical = await _db.WpfCustomerProjections
                .Where(p => licenseIds.Contains(p.LicenseId)
                    && p.Platform == platformLower
                    && p.Username == identity.Username)
                .Select(p => new CanonicalNames(p.Id, p.DisplayName, p.FullName))
                .FirstOrDefaultAsync(ct);
        }

        return Ok(new CustomerSummaryDto(
            customerId,
            identity.DisplayName,
            identity.Username,
            identity.Platform,
            stats?.Count ?? 0,
            stats?.Total ?? 0m,
            showOrders ? activeShipments.Count : null,
            firstLast.First,
            firstLast.Last,
            recent,
            activeShipments,
            canonical?.Id,
            HandleOf(identity.Platform, identity.Username, identity.DisplayName, canonical?.DisplayName, canonical?.FullName)));
    }

    /// <summary>Asıl kaydın Id'si ve tanıtıcının girdileri (kartın tek projeksiyon okuması).</summary>
    private sealed record CanonicalNames(Guid Id, string? DisplayName, string? FullName);

}
