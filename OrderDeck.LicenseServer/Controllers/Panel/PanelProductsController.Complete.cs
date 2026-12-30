using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.Shared.Text;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Tek ekrandan ürün girişi (tasarım §6.1): yeni kartın kaydı ve kart doğmadan fotoğraf yükleme adresi. İki eylem de
/// bu denetleyicide: yol sabit (<c>api/panel/products/complete…</c>), kayıt ucuyla aynı yerde durur. Yeni uçların
/// retleri <see cref="ProductEntryRules"/> kataloğundan, ProblemDetails biçiminde döner (§6.1.11); fotoğraf adresinin
/// tür ve boyut retleri bugünkü <see cref="ProductPhotoRules"/> başlık ve metinleriyle.
/// </summary>
public sealed partial class PanelProductsController
{
    /// <summary>Kayıt ucunun iç deneme sayısı (§6.1.7): yarışta baştan denenir, tükenince ret.</summary>
    private const int MaxAttempts = 3;

    /// <summary>
    /// Yeni kart tek istekte, tek işlemde (§6.1.1): kart, bedenler, ilk adetler ("Giriş" hareketleri), yayın kodu,
    /// fotoğraf satırları, barkod numaraları ve istek günlüğü satırı tek <c>SaveChanges</c>'te yazılır. 201, gövde
    /// <see cref="ProductDto"/>, <c>Location</c> göreli kart yolu (§6.1.2); her ret hiçbir şey yazmaz.
    /// </summary>
    /// <remarks>
    /// Çağrı başına tam bir bilgi satırı (§6.1.13): sonuç (durum ya da ret kodu), lisans, kimlik, beden, hareket ve
    /// fotoğraf sayısı, kodun varlığı. Ürün adı ve kod metni yazılmaz. Yakalanmayan istisnada sonuç "500".
    /// </remarks>
    [PanelAccess(PanelSection.Catalog)]
    [HttpPost("complete")]
    public async Task<IActionResult> CreateComplete([FromBody] CompleteProductRequest req, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        var outcome = "500";
        try
        {
            var result = licenseId is null
                ? Reject(ProductEntryRules.NoActiveLicense)
                : await CompleteAsync(req, licenseId.Value, ct);
            outcome = OutcomeOf(result);
            return result;
        }
        finally
        {
            _log.LogInformation(
                "products/complete: {Outcome} (license={LicenseId}, product={ProductId}, beden={Sizes}, hareket={Movements}, kod={Code}, fotoğraf={Photos})",
                outcome, licenseId, req.ProductId, req.Sizes?.Count ?? 0, ProductEntryRules.MovementCount(req),
                ProductEntryRules.Clean(req.BroadcastCode) is null ? "yok" : "var", req.Photos?.Count ?? 0);
        }
    }

    /// <summary>
    /// Kart henüz doğmadan fotoğraf için imzalı yükleme adresi (§6.1.10). Sıra: lisans, kimlik, bu lisansta kart
    /// (başka lisansa bakılmaz: kimliğin varlığı sızmasın), tür, boyut. Anahtar bugünkü önekte
    /// (<c>{licenseId:N}/products/{productId:N}/{guid:N}.img</c>): karta bağlanırsa ürün silmesiyle birlikte silinir;
    /// hiç bağlanmazsa gece yetim temizliği (24 saat sonra) ya da lisans silme onu değişmeden süpürür. Veritabanına
    /// yazılmaz.
    /// </summary>
    [PanelAccess(PanelSection.Catalog)]
    [HttpPost("complete/photo-upload-url")]
    public async Task<IActionResult> CreateCompletePhotoUploadUrl(
        [FromBody] CompletePhotoUploadRequest req, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Reject(ProductEntryRules.NoActiveLicense);

        if (req.ProductId is not { } productId || productId == Guid.Empty)
            return Reject(ProductEntryRules.InvalidProductId);

        if (await _db.Products.AnyAsync(p => p.Id == productId && p.LicenseId == licenseId.Value, ct))
            return Reject(ProductEntryRules.ProductExists);

        if (!ProductPhotoRules.IsAllowedType(req.ContentType))
            return Problem(title: ProductPhotoRules.UnsupportedTypeTitle,
                detail: ProductPhotoRules.UnsupportedTypeDetail, statusCode: 400);
        if (!ProductPhotoRules.IsAllowedSize(req.SizeBytes ?? 0))
            return Problem(title: ProductPhotoRules.TooLargeTitle,
                detail: ProductPhotoRules.TooLargeDetail, statusCode: 400);

        var objectKey = BroadcastMediaKeys.ProductPhotoPrefix(licenseId.Value, productId)
                        + Guid.NewGuid().ToString("N") + ".img";
        var url = await _storage.CreateUploadUrlAsync(objectKey, req.ContentType!, req.SizeBytes!.Value, ct);

        return Ok(new PanelProductPhotoController.UploadUrlDto(objectKey, url));
    }

