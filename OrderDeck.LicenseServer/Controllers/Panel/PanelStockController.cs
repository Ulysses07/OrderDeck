using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Panelin stok yüzü: bakiye okuma, mal kabul girişi, sayım düzeltmesi ve
/// hareket dökümü.
///
/// Tümü <c>stock</c> bölümü ister (<see cref="PanelAccessAttribute"/>, Y08). Kural yalnız
/// metotlara konabiliyor (derleyici zorluyor), yani yarın bu sınıfa eklenen bir uç
/// kendiliğinden açık gelmez.
///
/// Spec'in "müşteri, sipariş, ödeme ve ciro bilgilerini göremez" kuralı
/// bozulmuyor: hareket dökümü ürün/miktar/sebep alanlarını döner, satışı yapan
/// müşteriyi değil; sipariş bağı yalnız <c>orders</c> açıkken dolar.
/// </summary>
[ApiController]
[Route("api/panel/stock")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelStockController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly StockBalanceService _balances;
    private readonly DbContextOptions<LicenseDbContext> _dbOptions;

    public PanelStockController(LicenseDbContext db, StockBalanceService balances,
        DbContextOptions<LicenseDbContext> dbOptions)
    {
        _db = db;
        _balances = balances;
        _dbOptions = dbOptions;
    }

    /// <summary>Tek istekte sorulabilecek ürün sayısı. Katalog ölçeği lisans
    /// başına yüzler mertebesinde; panelin tek ekranda bundan fazlasına ihtiyacı
    /// yok. Sayı <c>AdminWhatsAppConversationsController</c> ile aynı deyimden.</summary>
    private const int MaxBalanceProductIds = 200;

    private const int MaxConcurrentCounts = 16;
    private const int CountWaitMilliseconds = 100;
    // Tekil ve tam sayım tüm lisanslarda aynı sınırı paylaşır. Anahtar yalnız kapasitedir (1–16).
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> CountSlots = new();

    /// <param name="ReservedCount">Varyantın açık değişim notu sayısı ("ayrılmış: N", iade planı G26). Yalnız
    /// <c>GET balances</c> yanıtında ve yalnız <c>stock</c> ile <c>returns</c> birlikte açıkken dolar; aksi hâlde alan
    /// JSON'da hiç yoktur. Gösterim içindir: miktardan düşülmez, sayım görüntüsüne ve sürümüne girmez.</param>
    public sealed record StockBalanceDto(Guid ProductId, Guid? ProductVariantId, int Quantity,
        [property: System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        int? ReservedCount = null);

    public sealed record CountAxisDto(string Name, AxisRole? Role);
    public sealed record CountRowDto(Guid? ProductVariantId, IReadOnlyList<string?> AxisValues,
        bool IsActive, int Quantity, int UnshippedCount, int UnknownShipmentCount);

    public sealed record StockMovementDto(
        Guid Id, Guid ProductId, Guid? ProductVariantId,
        int Quantity, int Reason, Guid? OrderId, string? Note,
        DateTimeOffset OccurredAt, DateTimeOffset CreatedAt);

    // DİKKAT — positional record'da doğrulama attribute'u PARAMETREYE yazılır,
    // [property:] hedefiyle DEĞİL. MVC record'un birincil kurucusunu okuyor;
    // metadata property'ye taşınırsa çalışma zamanında istisna atıyor
    // ("validation metadata must be associated with the constructor parameter").
    public sealed record CreateEntryRequest(
        Guid ProductId,
        Guid? ProductVariantId,
        [Range(1, 100_000)] int Quantity,
        [MaxLength(CatalogLimits.MovementNote)] string? Note,
        Guid? RequestId = null);

    public sealed record CreateCountRequest(
        Guid ProductId,
        Guid? ProductVariantId,
        [Range(0, 1_000_000)] int CountedQuantity,
        [MaxLength(CatalogLimits.MovementNote)] string? Note,
        string? ExpectedVersion = null);

    public sealed record CountLine(
        Guid? ProductVariantId,
        [property: System.Text.Json.Serialization.JsonRequired]
        [Range(0, 1_000_000)] int CountedQuantity);

    public sealed record FullCountRequest(
        Guid ProductId,
        [Required] IReadOnlyList<CountLine> Lines,
        [MaxLength(CatalogLimits.MovementNote)] string? Note = null,
        string? ExpectedVersion = null);

    /// <summary>
    /// Bakiyeler. <c>productId</c> birden çok kez verilebilir; hiç verilmezse
    /// lisansın tamamı döner.
    /// </summary>
    [HttpGet("balances")]
    [PanelAccess(PanelSection.Stock)]
    public async Task<IActionResult> Balances(
        [FromQuery] Guid[]? productId, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return NoLicense();

        // Tavan aşılınca sessizce kırpmak yerine reddediliyor: kırpılan istek
        // eksik bakiye döner ve panelin bunu anlamasının bir yolu yoktur.
        if (productId is { Length: > MaxBalanceProductIds })
            return Problem(title: "too-many-products",
                detail: $"En çok {MaxBalanceProductIds} ürün sorulabilir.",
                statusCode: 400);

        var rows = await _balances.GetAsync(licenseId.Value, productId, ct);
        if (rows.Any(b => b.ProductVariantId is not null))
        {
            var products = _db.Products.Where(p => p.LicenseId == licenseId.Value);
            if (productId is { Length: > 0 })
                products = products.Where(p => productId.Contains(p.Id));

            var policies = await StockKeyPolicy.ForProducts(products).ToListAsync(ct);
            var axisless = policies.Where(p => p.Axisless).Select(p => p.ProductId).ToHashSet();
            rows = StockKeyPolicy.Fold(rows, axisless);
        }

        // İade planı G26: açık değişim notu sayısı yalnız stock VE returns birlikte açıkken. Allows verilen bitlerden
        // herhangi birini yeterli saydığından iki bölüm ayrı ayrı sorulur (sahip ikisine de erişir). Aksi hâlde not
        // sorgusu çalışmaz, alan JSON'da yer almaz ve not yüzünden satır eklenmez.
        var access = PanelAccess.Current(HttpContext);
        if (access is null || !access.Allows(PanelSection.Stock) || !access.Allows(PanelSection.Returns))
            return Ok(rows
                .Select(b => new StockBalanceDto(b.ProductId, b.ProductVariantId, b.Quantity))
                .ToList());

        // Sayı yalnız gösterilir: miktar defterden gelir, sayı ondan düşülmez. Notu olmayan satırda 0.
        var reserved = await OpenExchangeCountsAsync(licenseId.Value, productId, ct);
        var result = rows
            .Select(b => new StockBalanceDto(b.ProductId, b.ProductVariantId, b.Quantity,
                reserved.GetValueOrDefault(new StockKey(b.ProductId, b.ProductVariantId))))
            .ToList();
        // Hareketsiz ama açık notlu varyant birleşime miktar 0 ile girer.
        var listed = rows.Select(b => new StockKey(b.ProductId, b.ProductVariantId)).ToHashSet();
        result.AddRange(reserved
            .Where(r => !listed.Contains(r.Key))
            .Select(r => new StockBalanceDto(r.Key.ProductId, r.Key.ProductVariantId, 0, r.Value)));
        return Ok(result);
    }

    /// <summary>
    /// Lisansın açık değişim notlarını gerçek hedef ürün ve varyanta göre tek sorguda sayar (iade planı G26), bakiyeyle
    /// aynı ürün süzgeciyle. Yalnız lisansın katalogdaki eksenli ürününün kendi varyantı sayılır (pasif dahil): genel
    /// satır, eksensiz ürünün otomatik varyantı ve katalogda olmayan hedef ayrı not satırı üretmez. Ad, paket veya
    /// müşteri bilgisi okunmaz.
    /// </summary>
    private async Task<Dictionary<StockKey, int>> OpenExchangeCountsAsync(
        Guid licenseId, Guid[]? productIds, CancellationToken ct)
    {
        var notes = _db.PendingExchanges
            .Where(p => p.LicenseId == licenseId && p.Status == PendingExchangeStatus.Open);
        if (productIds is { Length: > 0 })
            notes = notes.Where(p => productIds.Contains(p.ProductId));

        // Eksensizlik StockKeyPolicy ile aynı tanım: iki eksen adı da boş.
        var counts = await notes
            .Where(p => _db.ProductVariants.Any(v => v.LicenseId == licenseId && v.Id == p.ProductVariantId
                && v.ProductId == p.ProductId && v.Product.LicenseId == licenseId
                && (v.Product.Axis1Name != null || v.Product.Axis2Name != null)))
            .GroupBy(p => new { p.ProductId, p.ProductVariantId })
            .Select(g => new { g.Key.ProductId, g.Key.ProductVariantId, Count = g.Count() })
            .ToListAsync(ct);
        return counts.ToDictionary(c => new StockKey(c.ProductId, c.ProductVariantId), c => c.Count);
    }

    /// <summary>Tekil ve tam sayımın ortak başlangıcı. Kargo adetleri serbest stok sayımında yalnız bilgi verir.</summary>
    [HttpGet("count-context")]
    [PanelAccess(PanelSection.Stock)]
    public async Task<IActionResult> CountContext([FromQuery] Guid productId, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return NoLicense();

        var image = await new CountSnapshot(_db).ReadAsync(licenseId.Value, productId, ct);
        if (image is null) return NotFound(TargetProblem());

        var axes = new List<CountAxisDto>(2);
        if (image.Axis1Name is { } first) axes.Add(new(first, image.Axis1Role));
        if (image.Axis2Name is { } second) axes.Add(new(second, image.Axis2Role));
        var rows = new List<CountRowDto>
        {
            new(null, [], true, image.General, image.GeneralSales.UnshippedCount, image.GeneralSales.UnknownShipmentCount)
        };
        if (!image.Axisless)
        {
            // Satırlar beden sırasında (SizeOrder); sürümün özet girdisi CountSnapshot'ta kimlik sırasında kalır, yani
            // dağıtım anında açık bir sayım ekranı bayatlamaz. Genel satır yine ilk.
            foreach (var variant in SizeOrder.Sort(image.Variants.Values, v => v.Axis1Value, v => v.Axis2Value, v => v.Id))
            {
                var values = new List<string?>(axes.Count);
                if (image.Axis1Name is not null) values.Add(variant.Axis1Value);
                if (image.Axis2Name is not null) values.Add(variant.Axis2Value);
                rows.Add(new(variant.Id, values, variant.IsActive, variant.Quantity,
                    variant.Sales.UnshippedCount, variant.Sales.UnknownShipmentCount));
            }
        }

        return Ok(new
        {
            image.ProductId, image.Version, axes,
            unshippedCount = rows.Sum(r => r.UnshippedCount),
            unknownShipmentCount = rows.Sum(r => r.UnknownShipmentCount),
            rows
        });
    }

    /// <summary>Hareket dökümü — en yeni önce.</summary>
    [HttpGet("movements")]
    [PanelAccess(PanelSection.Stock)]
    public async Task<IActionResult> Movements(
        [FromQuery] Guid productId,
        [FromQuery] Guid? productVariantId,
        [FromQuery] int take = 100,
        CancellationToken ct = default)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return NoLicense();

        take = Math.Clamp(take, 1, 500);

        // OrderId siparişe götüren bir tutamaç: yalnız `orders` bölümü açık olana
        // dolu döner (sahip her zaman). Karar rolden veya jetondan değil, bu
        // istekte veritabanından okunan erişimden gelir; erişim okunamadıysa
        // gizli. Uç kapanmıyor, yalnız bu alan maskeleniyor (maliyet maskesiyle aynı).
        var hideOrder = PanelAccess.Current(HttpContext)?.Allows(PanelSection.Orders) != true;

        var q = _db.StockMovements
            .Where(m => m.LicenseId == licenseId.Value && m.ProductId == productId);
        if (productVariantId is not null)
            q = q.Where(m => m.ProductVariantId == productVariantId);

        var rows = await q
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Take(take)
            .Select(m => new StockMovementDto(
                m.Id, m.ProductId, m.ProductVariantId,
                m.Quantity, (int)m.Reason, hideOrder ? null : m.OrderId, m.Note,
                m.OccurredAt, m.CreatedAt))
            .ToListAsync(ct);

        return Ok(rows);
    }

    /// <summary>Mal kabul / stok girişi.</summary>
    [HttpPost("entries")]
    [PanelAccess(PanelSection.Stock)]
    public async Task<IActionResult> CreateEntry(
        [FromBody] CreateEntryRequest req, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return NoLicense();
        if (req.RequestId == Guid.Empty)
            return Problem(title: "invalid-request-id", detail: "İstek kimliği boş olamaz.",
                statusCode: StatusCodes.Status400BadRequest);

        DbUpdateException? collision = null;
        while (true)
        {
            await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
            if (!await new ProductStructureLock(_db).AcquireAsync(licenseId.Value, req.ProductId, ProductLockMode.Shared, ct))
                return CatalogWriteConflict.StructureBusy(this);

            var target = await ResolveTargetAsync(licenseId.Value, req.ProductId, req.ProductVariantId, ct);
            if (target is null) return NotFound(TargetProblem());

            var key = target.KeyFor(req.ProductVariantId);
            var previous = req.RequestId is { } requestId
                ? await FindEntryAsync(licenseId.Value, requestId, ct)
                : null;
            if (previous is not null)
            {
                if (previous.ProductId != key.ProductId || previous.ProductVariantId != key.ProductVariantId
                    || previous.Quantity != req.Quantity || previous.Note?.Trim() != req.Note?.Trim())
                    return Problem(title: "stock-entry-conflict",
                        detail: "Bu istek kimliğiyle farklı bir stok girişi kaydedilmiş. Hareketleri kontrol edin.",
                        statusCode: StatusCodes.Status409Conflict);
            }
            else
            {
                // Tekil indeks yarışından sonra yalnız kazananı okuruz. İkinci kez yazma.
                if (collision is not null) ExceptionDispatchInfo.Throw(collision);

                // Yalnız yeni girişin gerçek hedefini denetle. Eksensiz üründe hedef geneldir.
                if (key.ProductVariantId is { } variantId && await _db.ProductVariants.AnyAsync(v =>
                        v.Id == variantId && v.ProductId == key.ProductId && v.LicenseId == licenseId.Value
                        && !v.IsActive, ct))
                    return Problem(title: "variant-inactive",
                        detail: "Pasif varyanta stok girişi yapılamaz. Ürünü yenileyip aktif bir varyant seçin.",
                        statusCode: StatusCodes.Status409Conflict);

                var now = DateTimeOffset.UtcNow;
                var entry = _db.StockMovements.Add(new StockMovement
                {
                    Id = Guid.NewGuid(), LicenseId = licenseId.Value, RequestId = req.RequestId,
                    ProductId = key.ProductId, ProductVariantId = key.ProductVariantId,
                    Quantity = req.Quantity, Reason = StockMovementReason.Entry, Note = req.Note,
                    OccurredAt = now, CreatedAt = now, CreatedByOperatorId = User.GetOperatorId()
                });
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException ex) when (transaction is not null && req.RequestId is not null
                    && ex.InnerException is SqlException { Number: 2601 or 2627 } sql
                    && sql.Message.Contains(StockMovement.EntryRequestIndex, StringComparison.Ordinal))
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    entry.State = EntityState.Detached;
                    collision = ex;
                    continue;
                }
            }

            if (transaction is not null) await transaction.CommitAsync(ct);
            var current = await ProductBalancesAsync(licenseId.Value, target, ct);
            return StatusCode(previous is null ? StatusCodes.Status201Created : StatusCodes.Status200OK,
                new StockBalanceDto(key.ProductId, key.ProductVariantId, current.GetValueOrDefault(key)));
        }
    }

    private Task<StockMovement?> FindEntryAsync(Guid licenseId, Guid requestId, CancellationToken ct)
        => _db.StockMovements.AsNoTracking().SingleOrDefaultAsync(m =>
            m.LicenseId == licenseId && m.RequestId == requestId && m.Reason == StockMovementReason.Entry, ct);

    [HttpPost("counts")]
    [PanelAccess(PanelSection.Stock)]
    public Task<IActionResult> CreateCount(
        [FromBody] CreateCountRequest req, CancellationToken ct)
        => CountAsync(req.ProductId, [new CountLine(req.ProductVariantId, req.CountedQuantity)],
            req.Note, req.ExpectedVersion, full: false, ct);

    [HttpPost("full-counts")]
    [PanelAccess(PanelSection.Stock)]
    public Task<IActionResult> CreateFullCount(
        [FromBody] FullCountRequest req, CancellationToken ct)
        => CountAsync(req.ProductId, req.Lines, req.Note, req.ExpectedVersion, full: true, ct);

    private async Task<IActionResult> CountAsync(Guid productId, IReadOnlyList<CountLine> lines,
        string? note, string? expectedVersion, bool full, CancellationToken ct)
    {
        // Her sayım dış işlemi tutarken kısa okuma için ikinci bir bağlantı ister.
        // Küçük havuzlarda da bu bağlantıya yer bırak. İki bağlantıya tek sayım sığar.
        var limit = MaxConcurrentCounts;
        if (_db.Database.IsSqlServer())
        {
            var pool = new SqlConnectionStringBuilder(_db.Database.GetConnectionString());
            if (pool.Pooling)
            {
                if (pool.MaxPoolSize < 2) return CountConflict();
                limit = Math.Clamp((pool.MaxPoolSize - 1) / 2, 1, MaxConcurrentCounts);
            }
        }

        var slots = CountSlots.GetOrAdd(limit, static n => new SemaphoreSlim(n, n));
        if (!await slots.WaitAsync(CountWaitMilliseconds, ct)) return CountConflict();
        try
        {
            return await CountCoreAsync(productId, lines, note, expectedVersion, full, ct);
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task<IActionResult> CountCoreAsync(Guid productId, IReadOnlyList<CountLine> lines,
        string? note, string? expectedVersion, bool full, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return NoLicense();

        await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
        // İade planı G17: sıra lisans (paylaşımlı) → ürün yapısı (paylaşımlı) → kargo kararı (paylaşımlı) → sayım hedefleri
        // → kısa okuma. Lisans kaynağı iade kuralının açılışıyla, kargo kararı kilidi bekleyen iptalin başlangıç ve sonuyla
        // sıralar: kısa okuma ile commit arasına bekleme başlangıcı giremez. Kilit çakışmasında fark yazılmaz.
        if (transaction is not null)
        {
            try
            {
                await SalesCommandLock.AcquireOrderReturnsSharedAsync(_db, licenseId.Value, ct);
            }
            catch (SalesCommandRejection)
            {
                return CountConflict();
            }
        }
        var structure = new ProductStructureLock(_db);
        if (!await structure.AcquireAsync(licenseId.Value, productId, ProductLockMode.Shared, ct))
            return CatalogWriteConflict.StructureBusy(this);
        if (!await structure.AcquireShipmentDecisionAsync(licenseId.Value, productId, ProductLockMode.Shared, ct))
            return CountConflict();

        // Eski panelin otomatik hedefi, başka bir sayımla yarışmadan önce reddedilmeli.
        var variantId = full ? null : lines[0].ProductVariantId;
        if (expectedVersion is null && variantId is not null)
        {
            var target = await ResolveTargetAsync(licenseId.Value, productId, variantId, ct);
            if (target is null) return NotFound(TargetProblem());
            if (target.Axisless) return AxislessCountProblem();
        }

        if (transaction is not null && !await LockCountTargetsAsync(
                licenseId.Value, productId, full, variantId, transaction, ct))
            return CountConflict();

        // Yapı ve sayım kilitleri dış işlemde kalır. Ayrı bağlantıdaki kısa okuma
        // bitince giriş ve satışlar farkın yazılmasını beklemeden devam edebilir.
        CountSnapshot.Image? image;
        await using (var reader = new LicenseDbContext(_dbOptions))
            image = await new CountSnapshot(reader).ReadAsync(licenseId.Value, productId, ct);
        if (image is null) return NotFound(TargetProblem());

        // Kargo kararı bekleyen iptal (G17): sürüm güncel, eski ya da eksik olsa da sayım kesinleşmez. Sayım kararı
        // çözmez; kanıt gelince karar ve defter farkı yazıcının işleminde kesinleşir, sayım yeni görüntüyle tekrarlanır.
        if (image.AwaitsShipmentDecision)
            return Problem(title: "stock-count-stale",
                detail: "Bu ürünün iptal edilmiş bir satışı için kargo bilgisi bekleniyor. Kargo bilgisi gelince sayımı "
                    + "yeniden açıp tekrarlayın.",
                statusCode: StatusCodes.Status409Conflict);

        // Silinen bir beden de eski görüntünün parçasıydı. Önce sürümü karşılaştır.
        if (expectedVersion is not null && expectedVersion != image.Version)
            return Problem(title: "stock-count-stale",
                detail: "Stok, ürün veya kargo bilgileri değişti. Güncel sayımı açıp yeniden deneyin.",
                statusCode: StatusCodes.Status409Conflict);

        if (lines.Any(l => l?.ProductVariantId is { } id && !image.Variants.ContainsKey(id)))
            return NotFound(TargetProblem());
        if (image.Axisless && variantId is not null) return AxislessCountProblem();

        if (expectedVersion is null && (full || image.Quantity(lines[0].ProductVariantId) != lines[0].CountedQuantity))
            return Problem(title: "stock-count-version-required",
                detail: "Sayımı kaydetmek için paneli güncelleyin ve sayımı yeniden açın.",
                statusCode: StatusCodes.Status409Conflict);

        if (full && (image.Axisless || image.Variants.Count == 0 || lines.Count != image.Variants.Count
            || lines.Any(l => l?.ProductVariantId is null)
            || lines.Select(l => l.ProductVariantId).Distinct().Count() != lines.Count))
            return Problem(title: "invalid-full-count",
                detail: "Tam sayım için pasifler dahil tüm varyantları birer kez sayın.",
                statusCode: StatusCodes.Status400BadRequest);

        // Genel artı veya eksiyi yalnız tam sayım kapatır. Tüm farklar aynı görüntüye aittir.
        var targets = full ? lines.Prepend(new CountLine(null, 0)) : lines;
        var now = DateTimeOffset.UtcNow;
        var actor = User.GetOperatorId();
        var adjustments = new List<StockMovement>();
        foreach (var line in targets)
        {
            var delta = line.CountedQuantity - image.Quantity(line.ProductVariantId);
            if (delta == 0) continue;
            adjustments.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = licenseId.Value, ProductId = productId,
                ProductVariantId = line.ProductVariantId, Quantity = delta,
                Reason = StockMovementReason.CountAdjustment, Note = note,
                OccurredAt = now, CreatedAt = now, CreatedByOperatorId = actor
            });
        }

        if (adjustments.Count > 0)
        {
            _db.StockMovements.AddRange(adjustments);
            await _db.SaveChangesAsync(ct);
        }
        if (transaction is not null) await transaction.CommitAsync(ct);

        // Yalnız yanıt için güncel toplamı oku. Farklı varyantların yazıcıları kendi
        // INSERT kilitlerini tutarken birbirinin satırını okumaya çalışmasın.
        var current = adjustments.Count == 0 ? null
            : await ProductBalancesAsync(licenseId.Value, new StockKeyPolicy(productId, image.Axisless), ct);
        var result = targets.Select(l => new StockBalanceDto(productId, l.ProductVariantId,
            current?.GetValueOrDefault(new StockKey(productId, l.ProductVariantId)) ?? l.CountedQuantity)).ToArray();
        return StatusCode(adjustments.Count == 0 ? StatusCodes.Status200OK : StatusCodes.Status201Created,
            full ? result : result[0]);
    }

    private async Task<bool> LockCountTargetsAsync(Guid licenseId, Guid productId, bool full, Guid? variantId,
        IDbContextTransaction transaction, CancellationToken ct)
    {
        async Task<bool> LockAsync(Guid? id)
        {
            var code = await AcquireCountLockAsync(licenseId, productId, id, transaction, ct);
            if (code is -1 or -3) return false;
            if (code == -2) ct.ThrowIfCancellationRequested();
            if (code < 0) throw new InvalidOperationException($"SQL Server stock-count lock failed with code {code}.");
            return true;
        }

        if (!await LockAsync(variantId)) return false;
        if (!full) return true;

        // Yapı kilidi altında küme sabit. SQL Server'ın uniqueidentifier sırasına güvenme.
        var ids = await _db.ProductVariants
            .Where(v => v.LicenseId == licenseId && v.ProductId == productId)
            .Select(v => v.Id).ToListAsync(ct);
        foreach (var id in ids.Order())
            if (!await LockAsync(id)) return false;
        return true;
    }

    // ─── yardımcılar ──────────────────────────────────────────────────

    /// <summary>Kardeş panel controller'larının ortak yanıtı. 404 DEĞİL: panel
    /// "lisansın yok" ile "ürün yok"u ayırt edebilmeli, yoksa kullanıcıya yanlış
    /// şey söyler.</summary>
    private IActionResult NoLicense()
        => Problem(title: "no-active-license", statusCode: 400);

    private IActionResult CountConflict() =>
        Problem(title: "stock-count-conflict",
            detail: "Bu stok için başka bir sayım işleniyor. Güncel bakiyeyle yeniden deneyin.",
            statusCode: StatusCodes.Status409Conflict);

    private IActionResult AxislessCountProblem() =>
        Problem(title: "axisless-count-use-product",
            detail: "Bu ürün tek stokla sayılır. Paneli güncelle ve Ürün geneli satırını kullan.",
            statusCode: StatusCodes.Status409Conflict);

    private ProblemDetails TargetProblem() => new()
    {
        Title = "stock-target-not-found",
        Detail = "Ürün veya varyant bulunamadı.",
        Status = StatusCodes.Status404NotFound,
    };

    /// <summary>
    /// Ürünün (ve verilmişse varyantın) bu lisansa ait olduğunu doğrular.
    /// Varyantın <c>ProductId</c>'si de kontrol edilir: başka ürünün varyantına
    /// giriş yapmak sessiz veri bozulmasıdır.
    /// </summary>
    private Task<StockKeyPolicy?> ResolveTargetAsync(
        Guid licenseId, Guid productId, Guid? variantId, CancellationToken ct)
    {
        var products = _db.Products.Where(p => p.Id == productId && p.LicenseId == licenseId);
        if (variantId is not null)
            products = products.Where(p => p.Variants.Any(v => v.Id == variantId && v.LicenseId == licenseId));

        return StockKeyPolicy.ForProducts(products).SingleOrDefaultAsync(ct);
    }

    private async Task<Dictionary<StockKey, int>> ProductBalancesAsync(
        Guid licenseId, StockKeyPolicy target, CancellationToken ct)
    {
        var rows = await _balances.GetAsync(licenseId, [target.ProductId], ct);
        if (target.Axisless)
            rows = StockKeyPolicy.Fold(rows, new HashSet<Guid> { target.ProductId });
        return rows.ToDictionary(b => new StockKey(b.ProductId, b.ProductVariantId), b => b.Quantity);
    }

    private async Task<int> AcquireCountLockAsync(
        Guid licenseId,
        Guid productId,
        Guid? variantId,
        IDbContextTransaction transaction,
        CancellationToken ct)
    {
        var variantPart = variantId is null
            ? "product"
            : $"variant:{variantId.Value:N}";
        var resource = $"orderdeck:stock-count:{licenseId:N}:{productId:N}:{variantPart}";

        await using var command = _db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock
                @Resource = @resource,
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 0;
            SELECT @result;
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@resource";
        parameter.DbType = DbType.String;
        parameter.Size = 255;
        parameter.Value = resource;
        command.Parameters.Add(parameter);

        var raw = await command.ExecuteScalarAsync(ct);
        if (raw is not int lockCode)
            throw new InvalidOperationException(
                $"SQL Server stock-count lock returned an invalid value: " +
                Convert.ToString(raw, CultureInfo.InvariantCulture));
        return lockCode;
    }

    private Task<Guid?> ResolveActiveLicenseAsync(CancellationToken ct)
        => PanelLicenseScope.ResolveAsync(_db, User, ct);
}
