using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>Müşteri kartının satış işlemleri okuması. Mod Off'ta <c>ModeOn=false</c> ve boş liste.</summary>
/// <param name="ModeOn">Lisansın satış senkronu On: sunucu satırların yazıcısıdır.</param>
/// <param name="OffBroadcastReady">"Ürün ekle" açık (<see cref="OffBroadcastGate"/>).</param>
/// <param name="Orders">İptal edilebilir satırlar, en yenisi önde; en çok <see cref="UnshippedCancellation.MaxOrders"/>.</param>
/// <param name="LiveOrderCount">Canlı ya da devrediliyor yayındaki, aksi hâlde iptal edilebilir satır sayısı; bunlar
/// listede değil, masaüstünden iptal edilir.</param>
/// <param name="Truncated">Uygun satır <see cref="UnshippedCancellation.MaxOrders"/>'ı aşıyor; liste en yenileri.</param>
public sealed record SalesActionsDto(
    bool ModeOn,
    bool OffBroadcastReady,
    IReadOnlyList<CancellableOrderDto> Orders,
    int LiveOrderCount,
    bool Truncated);

/// <summary>Kargoya çıkmamış, devredilmiş yayındaki satır. <c>Version</c> toplu iptalde aynen geri gönderilir.</summary>
/// <param name="ShipmentStatus">Bağlı dosyanın durumu küçük harfle (<c>pending</c>, <c>held</c>,
/// <c>recipientpays</c>); bağsızsa null.</param>
public sealed record CancellableOrderDto(
    Guid Id,
    int Version,
    string? Code,
    string MessageText,
    decimal Price,
    DateTimeOffset AddedAt,
    bool Printed,
    string? SessionTitle,
    bool OffBroadcast,
    string? ShipmentStatus);

/// <summary>
/// Satış için dar ürün (<c>sale-products</c>): "Ürün ekle"nin ihtiyacı kadar. Maliyet, raf, kategori ve barkod yok.
/// </summary>
/// <param name="Price">Katalog fiyatı (<see cref="Product.DefaultPrice"/>); öneridir, satırda değiştirilebilir.</param>
/// <param name="CoverUrl">Katalog listesindekiyle aynı kapak adresi; fotoğrafsız üründe null.</param>
/// <param name="Variants">Etkin varyantlar, eksen değerine göre sıralı; eksensiz üründe boş.</param>
/// <param name="MatchedVariantId">Sorgu bu varyantın barkoduna tam eşit; değilse null.</param>
public sealed record SaleProductDto(
    Guid Id,
    string Code,
    string Name,
    decimal Price,
    string? CoverUrl,
    string? Axis1Name,
    string? Axis2Name,
    IReadOnlyList<SaleVariantDto> Variants,
    Guid? MatchedVariantId);

/// <summary>Satış aramasındaki etkin varyant.</summary>
public sealed record SaleVariantDto(Guid Id, string? Axis1Value, string? Axis2Value);

