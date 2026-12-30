using System.Text.Json;
using System.Text.Json.Serialization;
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
/// <param name="OffBroadcastReady">"Ürün ekle" açık (<see cref="OffBroadcastGate"/>). Nedeni okumayan eski panel için
/// kalır.</param>
/// <param name="Orders">İptal edilebilir satırlar, en yenisi önde; en çok <see cref="UnshippedCancellation.MaxOrders"/>.</param>
/// <param name="LiveOrderCount">Canlı ya da devrediliyor yayındaki, aksi hâlde iptal edilebilir satır sayısı; bunlar
/// listede değil, masaüstünden iptal edilir.</param>
/// <param name="Truncated">Uygun satır <see cref="UnshippedCancellation.MaxOrders"/>'ı aşıyor; liste en yenileri.</param>
/// <param name="OffBroadcastReason">"Ürün ekle" kapalıyken nedeni (<see cref="OffBroadcastGate.NotReadyReasonAsync"/>:
/// <c>sales-sync-off</c>, <c>desktop-version-pending</c>, <c>not-enabled-for-license</c>); açıkken null. Eklemeli ve
/// sonda: panel cümleyi bu koddan seçer, bilinmeyen kodu nötr cümleyle gösterir.</param>
/// <param name="SaleCustomerId">Kişinin satış hesabı ("N" hex, <see cref="SaleAccountRule"/>; birleşik müşteri spec'i
/// 2026-12-21 §7.2): panel "Ürün ekle"yi bu kimliğin yoluna gönderir. Yalnız mod On'da; mod Off'ta alan yok.</param>
public sealed record SalesActionsDto(
    bool ModeOn,
    bool OffBroadcastReady,
    IReadOnlyList<CancellableOrderDto> Orders,
    int LiveOrderCount,
    bool Truncated,
    string? OffBroadcastReason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SaleCustomerId = null);

/// <summary>Kargoya çıkmamış, devredilmiş yayındaki satır. <c>Version</c> toplu iptalde aynen geri gönderilir.</summary>
/// <param name="ShipmentStatus">Bağlı dosyanın durumu küçük harfle (<c>pending</c>, <c>held</c>,
/// <c>recipientpays</c>); bağsızsa null.</param>
/// <param name="Handle">Kişinin birden çok hesabı varsa satırın hesabının tanıtıcısı
/// (<see cref="CustomerIdentity.HandleOf"/>; silinmiş üyede <see cref="CustomerIdentity.PurgedText"/>); tek hesapta alan
/// yok.</param>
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
    string? ShipmentStatus,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Handle = null);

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

/// <summary>"Ürün ekle" isteği.</summary>
/// <param name="RequestId">Panelin istemcide ürettiği kimlik; komut kimliğidir. Aynı kimlik ve içerik ilk sonucu alır,
/// farklı içerik 409 <c>content-conflict</c>. Boşsa 400.</param>
/// <param name="Lines">Satış satırları, verildiği sırada (<c>add-sale</c> sınırları).</param>
public sealed record AddOffBroadcastSaleRequest(Guid RequestId, IReadOnlyList<AddSaleLineRequest> Lines);

/// <summary>Bir satış satırı. <c>NewOrderId</c> panelde üretilir, tekrarda aynı gider.</summary>
/// <param name="Price">Zorunlu; boşsa 400. 0 TL yalnız <c>ZeroPriceConfirmed</c> ile.</param>
public sealed record AddSaleLineRequest(
    Guid NewOrderId, Guid ProductId, Guid? ProductVariantId, decimal? Price, bool ZeroPriceConfirmed);

/// <summary>Yayın dışı satışın sonucu: günün oturumu ve yazılan siparişler, istekteki sırayla.</summary>
public sealed record OffBroadcastSaleResultDto(
    Guid RequestId, Guid SessionId, string SessionTitle, IReadOnlyList<OffBroadcastSaleOrderDto> Orders);

/// <summary>Yazılan satış satırı.</summary>
public sealed record OffBroadcastSaleOrderDto(Guid Id, string? Code, string MessageText, decimal Price);

/// <summary>Kargoya çıkmamış satırların toplu iptali.</summary>
/// <param name="RequestId">Komut kimliği (<see cref="AddOffBroadcastSaleRequest.RequestId"/> gibi).</param>
/// <param name="Lines">Seçilen satırlar, <c>sales-actions</c>'ta okunan sürümleriyle.</param>
/// <param name="Reason">İptal nedeni (<c>cancel</c> ile aynı sınır).</param>
public sealed record CancelOrdersRequest(Guid RequestId, IReadOnlyList<CancelOrderLine> Lines, string Reason);

