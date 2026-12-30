using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.Shared.Text;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Ürün kartı (Faz 1a). Kart iki eksen taşır; her eksenin <b>adı</b> ve
/// <b>rolü</b> ürüne özeldir (satıcı ekseni barkotla sabitlenir, izleyici ekseni
/// yorumdan gelir). İkisi de kapatılabilir.
///
/// Eksensiz ürün de tek bir varyant satırı taşır (iki eksen değeri de boş) —
/// böylece Faz 1b'de stok hareketi her zaman bir varyanta bağlanabilir.
/// </summary>
[ApiController]
[Route("api/panel/products")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed partial class PanelProductsController : ControllerBase
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;

    private readonly LicenseDbContext _db;
    private readonly IBroadcastMediaStorage _storage;
    private readonly BarcodeAllocator _barcodes;
    private readonly ILogger<PanelProductsController> _log;
    private readonly bool _productBarcodes;

    public PanelProductsController(
        LicenseDbContext db, IBroadcastMediaStorage storage, BarcodeAllocator barcodes,
        ILogger<PanelProductsController> log, IOptions<ProductBarcodeOptions> productBarcodes)
    {
        _db = db;
        _storage = storage;
        _barcodes = barcodes;
        _log = log;
        _productBarcodes = productBarcodes.Value.Enabled;
    }

    // DİKKAT — positional record'da doğrulama attribute'u PARAMETREYE yazılır,
    // [property:] hedefiyle DEĞİL. MVC record'un birincil kurucusunu okuyor;
    // metadata property'ye taşınırsa çalışma zamanında istisna atıyor
    // ("validation metadata must be associated with the constructor parameter").
    public sealed record UpsertRequest(
        [MaxLength(CatalogLimits.ProductName)] string Name,
        Guid? CategoryId,
        decimal DefaultPrice,
        [MaxLength(CatalogLimits.ShelfLocation)] string? ShelfLocation,
        [MaxLength(CatalogLimits.AxisName)] string? Axis1Name,
        AxisRole? Axis1Role,
        [MaxLength(CatalogLimits.AxisName)] string? Axis2Name,
        AxisRole? Axis2Role)
    {
        private readonly decimal? _cost;

        /// <summary>
        /// Ürün maliyeti. Kurucu parametresi DEĞİL, bilerek: kurucuda eksik alan ile açık <c>null</c> aynı değere
        /// düşer. JSON çözücü bu özelliği yalnız alan gövdede varsa atar; <see cref="CostSpecified"/> o anda dolar.
        /// </summary>
        public decimal? Cost
        {
            get => _cost;
            init
            {
                _cost = value;
                CostSpecified = true;
            }
        }

        /// <summary>
        /// Gövdede <c>cost</c> alanı vardı (değer <c>null</c> olsa bile). Yalnız sunucu üretir: JSON'dan okunmaz,
        /// dışarıdan atanamaz; tek yolu <see cref="Cost"/> atamasıdır.
        /// </summary>
        [JsonIgnore]
        public bool CostSpecified { get; private init; }
    }

    public sealed record VariantDto(
        Guid Id, string? Axis1Value, string? Axis2Value, string? Barcode, bool IsActive);

    /// <summary>
    /// Bir hedefin ürün barkodu (tasarım §5.1): satıcı ekseni değeri satırın ham yazımıyla, satıcı ekseni yoksa
    /// <c>null</c>; numara 10 haneli, sayaçtan. Panelin kendi kaydı (<see cref="VariantDto"/> ile masaüstünün
    /// <c>CatalogVariantDto</c>'su gibi ayrı); JSON biçimi masaüstü çekmesinin <c>CatalogProductBarcodeDto</c>'suyla
    /// aynıdır ve testlerle sabittir.
    /// </summary>
    public sealed record ProductBarcodeDto(string? SellerAxisValue, string Barcode);

    /// <param name="ProductBarcodes">
    /// Ürünün canlı hedeflerinin ürün barkodları (<see cref="ProductBarcodeRules"/>), normalize değere göre ordinal,
    /// <c>""</c> önce. Bayrak (<c>ProductBarcodes:Enabled</c>) kapalıyken <c>null</c> ve telde yok; açıkken her zaman
    /// dizi (boş olabilir). Yalnız katalog görünümünde: stok kartı (<see cref="StockProductDto"/>) taşımaz.
    /// </param>
    public sealed record ProductDto(
        Guid Id,
        Guid? CategoryId,
        string Code,
        string Name,
        decimal DefaultPrice,
        decimal? Cost,
        string? ShelfLocation,
        string? Axis1Name,
        AxisRole? Axis1Role,
        string? Axis2Name,
        AxisRole? Axis2Role,
        IReadOnlyList<PanelProductPhotoController.PhotoDto> Photos,
        bool IsArchived,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        IReadOnlyList<VariantDto> Variants,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ProductBarcodeDto>? ProductBarcodes = null);

    public sealed record ProductRowDto(
        Guid Id,
        Guid? CategoryId,
        string Code,
        string Name,
        string? ShelfLocation,
        decimal DefaultPrice,
        bool IsArchived,
        string? CoverUrl,
        int VariantCount,
        DateTimeOffset UpdatedAt,
        bool HasBroadcastCode);

    public sealed record ProductPageDto(IReadOnlyList<ProductRowDto> Items, int Total);

    /// <summary>
    /// Stok ızgarasının satırı (<c>view=stock</c>). Fiyat, maliyet, raf, kategori ve güncelleme zamanı yok; stok
    /// listesi arşivi hiç içermediği için arşiv bayrağı da yok. Kapak, satırı tanımak için kalır.
    /// </summary>
    public sealed record StockProductRowDto(
        Guid Id, string Code, string Name, string? CoverUrl, int VariantCount, bool HasBroadcastCode);

    public sealed record StockProductPageDto(IReadOnlyList<StockProductRowDto> Items, int Total);

    /// <summary>Stok kartının varyantı: barkod yok (barkod katalog verisi).</summary>
    public sealed record StockVariantDto(Guid Id, string? Axis1Value, string? Axis2Value, bool IsActive);

    /// <summary>
    /// Stok kartı (<c>view=stock</c>): sayım ve yayın kodu düzenleyicisinin ihtiyacı kadar. Fiyat, raf, kategori,
    /// fotoğraf galerisi ve maliyet yok; imzalı fotoğraf adresi de üretilmez.
    /// </summary>
    public sealed record StockProductDto(
        Guid Id, string Code, string Name, bool IsArchived,
        string? Axis1Name, AxisRole? Axis1Role, string? Axis2Name, AxisRole? Axis2Role,
        IReadOnlyList<StockVariantDto> Variants);

    /// <summary>
    /// Ürün maliyetini yalnız <c>reports</c> bölümü açık olan görür ve yazar
    /// (alış maliyeti kârın ta kendisi; ayrı maliyet kutucuğu yok). Karar
    /// rolden veya jetondan değil, bu istekte veritabanından okunan erişimden
    /// gelir: sahip her zaman görür, izni kapatılan eleman sonraki istekte
    /// göremez. Erişim okunamadıysa varsayılan kapalıdır.
    ///
    /// Maskelenen alan için AYRI bir DTO tipi bilerek yapılmadı: sözleşme ikiye
    /// bölünürse panel aynı ucun iki şeklini bilmek zorunda kalır. Tek şekli
    /// koruyup alanı <c>null</c> döndürmek hem istemciyi hem OpenAPI'yi sade
    /// tutuyor.
    /// </summary>
    private bool HidesCost => PanelAccess.Current(HttpContext)?.Allows(PanelSection.Reports) != true;

    /// <summary>
    /// Katalog ve stok ızgaralarının ortak listesi. <c>view=catalog</c> ve görünümsüz eski istek mevcut satırı,
    /// <c>view=stock</c> dar satırı alır (<see cref="PanelViewScope"/>). Stok görünümünde arşiv ve kategori seçimi
    /// yok sayılır: kapsam genişlemez, kategori kimliği de sorgulanmaz.
    /// </summary>
    [PanelAccess(PanelSection.Catalog | PanelSection.Stock)]
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] Guid? categoryId,
        [FromQuery] string? q,
        [FromQuery] bool includeArchived,
        [FromQuery] int page,
        [FromQuery] int pageSize,
        CancellationToken ct)
    {
        var rejected = PanelViewScope.Resolve(this, PanelSection.Catalog | PanelSection.Stock, out var view);
        if (rejected is not null) return rejected;

        var stockView = view == PanelSection.Stock;
        if (stockView)
        {
            includeArchived = false;
            categoryId = null;
        }

        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        var query = _db.Products.Where(p => p.LicenseId == licenseId.Value);

        if (!includeArchived)
            query = query.Where(p => !p.IsArchived);

        if (categoryId is not null)
        {
            var path = await _db.Categories
                .Where(c => c.Id == categoryId.Value && c.LicenseId == licenseId.Value)
                .Select(c => c.Path)
                .FirstOrDefaultAsync(ct);

            if (path is null)
                return Problem(title: "category-not-found",
                    detail: "Kategori bulunamadı.", statusCode: 400);

            // Alt ağaç filtresi TEK ifadede kalıyor: alt kategori id'lerini
            // istemciye çekip geri `IN (@p0, @p1, …)` olarak göndermek hem
            // fazladan bir gidiş-dönüş, hem de SQL Server'ın 2100 parametre
            // sınırına çarpma riski — derin bir ağaçta sorgu tamamen patlardı.
            query = query.Where(p => _db.Categories.Any(c =>
                c.Id == p.CategoryId
                && c.LicenseId == licenseId.Value
                && c.Path.StartsWith(path)));
        }

        // Eşleşme satış aramasıyla ortak kuraldır (ad, SK kodu, tam varyant barkodu, canlı ürün barkodu).
        if (!string.IsNullOrWhiteSpace(q))
            query = await ProductSearch.MatchAsync(_db, query, licenseId.Value, q, ct);

        var total = await query.CountAsync(ct);

        var size = pageSize <= 0 ? DefaultPageSize : Math.Min(pageSize, MaxPageSize);

        // Hesap long'da yapılıyor: int aritmetiğinde ?page=2147483647 taşıp
        // NEGATİF bir atlamaya dönüşüyordu → "OFFSET -N ROWS" → SQL hatası, 500.
        // Bozuk pageSize gibi bozuk page de reddedilmeyip KIRPILIYOR; uç nokta
        // tek bir davranışta kalsın diye 400 tercih edilmedi.
        var skip = (int)Math.Clamp(((long)page - 1) * size, 0, int.MaxValue);

        var rows = await query
            .OrderBy(p => p.Code)
            .Skip(skip)
            .Take(size)
            .Select(p => new ProductRowDto(
                p.Id, p.CategoryId, p.Code, p.Name, p.ShelfLocation, p.DefaultPrice, p.IsArchived,
                null /* CoverUrl — aşağıda doldurulacak */, p.Variants.Count, p.UpdatedAt,
                p.BroadcastCodes.Any(c => c.LicenseId == licenseId.Value)))
            .ToListAsync(ct);

        // Sayfadaki ürünlerin kapakları tek sorguda; satış aramasıyla aynı yoldan.
        var coverUrls = await ProductSearch.CoverUrlsAsync(_db, _storage, rows.Select(r => r.Id).ToList(), ct);
        var items = rows
            .Select(row => row with { CoverUrl = coverUrls.GetValueOrDefault(row.Id) })
            .ToList();

        if (stockView)
            return Ok(new StockProductPageDto(
                items.Select(r => new StockProductRowDto(
                    r.Id, r.Code, r.Name, r.CoverUrl, r.VariantCount, r.HasBroadcastCode)).ToList(),
                total));

        return Ok(new ProductPageDto(items, total));
    }

    public sealed record AxisValuesDto(string Name, IReadOnlyList<string> Values);

    private const int MaxAxisValueSuggestions = 100;

    /// <summary>
    /// Aynı lisansta bu eksen adı altında daha önce kullanılmış değerler.
    /// Eksen değerleri ürüne özel tutuluyor; bu uç olmadan her yeni üründe
    /// S/M/L/XL yeniden yazılmak zorunda.
    ///
    /// <b>Öneridir, zorlayıcı değil.</b> Eksen adı eşleşmesi tam eşitlik:
    /// harf duyarlılığı veritabanının collation'ına kalıyor (SQL Server
    /// duyarsız, PostgreSQL duyarlı olacak). Bu bilinçli — eşleşmeyen ad
    /// yalnız <i>daha az öneri</i> demek, yanlış veri demek değil. Bunun için
    /// ayrı bir normalleştirilmiş kolon açmak, kazandığından fazlasına mal
    /// olurdu.
    /// </summary>
    [PanelAccess(PanelSection.Catalog)]
    [HttpGet("axis-values")]
    public async Task<IActionResult> AxisValues(
        [FromQuery] string? name, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        var axisName = (name ?? string.Empty).Trim();
        if (axisName.Length == 0)
            return Problem(title: "missing-axis-name",
                detail: "Eksen adı gerekli.", statusCode: 400);

        var fromAxis1 = await _db.ProductVariants.AsNoTracking()
            .Where(v => v.LicenseId == licenseId
                        && v.Axis1Value != null
                        && v.Product.Axis1Name == axisName)
            .Select(v => v.Axis1Value!)
            .Distinct()
            .ToListAsync(ct);

        var fromAxis2 = await _db.ProductVariants.AsNoTracking()
            .Where(v => v.LicenseId == licenseId
                        && v.Axis2Value != null
                        && v.Product.Axis2Name == axisName)
            .Select(v => v.Axis2Value!)
            .Distinct()
            .ToListAsync(ct);

        // Son tekilleştirme bellekte: "Siyah" ile "siyah" kullanıcı için aynı
        // öneri. Ölçüt arama ile ORTAK normalleştirici, kopyası yazılmıyor.
        var values = fromAxis1.Concat(fromAxis2)
            .GroupBy(SearchNormalizer.Normalize, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(v => v, SizeOrder.Values)
            .Take(MaxAxisValueSuggestions)
            .ToList();

        return Ok(new AxisValuesDto(axisName, values));
    }

    /// <summary>
    /// Ürün ayrıntısı. <c>view=catalog</c> ve görünümsüz eski istek düzenleme kartını (<see cref="ProductDto"/>),
    /// <c>view=stock</c> yalnız stok kartını (<see cref="StockProductDto"/>) alır.
    /// </summary>
    [PanelAccess(PanelSection.Catalog | PanelSection.Stock)]
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var rejected = PanelViewScope.Resolve(this, PanelSection.Catalog | PanelSection.Stock, out var view);
        if (rejected is not null) return rejected;

        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        var product = await LoadAsync(id, licenseId.Value, ct);
        if (product is null) return NotFound();

        if (view == PanelSection.Stock) return Ok(ToStockDto(product));

        return Ok(await ToDtoAsync(product, ct));
    }

    [PanelAccess(PanelSection.Catalog)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] UpsertRequest req, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        var invalid = Validate(req);
        if (invalid is not null) return invalid;

        var categoryError = await ValidateCategoryAsync(req.CategoryId, licenseId.Value, ct);
        if (categoryError is not null) return categoryError;

        // Kod SİSTEMİN: istemci gövdesinde yok, buradan üretiliyor. Operatörün
        // yayında söylediği kod ayrı bir kavram (ProductBroadcastCode).
        var codes = await _db.Products
            .Where(p => p.LicenseId == licenseId.Value)
            .Select(p => p.Code)
            .ToListAsync(ct);
        var code = StockCodeSequence.Next(codes);

        var now = DateTimeOffset.UtcNow;
        var product = new Product
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId.Value,
            CategoryId = req.CategoryId,
            Code = code,
            Name = req.Name.Trim(),
            DefaultPrice = req.DefaultPrice,
            // Doğrulama geçtiyse ya maliyet yetkisi var ya da alan gövdede yok;
            // gönderilmeyen maliyet (req.Cost null) yeni kartta boş başlar.
            Cost = req.CostSpecified ? req.Cost : null,
            ShelfLocation = Trim(req.ShelfLocation),
            Axis1Name = Trim(req.Axis1Name),
            Axis1Role = Trim(req.Axis1Name) is null ? null : req.Axis1Role,
            Axis2Name = Trim(req.Axis2Name),
            Axis2Role = Trim(req.Axis2Name) is null ? null : req.Axis2Role,
            IsArchived = false,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
        if (!await new ProductStructureLock(_db).AcquireAsync(licenseId.Value, product.Id, ProductLockMode.Exclusive, ct))
            return CatalogWriteConflict.StructureBusy(this);

        _db.Products.Add(product);

        var conflict = await SaveProductAsync(product, now, ct);
        if (conflict is not null) return conflict;
        if (transaction is not null) await transaction.CommitAsync(ct);

        var saved = await LoadAsync(product.Id, licenseId.Value, ct);
        return CreatedAtAction(nameof(Get), new { id = product.Id }, await ToDtoAsync(saved!, ct));
    }

    [PanelAccess(PanelSection.Catalog)]
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(
        Guid id, [FromBody] UpsertRequest req, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
        if (!await new ProductStructureLock(_db).AcquireAsync(licenseId.Value, id, ProductLockMode.Exclusive, ct))
            return CatalogWriteConflict.StructureBusy(this);

        var product = await LoadAsync(id, licenseId.Value, ct);
        if (product is null) return NotFound();

        var invalid = Validate(req);
        if (invalid is not null) return invalid;

        var categoryError = await ValidateCategoryAsync(req.CategoryId, licenseId.Value, ct);
        if (categoryError is not null) return categoryError;

        var newAxis1 = Trim(req.Axis1Name);
        var newAxis2 = Trim(req.Axis2Name);

        // Rol, adı boş olan eksende null'lanır. Bu normalleştirme hem aşağıdaki
        // atamayı hem de kıyaslamayı besliyor — tek kaynaktan; ikisi ayrışırsa
        // hiçbir şeyi değiştirmeyen bir kaydetme "değişti" görünüp 409'a düşer.
        var newRole1 = newAxis1 is null ? null : req.Axis1Role;
        var newRole2 = newAxis2 is null ? null : req.Axis2Role;

        // Eksen KİMLİĞİ = (ad, rol) ikilisi; varyant değerleri eksene konumla bağlı,
        // referansla değil. Bu yüzden kural bilerek katı: dört alandan herhangi biri
        // değişirse, değerli varyant varken tümü reddedilir.
        //
        // Daha dar bir kural (yalnız takas + rol değişimi engelle, yeniden adlandırmaya
        // izin ver) BİLEREK seçilmedi: yazım düzeltme ("Renkk"→"Renk") ile anlam
        // değiştirme ("Renk"→"Beden") string olarak AYIRT EDİLEMEZ; ayırmayı deneyen
        // her kural sezgiseldir ve vaka eklendikçe çürür. Bedeli de yok — kapı yalnız
        // değerli varyant varken kapanır, kart yeni açıkken yeniden adlandırma bedava.
        var axisIdentityChanged =
            !string.Equals(product.Axis1Name, newAxis1, StringComparison.Ordinal)
            || !string.Equals(product.Axis2Name, newAxis2, StringComparison.Ordinal)
            || product.Axis1Role != newRole1
            || product.Axis2Role != newRole2;

        if (axisIdentityChanged)
        {
            var hasValued = product.Variants.Any(
                v => v.Axis1Value is not null || v.Axis2Value is not null);
            if (hasValued)
                return Problem(title: "axis-in-use",
                    detail: "Eksenin adı ya da rolü, dolu varyantlar dururken "
                          + "değiştirilemez (eksen açıp kapatmak da dahil). "
                          + "Önce varyantları silmelisin.",
                    statusCode: 409);

            // Eksen değiştirmek geçmiş bakiyelerin nasıl toplanacağını da değiştirir.
            // RemoveRange öncesinde hem ürün genelini hem eski otomatik varyantı koru.
            var hasMovements = await _db.StockMovements
                .AnyAsync(m => m.LicenseId == product.LicenseId && m.ProductId == product.Id, ct);
            if (hasMovements)
                return Problem(title: "axis-in-use-stock",
                    detail: "Bu ürünün stok hareketleri var; eksen yapısı artık "
                          + "değiştirilemez (eksen açıp kapatmak da dahil). "
                          + "Hareketler geçmiş satışların dayanağı olduğu için "
                          + "silinemez. Farklı bir eksen yapısı gerekiyorsa yeni "
                          + "bir ürün kartı açmalısın.",
                    statusCode: 409);

            // Yayın kodu varsa eksen yapısı bir daha DEĞİŞMEZ; kontrol bilerek
            // varyant sayısından bağımsız. Delik tam da varyant kalmamışken
            // açılıyordu: operatör önce tüm varyantları siler (stok hareketi
            // yoksa serbest), sonra Renk(Seller)→Model(Seller) yapar; kod satırı
            // SellerAxisValue = "Siyah" ile yerinde kalır ve yeni eksende
            // açılacak "Siyah" değerine sessizce bağlanır. Kod bir daha
            // devredilemediği için (bkz. ProductBroadcastCode XML doc) bu hata
            // geri alınamaz: yayında "ATEŞ = siyah RENK" duyan izleyicinin
            // siparişi "Siyah MODEL"e düşer.
            //
            // Yeniden adlandırmaya izin verip anlam değişimini engellemek
            // mümkün değil — gerekçesi yukarıda (Renkk→Renk ile Renk→Beden
            // string olarak ayırt edilemez). Satıcı ekseni olmayan ürüne
            // sonradan satıcı ekseni eklenmesi de aynı sorunu üretir (o
            // kodların SellerAxisValue'su null'dur); tek "kod var mı" kontrolü
            // ikisini de kapsıyor.
            //
            // Yeri, bir üstteki axis-in-use-stock kontrolüyle aynı gerekçeyle
            // burada: RemoveRange'ten ÖNCE, sahiplik doğrulandıktan SONRA.
            // LicenseId süzgecinin gerekçesi silme bekçisinde yazılı.
            //
            // Arşivleme bu kilidi MEŞRU şekilde açıyor: Archive ürünün tüm kod
            // satırlarını siliyor, dolayısıyla arşivdeki üründe eksen yapısı
            // serbestçe değiştirilebiliyor. Delik değil — yukarıdaki senaryonun
            // dayandığı "yerinde kalan kod satırı" ortada yok; ürün arşivden
            // çıkınca kodlar YENİ eksenlere göre sıfırdan veriliyor.
            if (await _db.ProductBroadcastCodes.AnyAsync(
                    x => x.LicenseId == product.LicenseId && x.ProductId == product.Id, ct))
                return Problem(title: "axis-in-use-broadcast-codes",
                    detail: "Bu ürünün yayın kodları var; eksen yapısı artık "
                          + "değiştirilemez (eksen açıp kapatmak da dahil). "
                          + "Kod bir daha devredilemediği için eski kod yeni "
                          + "eksende sessizce başka bir kırılıma bağlanırdı. "
                          + "Farklı bir eksen yapısı gerekiyorsa yeni bir ürün "
                          + "kartı açmalısın.",
                    statusCode: 409);

            _db.ProductVariants.RemoveRange(product.Variants.ToList());
            product.Variants.Clear();
        }

        var now = DateTimeOffset.UtcNow;
        product.CategoryId = req.CategoryId;
        product.Name = req.Name.Trim();
        product.DefaultPrice = req.DefaultPrice;
        // Eksik alan "dokunma", açık null "temizle" demek. Eksiği null diye okumak,
        // maliyeti göstermeyen bir formdan yalnız adı düzelten kaydetmede gerçek
        // maliyeti sessizce silerdi. Yetkisiz gönderim Validate'te 403 aldı;
        // HidesCost burada ikinci kilit.
        if (req.CostSpecified && !HidesCost)
            product.Cost = req.Cost;
        product.ShelfLocation = Trim(req.ShelfLocation);
        product.Axis1Name = newAxis1;
        product.Axis1Role = newRole1;
        product.Axis2Name = newAxis2;
        product.Axis2Role = newRole2;
        product.UpdatedAt = now;

        var conflict = await SaveProductAsync(product, now, ct);
        if (conflict is not null) return conflict;
        if (transaction is not null) await transaction.CommitAsync(ct);

        return Ok(await ToDtoAsync(product, ct));
    }

    private async Task<IActionResult?> SaveProductAsync(
        Product product, DateTimeOffset now, CancellationToken ct)
    {
        // Yeni eksensiz kartta veya eksen kapatılınca bir kez ayır. Var olan
        // varyantın barkodu ve sayaç sıradan bir düzenlemede değişmez.
        var needsVariant = product.Axis1Name is null && product.Variants.Count == 0;
        // Satıcı ekseni olmayan ürünün '' hedefi (tasarım §5.3): satırı yoksa bu
        // kayıtta numara alır, yayın kodunu beklemez (yeni kart, satıcı eksenini
        // kapatan güncelleme). Satırı olan kartta sıradan güncelleme ayırmaz; eksen
        // değişmeden eksik satır ancak özellikten önce açılmış kartta olur.
        var needsTarget = product.SellerAxis == 0
            && !await _db.ProductTargetBarcodes.AnyAsync(
                t => t.ProductId == product.Id && t.SellerAxisName == "", ct);
        if (needsVariant || needsTarget)
        {
            // Yeni ürün ucuyla ortak yardımcı: istek başına tek ayırma. Otomatik
            // satırın numarası önce, ürün barkodu ayırmanın sonunda; eksensiz kartın
            // otomatik varyant numarası ürün barkodu yapılmaz, iki ayrı numaradır.
            var numbers = await NewProductNumbers.AllocateAsync(
                _barcodes, product.LicenseId, needsVariant ? 1 : 0, needsTarget, ct);
            if (needsVariant)
            {
                var created = BuildAutoVariant(product, now, numbers.VariantBarcodes[0]);
                // Önce navigasyona, sonra DbSet'e: EF'in fixup'ı koleksiyonda zaten varsa
                // bir daha eklemez. Ters sırada aynı satır listeye İKİ kez giriyor ve
                // yanıt DTO'su varyantı çift gösteriyordu (DB'de tek satır vardı).
                product.Variants.Add(created);
                _db.ProductVariants.Add(created);
            }

            if (needsTarget)
                _db.ProductTargetBarcodes.Add(
                    ProductBarcodeRules.NewRow(product, null, numbers.ProductBarcode!, now));
        }

        try
        {
            // Sayaç, varyant, hedef satırı ve kart aynı işlemde yazılır.
            await _db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateException ex) when (CatalogWriteConflict.ProductCode(ex))
        {
            return Problem(title: "code-race",
                detail: "Ürün kodu üretilirken çakışma oldu. Lütfen tekrar kaydet.",
                statusCode: 409);
        }
        catch (DbUpdateException ex) when ((needsVariant || needsTarget) &&
            (CatalogWriteConflict.Counter(ex) || CatalogWriteConflict.Barcode(ex)
             || CatalogWriteConflict.ProductBarcode(ex)))
        {
            return CatalogWriteConflict.CounterBusy(this);
        }
    }

    [PanelAccess(PanelSection.Catalog)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
        if (!await new ProductStructureLock(_db).AcquireAsync(licenseId.Value, id, ProductLockMode.Exclusive, ct))
            return CatalogWriteConflict.StructureBusy(this);

        var product = await LoadAsync(id, licenseId.Value, ct);
        if (product is null) return NotFound();

        // Restrict FK zaten silmeyi engelliyor; buradaki kontrol kullanıcıya
        // 500 yerine Türkçe bir açıklama vermek için. Defteri olan ürün
        // silinemez — silinseydi geçmiş satışların dayanağı kaybolurdu.
        //
        // Kontrolün yeri kasıtlı: sahiplik doğrulandıktan SONRA. Önce olsaydı
        // başka lisansın ürününde hareket olup olmadığı 409/404 farkından
        // sızardı.
        var hasMovements = await _db.StockMovements
            .AnyAsync(m => m.LicenseId == licenseId.Value && m.ProductId == id, ct);
        if (hasMovements)
            return Problem(title: "product-has-stock-movements",
                detail: "Bu ürünün stok hareketleri var; silinemez. Arşivleyebilirsiniz.",
                statusCode: 409);

        // Yayın kodu için AYRI bir bekçi bilerek YOK — eskiden vardı, kaldırıldı.
        // Kod satırları ürünle birlikte gidiyor ve kod serbest kalıyor.
        //
        // Bu, "yayın kodu asla serbest kalmaz" aksiyomunun bilinçli gevşetilmesi
        // ve güvenliği bir üstteki bekçiden geliyor: buraya gelen ürünün HİÇ
        // stok hareketi yok, hareketler OrderId taşıdığı için (StockLedgerWriter)
        // hiç siparişi de yok. Yani serbest kalan kodla geçmişte tek bir satış
        // bile yapılmamış; kodu yarın başka bir ürüne vermek hiçbir geçmiş
        // kaydın anlamını değiştirmez.
        //
        // Kodu OLAN ama hareketi olan ürünün çıkış kapısı arşivleme (Archive):
        // orada kodlar siliniyor, ürün kartı duruyor.
        // Ayrıntı: docs/superpowers/plans/2026-08-15-urun-arsivleme-yayin-kodu.md

        // Galeri fotoğraflarının anahtarlarını DB commit öncesinde toplayıyoruz
        // — commit sonrası satırlar gider, anahtara erişemeyiz.
        var galleryKeys = await _db.ProductPhotos
            .Where(p => p.ProductId == product.Id)
            .Select(p => p.ObjectKey)
            .ToListAsync(ct);

        // Kod satırları AÇIKÇA siliniyor, cascade'e bırakılmıyor. FK zaten
        // Cascade (LicenseDbContext: ProductBroadcastCode → Product) ama o
        // cascade sağlayıcıya bağlı: EF InMemory referans bütünlüğü zorlamıyor
        // ve satırlar ortada kalıyor. Aynı gerekçeyle bir alt satırdaki varyant
        // silmesi de açık — depo kuralı: silinmesi anlamlı olan satır elle
        // silinir, çünkü "silindi" varsayımı testte de üretimde de aynı
        // davranmalı.
        var codes = await _db.ProductBroadcastCodes
            .Where(x => x.LicenseId == product.LicenseId && x.ProductId == product.Id)
            .ToListAsync(ct);
        _db.ProductBroadcastCodes.RemoveRange(codes);

        // Ürün barkodu satırları da aynı gerekçeyle açıkça siliniyor (FK yine
        // Cascade). Ürün silme satırları silen TEK yol; numara bir daha verilmez.
        var targetBarcodes = await _db.ProductTargetBarcodes
            .Where(x => x.LicenseId == product.LicenseId && x.ProductId == product.Id)
            .ToListAsync(ct);
        _db.ProductTargetBarcodes.RemoveRange(targetBarcodes);

        _db.ProductVariants.RemoveRange(product.Variants);
        _db.Products.Remove(product);
        await _db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);

        // Sıra kasıtlı: ÖNCE DB commit, SONRA R2 silme. Tersi olsaydı commit
        // başarısız olduğunda hâlâ duran ürünün fotoğrafı silinmiş olurdu —
        // yani kurtarılamaz veri kaybı. Bu sırayla en kötü hâl, ikisi arasında
        // süreç ölürse kovada kalan bir yetim nesne; onu da gecelik
        // ProductPhotoOrphanCleanupJob süpürüyor.
        //
        // Bu inline silme tek başına YETMEZ: DB'ye hiç yazılmamış anahtarlar
        // (presigned yükleme yapılıp Attach edilmeyen dosyalar) ve lisans
        // cascade'iyle giden ürünler buradan geçmez. Kovayı listeleyen
        // mutabakat işi o yüzden var.
        foreach (var key in galleryKeys)
            await _storage.DeleteAsync(key, ct);

        return NoContent();
    }

    /// <summary>
    /// Ürünü arşive alır ve <b>yayın kodlarını siler</b>.
    ///
    /// <para>Dayandığı kural: <i>yayın kodu olan ürün = yayında satılabilen
    /// ürün.</i> Arşivdeki ürün yayında satılamaz — bu bugün de yapısal olarak
    /// doğru: WPF çekme ucu arşivlileri süzüyor
    /// (<see cref="Licenses.LicensesWpfCatalogPullController"/>) ve WPF
    /// replikası her turda tam anlık görüntüyle DEĞİŞTİRİLİYOR
    /// (CatalogSyncService <c>Replace</c>), yani arşivlenen ürün bir sonraki
    /// turda WPF'ten de düşüyor. Satılamayan ürünün koda ihtiyacı olmadığı
    /// için kodlar burada bırakılmıyor, siliniyor.</para>
    ///
    /// <para>Bunun bedeli kabul edildi: kod serbest kalır ve ileride başka bir
    /// ürüne verilebilir. Teorik zarar (eski yayın kaydından gelen yorumun yeni
    /// ürüne düşmesi) iş modelinde karşılığı olmayan bir senaryo — mezat
    /// yayınları canlı izlenip canlı satılıyor. Emekli kod geçmişinin
    /// kaybolması da bilerek kabul edildi.</para>
    ///
    /// <para>Ters yön (<see cref="Unarchive"/>) ürünü <b>kodsuz</b> geri
    /// getirir; yeni kod istemek panelin işi.</para>
    /// </summary>
    [PanelAccess(PanelSection.Catalog)]
    [HttpPost("{id:guid}/archive")]
    public async Task<IActionResult> Archive(Guid id, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
        if (!await new ProductStructureLock(_db).AcquireAsync(licenseId.Value, id, ProductLockMode.Exclusive, ct))
            return CatalogWriteConflict.StructureBusy(this);

        var product = await LoadAsync(id, licenseId.Value, ct);
        if (product is null) return NotFound();

        // Zaten arşivliyse iş yok — uç bilerek idempotent.
        if (product.IsArchived) return Ok(await ToDtoAsync(product, ct));

        // Burada "yayın sürerken arşivleme yok" diye bir bekçi ARANMASIN:
        // 2026-08-15'te bilerek kaldırıldı (önce vardı, `EndedAt == null` bir
        // StreamSession görünce 409 dönüyordu).
        //
        // Sebep: sunucudaki StreamSessions pasif bir replika ve senkron outbox
        // — WPF bir oturumu ömrü boyunca yalnız İKİ kez push ediyor (açılış ve
        // kapanış, bkz. SessionRepository.GetUnsynced), heartbeat yok. Kapanış
        // push'u bir kez kaçarsa (çökme, makine değişimi, yeniden kurulum)
        // oturum sunucuda sonsuza kadar "açık" kalıyor ve o lisansta arşivleme
        // kalıcı olarak kilitleniyor; operatörün panelden çıkışı yok. Bu
        // varsayımsal değil: 13 Ağustos'ta kapanmayan bir oturum yüzünden
        // arşivleme kilitlendi, ancak DB'ye elle yazarak açıldı.
        //
        // "UpdatedAt bayatsa yok say" da çare değil: heartbeat olmadığı için
        // UpdatedAt gerçek bir 3,5 saatlik yayında da başlangıçta donuyor;
        // hayaleti temizleyecek kadar kısa her pencere gerçek yayını da
        // öldürür.
        //
        // Kaybedilen şey yalnızca bir kullanıcı hatası kalkanıydı; DOĞRULUK
        // bariyeri değil. Gerçek bariyer çekme ucundaki arşiv süzgeci
        // (LicensesWpfCatalogPullController) — arşivlenen ürün bir sonraki
        // turda WPF replikasından da düşüyor. Yayın ortasında yanlışlıkla
        // arşivlemeye karşı uyarı artık panelin onay kutusunda.

        // Güncel + emekli, ürünün TÜM kod satırları. LicenseId süzgeci kiracı
        // güvenliği için gereksiz (ürün sahiplik kontrolünden geçti) ama depo
        // kuralı: yayın kodu sorguları istisnasız kiracıyla süzülüyor.
        var codes = await _db.ProductBroadcastCodes
            .Where(x => x.LicenseId == product.LicenseId && x.ProductId == product.Id)
            .ToListAsync(ct);
        _db.ProductBroadcastCodes.RemoveRange(codes);

        var now = DateTimeOffset.UtcNow;
        product.IsArchived = true;
        product.ArchivedAt = now;
        // UpdatedAt şart: hem panel listesi hem WPF çekmesi bu kolonun
        // indeksinden besleniyor, dokunulmazsa arşivleme sıralamada görünmez.
        product.UpdatedAt = now;

        await _db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);

        return Ok(await ToDtoAsync(product, ct));
    }

    /// <summary>
    /// Ürünü arşivden çıkarır. Kodlar geri GELMEZ — arşive girerken silindiler.
    /// Ürün kodsuz döner; yeni kod istemek panelin işi (uç, kodları gövdede
    /// zorunlu tutmuyor: operatörü tek hamlede bütün varyantların kodunu
    /// doldurmaya mahkûm ederdi). Kodsuz ürün sunucuda hiçbir şeyi bozmaz,
    /// yalnızca yayında eşleşmez.
    /// </summary>
    [PanelAccess(PanelSection.Catalog)]
    [HttpPost("{id:guid}/unarchive")]
    public async Task<IActionResult> Unarchive(Guid id, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
        if (!await new ProductStructureLock(_db).AcquireAsync(licenseId.Value, id, ProductLockMode.Exclusive, ct))
            return CatalogWriteConflict.StructureBusy(this);

        var product = await LoadAsync(id, licenseId.Value, ct);
        if (product is null) return NotFound();

        if (!product.IsArchived) return Ok(await ToDtoAsync(product, ct));

        var now = DateTimeOffset.UtcNow;
        product.IsArchived = false;
        product.ArchivedAt = null;
        product.UpdatedAt = now;

        await _db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);

        return Ok(await ToDtoAsync(product, ct));
    }

    private IActionResult? Validate(UpsertRequest req)
    {
        // Slug bilerek "section-forbidden"dan ayrı: o "bu uç tamamen kapalı"
        // demek, bu ise "uç açık ama şu alan yasak". Panel ikisini ayrı ele
        // alabilmeli (biri sayfayı gizler, öbürü tek girdiyi). Alanın VARLIĞI
        // yeter (açık null da silme isteğidir) ve kontrol fiyat denetiminden
        // önce: negatif maliyet bile yetkisize 400 değil 403 döner.
        if (HidesCost && req.CostSpecified)
            return Problem(title: "cost-forbidden",
                detail: "Ürün maliyetini yalnız Raporlar yetkisi olan görebilir ve değiştirebilir.",
                statusCode: 403);

        if (string.IsNullOrWhiteSpace(req.Name))
            return Problem(title: "missing-name",
                detail: "Ürün adı boş olamaz.", statusCode: 400);

        if (req.DefaultPrice < 0 || req.Cost < 0)
            return Problem(title: "invalid-price",
                detail: "Fiyat ve maliyet negatif olamaz.", statusCode: 400);

        var axis1 = Trim(req.Axis1Name);
        var axis2 = Trim(req.Axis2Name);

        if (axis1 is null && axis2 is not null)
            return Problem(title: "axis-order",
                detail: "İkinci eksen için önce birinci ekseni tanımlamalısın.", statusCode: 400);

        if ((axis1 is not null && req.Axis1Role is null)
            || (axis2 is not null && req.Axis2Role is null))
            return Problem(title: "missing-axis-role",
                detail: "Her eksenin rolü seçilmeli (satıcı ya da izleyici).", statusCode: 400);

        if (axis1 is not null && axis2 is not null && req.Axis1Role == req.Axis2Role)
            return Problem(title: "duplicate-axis-role",
                detail: "İki eksene aynı rol verilemez.", statusCode: 400);

        return null;
    }

    private async Task<IActionResult?> ValidateCategoryAsync(
        Guid? categoryId, Guid licenseId, CancellationToken ct)
    {
        if (categoryId is null) return null;

        return await CategoryExistsAsync(categoryId.Value, licenseId, ct)
            ? null
            : Problem(title: "category-not-found", detail: "Kategori bulunamadı.", statusCode: 400);
    }

    /// <summary>
    /// Kategori bu lisansta var mı. Sorgu eski uçlarla yeni ürün ucunda ortak; metni
    /// her uç kendi kurar (eski uçlarda bugünkü "Kategori bulunamadı.").
    /// </summary>
    private Task<bool> CategoryExistsAsync(Guid categoryId, Guid licenseId, CancellationToken ct)
        => _db.Categories.AnyAsync(c => c.Id == categoryId && c.LicenseId == licenseId, ct);

    private static ProductVariant BuildAutoVariant(
        Product product, DateTimeOffset now, string barcode) => new()
    {
        Id = Guid.NewGuid(),
        LicenseId = product.LicenseId,
        ProductId = product.Id,
        Barcode = barcode,
        // Eksen değeri yok; Axis*ValueNorm boş dize kalır ve UNIQUE indeks
        // ürün başına tek otomatik satıra izin verir.
        IsActive = true,
        CreatedAt = now,
        UpdatedAt = now,
    };

    private Task<Product?> LoadAsync(Guid id, Guid licenseId, CancellationToken ct)
        => _db.Products
            .Include(p => p.Variants)
            .FirstOrDefaultAsync(p => p.Id == id && p.LicenseId == licenseId, ct);

    private static string? Trim(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// <see cref="ProductDto"/> YALNIZ burada kuruluyor; maliyet maskesi de o
    /// yüzden burada. Çağrı yerine (Get/Create/Update) yazılan bir maske, yarın
    /// eklenen dördüncü çağrıda unutulurdu — kural atlanamayacağı tek noktada.
    /// Metot bu yüzden static değil: erişim istekten (<see cref="HidesCost"/>) okunuyor.
    /// Get, Create, Update ve arşiv/geri açma (erken dönüşler dahil) hep buradan geçer.
    ///
    /// <para><see cref="ProductDto.ProductBarcodes"/> da YALNIZ burada kurulur (tasarım §5.6): Get, Create, Update,
    /// Archive, Unarchive ve tek ekran ucunun 201/200'ü buradan geçer; bayrağın ve canlı satır kuralının
    /// atlanabileceği ikinci bir yer yok. Bayrak kapalıyken alan <c>null</c>, telde hiç yok. Açıkken ürünün satırları
    /// izlemesiz okunur ve canlı süzgeç bellekte uygulanır (<see cref="ProductBarcodeRules.Live(Product, IEnumerable{ProductTargetBarcode})"/>):
    /// hedef anahtarının iki sütunu BIN2 ve SQL'de hiçbir sütunla karşılaştırılmıyor. Uyuyan ve yetim satırlar düşer;
    /// liste boş olabilir. Stok kartı (<see cref="ToStockDto"/>) numara taşımaz.</para>
    /// </summary>
    private async Task<ProductDto> ToDtoAsync(Product p, CancellationToken ct)
    {
        var photos = await _db.ProductPhotos.AsNoTracking()
            .Where(x => x.ProductId == p.Id)
            .OrderBy(x => x.SortOrder)
            .ToListAsync(ct);

        var photoDtos = new List<PanelProductPhotoController.PhotoDto>(photos.Count);
        foreach (var photo in photos)
            photoDtos.Add(new PanelProductPhotoController.PhotoDto(
                photo.Id, photo.ObjectKey, photo.ContentType, photo.SizeBytes,
                photo.Width, photo.Height, photo.SortOrder,
                await _storage.CreateDownloadUrlAsync(photo.ObjectKey, ct)));

        List<ProductBarcodeDto>? barcodes = null;
        if (_productBarcodes)
        {
            var rows = await _db.ProductTargetBarcodes.AsNoTracking()
                .Where(t => t.ProductId == p.Id)
                .ToListAsync(ct);
            barcodes = ProductBarcodeRules.Live(p, rows)
                .Select(t => new ProductBarcodeDto(t.SellerAxisValue, t.Barcode))
                .ToList();
        }

        return new ProductDto(
            p.Id, p.CategoryId, p.Code, p.Name, p.DefaultPrice,
            HidesCost ? null : p.Cost,
            p.ShelfLocation,
            p.Axis1Name, p.Axis1Role, p.Axis2Name, p.Axis2Role,
            photoDtos, p.IsArchived, p.CreatedAt, p.UpdatedAt,
            // Sıra SizeOrder'ın tek kuralı: küçükten büyüğe — harf merdiveni (S, M,
            // L, XL …), sonra sayılar değerine göre, sonra öbür adlar normalize
            // yazıyla ("Kırmızı" ile "kirmizi" aynı yere düşüyor); önce 1. eksen,
            // sonra 2. eksen, eşitlikte kimlik. Stok kartı, masaüstü çekmesi ve
            // öneri çipleri aynı karşılaştırıcıyı kullanıyor: bedenler her ekranda
            // aynı sırada durur.
            //
            // Burada collation riski YOK: p.Variants bir List ve Include ile zaten
            // belleğe yüklendi, bu sıralama LINQ-to-Objects — SQL'e hiç çevrilmiyor.
            // SizeOrder kültürden de bağımsız (sayı invariant okunur, yazı ordinal
            // karşılaştırılır); sunucunun kültürü değişince sıra değişmez.
            // Collation'a karşı asıl önlem WPF çekme ucunda
            // (LicensesWpfCatalogPullController) — sırayı istemci orada devralıyor.
            OrderedVariants(p)
                .Select(v => new VariantDto(
                    v.Id, v.Axis1Value, v.Axis2Value, v.Barcode, v.IsActive))
                .ToList(),
            ProductBarcodes: barcodes);
    }

    /// <summary>
    /// <see cref="StockProductDto"/> yalnız burada kurulur. Fotoğraf okunmaz ve imzalanmaz; barkod, fiyat, raf,
    /// kategori ve maliyet bu tipe hiç girmez — alan eklemek tipi değiştirmeyi gerektirir.
    /// </summary>
    private static StockProductDto ToStockDto(Product p) => new(
        p.Id, p.Code, p.Name, p.IsArchived,
        p.Axis1Name, p.Axis1Role, p.Axis2Name, p.Axis2Role,
        OrderedVariants(p)
            .Select(v => new StockVariantDto(v.Id, v.Axis1Value, v.Axis2Value, v.IsActive))
            .ToList());

    private static IEnumerable<ProductVariant> OrderedVariants(Product p)
        => SizeOrder.Sort(p.Variants, v => v.Axis1Value, v => v.Axis2Value, v => v.Id);

    private Task<Guid?> ResolveActiveLicenseAsync(CancellationToken ct)
        => PanelLicenseScope.ResolveAsync(_db, User, ct);
}
