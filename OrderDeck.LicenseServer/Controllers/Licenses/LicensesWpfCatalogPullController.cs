using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.Catalog;

namespace OrderDeck.LicenseServer.Controllers.Licenses;

/// <summary>
/// WPF'in yerel katalog kopyasını beslediği uç. <b>Tam anlık görüntü</b>,
/// artımlı değil.
///
/// Neden artımlı değil: panelden ürün ve varyant silinebiliyor; <c>since</c>
/// imleci silmeleri hiç göremez ve WPF'te hayalet satır bırakır — o satır da
/// yayında yanlış ürüne eşleşir. Katalog lisans başına yüzler mertebesinde
/// olduğu için tam sayfalı çekme hem ucuz hem kendini onarıcı.
/// </summary>
[ApiController]
[Route("api/v1/licenses/{licenseId:guid}/catalog")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class LicensesWpfCatalogPullController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly IBroadcastMediaStorage _storage;
    private readonly ILogger<LicensesWpfCatalogPullController> _log;
    private readonly bool _productBarcodes;

    public LicensesWpfCatalogPullController(
        LicenseDbContext db,
        IBroadcastMediaStorage storage,
        ILogger<LicensesWpfCatalogPullController> log,
        IOptions<ProductBarcodeOptions> productBarcodes)
    {
        _db = db;
        _storage = storage;
        _log = log;
        _productBarcodes = productBarcodes.Value.Enabled;
    }

    // VariantCode/Axis1Code/Axis2Code alanları burada YOKTUR ve geri gelmemeli.
    // Kavram sunucudan 920c40c ile silindi; bir süre "geçici uyum kalkanı"
    // olarak telde taşındılar. Sürüm arkeolojisi (2026-09-14) kalkanın hiçbir
    // saha sürümünü korumadığını gösterdi: bu alanları okuyan replika şeması
    // (SQLite göç 025, VariantCode NOT NULL) yalnız 026/027 ile birlikte,
    // ilk kez v0.8.0'da sahaya çıktı — o sürümün DTO'sunda alanlar zaten yok.
    // v0.7.1 ve öncesinde katalog senkronu hiç yoktu, bu uç hiç çağrılmıyordu.
    public sealed record CatalogVariantDto(
        Guid Id,
        string? Axis1Value,
        string? Axis2Value,
        string? Barcode,
        bool IsActive);

    /// <summary>
    /// Yayın kodunun tel modeli. <c>CodeNormalized</c> de gönderiliyor:
    /// eşleştirmeyi WPF yapıyor ve normalleştirmeyi orada bir kez daha
    /// uygulamak, iki tanımın zamanla ayrışması demekti — kural sunucuda
    /// tanımlı, telde taşınıyor.
    /// </summary>
    public sealed record CatalogBroadcastCodeDto(
        string? SellerAxisValue, string Code, string CodeNormalized, DateTimeOffset CreatedAt);

    /// <summary>
    /// Bir hedefin ürün barkodu (tasarım §5.1): satıcı ekseni değeri satırın ham yazımıyla, satıcı ekseni yoksa
    /// <c>null</c>; numara 10 haneli, sayaçtan.
    /// </summary>
    public sealed record CatalogProductBarcodeDto(string? SellerAxisValue, string Barcode);

    public sealed record CatalogCategoryDto(
        Guid Id,
        Guid? ParentCategoryId,
        string Name,
        string Path,
        int SortOrder,
        bool IsActive);

    /// <param name="Id">Ürün birincil anahtarı.</param>
    /// <param name="CategoryId">Bağlı kategori; kategorisiz ürünlerde null.</param>
    /// <param name="Code">Ürün kodu.</param>
    /// <param name="Name">Görünen ad.</param>
    /// <param name="NameSearch">Arama için normalleştirilmiş ad (büyük harf, Türkçe karakterler ASCII'ye dönüştürülmüş).</param>
    /// <param name="DefaultPrice">Varsayılan satış fiyatı.</param>
    /// <param name="ShelfLocation">Raf konumu; girilmemişse null.</param>
    /// <param name="Axis1Name">Birinci boyut adı (örn. "Beden").</param>
    /// <param name="Axis1Role">Birinci boyut rolü; yoksa null.</param>
    /// <param name="Axis2Name">İkinci boyut adı; yoksa null.</param>
    /// <param name="Axis2Role">İkinci boyut rolü; yoksa null.</param>
    /// <param name="UpdatedAt">Son değişiklik zaman damgası.</param>
    /// <param name="CoverPhotoKey">
    /// Kapak fotoğrafının R2 nesne anahtarı (en küçük <c>SortOrder</c>);
    /// fotoğraf yoksa null. <b>Önbellek anahtarı budur</b> — URL değil.
    /// </param>
    /// <param name="CoverPhotoUrl">
    /// Aynı nesne için <b>5 dakika</b> geçerli imzalı indirme adresi.
    /// Saklanmamalı; çekme döngüsünün hemen ardından indirilip
    /// <c>CoverPhotoKey</c> altına önbelleklenmeli.
    /// </param>
    /// <param name="Variants">Ürüne ait varyantlar; varyantsız ürün yoktur.</param>
    /// <param name="BroadcastCodes">
    /// Ürünün TÜM yayın kodları, emekliler dahil, en yeni başta. Emekliler
    /// bilerek gönderiliyor: izleyici eski yayın videosundaki kodu bugün
    /// yazabilir ve o kod hâlâ aynı ürünü gösteriyor.
    /// </param>
    /// <param name="ProductBarcodes">
    /// Ürünün canlı hedeflerinin ürün barkodları (<see cref="ProductBarcodeRules"/>), normalize değere göre ordinal,
    /// <c>""</c> önce. Bayrak (<c>ProductBarcodes:Enabled</c>) kapalıyken <c>null</c> ve telde yok; açıkken her zaman
    /// dizi (boş olabilir). Alan ürün düzeyinde ve sonda: <c>Variants</c>'a girmez.
    /// </param>
    public sealed record CatalogProductDto(
        Guid Id,
        Guid? CategoryId,
        string Code,
        string Name,
        string NameSearch,
        decimal DefaultPrice,
        string? ShelfLocation,
        string? Axis1Name, int? Axis1Role,
        string? Axis2Name, int? Axis2Role,
        DateTimeOffset UpdatedAt,
        string? CoverPhotoKey,
        string? CoverPhotoUrl,
        List<CatalogVariantDto> Variants,
        List<CatalogBroadcastCodeDto> BroadcastCodes,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<CatalogProductBarcodeDto>? ProductBarcodes = null);

    /// <summary>
    /// Ürün kataloğunun sayfalı anlık görüntüsü. Sayfalama <b>Id üstünde keyset</b>:
    /// <c>OrderBy(Id).Where(Id &gt; after)</c>. Offset kullanılmıyor — sayfalar
    /// arasında araya giren bir kayıt satır atlatırdı.
    /// </summary>
    /// <param name="licenseId">Katalogu çekilecek lisans.</param>
    /// <param name="after">Son alınan ürünün Id'si; ilk sayfada verilmez.</param>
    /// <param name="take">Varsayılan 200, üst sınır 500.</param>
    /// <param name="ct">İstek iptal jetonu.</param>
    [HttpGet("products")]
    public async Task<IActionResult> Products(
        Guid licenseId,
        [FromQuery] Guid? after,
        [FromQuery] int take = 200,
        CancellationToken ct = default)
    {
        var customerId = User.GetTenantCustomerId();
        var ownsLicense = await _db.Licenses
            .AnyAsync(l => l.Id == licenseId && l.CustomerId == customerId, ct);
        if (!ownsLicense) return NotFound();

        take = Math.Clamp(take, 1, 500);

        var q = _db.Products
            .Where(p => p.LicenseId == licenseId && !p.IsArchived);
        if (after is not null)
            q = q.Where(p => p.Id.CompareTo(after.Value) > 0);

        // Maliyet (Cost) bilerek dışarda: WPF'in eşleştirme ve kart gösterimi
        // için gerekmiyor, kâr hesabı panelde yapılıyor.
        var page = await q
            .OrderBy(p => p.Id)
            .Take(take)
            .Select(p => new
            {
                Card = new CatalogProductDto(
                    p.Id, p.CategoryId, p.Code, p.Name, p.NameSearch,
                    p.DefaultPrice, p.ShelfLocation,
                    p.Axis1Name, p.Axis1Role == null ? null : (int?)p.Axis1Role,
                    p.Axis2Name, p.Axis2Role == null ? null : (int?)p.Axis2Role,
                    p.UpdatedAt,
                    // Kapak = en küçük SortOrder (ayrı IsCover bayrağı bilerek yok).
                    p.Photos.OrderBy(x => x.SortOrder)
                            .Select(x => x.ObjectKey).FirstOrDefault(),
                    null,  // CoverPhotoUrl — ikinci aşamada, materyalizasyondan sonra imzalanarak doldurulur.
                    // Sıralama BİLEREK burada yok — SQL'e çevrilirdi ve sırayı
                    // veritabanının collation'ına bağlardı. Materyalizasyondan
                    // sonra, aşağıdaki döngüde bellekte SizeOrder ile sıralanıyor.
                    p.Variants
                        .Select(v => new CatalogVariantDto(
                            v.Id, v.Axis1Value, v.Axis2Value, v.Barcode, v.IsActive))
                        .ToList(),
                    // Varyantların aksine bu sıralama SQL'de kalabiliyor: CreatedAt
                    // bir tarih, sırası collation'dan bağımsız. Sıra yine de tel
                    // sözleşmesinin parçası — WPF'e "en yeni başta" diye veriliyor
                    // ve orada yeniden sıralanmıyor.
                    p.BroadcastCodes
                        .OrderByDescending(x => x.CreatedAt)
                        // Guid tie-break'i belirsiz; kararın gerekçesi
                        // PanelBroadcastCodesController.Get'te yazılı.
                        .ThenByDescending(x => x.Id)
                        .Select(x => new CatalogBroadcastCodeDto(
                            x.SellerAxisValue, x.Code, x.CodeNormalized, x.CreatedAt))
                        .ToList(),
                    // ProductBarcodes — aşağıdaki döngüde bellekte, bayrağa göre doldurulur.
                    // İfade ağacında isteğe bağlı parametre kullanılamaz (CS0854): açıkça null.
                    null),
                // Ürün barkodu satırları ürünle aynı projeksiyonda, aynı SQL deyiminde okunur
                // (tasarım §5.6). Canlı süzgeç SQL'de değil bellekte: hedef anahtarının iki
                // sütunu BIN2 ve SQL'de hiçbir sütunla karşılaştırılmıyor (ProductBarcodeRules).
                Targets = p.TargetBarcodes
                    .Select(t => new { t.SellerAxisName, t.SellerAxisValue, t.SellerAxisValueNorm, t.Barcode })
                    .ToList(),
            })
            .ToListAsync(ct);

        // Varyant sırası TEL SÖZLEŞMESİNİN parçası: CatalogPullDtos'ta yazdığı gibi
        // "dizideki konum sıralamanın kendisidir" — WPF geleni yeniden SIRALAMIYOR,
        // dizi indeksini SortOrder olarak yazıyor. Bu yüzden sıra veritabanının
        // collation'ına bağlı OLAMAZ: bugünkü SQL Server harf/aksan duyarsız,
        // PostgreSQL duyarlı; göç günü aynı katalog farklı sırada gelir ve WPF'teki
        // varyant listesi iki senkron arasında sessizce yeniden dizilirdi. Sıralama
        // bu yüzden SQL'de değil burada — belleğe alındıktan sonra, SizeOrder ile —
        // yapılıyor; sonuç sağlayıcıdan ve kültürden bağımsız, deterministik.
        //
        // Kural panelin ürün ve stok kartındakiyle aynı karşılaştırıcı: küçükten
        // büyüğe — harf merdiveni (S, M, L, XL …), sonra sayılar değerine göre,
        // sonra öbür adlar normalize yazıyla; önce 1. eksen, sonra 2. eksen,
        // eşitlikte kimlik (toplam sıra). Bedenler masaüstünde de panelde de aynı
        // sırada durur.
        //
        // Norm değerler tel modelinde taşınmıyor. Yalnız sıralamak için DTO'ya alan
        // eklemek yerine SizeOrder ham değeri SearchNormalizer ile yeniden
        // normalleştiriyor: kolonu dolduran fonksiyonun ta kendisi
        // (LicenseDbContext.SyncDerivedColumns), yani sonuç kolonla birebir aynı ve
        // istemci sözleşmesi genişlemiyor.
        //
        // Ürün barkodları da burada kurulur: yalnız canlı satırlar, kural tek yardımcıda
        // (ProductBarcodeRules.Live), sıra normalize değere göre ordinal. Alan BİLEREK
        // ürün düzeyinde ve sonda, `variants`'a girmez: eski masaüstü oraya giren her
        // satırı gerçek beden sayar (kart, etiket, sipariş hedefi). Bayrak kapalıyken
        // null: alan telde hiç yok, masaüstü bugünkü gibi davranır.
        var rows = new List<CatalogProductDto>(page.Count);
        foreach (var item in page)
        {
            var card = item.Card;
            rows.Add(card with
            {
                Variants = [.. SizeOrder.Sort(card.Variants, v => v.Axis1Value, v => v.Axis2Value, v => v.Id)],
                ProductBarcodes = _productBarcodes
                    ? ProductBarcodeRules.Live(
                            card.Axis1Name, (AxisRole?)card.Axis1Role, card.Axis2Name, (AxisRole?)card.Axis2Role,
                            card.Variants.Select(v => (v.Axis1Value, v.Axis2Value)),
                            item.Targets.Select(t => new ProductTargetBarcode
                            {
                                SellerAxisName = t.SellerAxisName,
                                SellerAxisValue = t.SellerAxisValue,
                                SellerAxisValueNorm = t.SellerAxisValueNorm,
                                Barcode = t.Barcode,
                            }))
                        .Select(t => new CatalogProductBarcodeDto(t.SellerAxisValue, t.Barcode))
                        .ToList()
                    : null,
            });
        }

        // İmzalama YEREL bir HMAC, ağ çağrısı değil — sayfa başına en çok 500
        // imza mikrosaniyeler sürer. Yine de fotoğrafsız ürünler atlanıyor.
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].CoverPhotoKey is not { Length: > 0 } key) continue;

            // İmzalama hatası sayfayı düşürmesin: CoverPhotoUrl null kalır, döngü
            // devam eder, uç yine 200 döner. Hata yutulmuyor — ürün verisi ve
            // CoverPhotoKey akar; istemci elindeki önbelleği korur. Alternatifi
            // R2 kimlik bilgisi eksik bir sunucuda bütün kataloğun kurulamamasıdır.
            try
            {
                rows[i] = rows[i] with
                {
                    CoverPhotoUrl = await _storage.CreateDownloadUrlAsync(key, ct)
                };
            }
            // Yalnız GERÇEK iptal fırlatılır. Koşulsuz bir OperationCanceledException
            // dalı, depolama bir gün ağ çağrısı yapmaya başlarsa (R2 zaman aşımı →
            // ct iptal edilmemişken TaskCanceledException) sayfayı yine düşürürdü.
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex,
                    "Kapak fotoğrafı imzalanamadı, CoverPhotoUrl null bırakıldı. Key={Key}", key);
            }
        }

        return Ok(rows);
    }

    /// <summary>
    /// Kategori ağacının tamamı. <b>Sayfalama yok</b>: derinlik
    /// <c>CatalogLimits.CategoryMaxDepth</c> ile sınırlı ve ağaç lisans başına
    /// onlar mertebesinde — sayfalamak, çözdüğünden çok karmaşıklık getirirdi.
    ///
    /// Pasif kategoriler de dönüyor: ürün pasif bir kategoriye bağlı kalmış
    /// olabilir ve WPF'te adının kaybolması "kategori yok" gibi görünürdü.
    /// Sıralama <c>Path</c> üstünde — ata her zaman çocuğundan önce gelir.
    /// </summary>
    [HttpGet("categories")]
    public async Task<IActionResult> Categories(Guid licenseId, CancellationToken ct = default)
    {
        var customerId = User.GetTenantCustomerId();
        var ownsLicense = await _db.Licenses
            .AnyAsync(l => l.Id == licenseId && l.CustomerId == customerId, ct);
        if (!ownsLicense) return NotFound();

        var rows = await _db.Categories
            .Where(c => c.LicenseId == licenseId)
            .OrderBy(c => c.Path)
            .Select(c => new CatalogCategoryDto(
                c.Id, c.ParentCategoryId, c.Name, c.Path, c.SortOrder, c.IsActive))
            .ToListAsync(ct);

        return Ok(rows);
    }
}
