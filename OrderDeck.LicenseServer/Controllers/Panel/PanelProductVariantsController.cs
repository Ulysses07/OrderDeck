using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.Shared.Text;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Ürün varyantları (Faz 1a). Varyantın <b>kodu yoktur</b>: kimliği
/// <c>Id</c>, kullanıcıya görünen adı eksen değerleridir ("Siyah · M").
/// Yayında söylenen kod ürün + satıcı ekseni seviyesinde ve ayrı bir
/// kaynakta (<see cref="ProductBroadcastCode"/>) yaşıyor.
///
/// Benzersizlik normalize eksen değerlerinde
/// (<c>Axis1ValueNorm</c>, <c>Axis2ValueNorm</c>) — türetilmiş kısaltmalarda
/// değil. Barkod yükü varyant YARATILIRKEN atanır (basım anında değil): boş
/// gönderilirse sunucu lisans sayacından doldurur, benzersizliği
/// (LicenseId, Barcode) indeksi korur.
/// </summary>
[ApiController]
[Route("api/panel/products/{productId:guid}/variants")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelProductVariantsController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly BarcodeAllocator _barcodes;
    private readonly ILogger<PanelProductVariantsController> _log;

    public PanelProductVariantsController(
        LicenseDbContext db, BarcodeAllocator barcodes, ILogger<PanelProductVariantsController> log)
    {
        _db = db;
        _barcodes = barcodes;
        _log = log;
    }

    // Doğrulama attribute'ları positional record'un PARAMETRESİNE yazılıyor;
    // deponun kalıbı bu. [property:] hedefiyle ne olacağını denemedik —
    // kalıptan sapmamak için parametre üstünde duruyorlar.
    public sealed record VariantRequest(
        [MaxLength(CatalogLimits.AxisValue)] string? Axis1Value,
        [MaxLength(CatalogLimits.AxisValue)] string? Axis2Value,
        bool IsActive,
        [MaxLength(CatalogLimits.Barcode)] string? Barcode = null);

    [PanelAccess(PanelSection.Catalog)]
    [HttpPost]
    public async Task<IActionResult> Create(
        Guid productId, [FromBody] VariantRequest req, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
        if (!await new ProductStructureLock(_db).AcquireAsync(licenseId.Value, productId, ProductLockMode.Exclusive, ct))
            return CatalogWriteConflict.StructureBusy(this);

        var product = await LoadProductAsync(productId, licenseId.Value, ct);
        if (product is null) return NotFound();

        var built = BuildSegments(product, req, out var error);
        if (error is not null) return error;

        var conflict = await VariantValuesTakenAsync(product.Id, built, excludeId: null, ct);
        if (conflict is not null) return conflict;

        // Elle yazılan değer 10 haneli saf sayıysa sayaç satırı da bu kayıtta
        // yazılır (tasarım §5.13): ürün barkoduyla yarışı tek indeks görmez, aynı
        // anda koşan bir ayırmayla sayaçta çakışır. Dokunuş yineleme
        // denetiminden ÖNCE: sayaç satırı sonra okunsaydı arada kaydedilen bir
        // ayırmayı ne denetim ne kayıt görürdü (BarcodeAllocator sınıf notu).
        var manual = Trim(req.Barcode);
        var touched = manual is not null && BarcodeAllocator.IsCounterFormat(manual);
        if (touched) await _barcodes.TouchAsync(product.LicenseId, ct);

        if (manual is not null
            && await CheckManualBarcodeAsync(product.LicenseId, manual, ct) is { } invalid)
            return invalid;

        // Yeni satıcı değerinin hedefi satırsızsa numarasını bu istekte alır.
        var missing = await MissingSellerTargetsAsync(product, [built], ct);

        // İstek başına TEK ayırma (tasarım §5.3): boş barkodun numarası önce,
        // hedef numaraları sonra. Elle yazılan değer ayrılmış sayılır; hedef
        // numarası onu atlar, iki tabloda aynı numara doğmaz.
        var automatic = manual is null;
        var auto = automatic ? 1 : 0;
        var allocated = auto + missing.Count;
        IReadOnlyList<string> numbers = allocated == 0
            ? []
            : await _barcodes.AllocateAsync(
                product.LicenseId, allocated, manual is null ? [] : [manual], ct);
        var barcode = manual ?? numbers[0];

        var barcodeConflict = await BarcodeTakenAsync(
            product.LicenseId, barcode, excludeId: null, ct, automatic);
        if (barcodeConflict is not null) return barcodeConflict;

        var now = DateTimeOffset.UtcNow;
        var variant = new ProductVariant
        {
            Id = Guid.NewGuid(),
            LicenseId = product.LicenseId,
            ProductId = product.Id,
            Axis1Value = built.Axis1Value,
            Axis2Value = built.Axis2Value,
            Barcode = barcode,
            IsActive = req.IsActive,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _db.ProductVariants.Add(variant);
        for (var i = 0; i < missing.Count; i++)
            _db.ProductTargetBarcodes.Add(
                ProductBarcodeRules.NewRow(product, missing[i], numbers[auto + i], now));
        product.UpdatedAt = now;

        try
        {
            // Sayaç, beden, hedef satırları ve kart aynı işlemde yazılır.
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when ((allocated > 0 || touched)
            && (CatalogWriteConflict.Counter(ex) || CatalogWriteConflict.ProductBarcode(ex)))
        {
            return CounterBusy(ex);
        }
        catch (DbUpdateException ex) when (CatalogWriteConflict.Variant(ex))
        {
            var raced = await VariantValuesTakenAsync(product.Id, built, excludeId: null, ct);
            if (raced is not null) return raced;
            var racedBarcode = await BarcodeTakenAsync(
                product.LicenseId, barcode, excludeId: null, ct, automatic);
            if (racedBarcode is not null) return racedBarcode;
            throw;
        }

        if (transaction is not null) await transaction.CommitAsync(ct);
        return Created(
            $"/api/panel/products/{product.Id}/variants/{variant.Id}", ToDto(variant));
    }

    public sealed record BulkRequest(List<VariantRequest> Items);
    public sealed record BulkResultDto(
        IReadOnlyList<PanelProductsController.VariantDto> Variants);

    /// <summary>
    /// Varyant üreteci 12–20 satır birden çıkarıyor. Bunları tek tek POST etmek,
    /// ortada bir hata olursa <b>yarım kurulmuş ürün</b> bırakır; kullanıcı
    /// tekrar denediğinde ilk yazılanlar çakışır ve o noktadan sonrası elle
    /// temizlik olur. Bu uç ya hepsini yazar ya hiçbirini.
    ///
    /// <b>Atomikliği nasıl sağlıyor:</b> açık bir <c>BeginTransaction</c> YOK.
    /// Bütün doğrulama ve çakışma kontrolü hiçbir şey yazmadan önce bitiyor,
    /// sonra tek bir <c>SaveChangesAsync</c> çağrılıyor — EF onu zaten tek
    /// işlemde gönderiyor. Açık işlem açmak testleri de bozardı: EF InMemory
    /// işlem desteklemiyor, <c>BeginTransaction</c> orada uyarı/istisna üretir.
    /// </summary>
    [PanelAccess(PanelSection.Catalog)]
    [HttpPost("bulk")]
    public async Task<IActionResult> CreateBulk(
        Guid productId, [FromBody] BulkRequest req, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
        if (!await new ProductStructureLock(_db).AcquireAsync(licenseId.Value, productId, ProductLockMode.Exclusive, ct))
            return CatalogWriteConflict.StructureBusy(this);

        var product = await LoadProductAsync(productId, licenseId.Value, ct);
        if (product is null) return NotFound();

        var items = req.Items ?? [];
        if (items.Count == 0)
            return Problem(title: "empty-batch",
                detail: "Yazılacak varyant yok.", statusCode: 400);
        if (items.Count > CatalogLimits.MaxBulkVariants)
            return Problem(title: "batch-too-large",
                detail: $"Tek seferde en çok {CatalogLimits.MaxBulkVariants} varyant "
                      + "yazılabilir.", statusCode: 400);

        // 1) Hepsini doğrula. Tek satır bile geçmezse hiçbir şey yazılmaz.
        var built = new List<Segments>(items.Count);
        foreach (var item in items)
        {
            var segments = BuildSegments(product, item, out var error);
            if (error is not null) return error;
            built.Add(segments);
        }

        // 2) Parti İÇİ tekrar. Veritabanına sormadan yakalanır: üreteç aynı
        //    kombinasyonu iki kez üretmiş ya da iki farklı yazım aynı değere
        //    normalize olmuş olabilir ("Siyah" / "siyah"). Bu kontrol olmasaydı
        //    hata ancak benzersiz indeksten dönerdi — yani prod'da 500 olarak.
        //    Tarama kuralı yeni ürün ucuyla ortak (VariantValues); metin burada kalır.
        if (VariantValues.FirstDuplicate(
                built.Select(b => (b.Axis1ValueNorm, b.Axis2ValueNorm)).ToList()) is { } dup)
            return Problem(title: "duplicate-in-batch",
                detail: $"'{Describe(built[dup.Second].Axis1Value, built[dup.Second].Axis2Value)}' "
                      + "listede birden fazla kez var.",
                statusCode: 409);

        // 3) Var olanlarla çakışma — tekil uçla aynı kural, aynı metot.
        foreach (var segments in built)
        {
            var conflict = await VariantValuesTakenAsync(product.Id, segments, null, ct);
            if (conflict is not null) return conflict;
        }

        // 4) Elle yazılmış barkodların HEPSİ, ayırmadan ÖNCE doğrulanır.
        //    Sıra keyfî değil: geçersiz bir satır yüzünden buradan dönülürse
        //    sayaç hiç ilerletilmemiş olur. (Erken dönüşte SaveChanges
        //    çalışmadığı için ilerlemiş sayaç zaten diske yazılmazdı — ama o
        //    güvence isteğin şekline bağlı bir tesadüf; ayırmayı doğrulamanın
        //    ARDINA almak "istek başına tam bir ayırma" kuralını yapısal kılar.)
        //
        //    Elle değerlerden biri 10 haneli saf sayıysa sayaç satırı da bu
        //    kayıtta yazılır (gerekçe Create'te). Dokunuş denetimlerden ÖNCE ve
        //    yalnız bellekte: erken dönüşte hiçbir şey yazılmaz.
        var touched = items.Any(
            item => Trim(item.Barcode) is { } typed && BarcodeAllocator.IsCounterFormat(typed));
        if (touched) await _barcodes.TouchAsync(product.LicenseId, ct);

        var explicitCodes = new string?[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            // Null bir yuva aşağıda "boş, ayırma gerekiyor" demek.
            var manual = Trim(items[i].Barcode);
            if (manual is null) continue;

            if (await CheckManualBarcodeAsync(product.LicenseId, manual, ct) is { } invalid)
                return invalid;
            explicitCodes[i] = manual;
        }

        // Satırı olmayan yeni satıcı değerleri, partideki ilk yazımlarıyla.
        var missing = await MissingSellerTargetsAsync(product, built, ct);

        // Tek ayırma çağrısı: ayırıcı yalnız KAYDEDİLMİŞ satırları görüyor,
        // parti içinde ikinci kez çağırmak aynı numaraları verirdi. Beden ve
        // hedef numaraları birlikte; elle yazılan değerler ayrılmış sayılır.
        var autoCount = explicitCodes.Count(c => c is null);
        var allocated = autoCount + missing.Count;
        var pool = new Queue<string>(
            await _barcodes.AllocateAsync(
                product.LicenseId, allocated, explicitCodes.OfType<string>().ToList(), ct));

        // Konum eşlemesi korunuyor: barcodes[i] ↔ items[i] ↔ built[i]. Aşağıdaki
        // Select((segments, i) => …) bu hizaya güveniyor; listenin uzunluğu ve
        // sırası items ile birebir aynı kalmalı. Kuyruk önce boş bedenlere,
        // kalanı sırayla hedeflere.
        var barcodes = new List<string>(items.Count);
        for (var i = 0; i < items.Count; i++)
            barcodes.Add(explicitCodes[i] ?? pool.Dequeue());

        // Parti içi tekrar — eksen değerlerindekiyle aynı gerekçe: benzersiz
        // indeksten dönen hata prod'da 500 olurdu.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var code in barcodes)
            if (!seen.Add(code))
                return Problem(title: "duplicate-barcode-in-batch",
                    detail: $"'{code}' barkodu listede birden fazla kez var.",
                    statusCode: 409);

        // Karışık partide çakışan numaranın kaynağını satırın konumu belirler.
        async Task<IActionResult?> FindBarcodeConflictAsync()
        {
            for (var i = 0; i < barcodes.Count; i++)
            {
                var conflict = await BarcodeTakenAsync(
                    product.LicenseId, barcodes[i], excludeId: null, ct, automatic: explicitCodes[i] is null);
                if (conflict is not null) return conflict;
            }
            return null;
        }

        var barcodeConflict = await FindBarcodeConflictAsync();
        if (barcodeConflict is not null) return barcodeConflict;

        var now = DateTimeOffset.UtcNow;
        var variants = built.Select((segments, i) => new ProductVariant
        {
            Id = Guid.NewGuid(),
            LicenseId = product.LicenseId,
            ProductId = product.Id,
            Axis1Value = segments.Axis1Value,
            Axis2Value = segments.Axis2Value,
            Barcode = barcodes[i],
            IsActive = items[i].IsActive,
            CreatedAt = now,
            UpdatedAt = now,
        }).ToList();

        _db.ProductVariants.AddRange(variants);
        foreach (var value in missing)
            _db.ProductTargetBarcodes.Add(
                ProductBarcodeRules.NewRow(product, value, pool.Dequeue(), now));
        product.UpdatedAt = now;

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when ((allocated > 0 || touched)
            && (CatalogWriteConflict.Counter(ex) || CatalogWriteConflict.ProductBarcode(ex)))
        {
            return CounterBusy(ex);
        }
        catch (DbUpdateException ex) when (CatalogWriteConflict.Variant(ex))
        {
            // Create'teki yarışın aynısı (gerekçe orada). Tek fark: hangi satırın
            // çakıştığını bilmiyoruz, hepsini yeniden soruyoruz.
            foreach (var segments in built)
            {
                var raced = await VariantValuesTakenAsync(product.Id, segments, null, ct);
                if (raced is not null) return raced;
            }
            var racedBarcode = await FindBarcodeConflictAsync();
            if (racedBarcode is not null) return racedBarcode;
            throw;
        }

        if (transaction is not null) await transaction.CommitAsync(ct);
        return Ok(new BulkResultDto(variants.Select(ToDto).ToList()));
    }

    [PanelAccess(PanelSection.Catalog)]
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(
        Guid productId, Guid id, [FromBody] VariantRequest req, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
        if (!await new ProductStructureLock(_db).AcquireAsync(licenseId.Value, productId, ProductLockMode.Exclusive, ct))
            return CatalogWriteConflict.StructureBusy(this);

        var product = await LoadProductAsync(productId, licenseId.Value, ct);
        if (product is null) return NotFound();

        var variant = product.Variants.FirstOrDefault(v => v.Id == id);
        if (variant is null) return NotFound();

        var built = BuildSegments(product, req, out var error);
        if (error is not null) return error;

        var conflict = await VariantValuesTakenAsync(product.Id, built, id, ct);
        if (conflict is not null) return conflict;

        // Boş gönderilen barkod, MEVCUT değeri korur. "Sil" anlamına gelseydi
        // panelde alanı temizleyen bir yanlış tıklama basılı etiketi
        // geçersizleştirirdi; barkodsuz varyant zaten var olamaz.
        //
        // Mevcut değer BOŞSA (kolon henüz nullable; barkod öncesi yazılmış eski
        // satırlar) burası onu doldurmuyor — bilerek. Eski satırların iyileştirmesi
        // bu planın ilerleyen görevindeki NOT NULL göçüne ve onunla gelen
        // geri-doldurmaya ait. Güncelleme yolu böylece saf kalıyor: yalnız
        // ÇAĞIRANIN istediğini yapıyor, yan etkiyle veri onarmıyor. Aksi hâlde
        // "sadece IsActive'i kapat" isteği sessizce barkod da atardı.
        //
        // Bugünkü değer aynen geldiyse (panel PUT'u barkodu hep gönderir; bedeni
        // pasife alma yayında en sık yazım) dala girilmez ve sayaca dokunulmaz:
        // eşzamanlı numara verme bu güncellemeyi 409'a düşürmez. Değişen elle
        // değer 10 haneli saf sayıysa sayaç satırı da bu kayıtta yazılır (tasarım
        // §5.13; gerekçe Create'te). Dokunuş yineleme denetiminden ÖNCE: sayaç
        // satırı sonra okunsaydı arada kaydedilen bir ayırmayı ne denetim ne kayıt
        // görürdü (BarcodeAllocator sınıf notu).
        var requestedBarcode = Trim(req.Barcode);
        string? manual = null;
        var touched = false;
        if (requestedBarcode is not null
            && !string.Equals(requestedBarcode, variant.Barcode, StringComparison.Ordinal))
        {
            manual = requestedBarcode;
            touched = BarcodeAllocator.IsCounterFormat(requestedBarcode);
            if (touched) await _barcodes.TouchAsync(product.LicenseId, ct);

            if (await CheckManualBarcodeAsync(product.LicenseId, requestedBarcode, ct) is { } invalid)
                return invalid;

            var barcodeConflict = await BarcodeTakenAsync(
                product.LicenseId, requestedBarcode, id, ct);
            if (barcodeConflict is not null) return barcodeConflict;

            variant.Barcode = requestedBarcode;
        }

        // Eski satıcı değeri, atamalardan ÖNCE okunmalı: aşağıdaki satırlar
        // variant'ı yerinde değiştiriyor.
        var oldSellerNorm = SearchNormalizer.Normalize(product.SellerAxisValueOf(variant));

        var now = DateTimeOffset.UtcNow;
        variant.Axis1Value = built.Axis1Value;
        variant.Axis2Value = built.Axis2Value;
        variant.IsActive = req.IsActive;
        variant.UpdatedAt = now;
        product.UpdatedAt = now;

        // Satıcı ekseni değeri yeniden adlandırıldıysa yayın kodunu da taşı.
        // Kod, ürün + satıcı ekseni DEĞERİNE bağlı; değer değişip kod yerinde
        // kalsaydı kod hiçbir kırılıma çözülemez hâle gelirdi.
        //
        // Şart: eski değeri taşıyan BAŞKA varyant kalmamış olmalı. Kalmışsa bu
        // yeniden adlandırma değil, tek satırın başka değere geçirilmesidir ve
        // eski kod hâlâ geçerli bir kırılımı gösteriyor.
        //
        // Aynı SaveChanges içinde: ayrı bir kaydetme, arada düşen bir istekte
        // kodu sahipsiz bırakırdı.
        var newSellerNorm = SearchNormalizer.Normalize(product.SellerAxisValueOf(variant));
        var allocated = 0;
        if (product.SellerAxis != 0
            && oldSellerNorm.Length > 0
            && !string.Equals(oldSellerNorm, newSellerNorm, StringComparison.Ordinal))
        {
            var stillUsed = product.Variants.Any(v =>
                v.Id != variant.Id
                && string.Equals(
                    SearchNormalizer.Normalize(product.SellerAxisValueOf(v)),
                    oldSellerNorm, StringComparison.Ordinal));
            var newSellerValue = product.SellerAxisValueOf(variant);

            if (!stillUsed)
            {
                // LicenseId süzgeci burada gereksiz — ürün sahiplik kontrolünden
                // geçti ve ProductId kiracıyı zaten belirliyor. Yine de duruyor:
                // bu depoda yayın kodu sorguları İSTİSNASIZ kiracıyla süzülüyor
                // (bkz. PanelBroadcastCodesController) ve tek bir istisna, çok
                // kiracılı bir sistemde okuyanı "demek ki şart değilmiş"e götürür.
                var affected = await _db.ProductBroadcastCodes
                    .Where(x => x.LicenseId == product.LicenseId
                                && x.ProductId == product.Id)
                    .ToListAsync(ct);

                foreach (var codeRow in affected)
                    if (string.Equals(
                            SearchNormalizer.Normalize(codeRow.SellerAxisValue),
                            oldSellerNorm, StringComparison.Ordinal))
                        codeRow.SellerAxisValue = newSellerValue;
            }

            // Ürün barkodu satırı (tasarım §5.4), aynı SaveChanges içinde. Yeni
            // değerin satırı yoksa: eski değerde başka varyant kalmadıysa eski
            // satır taşınır (numara ve eksen adı aynı; norm SyncDerivedColumns'ta),
            // kaldıysa yeni değer yeni numara alır. Yeni değerin satırı varsa
            // dokunulmaz; eski satır yetim kalır. Hiçbir satır silinmez.
            // Satırlar izlemeli ve bellekte karşılaştırılır: hedef anahtarının
            // sütunları BIN2, SQL'de hiçbir sütunla karşılaştırılmaz.
            var name = ProductBarcodeRules.SellerAxisNameOf(product);
            var rows = await _db.ProductTargetBarcodes
                .Where(t => t.LicenseId == product.LicenseId && t.ProductId == product.Id)
                .ToListAsync(ct);
            var oldRow = rows.FirstOrDefault(r =>
                r.SellerAxisName == name && r.SellerAxisValueNorm == oldSellerNorm);
            var newRow = rows.FirstOrDefault(r =>
                r.SellerAxisName == name && r.SellerAxisValueNorm == newSellerNorm);

            if (newRow is null)
            {
                if (!stillUsed && oldRow is not null)
                {
                    oldRow.SellerAxisValue = newSellerValue;
                }
                else
                {
                    // İstek başına tek ayırma; değişen elle değer ayrılmış sayılır,
                    // hedef numarası onu atlar.
                    var numbers = await _barcodes.AllocateAsync(
                        product.LicenseId, 1, manual is null ? [] : [manual], ct);
                    allocated = numbers.Count;
                    _db.ProductTargetBarcodes.Add(
                        ProductBarcodeRules.NewRow(product, newSellerValue, numbers[0], now));
                }
            }
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when ((allocated > 0 || touched)
            && (CatalogWriteConflict.Counter(ex) || CatalogWriteConflict.ProductBarcode(ex)))
        {
            // Ayırma ya da dokunuş varsa sayaç satırı ya da ürün barkodu indeksi
            // eşzamanlı bir yazıcıyla çakışabilir; kaybedene tekrar dene (tasarım
            // §5.3 Yarışlar).
            return CounterBusy(ex);
        }
        catch (DbUpdateException ex) when (CatalogWriteConflict.Variant(ex))
        {
            // Create'teki yarışın aynısı (gerekçe orada); kendi satırı çakışma
            // sayılmasın diye dışlanıyor.
            var raced = await VariantValuesTakenAsync(product.Id, built, id, ct);
            if (raced is not null) return raced;

            // Barkod da aynı işlemde yazılıyor; yarışı Create/CreateBulk ile
            // birebir aynı biçimde sınıflandırıyoruz, yoksa aynı çakışma uca
            // göre farklı cevap alırdı. Fark yalnız excludeId: bu satır zaten
            // veritabanında duruyor, kendi barkodu çakışma sayılmamalı.
            var racedBarcode = await BarcodeTakenAsync(
                product.LicenseId, variant.Barcode, id, ct);
            if (racedBarcode is not null) return racedBarcode;
            throw;
        }

        if (transaction is not null) await transaction.CommitAsync(ct);
        return Ok(ToDto(variant));
    }

    [PanelAccess(PanelSection.Catalog)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(
        Guid productId, Guid id, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
        if (!await new ProductStructureLock(_db).AcquireAsync(licenseId.Value, productId, ProductLockMode.Exclusive, ct))
            return CatalogWriteConflict.StructureBusy(this);

        var product = await LoadProductAsync(productId, licenseId.Value, ct);
        if (product is null) return NotFound();

        var variant = product.Variants.FirstOrDefault(v => v.Id == id);
        if (variant is null) return NotFound();

        // Eksensiz üründe hareketler genele yazılır. Otomatik varyant silinirse
        // yedek onayında asıl siparişin ürün bağı doğrulanamaz.
        var axisless = product.Axis1Name is null && product.Axis2Name is null;
        var hasMovements = await _db.StockMovements
            .AnyAsync(m => m.LicenseId == product.LicenseId && m.ProductId == product.Id
                && (axisless || m.ProductVariantId == id), ct);
        if (hasMovements)
            return Problem(title: "variant-has-stock-movements",
                detail: "Bu varyantın stok hareketleri var; silinemez. Pasife alabilirsiniz.",
                statusCode: 409);

        _db.ProductVariants.Remove(variant);
        product.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return NoContent();
    }

    private readonly record struct Segments(
        string? Axis1Value, string? Axis2Value,
        string Axis1ValueNorm, string Axis2ValueNorm);

    /// <summary>
    /// Eksen değerlerini doğrular ve karşılaştırma biçimlerini kurar.
    /// Hata varsa <paramref name="error"/> dolar; dönen değer o durumda anlamsızdır.
    /// </summary>
    private Segments BuildSegments(Product product, VariantRequest req, out IActionResult? error)
    {
        error = null;

        if (product.Axis1Name is null)
        {
            error = Problem(title: "product-has-no-axis",
                detail: "Eksensiz üründe varyant satırı elle eklenemez.", statusCode: 400);
            return default;
        }

        var axis1Value = VariantValues.Trim(req.Axis1Value);
        var axis2Value = VariantValues.Trim(req.Axis2Value);

        if (axis1Value is null || (product.Axis2Name is not null && axis2Value is null))
        {
            error = Problem(title: "missing-axis-value",
                detail: "Her eksen için bir değer girmelisin.", statusCode: 400);
            return default;
        }

        if (product.Axis2Name is null && axis2Value is not null)
        {
            error = Problem(title: "unexpected-axis-value",
                detail: "Bu ürünün ikinci ekseni yok.", statusCode: 400);
            return default;
        }

        // Normalleştirici arama, benzersizlik ve canlı eşleştirme ile ORTAK
        // (VariantValues.Normalize → SearchNormalizer): kopyası yazılsaydı
        // tanımlar zamanla ayrışırdı. Kolonun kendisi SaveChanges zincirinde de
        // aynı fonksiyonla doluyor; buradaki hesap yalnız ÖN kontrol sorgusu için.
        return new Segments(
            axis1Value, axis2Value,
            VariantValues.Normalize(axis1Value),
            VariantValues.Normalize(axis2Value));
    }

    /// <summary>
    /// Code128 yalnız ASCII 32-126 basar. Türkçe harf ya da kontrol karakteri
    /// içeren bir yük, yazıcıya gitse okunamayan sembol üretirdi — kabulü
    /// burada, yazma yolunun başında kesiyoruz.
    /// </summary>
    private static bool IsPrintableCode128(string s) =>
        s.All(c => c >= ' ' && c <= '~');

    /// <summary>
    /// Elle yazılmış barkod yükünü doğrular: geçerliyse <c>null</c>, değilse
    /// hata yanıtı. <paramref name="barcode"/> kırpılmış ve dolu gelir
    /// (çağıran <see cref="Trim"/>'den geçirdi).
    ///
    /// <para><b>Ayırma YOK:</b> boş barkodun numarası çağıranda, hedef
    /// numaralarıyla birlikte istek başına tek ayırmada alınır (tasarım §5.3).
    /// Ayırma burada kalsaydı aynı istekteki hedef numarası ikinci bir ayırma
    /// isterdi; ayırıcı kaydedilmemiş numaraları görmediği için ikincisi
    /// birincinin numaralarını yeniden verebilirdi.</para>
    ///
    /// <para><b>Boş = hata değil:</b> kural "kullanıcı barkod yazsın" değil,
    /// "barkodsuz varyant var olmasın". Sunucu boşluğu kendisi doldurunca
    /// kural ihlal edilemez hâle geliyor ve ileride gelecek Excel toplu
    /// içe aktarımı barkod sütunu boş bir dosyayla da çalışabiliyor.</para>
    ///
    /// <para>Uzunluk burada KONTROL EDİLMİYOR: <c>VariantRequest.Barcode</c>
    /// üzerindeki <c>[MaxLength]</c> sayesinde taşan girdi <c>[ApiController]</c>
    /// model doğrulamasında 400 alıyor ve eylem gövdesine hiç ulaşmıyor.
    /// Buradaki ikinci kontrol ölü koddu.</para>
    /// </summary>
    private async Task<IActionResult?> CheckManualBarcodeAsync(
        Guid licenseId, string barcode, CancellationToken ct)
    {
        if (!IsPrintableCode128(barcode))
            return Problem(title: "barcode-not-printable",
                detail: "Barkod yalnız İngiliz alfabesi harfleri, rakam ve "
                      + "temel noktalama içerebilir (Code128).",
                statusCode: 400);

        // Yayın kodu uzayıyla çakışmayı engelle. Kutuda kod barkodu YENİYOR
        // (BroadcastCodeResolver: önce kod, bulunamazsa barkod), yani bir yayın
        // koduyla aynı barkod hiç açılmayan bir etiket demek — ürün kartı hep
        // kodun sahibine gider. Sessizce ölü etiket basmak yerine yazarken
        // reddediyoruz; kaybedilen tek şey bir barkod tercihi.
        //
        // Yalnız ELLE yazılan yolda: sayaç barkodu 10 haneli saf sayı ve o
        // biçim yayın kodu olarak zaten yasak (reserved-barcode-format), yani
        // otomatik yolda çakışma imkânsız — orada sorgu yapmak boşuna gecikme.
        //
        // Karşılaştırma normalize hâl üzerinden, çünkü kutu kodu öyle arıyor.
        // Barkod ASCII 32-126 ile sınırlı olduğundan (IsPrintableCode128)
        // Normalize onun için sadece büyük harfe çevirmek demek.
        //
        // Geriye dönük DEĞİL: bekçiden önce yazılmış veriyi onarmıyor.
        var normalized = SearchNormalizer.Normalize(barcode);
        var shadows = await _db.ProductBroadcastCodes
            .AsNoTracking()
            .AnyAsync(c => c.LicenseId == licenseId && c.CodeNormalized == normalized, ct);
        if (shadows)
            return Problem(title: "barcode-shadows-broadcast-code",
                detail: $"'{barcode}' bir yayın koduyla aynı; bu barkod "
                      + "okutulduğunda kodun sahibi ürün açılır. Başka bir "
                      + "barkod yaz ya da boş bırak.",
                statusCode: 409);

        return null;
    }

    /// <summary>
    /// Bu barkod lisansta zaten kullanılıyorsa 409 döndürür, yoksa null.
    /// <c>VariantValuesTakenAsync</c> ile aynı gerekçe: hem SaveChanges öncesi
    /// ön kontrol hem sonrası yarış sınıflandırması tek metottan geçsin.
    ///
    /// <para>Önce beden barkodları, sonra ürün barkodları (tasarım §5.3, elle
    /// girilen beden barkodu bekçisi): <c>(LicenseId, Barcode)</c> tekillik
    /// indeksi yalnız kendi tablosunu korur, ürün barkoduna eşit bir beden
    /// barkodunu hiçbir indeks görmez. Elle yazılmışsa
    /// <c>barcode-is-product-barcode</c>; sayaçtan gelmişse numarayı arada
    /// başka bir yazıcı almıştır, <c>barcode-counter-busy</c>.</para>
    /// </summary>
    private async Task<IActionResult?> BarcodeTakenAsync(
        Guid licenseId, string barcode, Guid? excludeId, CancellationToken ct, bool automatic = false)
    {
        var exists = await _db.ProductVariants
            .AsNoTracking()
            .AnyAsync(v => v.LicenseId == licenseId
                           && v.Barcode == barcode
                           && (excludeId == null || v.Id != excludeId), ct);

        if (exists)
        {
            // Tahsis ile ön kontrol arasında da başka bir yazıcı numarayı alabilir.
            if (automatic) return CatalogWriteConflict.CounterBusy(this);

            return Problem(title: "duplicate-barcode",
                detail: $"'{barcode}' barkodu başka bir varyantta kullanılıyor.",
                statusCode: 409);
        }

        var isProductBarcode = await _db.ProductTargetBarcodes
            .AsNoTracking()
            .AnyAsync(t => t.LicenseId == licenseId && t.Barcode == barcode, ct);

        if (!isProductBarcode) return null;

        if (automatic) return CatalogWriteConflict.CounterBusy(this);

        return Problem(title: "barcode-is-product-barcode",
            detail: $"'{barcode}' bir ürünün barkodu; varyanta verilemez. "
                  + "Başka bir barkod yaz ya da boş bırak.",
            statusCode: 409);
    }

    /// <summary>
    /// Satırı olmayan satıcı değeri hedefleri, <paramref name="built"/> sırasıyla
    /// ve ilk yazımlarıyla (<see cref="ProductBarcodeRules.MissingTargets"/>).
    /// Satıcı ekseni yoksa boş: varyant yolları yalnız satıcı değeri hedeflerini
    /// doğurur, <c>''</c> hedefi ürün kaydının ve onarım işinindir (tasarım §5.3).
    /// Ürünün satırları bellekte karşılaştırılır: hedef anahtarının sütunları
    /// BIN2, SQL'de hiçbir sütunla karşılaştırılmaz.
    /// </summary>
    private async Task<IReadOnlyList<string?>> MissingSellerTargetsAsync(
        Product product, IReadOnlyList<Segments> built, CancellationToken ct)
    {
        if (product.SellerAxis == 0) return [];

        var rows = await _db.ProductTargetBarcodes
            .AsNoTracking()
            .Where(t => t.LicenseId == product.LicenseId && t.ProductId == product.Id)
            .ToListAsync(ct);
        return ProductBarcodeRules.MissingTargets(
            product, built.Select(s => product.SellerAxis == 1 ? s.Axis1Value : s.Axis2Value), rows);
    }

    private IActionResult CounterBusy(DbUpdateException ex)
    {
        // SQL iletisi anahtar değeri taşıyabilir. Yalnız tür, numara ve hangi
        // sınıflandırıcının tuttuğunu yaz: sayaç mı, ürün barkodu indeksi mi.
        _log.LogWarning(
            "Varyant kaydında barkod yazımı çakıştı ({Cause}; {ExceptionType}, SqlError={SqlError}); barcode-counter-busy dönülüyor",
            CatalogWriteConflict.Counter(ex) ? "sayaç" : "ürün barkodu indeksi",
            ex.GetType().Name, (ex.InnerException as Microsoft.Data.SqlClient.SqlException)?.Number);
        return CatalogWriteConflict.CounterBusy(this);
    }

    /// <summary>
    /// Bu kırılım üründe zaten varsa 409 döndürür, yoksa null.
    ///
    /// <para>Tek bir çakışma türü kaldı: <c>duplicate-variant</c>. Eski
    /// <c>variant-code-collision</c> dalı, türetilmiş kısaltmaların yapay
    /// çakışmasıydı ("Kırmızı" ve "Kırmızılı" ikisi de KIRM) — benzersizlik
    /// değerin kendisine taşındığı için o durum artık çakışma değil.</para>
    ///
    /// <para>Hem <c>SaveChanges</c> ÖNCESİ ön kontrol hem SONRASI yarış
    /// sınıflandırması buradan geçiyor: iki ayrı kopya olsaydı biri değişip
    /// öbürü kalır, aynı çakışma isteğin zamanlamasına göre farklı cevap
    /// alırdı.</para>
    ///
    /// <para>Sorgu <c>AsNoTracking</c>: <see cref="DbUpdateException"/> sonrası
    /// ChangeTracker'da başarısız varyant hâlâ <c>Added</c> durumunda kalır.
    /// <c>AnyAsync</c> şu an <c>EXISTS</c>'e çevrildiği ve entity materyalize
    /// etmediği için kimlik çözümlemesi devreye girmiyor — yani pratikte fark
    /// etmiyor. Yine de kalıyor: sorgu ileride <c>FirstOrDefault</c>'a dönerse
    /// izlenen kirli kayıt sonuca karışıp yanlış cevap verir.</para>
    /// </summary>
    private async Task<IActionResult?> VariantValuesTakenAsync(
        Guid productId, Segments built, Guid? excludeId, CancellationToken ct)
    {
        var axis1 = built.Axis1ValueNorm;
        var axis2 = built.Axis2ValueNorm;

        var exists = await _db.ProductVariants
            .AsNoTracking()
            .AnyAsync(v => v.ProductId == productId
                           && v.Axis1ValueNorm == axis1
                           && v.Axis2ValueNorm == axis2
                           && (excludeId == null || v.Id != excludeId), ct);

        if (!exists) return null;

        return Problem(title: "duplicate-variant",
            detail: $"'{Describe(built.Axis1Value, built.Axis2Value)}' varyantı "
                  + "bu üründe zaten var.",
            statusCode: 409);
    }

    /// <summary>
    /// Mesajlarda değer kodla değil ham eksen değeriyle anılır; iki eksende
    /// "Siyah / M".
    ///
    /// <para>DİKKAT — anılan hâl <b>bu istekte yazılan</b> değerdir, çakışan
    /// satırın kayıtlı hâli değil: çakışan satır artık veritabanından geri
    /// okunmuyor. Yani kullanıcı "  kirmizi  " yazarsa kartta "Kırmızı" görünse
    /// bile mesaj "'kirmizi' zaten var" der. Kabul edildi: normalize eşleşme
    /// zaten yazımdan bağımsız ve kullanıcı kendi yazdığını tanır.</para>
    /// </summary>
    private static string Describe(string? axis1Value, string? axis2Value)
        => axis2Value is null
            ? axis1Value ?? string.Empty
            : $"{axis1Value} / {axis2Value}";

    private Task<Product?> LoadProductAsync(Guid id, Guid licenseId, CancellationToken ct)
        => _db.Products
            .Include(p => p.Variants)
            .FirstOrDefaultAsync(p => p.Id == id && p.LicenseId == licenseId, ct);

    private static string? Trim(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static PanelProductsController.VariantDto ToDto(ProductVariant v) => new(
        v.Id, v.Axis1Value, v.Axis2Value, v.Barcode, v.IsActive);

    private Task<Guid?> ResolveActiveLicenseAsync(CancellationToken ct)
        => PanelLicenseScope.ResolveAsync(_db, User, ct);
}

// Ürün ve varyant aynı kayıtta birden çok tekillik kuralına takılabilir.
// Yalnız sayaç satırının izlenmesi, hatanın sayaç yarışı olduğunu göstermez.
internal static class CatalogWriteConflict
{
    public static IActionResult StructureBusy(ControllerBase controller) =>
        controller.Problem(title: "product-structure-conflict",
            detail: "Bu ürün için başka bir işlem sürüyor. Güncel bilgilerle yeniden deneyin.",
            statusCode: 409);

    public static bool Counter(DbUpdateException ex) =>
        (ex is DbUpdateConcurrencyException && ex.Entries.Any(e => e.Entity is BarcodeCounter))
        || Violates(ex, "PK_BarcodeCounters");

    public static bool ProductCode(DbUpdateException ex) => Violates(ex, "IX_Products_LicenseId_Code");

    public static bool Barcode(DbUpdateException ex) => Violates(ex, "IX_ProductVariants_LicenseId_Barcode");

    public static bool Variant(DbUpdateException ex) => Barcode(ex) || VariantAxisKey(ex);

    /// <summary>Kartta iki beden aynı sayıldı: eksen değerlerinin normalize benzersiz indeksi.</summary>
    public static bool VariantAxisKey(DbUpdateException ex) =>
        Violates(ex, "IX_ProductVariants_ProductId_Axis1ValueNorm_Axis2ValueNorm");

    /// <summary>Yayın kodu lisansta alınmış: normalize kodun benzersiz indeksi (tek ekran kaydı).</summary>
    public static bool BroadcastCode(DbUpdateException ex) => Violates(ex, "IX_ProductBroadcastCodes_LicenseId_CodeNormalized");

    /// <summary>Fotoğraf anahtarı başka bir satırda: anahtarın benzersiz indeksi (tek ekran kaydı).</summary>
    public static bool PhotoKey(DbUpdateException ex) => Violates(ex, "IX_ProductPhotos_ObjectKey");

    /// <summary>Kart kimliği alınmış: aynı kimlikle eşzamanlı ya da başka lisansta yazılmış bir kart (tek ekran kaydı).</summary>
    public static bool ProductKey(DbUpdateException ex) => Violates(ex, "PK_Products");

    /// <summary>İstek günlüğünde aynı <c>CommandId</c> alınmış (tek ekran kaydının kimliği).</summary>
    public static bool CommandLogKey(DbUpdateException ex) => Violates(ex, "PK_SalesCommandLogs");

    /// <summary>
    /// Ürün barkodu tablosunun iki tekil indeksinden biri ihlal edildi. İkisi de ancak eşzamanlı
    /// bir yazıcıyla doğar (aynı numara ya da aynı hedef başka bir işlemde yazıldı); kaybedene
    /// <see cref="CounterBusy"/>, tekrar dene doğru cevap.
    /// </summary>
    public static bool ProductBarcode(DbUpdateException ex) =>
        Violates(ex, ProductTargetBarcode.BarcodeIndex) || Violates(ex, ProductTargetBarcode.TargetIndex);

    private static bool Violates(DbUpdateException ex, string index) =>
        ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 } sql
        && sql.Message.Contains($"'{index}'", StringComparison.Ordinal);

    public static IActionResult CounterBusy(ControllerBase controller) =>
        controller.Problem(title: "barcode-counter-busy",
            detail: "Aynı anda başka bir barkod işlemi yapıldı; tekrar dene.",
            statusCode: 409);
}