/// <summary>Seçilen satır ve okunan sürümü.</summary>
public sealed record CancelOrderLine(Guid OrderId, int Version);

/// <summary>Toplu iptalin sonucu: bu komutla iptal edilen satırlar.</summary>
public sealed record CancelOrdersResultDto(Guid RequestId, IReadOnlyList<Guid> Cancelled);

/// <summary>Komut retinin <c>current</c> öğesi panelde: yalnız kimlik, sürüm ve iptal durumu; ad ve metin yok.</summary>
public sealed record PanelOrderStateDto(Guid Id, int Version, bool Cancelled);

/// <summary>
/// Panel müşteri kartından yayın dışı satış ve kargoya çıkmamış satırların toplu iptali (plan 2026-12-18, tasarım §6).
/// Eylemler yalnız <c>orders</c> ister. Kiracı denetimi ve lisans <see cref="CustomerIdResolver.LocateForTenantAsync"/>
/// ile alınır: müşteri kimliği hesabın bir lisansında olmalı (kopya kimliği de bulunur, asıl kayda çözülür), değilse
/// 404. GUID olmayan (sunucuya eşitlenmemiş) müşteri kimliği 409 <c>customer-not-synced</c>.
///
/// <para>İki yazma ucu (<see cref="AddSale"/>, <see cref="CancelOrders"/>) <see cref="SalesCommandService.ExecutePanelAsync"/>
/// yolundan geçer: panelin <c>requestId</c>'si komut kimliğidir, kayıt, özet ve tekrar o hattındır. Komut yükünün
/// müşterisi rotadaki <b>ham</b> kimliktir (küçük harf <c>N</c>), çözülmüş asıl kayıt değil: asıl kayıt komut uygulanırken
/// çözülür, iki deneme arasında müşteri birleştirilse de tekrar aynı özeti üretir. Komutun reddi ProblemDetails'tir
/// (<c>title</c> = kod); <c>current</c> yalnız kimlik, sürüm ve iptal durumu taşır (<see cref="PanelOrderStateDto"/>).
/// Günlüğe yalnız lisans, istek kimliği ve sayı yazılır.</para>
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

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly LicenseDbContext _db;
    private readonly CustomerIdResolver _customerIds;
    private readonly PersonScopeReader _people;
    private readonly OffBroadcastOptions _offBroadcast;
    private readonly IBroadcastMediaStorage _storage;
    private readonly SalesCommandService _commands;
    private readonly ILogger<PanelOffBroadcastSalesController> _log;

    public PanelOffBroadcastSalesController(
        LicenseDbContext db, CustomerIdResolver customerIds, PersonScopeReader people,
        IOptions<OffBroadcastOptions> offBroadcast, IBroadcastMediaStorage storage, SalesCommandService commands,
        ILogger<PanelOffBroadcastSalesController> log)
    {
        _db = db;
        _customerIds = customerIds;
        _people = people;
        _offBroadcast = offBroadcast.Value;
        _storage = storage;
        _commands = commands;
        _log = log;
    }

    /// <summary>
    /// Kişinin iptal edilebilir BÜTÜN satırları (<see cref="UnshippedCancellation.IsEligible"/>; kartın son 20 siparişi
    /// yetmez), en yenisi önde, en çok <see cref="UnshippedCancellation.MaxOrders"/>; canlı ve devrediliyor yayındakiler
    /// yalnız sayılır. "Ürün ekle" hazırlığı ve kapalıysa nedeni de buradan okunur. Sürümler iptalde geri gönderildiği
    /// için yanıt önbelleğe alınmaz.
    ///
    /// <para><b>Kişi</b> (birleşik müşteri spec'i 2026-12-21 §7.2, §8): <see cref="PersonScopeReader"/> ile; satırlar
    /// kişinin eylem sipariş anahtarlarından (<see cref="PersonScope.ActionOrderKeys"/>: bütün üyeler, gruplu kişide
    /// silinmişler dahil, A3, ve kopyaları). Birden çok hesaplı kişide her satır hesabının tanıtıcısını taşır. Yanıtın
    /// <c>saleCustomerId</c>'si kişinin satış hesabıdır (<see cref="SaleAccountRule"/>). Anahtar kapalıyken
    /// (<c>CustomerPersonScope:Enabled=false</c>) kişi bugünkü gibi asıl kayıt ve kopyalarıdır.</para>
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
            return Ok(new SalesActionsDto(false, false, [], 0, false, OffBroadcastGate.SalesSyncOff));

        var notReady = await OffBroadcastGate.NotReadyReasonAsync(_db, licenseId, _offBroadcast, ct);

        var person = await _people.ReadAsync(licenseId, canonicalId.ToString("N"), ct);

        // Anahtarlar PersonScopeReader.LoadChunk'lık parçalarla (SQL Server'ın parametre sınırı); her parçadan en yeni
        // MaxOrders + 1 satır, birleşimde yine en yeniler.
        var liveOrderCount = 0;
        var rows = new List<Order>();
        foreach (var chunk in person.ActionOrderKeys.Chunk(PersonScopeReader.LoadChunk).Select(c => c.ToList()))
        {
            var candidates = UnshippedCancellation.Candidates(_db, licenseId, chunk).AsNoTracking();
            liveOrderCount += await candidates.CountAsync(o => o.Session!.ReleasedAt == null, ct);

            // Kırpılma sayımı Candidates ile IsEligible'ın devredilmiş satırlarda eşdeğer olmasına dayanır (bkz. Candidates).
            rows.AddRange(await candidates
                .Where(o => o.Session!.ReleasedAt != null)
                .Include(o => o.Session)
                .OrderByDescending(o => o.AddedAt)
                .ThenByDescending(o => o.Id)
                .Take(UnshippedCancellation.MaxOrders + 1)
                .ToListAsync(ct));
        }
        rows = rows
            .DistinctBy(o => o.Id)
            .OrderByDescending(o => o.AddedAt)
            .ThenByDescending(o => o.Id)
            .Take(UnshippedCancellation.MaxOrders + 1)
            .ToList();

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

        // Birden çok hesaplı kişide satırın hesabı; tek hesapta tel biçimi bugünkü gibi (alan yok).
        var handles = person.ActionMembers.Count > 1 ? await HandlesAsync(licenseId, person, ct) : null;
        var saleCustomerId = SaleAccountRule.Pick(
            person, await SaleAccountRule.LastOrderAtByMemberAsync(_db, licenseId, person, ct), person.CanonicalKey);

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
                x.Shipment?.Status.ToString().ToLowerInvariant(),
                handles is not null && person.MemberOf(x.Order.CustomerId) is { } owner
                    ? handles.GetValueOrDefault(owner)
                    : null))
            .ToList();

        return Ok(new SalesActionsDto(
            ModeOn: true,
            OffBroadcastReady: notReady is null,
            Orders: orders,
            LiveOrderCount: liveOrderCount,
            Truncated: eligible.Count > UnshippedCancellation.MaxOrders,
            OffBroadcastReason: notReady,
            SaleCustomerId: saleCustomerId));
    }

    /// <summary>
    /// Kişinin eylem üyelerinin tanıtıcıları, üyenin "N" hex'iyle (<see cref="PersonScope.MemberOf"/>'un değeri).
    /// Silinmiş üyede <see cref="CustomerIdentity.PurgedText"/>: kimlik alanları okunsa da taşınmaz.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string?>> HandlesAsync(
        Guid licenseId, PersonScope person, CancellationToken ct)
    {
        var ids = person.ActionMembers
            .Select(k => Guid.TryParseExact(k, "N", out var id) ? id : (Guid?)null)
            .OfType<Guid>()
            .ToList();
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in ids.Chunk(PersonScopeReader.LoadChunk).Select(c => c.ToList()))
            foreach (var p in await _db.WpfCustomerProjections.AsNoTracking()
                         .Where(p => p.LicenseId == licenseId && chunk.Contains(p.Id))
                         .Select(p => new { p.Id, p.Platform, p.Username, p.DisplayName, p.FullName, p.PurgedAt })
                         .ToListAsync(ct))
                result[p.Id.ToString("N")] = CustomerIdentity.HandleOrPurged(
                    p.PurgedAt is not null, p.Platform, p.Username, null, p.DisplayName, p.FullName);
        return result;
    }

    /// <summary>
    /// "Ürün ekle" araması: müşterinin lisansında, arşivsiz, katalog listesiyle aynı eşleşme
    /// (<see cref="ProductSearch.MatchAsync"/>: ad, SK kodu, tam varyant barkodu, canlı ürün barkodu), kod sırasıyla en çok
    /// <see cref="MaxSaleProducts"/> ürün. Yalnız <c>orders</c> ister; katalog ve stok listesinin <c>view</c> kuralı bu
    /// uca uygulanmaz. Eksensizlik <see cref="StockKeyPolicy"/>'dendir (satış da onu uygular): eksensiz üründe varyant
    /// dizisi boştur. Barkod eşleşmesi yalnız etkin varyantı seçer. Ürün barkodu varyant seçmez (<c>matchedVariantId</c>
    /// boş, bedeni panel sorar) ve çok renkli kartın varyantlarını daraltmaz; numara yanıtta yok.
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

        var products = await (await ProductSearch.MatchAsync(_db, _db.Products.AsNoTracking(), licenseId, term, ct))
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
            // Ürün kartının sırası: SizeOrder'ın tek beden kuralı (küçükten büyüğe; önce 1. eksen, sonra 2. eksen,
            // eşitlikte kimlik), bellekte ve kültürden bağımsız.
            var own = SizeOrder.Sort(byProduct[p.Id], v => v.Axis1Value, v => v.Axis2Value, v => v.Id).ToList();
            return new SaleProductDto(
                p.Id, p.Code, p.Name, p.DefaultPrice, covers.GetValueOrDefault(p.Id), p.Axis1Name, p.Axis2Name,
                own.Select(v => new SaleVariantDto(v.Id, v.Axis1Value, v.Axis2Value)).ToList(),
                own.FirstOrDefault(v => v.Scanned)?.Id);
        }).ToList());
    }

    /// <summary>
    /// "Ürün ekle": yayın dışı satış (<c>add-sale</c>) günün yayın dışı oturumuna. Yalnız <c>orders</c> ister. Yanıt
    /// günün oturumu ve yazılan siparişlerdir; aynı <c>requestId</c> ve gövdenin tekrarı aynı yanıtı alır. Retler komut
    /// hattınındır: Mod Off 409 <c>mode-off</c> (tekrar denetiminden önce); tekrar denetiminden sonra
    /// <c>off-broadcast-not-ready</c>, <c>product-unavailable</c>, <c>customer-unavailable</c>, <c>stale</c>; aynı kimlik
    /// başka içerikle 409 <c>content-conflict</c>; bozuk gövde ve boş <c>requestId</c> 400.
    /// </summary>
    [HttpPost("{customerId}/off-broadcast-sales")]
    [PanelAccess(PanelSection.Orders)]
    public async Task<IActionResult> AddSale(string customerId, AddOffBroadcastSaleRequest req, CancellationToken ct)
    {
        if (!Guid.TryParse(customerId, out var requestedId))
            return Problem(title: CustomerNotSyncedTitle, statusCode: StatusCodes.Status409Conflict,
                detail: "Müşteri henüz sunucuya eşitlenmedi.");

        if (await _customerIds.LocateForTenantAsync(User.GetTenantCustomerId(), requestedId, ct)
            is not { } located)
            return NotFound();
        var licenseId = located.LicenseId;

        // Ham kimlik, çözülmüş asıl kayıt değil: asıl kayıt komut uygulanırken çözülür.
        var payload = JsonSerializer.SerializeToElement(new
        {
            customerId = requestedId.ToString("N"),
            items = req.Lines?.Select(l => l is null
                ? null
                : new
                {
                    newOrderId = l.NewOrderId,
                    productId = l.ProductId,
                    productVariantId = l.ProductVariantId,
                    price = l.Price,
                    zeroPriceConfirmed = l.ZeroPriceConfirmed,
                }).ToList(),
        }, Web);

        var reply = await _commands.ExecutePanelAsync(
            licenseId, req.RequestId, AddSaleCommandHandler.KindName, payload, expected: null, ct);
        Log(AddSaleCommandHandler.KindName, licenseId, req.RequestId, req.Lines?.Count ?? 0, reply);
        return Reply(reply, response =>
        {
            // Siparişler istekteki sırayla, hepsi günün tek oturumunda.
            var session = response.Sessions.Single();
            return new OffBroadcastSaleResultDto(
                req.RequestId, session.Id, session.Title ?? string.Empty,
                response.Orders.Select(o => new OffBroadcastSaleOrderDto(o.Id, o.Code, o.MessageText, o.Price))
                    .ToList());
        });
    }

    /// <summary>
    /// Kargoya çıkmamış satırların toplu iptali (<c>cancel-unshipped</c>): müşterinin kargo kilidi altında hepsi ya da
    /// hiçbiri. Yalnız <c>orders</c> ister; yayın dışı satış kapısına bakmaz. Her satır <c>sales-actions</c>'ta okunan
    /// sürümüyle gelir (komutun <c>expected</c>'ı). Yanıt bu komutla iptal edilen satırlardır; tekrar aynı yanıtı alır.
    /// Retler 409 <c>selection-changed</c>, <c>stale</c>, <c>session-live</c>, <c>mode-off</c>,
    /// <c>content-conflict</c>; bozuk gövde ve boş <c>requestId</c> 400.
    /// </summary>
    [HttpPost("{customerId}/order-cancellations")]
    [PanelAccess(PanelSection.Orders)]
    public async Task<IActionResult> CancelOrders(string customerId, CancelOrdersRequest req, CancellationToken ct)
    {
        if (!Guid.TryParse(customerId, out var requestedId))
            return Problem(title: CustomerNotSyncedTitle, statusCode: StatusCodes.Status409Conflict,
                detail: "Müşteri henüz sunucuya eşitlenmedi.");

        if (await _customerIds.LocateForTenantAsync(User.GetTenantCustomerId(), requestedId, ct)
            is not { } located)
            return NotFound();
        var licenseId = located.LicenseId;

        var lines = req.Lines ?? [];
        var payload = JsonSerializer.SerializeToElement(new
        {
            customerId = requestedId.ToString("N"),
            items = lines.Select(l => l?.OrderId).ToList(),
            reason = req.Reason,
        }, Web);
        var expected = lines.Select(l => new SalesCommandExpectedDto(l?.OrderId, l?.Version)).ToList();

        var reply = await _commands.ExecutePanelAsync(
            licenseId, req.RequestId, CancelUnshippedCommandHandler.KindName, payload, expected, ct);
        Log(CancelUnshippedCommandHandler.KindName, licenseId, req.RequestId, lines.Count, reply);
        return Reply(reply, response =>
        {
            var result = response.Result.Deserialize<SalesCommandResult>(Web)
                         ?? throw new InvalidOperationException("Komutun sonucu okunamadı.");
            return new CancelOrdersResultDto(req.RequestId, result.Changed);
        });
    }

    /// <summary>
    /// Retin panele taşınan ekleri (PA-01, izin listesi): satır ve ürün kimlikleri. Masaüstü sözleşmesinin öbür ekleri
    /// (ör. <c>session-live</c>'ın yayının sahibi bilgisayarın adı, son sinyali ve yayın kimliği) <c>orders</c> elemanına
    /// gösterilmez; yeni bir ek de buraya eklenmeden panele çıkmaz.
    /// </summary>
    private static readonly HashSet<string> PanelExtensions =
        new(StringComparer.Ordinal) { "orderIds", "productIds", "orderId" };

    /// <summary>
    /// Komut sonucunu yanıta çevirir: başarı 200, ret ProblemDetails (<c>title</c> = kod, ek üyeler yalnız
    /// <see cref="PanelExtensions"/> ve <c>current</c>). Retin satırları akış biçimindedir (ad, kullanıcı adı, mesaj
    /// metni; seçimdeki başka müşterinin satırı dahil): <c>current</c> panelde yalnız kimlik, sürüm ve iptal durumudur;
    /// dosyaların akış biçimi (<c>currentShipments</c>) panel sözleşmesinde yoktur, gönderilmez.
    /// </summary>
    private IActionResult Reply<T>(SalesCommandReply reply, Func<SalesCommandResponse, T> success)
    {
        switch (reply)
        {
            case SalesCommandSucceeded succeeded:
                return Ok(success(succeeded.Response));
            case SalesCommandFailed failed:
                var problem = Problem(title: failed.Code, detail: failed.Detail, statusCode: failed.StatusCode);
                var details = (ProblemDetails)problem.Value!;
                foreach (var (key, value) in failed.Extensions)
                {
                    if (key == "current")
                    {
                        if (value is IEnumerable<SalesOrderItem> rows)
                            details.Extensions[key] = rows
                                .Select(o => new PanelOrderStateDto(o.Id, o.Version, o.CancelledAt is not null))
                                .ToList();
                        continue;
                    }
                    if (PanelExtensions.Contains(key)) details.Extensions[key] = value;
                }
                return problem;
            default:
                throw new InvalidOperationException($"Bilinmeyen komut sonucu: {reply.GetType().Name}");
        }
    }

    /// <summary>Günlüğe yalnız tür, sonuç kodu, lisans, istek kimliği ve satır sayısı.</summary>
    private void Log(string kind, Guid licenseId, Guid requestId, int lines, SalesCommandReply reply) =>
        _log.LogInformation(
            "panel: {Kind} {Status} (license={LicenseId}, request={RequestId}, satır={Lines})",
            kind, reply is SalesCommandFailed failed ? failed.StatusCode : StatusCodes.Status200OK,
            licenseId, requestId, lines);

    /// <summary>Satış aramasının okuduğu varyant alanları; barkodun kendisi okunmaz, yalnız sorguya eşitliği.</summary>
    private sealed record SaleVariantRow(
        Guid Id, Guid ProductId, string? Axis1Value, string? Axis2Value, string Axis1Norm, string Axis2Norm,
        bool Scanned);
}