/// <summary>
/// Panel müşteri kartından yayın dışı satış ve kargoya çıkmamış satırların toplu iptali (plan 2026-12-18, tasarım §6).
/// Eylemler yalnız <c>orders</c> ister. Kiracı denetimi ve lisans <see cref="CustomerIdResolver.LocateForTenantAsync"/>
/// ile alınır: müşteri kimliği hesabın bir lisansında olmalı (kopya kimliği de bulunur, asıl kayda çözülür), değilse
/// 404. GUID olmayan (sunucuya eşitlenmemiş) müşteri kimliği 409 <c>customer-not-synced</c>.
/// </summary>
[ApiController]
[Route("api/panel/customers")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelOffBroadcastSalesController : ControllerBase
{
    /// <summary>Müşteri kimliği GUID değil: kayıt sunucuya hiç eşitlenmemiş.</summary>
    public const string CustomerNotSyncedTitle = "customer-not-synced";

    /// <summary>Satış aramasının kırpılmış sorgusu <see cref="SaleQueryMinLength"/>'ten kısa.</summary>
    public const string QueryTooShortTitle = "query-too-short";

    /// <summary>Satış aramasının en kısa (kırpılmış) sorgusu.</summary>
    public const int SaleQueryMinLength = 2;

    /// <summary>Satış aramasının en çok sonucu.</summary>
    public const int MaxSaleProducts = 20;

    private readonly LicenseDbContext _db;
    private readonly CustomerIdResolver _customerIds;
    private readonly OffBroadcastOptions _offBroadcast;
    private readonly IBroadcastMediaStorage _storage;

    public PanelOffBroadcastSalesController(
        LicenseDbContext db, CustomerIdResolver customerIds, IOptions<OffBroadcastOptions> offBroadcast,
        IBroadcastMediaStorage storage)
    {
        _db = db;
        _customerIds = customerIds;
        _offBroadcast = offBroadcast.Value;
        _storage = storage;
    }

    /// <summary>
    /// Kişinin (asıl ve kopya kayıtları) iptal edilebilir BÜTÜN satırları (<see cref="UnshippedCancellation.IsEligible"/>;
    /// kartın son 20 siparişi yetmez), en yenisi önde, en çok <see cref="UnshippedCancellation.MaxOrders"/>; canlı ve
    /// devrediliyor yayındakiler yalnız sayılır. "Ürün ekle" hazırlığı da buradan okunur. Sürümler iptalde geri
    /// gönderildiği için yanıt önbelleğe alınmaz.
    /// </summary>
    [HttpGet("{customerId}/sales-actions")]
    [PanelAccess(PanelSection.Orders)]
    public async Task<IActionResult> SalesActions(string customerId, CancellationToken ct)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        if (!Guid.TryParse(customerId, out var requestedId))
            return Problem(title: CustomerNotSyncedTitle, statusCode: StatusCodes.Status409Conflict,
                detail: "Müşteri henüz sunucuya eşitlenmedi.");

        if (await _customerIds.LocateForTenantAsync(User.GetTenantCustomerId(), requestedId, ct)
            is not { } located)
            return NotFound();
        var (licenseId, canonicalId) = located;

        var mode = await _db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => l.SalesSyncMode)
            .SingleAsync(ct);
        if (mode != SalesSyncMode.On)
            return Ok(new SalesActionsDto(false, false, [], 0, false));

        var ready = await OffBroadcastGate.IsReadyAsync(_db, licenseId, _offBroadcast, ct);

        var copies = await _customerIds.CopiesOfAsync(licenseId, [canonicalId], ct);
        var person = copies.Prepend(canonicalId).Select(id => id.ToString("N")).ToList();
        var candidates = UnshippedCancellation.Candidates(_db, licenseId, person).AsNoTracking();

        var liveOrderCount = await candidates.CountAsync(o => o.Session!.ReleasedAt == null, ct);

        var rows = await candidates
            .Where(o => o.Session!.ReleasedAt != null)
            .Include(o => o.Session)
            .OrderByDescending(o => o.AddedAt)
            .ThenByDescending(o => o.Id)
            .Take(UnshippedCancellation.MaxOrders + 1)
            .ToListAsync(ct);

        var shipmentIds = rows.Where(o => o.ShipmentId != null).Select(o => o.ShipmentId!.Value).Distinct().ToList();
        var shipments = shipmentIds.Count == 0
            ? new Dictionary<Guid, Shipment>()
            : await _db.Shipments.AsNoTracking()
                .Where(s => s.LicenseId == licenseId && shipmentIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);

        var eligible = rows
            .Select(o => (Order: o, Shipment: o.ShipmentId is { } sid ? shipments.GetValueOrDefault(sid) : null))
            .Where(x => UnshippedCancellation.IsEligible(x.Order, x.Order.Session, x.Shipment))
            .ToList();

        var orders = eligible
            .Take(UnshippedCancellation.MaxOrders)
            .Select(x => new CancellableOrderDto(
                x.Order.Id,
                x.Order.SyncVersion,
                x.Order.Code,
                x.Order.MessageText,
                x.Order.Price,
                x.Order.AddedAt,
                x.Order.PrintedAt is not null,
                x.Order.Session!.Title,
                x.Order.Session.OffBroadcastDay is not null,
                x.Shipment?.Status.ToString().ToLowerInvariant()))
            .ToList();

        return Ok(new SalesActionsDto(
            ModeOn: true,
            OffBroadcastReady: ready,
            Orders: orders,
            LiveOrderCount: liveOrderCount,
            Truncated: eligible.Count > UnshippedCancellation.MaxOrders));
    }

    /// <summary>
    /// "Ürün ekle" araması: müşterinin lisansında, arşivsiz, katalog listesiyle aynı eşleşme
    /// (<see cref="ProductSearch.Match"/>: ad, SK kodu, tam varyant barkodu), kod sırasıyla en çok
    /// <see cref="MaxSaleProducts"/> ürün. Yalnız <c>orders</c> ister; katalog ve stok listesinin <c>view</c> kuralı bu
    /// uca uygulanmaz. Eksensizlik <see cref="StockKeyPolicy"/>'dendir (satış da onu uygular): eksensiz üründe varyant
    /// dizisi boştur. Barkod eşleşmesi yalnız etkin varyantı seçer.
    /// </summary>
    [HttpGet("{customerId}/sale-products")]
    [PanelAccess(PanelSection.Orders)]
    public async Task<IActionResult> SaleProducts(string customerId, [FromQuery] string? q, CancellationToken ct)
    {
        if (!Guid.TryParse(customerId, out var requestedId))
            return Problem(title: CustomerNotSyncedTitle, statusCode: StatusCodes.Status409Conflict,
                detail: "Müşteri henüz sunucuya eşitlenmedi.");

        var term = q?.Trim() ?? string.Empty;
        if (term.Length < SaleQueryMinLength)
            return Problem(title: QueryTooShortTitle, statusCode: StatusCodes.Status400BadRequest,
                detail: "Aramak için en az iki karakter yazın.");

        if (await _customerIds.LocateForTenantAsync(User.GetTenantCustomerId(), requestedId, ct)
            is not { } located)
            return NotFound();
        var licenseId = located.LicenseId;

        var products = await ProductSearch.Match(_db.Products.AsNoTracking(), licenseId, term)
            .Where(p => !p.IsArchived)
            .OrderBy(p => p.Code)
            .Take(MaxSaleProducts)
            .Select(p => new { p.Id, p.Code, p.Name, p.DefaultPrice, p.Axis1Name, p.Axis2Name })
            .ToListAsync(ct);
        if (products.Count == 0) return Ok(Array.Empty<SaleProductDto>());

        var ids = products.Select(p => p.Id).ToList();
        var policies = await StockKeyPolicy
            .ForProducts(_db.Products.AsNoTracking().Where(p => p.LicenseId == licenseId && ids.Contains(p.Id)))
            .ToDictionaryAsync(p => p.ProductId, ct);
        var withAxes = ids.Where(id => !policies[id].Axisless).ToList();

        // Barkod karşılaştırması eşleşmeyle aynı yerde, SQL'de: harf duyarlılığı iki yerde de sütunun collation'ı.
        var variants = withAxes.Count == 0
            ? []
            : await _db.ProductVariants.AsNoTracking()
                .Where(v => v.LicenseId == licenseId && withAxes.Contains(v.ProductId) && v.IsActive)
                .Select(v => new SaleVariantRow(
                    v.Id, v.ProductId, v.Axis1Value, v.Axis2Value, v.Axis1ValueNorm, v.Axis2ValueNorm,
                    v.Barcode == term))
                .ToListAsync(ct);
        var byProduct = variants.ToLookup(v => v.ProductId);

        var covers = await ProductSearch.CoverUrlsAsync(_db, _storage, ids, ct);

        return Ok(products.Select(p =>
        {
            // Ürün kartının sırası: normalleştirilmiş eksen değerleri, kültürden bağımsız ordinal.
            var own = byProduct[p.Id]
                .OrderBy(v => v.Axis1Norm, StringComparer.Ordinal)
                .ThenBy(v => v.Axis2Norm, StringComparer.Ordinal)
                .ToList();
            return new SaleProductDto(
                p.Id, p.Code, p.Name, p.DefaultPrice, covers.GetValueOrDefault(p.Id), p.Axis1Name, p.Axis2Name,
                own.Select(v => new SaleVariantDto(v.Id, v.Axis1Value, v.Axis2Value)).ToList(),
                own.FirstOrDefault(v => v.Scanned)?.Id);
        }).ToList());
    }

    /// <summary>Satış aramasının okuduğu varyant alanları; barkodun kendisi okunmaz, yalnız sorguya eşitliği.</summary>
    private sealed record SaleVariantRow(
        Guid Id, Guid ProductId, string? Axis1Value, string? Axis2Value, string Axis1Norm, string Axis2Norm,
        bool Scanned);
}
