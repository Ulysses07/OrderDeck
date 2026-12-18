using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync;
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

    private readonly LicenseDbContext _db;
    private readonly CustomerIdResolver _customerIds;
    private readonly OffBroadcastOptions _offBroadcast;

    public PanelOffBroadcastSalesController(
        LicenseDbContext db, CustomerIdResolver customerIds, IOptions<OffBroadcastOptions> offBroadcast)
    {
        _db = db;
        _customerIds = customerIds;
        _offBroadcast = offBroadcast.Value;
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
}