    /// <summary>
    /// Kayıt ucunun lisanstan sonraki denetim sırası (§6.1.4, bağlayıcı): kimlik → özet → tekrar araması (kart, sonra
    /// günlük) → alan yetkisi (önce maliyet, sonra stok alanları) → saf denetimler → veritabanı ön denetimleri (kategori →
    /// kod verilmiş mi → kod bir barkodu gölgeliyor mu) → fotoğraf yoklaması (işlemden önce) → yazım → yanıt. İlk ret
    /// döner. Yazım düşerse izleyici temizlenir ve önce günlük yeniden okunur (§6.1.7).
    /// </summary>
    private async Task<IActionResult> CompleteAsync(CompleteProductRequest req, Guid licenseId, CancellationToken ct)
    {
        if (req.ProductId is not { } productId || productId == Guid.Empty)
            return Reject(ProductEntryRules.InvalidProductId);

        // Tekrar özeti (§6.1.5): yalnız hesap, doğrulanmamış istekle de çalışır; istek günlüğü satırına
        // (SalesCommandLog.RequestHash) yazılır.
        var digest = ProductEntryRules.Digest(req);

        // Tekrar araması bütün doğrulamalardan önce (§6.1.4 adım 6): ilk denemesi yazılmış bir tekrar ne kendi kodu
        // yüzünden "verilmiş" reddi ne de sonradan kapanan izin yüzünden 403 alır; fotoğraf yoklaması da yapılmaz. Önce
        // kart (lisans süzgeçsiz), sonra günlük: ikisi aynı işlemde yazıldığı için kartı gören okuma günlüğü de görür,
        // arada yazan kazanan çift dokunuşta yanlış "daha önce kaydedilmiş" doğurmaz.
        var owner = await _db.Products.AsNoTracking().Where(p => p.Id == productId).Select(p => (Guid?)p.LicenseId).FirstOrDefaultAsync(ct);
        if (await ReplayAsync(licenseId, productId, digest, ct) is { } replay) return replay;
        if (owner == licenseId) return Reject(ProductEntryRules.CreateConflict, productId);
        if (owner is not null) return Reject(ProductEntryRules.IdConflict);

        // Alan yetkisi alanın varlığına bakar (null ve 0 dahil), değerine değil; erişim istekte veritabanından okundu.
        var access = PanelAccess.Current(HttpContext);
        if (req.CostSpecified && access?.Allows(PanelSection.Reports) != true)
            return Reject(ProductEntryRules.CostForbidden);
        if (ProductEntryRules.HasStockFields(req) && access?.Allows(PanelSection.Stock) != true)
            return Reject(ProductEntryRules.StockForbidden);

        if (ProductEntryRules.Validate(req, licenseId) is { } invalid) return Reject(invalid);

        // Ön denetimler doğru ileti içindir (taahhüt edilmiş veri, RCSI'de beklemez); son bekçi benzersiz indeksler.
        if (req.CategoryId is { } categoryId && !await CategoryExistsAsync(categoryId, licenseId, ct))
            return Reject(ProductEntryRules.CategoryNotFound);
        if (ProductEntryRules.Clean(req.BroadcastCode) is { } code)
        {
            // Kodu tutan bu kimlikse tekrar aramasından sonra kazanan yazmıştır: kod satırı kartla aynı işlemde yazıldığı
            // için kart ve günlük de vardır. Kendi ilk denemesinin koduna "verilmiş" denmez.
            if (await CodeTakenAsync(code, licenseId, ct) is { } taken)
                return taken.HolderProductId == productId
                    ? await ReplayAsync(licenseId, productId, digest, ct) ?? Reject(ProductEntryRules.CreateConflict, productId)
                    : Reject(taken.Rejection);
            if (await BroadcastCodeRules.ShadowsBarcodeAsync(_db, licenseId, SearchNormalizer.Normalize(code), ct))
                return Reject(ProductEntryRules.CodeShadowsBarcode);
        }

        // Ağ çağrısı işlemin dışında, ondan önce (§6.1.6): işlem kısa kalır.
        var (photos, photoRejection) = await ProductPhotoProbe.ProbeAsync(
            _storage, req.Photos?.Select(p => p!).ToList() ?? [], DateTimeOffset.UtcNow, _log, ct);
        if (photoRejection is not null) return Reject(photoRejection);

        // Deneme döngüsü (§6.1.7): beklemesiz; her deneme yeni işlem, yeni now, temiz izleyici. Hiçbir şey taahhüt
        // edilmediği için güvenli. Yarışlar (SK, sayaç, barkod, kilitlenme) baştan denenir; kod indeksi sahibi
        // okunursa reddedilir, okunamazsa baştan denenir; beden ve fotoğraf indeksleri denenmez, sahibin diliyle
        // reddedilir; başka her hata yeniden fırlar (500).
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (!await TryWriteAsync(req, licenseId, productId, digest, photos, ct)) return Reject(ProductEntryRules.CreateInProgress);
                return Created($"/api/panel/products/{productId}", await ToDtoAsync((await LoadAsync(productId, licenseId, ct))!, ct));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // İşlem await using ile zaten geri alındı; izleyicide yarım kart kalmasın. Önce günlük: aynı kimliğin
                // kazananı varsa §6.1.5; yoksa kart ya da günlük birincil anahtarı ihlali kimliğin başkasında olduğunu söyler.
                _db.ChangeTracker.Clear();
                if (await ReplayAsync(licenseId, productId, digest, ct) is { } winner) return winner;
                ProductEntryRejection? busy = null;
                if (ex is DbUpdateException u)
                {
                    if (CatalogWriteConflict.ProductKey(u) || CatalogWriteConflict.CommandLogKey(u)) return Reject(ProductEntryRules.IdConflict);
                    if (CatalogWriteConflict.BroadcastCode(u))
                    {
                        if (await CodeTakenAsync(ProductEntryRules.Clean(req.BroadcastCode)!, licenseId, ct) is { } taken) return Reject(taken.Rejection);
                        busy = ProductEntryRules.CreateBusy;                          // sahip okunamadı: baştan dene
                    }
                    else if (CatalogWriteConflict.VariantAxisKey(u)) return Reject(DuplicateSizeFromDatabase(req));
                    else if (CatalogWriteConflict.PhotoKey(u)) return Reject(await PhotoKeyFromDatabaseAsync(req, ct));
                    else if (CatalogWriteConflict.ProductCode(u)) busy = ProductEntryRules.CodeRace;
                    else if (CatalogWriteConflict.Counter(u) || CatalogWriteConflict.Barcode(u) || CatalogWriteConflict.ProductBarcode(u))
                        busy = ProductEntryRules.CounterBusy;
                }
                if (busy is null && PersonBalance.IsDeadlock(ex)) busy = ProductEntryRules.CreateBusy;
                if (busy is null) throw;
                if (attempt == MaxAttempts) return Reject(busy);
            }
        }
    }

    /// <summary>
    /// Benzersiz beden indeksinin ihlali (bellekteki denetimden kaçan, yalnız veritabanı harmanlamasında eşit iki
    /// yazım): kırpılmış değerlerin normalize hâlleri büyük-küçük harf, genişlik ve kana türü gözetmeden karşılaştırılır;
    /// ilk eşit çift (önce küçük i) <see cref="ProductEntryRules.DuplicateSize"/>. Çift bulunamazsa alan liste düzeyinde
    /// (<see cref="ProductEntryRules.DuplicateSizeUnlocated"/>): hangi çiftin çakıştığını SQL hatası söylemiyor.
    /// </summary>
    private static ProductEntryRejection DuplicateSizeFromDatabase(CompleteProductRequest req)
    {
        var values = req.Sizes?.Select(s => ProductEntryRules.Clean(s?.Value)).ToList() ?? [];
        var compare = CultureInfo.InvariantCulture.CompareInfo;
        const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType;
        for (var i = 0; i < values.Count; i++)
        for (var j = i + 1; j < values.Count; j++)
            if (values[i] is { } a && values[j] is { } b
                && compare.Compare(VariantValues.Normalize(a), VariantValues.Normalize(b), options) == 0)
                return ProductEntryRules.DuplicateSize(a, b, j);

        return ProductEntryRules.DuplicateSizeUnlocated;
    }

    /// <summary>
    /// Fotoğraf anahtarı indeksinin ihlali (eşzamanlı bir yazım aynı anahtarı aldı): istekteki anahtarlardan
    /// <c>ProductPhotos</c>'ta şimdi bulunan ilkinin sırası <see cref="ProductEntryRules.PhotoKeyInvalid"/>; hiçbiri
    /// bulunamazsa alan liste düzeyinde (<see cref="ProductEntryRules.PhotoKeyUnlocated"/>).
    /// </summary>
    private async Task<ProductEntryRejection> PhotoKeyFromDatabaseAsync(CompleteProductRequest req, CancellationToken ct)
    {
        var keys = req.Photos?.Select(p => p?.ObjectKey).ToList() ?? [];
        var wanted = keys.OfType<string>().ToList();
        var taken = (await _db.ProductPhotos.AsNoTracking()
                .Where(p => wanted.Contains(p.ObjectKey))
                .Select(p => p.ObjectKey)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);                                   // veritabanının eşit saydığı her satır

        for (var i = 0; i < keys.Count; i++)
            if (keys[i] is { } key && taken.Contains(key))
                return ProductEntryRules.PhotoKeyInvalid(i);

        return ProductEntryRules.PhotoKeyUnlocated;
    }

    /// <summary>
    /// Bir yazım denemesi (§6.1.6). <c>now</c> bu denemede alınır; ürün kimliği üstünde Exclusive yapı kilidi
    /// alınamazsa (aynı kimlikle başka bir istek sürüyor) <c>false</c>. SK işlemin içinde okunur; barkod numaraları
    /// <b>tek</b> ayırmadan: bedenlere istek sırasıyla, <c>''</c> hedefinin ürün barkodu ayırmanın sonunda (§6.1.8).
    /// Kart bedenleri, kodu, fotoğrafları ve ürün barkodu satırıyla gezinme listeleri üzerinden tek <c>Add</c>'le
    /// eklenir; hareketler ve istek günlüğü kendi kümelerine. Tek <c>SaveChanges</c>, sonra commit. Kayıt hatası
    /// dışarı fırlar.
    /// </summary>
    /// <remarks>
    /// Beden, kod ve fotoğraf satırlarının <c>LicenseId</c>'sinin yabancı anahtarı yok: unutulursa SQL sessizce
    /// <see cref="Guid.Empty"/> yazar, sayım görüntüsü bedeni görmez. Bu yüzden her satırda açıkça atanır.
    /// </remarks>
    private async Task<bool> TryWriteAsync(CompleteProductRequest req, Guid licenseId, Guid productId, byte[] digest,
        IReadOnlyList<ProbedPhoto> photos, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await using var transaction = await ProductStructureLock.BeginAsync(_db, ct);
        if (!await new ProductStructureLock(_db).AcquireAsync(licenseId, productId, ProductLockMode.Exclusive, ct))
            return false;

        var codes = await _db.Products
            .Where(p => p.LicenseId == licenseId)
            .Select(p => p.Code)
            .ToListAsync(ct);

        // Validate'ten geçti: bedenliyse liste dolu ve öğeler boş değil, ad ve fiyat var.
        var hasSizes = req.HasSizes!.Value;
        var numbers = await NewProductNumbers.AllocateAsync(
            _barcodes, licenseId, hasSizes ? req.Sizes!.Count : 1, withProductBarcode: true, ct);

        var product = new Product
        {
            Id = productId,
            LicenseId = licenseId,
            CategoryId = req.CategoryId,
            Code = StockCodeSequence.Next(codes),
            Name = ProductEntryRules.Clean(req.Name)!,
            DefaultPrice = req.DefaultPrice!.Value,
            Cost = req.CostSpecified ? req.Cost : null,
            ShelfLocation = ProductEntryRules.Clean(req.ShelfLocation),
            // Eksen istekten okunmaz: bedenli kart tek izleyici ekseni "Beden", bedensiz kart eksensiz (§6.1.2).
            Axis1Name = hasSizes ? ProductEntryRules.SizeAxisName : null,
            Axis1Role = hasSizes ? AxisRole.Viewer : null,
            IsArchived = false,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var operatorId = User.GetOperatorId();
        var movements = new List<StockMovement>();
        if (hasSizes)
        {
            var sizes = req.Sizes!;
            for (var i = 0; i < sizes.Count; i++)
            {
                var size = sizes[i]!;
                var variant = new ProductVariant
                {
                    Id = Guid.NewGuid(),
                    LicenseId = licenseId,
                    ProductId = productId,
                    Axis1Value = ProductEntryRules.Clean(size.Value)!,
                    Barcode = numbers.VariantBarcodes[i],
                    // Toplu ucun "isActive yoksa pasif" kuralı devralınmaz.
                    IsActive = true,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                product.Variants.Add(variant);
                // Adedi 0 ya da boş beden açılır, hareket yazılmaz; bedenli kartta ürün geneline satır yazılmaz.
                if (size.Quantity is { } quantity && quantity >= 1)
                    movements.Add(StockEntryRow.Create(
                        licenseId, productId, variant.Id, quantity, null, null, operatorId, now));
            }
        }
        else
        {
            product.Variants.Add(BuildAutoVariant(product, now, numbers.VariantBarcodes[0]));
            // Bedensiz kartın adedi ürün genelinedir (varyant boş), stok anahtarıyla aynı.
            if (req.Quantity is { } quantity && quantity >= 1)
                movements.Add(StockEntryRow.Create(licenseId, productId, null, quantity, null, null, operatorId, now));
        }

        if (ProductEntryRules.Clean(req.BroadcastCode) is { } code)
            product.BroadcastCodes.Add(new ProductBroadcastCode
            {
                Id = Guid.NewGuid(),
                LicenseId = licenseId,
                ProductId = productId,
                SellerAxisValue = null,
                // Kırpılmış yazım; normalize sütunu SyncDerivedColumns doldurur.
                Code = code,
                CreatedAt = now,
            });

        for (var i = 0; i < photos.Count; i++)
            product.Photos.Add(new ProductPhoto
            {
                Id = Guid.NewGuid(),
                LicenseId = licenseId,
                ProductId = productId,
                ObjectKey = photos[i].ObjectKey,
                ContentType = photos[i].ContentType,
                SizeBytes = photos[i].SizeBytes,
                Width = photos[i].Width,
                Height = photos[i].Height,
                SortOrder = i,
                CreatedAt = now,
            });

        // Ürün barkodu (barkod tasarımı §5.3): uç satıcı ekseni kuramaz, hedef hep ''. Bedensizde de otomatik satırın
        // numarası ürün barkodu yapılmaz; ayrı numaradır.
        product.TargetBarcodes.Add(ProductBarcodeRules.NewRow(product, null, numbers.ProductBarcode!, now));

        // Çocuklar yalnız gezinme listelerinde: ayrıca DbSet'e eklenmez (yanıtta çift satır tuzağı, SaveProductAsync).
        _db.Products.Add(product);
        _db.StockMovements.AddRange(movements);
        _db.SalesCommandLogs.Add(new SalesCommandLog
        {
            CommandId = productId,
            LicenseId = licenseId,
            ReplicaId = SalesCommandService.PanelReplicaId,
            Kind = ProductEntryRules.LogKind,
            RequestHash = digest,
            Status = SalesCommandLog.StatusApplied,
            // Yalnız kimlik: ad ve kod yok.
            ResultJson = JsonSerializer.Serialize(new { productId }),
            CreatedAt = now,
        });

        await _db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Kimliğin istek günlüğündeki karşılığı (§6.1.5 tablosu). Satır yoksa <c>null</c>: istek ilk gönderim sayılır.
    /// Başka lisansın ya da başka türün satırı <c>product-id-conflict</c> (kimlik bilgisi sızdırılmaz); kart silinmişse
    /// <c>product-create-gone</c>; özet bayt bayt aynıysa 200 ve kartın güncel hâli (maliyet maskesi bu isteğin
    /// erişimiyle), değilse <c>product-create-conflict</c> ve kimlik. Hiçbir şey yazmaz.
    /// </summary>
    private async Task<IActionResult?> ReplayAsync(Guid licenseId, Guid productId, byte[] digest, CancellationToken ct)
    {
        var logged = await _db.SalesCommandLogs.AsNoTracking().SingleOrDefaultAsync(c => c.CommandId == productId, ct);
        if (logged is null) return null;
        if (logged.LicenseId != licenseId || logged.Kind != ProductEntryRules.LogKind)
            return Reject(ProductEntryRules.IdConflict);

        var product = await LoadAsync(productId, licenseId, ct);
        if (product is null) return Reject(ProductEntryRules.CreateGone);

        return logged.RequestHash.AsSpan().SequenceEqual(digest)
            ? Ok(await ToDtoAsync(product, ct))
            : Reject(ProductEntryRules.CreateConflict, productId);
    }

    /// <summary>
    /// Kod (<paramref name="code"/>, kırpılmış) bu lisansta bir kartta mı (emekli kodlar dahil, normalize
    /// karşılaştırma). Öyleyse kodu tutan kart ve sahibini SK'sı ve adıyla, yazım farkını ve renk ekini söyleyen ret.
    /// Sahip satırı yoksa ya da sahibin kartı okunamazsa <c>null</c>: kod serbest sayılır, son bekçi benzersiz indeks.
    /// </summary>
    private async Task<(Guid HolderProductId, ProductEntryRejection Rejection)?> CodeTakenAsync(
        string code, Guid licenseId, CancellationToken ct)
    {
        var holder = await BroadcastCodeRules
            .Holding(_db.ProductBroadcastCodes.AsNoTracking(), licenseId, SearchNormalizer.Normalize(code))
            .FirstOrDefaultAsync(ct);
        if (holder is null) return null;

        var label = await BroadcastCodeRules.OwnerLabelAsync(_db, holder, ct);
        if (label is null) return null;

        return (holder.ProductId, ProductEntryRules.CodeTaken(code, holder.Code, label, holder.SellerAxisValue));
    }

    /// <summary>Günlük satırının sonucu: ret kodu (<c>title</c>) ya da durum kodu.</summary>
    private static string OutcomeOf(IActionResult result) => result switch
    {
        ObjectResult { Value: ProblemDetails p } => p.Title ?? "?",
        IStatusCodeActionResult { StatusCode: { } status } => status.ToString(CultureInfo.InvariantCulture),
        _ => "?",
    };

    /// <summary>
    /// Yeni uçların reddi: <c>title</c> kod, <c>detail</c> sahibin dilinde cümle; alan hatasında uzantı <c>field</c>,
    /// verilmişse uzantı <c>productId</c>.
    /// </summary>
    private ObjectResult Reject(ProductEntryRejection rejection, Guid? productId = null)
    {
        var result = Problem(title: rejection.Title, detail: rejection.Detail, statusCode: rejection.Status);
        if (rejection.Field is not null) ((ProblemDetails)result.Value!).Extensions["field"] = rejection.Field;
        if (productId is not null) ((ProblemDetails)result.Value!).Extensions["productId"] = productId.Value;
        return result;
    }
}
