using System.Data;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Shared.Text;

namespace OrderDeck.Core.Catalog;

/// <summary>
/// Yayın kodunu çözer. Operatörün kod kutusuna yazdığı kod ürünü <b>ve</b> satıcı
/// ekseninin değerini birlikte belirler; geriye kalan tek serbestlik izleyici
/// ekseni olur — yorumdan çıkarılacak şey tam olarak odur.
///
/// Hem ürün kartı hem sipariş akışı bu sınıfı kullanır: kartta görünen varyant
/// listesiyle çekmecede seçilebilen değerlerin ayrışması mümkün olmamalı.
/// </summary>
public sealed class BroadcastCodeResolver
{
    // Sunucudaki AxisRole enum'ının sayısal karşılıkları (Product.cs).
    // Replika bunları ham int olarak taşıyor; paylaşılan bir enum yok.
    private const int SellerRole = 1;
    private const int ViewerRole = 2;

    private readonly CatalogReplicaRepository _repo;

    public BroadcastCodeResolver(CatalogReplicaRepository repo) => _repo = repo;

    public CatalogSaleTarget Capture(string? code)
    {
        var raw = code?.Trim() ?? "";
        return raw.Length == 0 ? CatalogSaleTarget.Empty : _repo.ReadSnapshot(tx => Capture(raw, tx));
    }

    internal CatalogSaleTarget Capture(string raw, IDbTransaction tx)
    {
        if (raw.Length == 0) return CatalogSaleTarget.Empty;
        var direct = _repo.FindBroadcastCode(raw, tx);
        var hit = direct is not null ? new BarcodeHit(direct, null) : ResolveByBarcode(raw, tx);
        return new CatalogSaleTarget(raw, ResolveProduct(hit.Code, tx), direct is null, tx, hit.Uncoded);
    }

    /// <summary>
    /// Kutuya yazılan/okutulan metni çözer.
    ///
    /// <para><b>Sıra:</b> yayın kodu → beden barkodu → ürün barkodu —
    /// operatörün ağzından çıkan kod, elindeki parçadan önce gelir; basılı her
    /// beden etiketi de ürün etiketinden önce, bugünkü gibi davranır.</para>
    ///
    /// <para><b>Bu sıra estetik değil, TAŞIYICI.</b> Çakışmada kod kazanıyor,
    /// yani barkodun sahibi ürüne bu yolla ERİŞİLEMEZ olur. Sırayı çevirmek
    /// daha kötüsünü yapardı: operatörün söylediği koda başkasının etiketi
    /// gölge düşürürdü. Sıra testlerle sabit
    /// (<c>Yayin_kodu_barkoda_gore_oncelikli</c>: kod barkoddan önce;
    /// <c>Yayin_kodu_ve_beden_barkodu_urun_barkodundan_once</c>: beden
    /// barkodu ürün barkodundan önce).</para>
    ///
    /// <para><b>Çakışma sunucuda ÖNLENİYOR:</b> lisans içinde iki uzay ayrık
    /// tutuluyor — sayaç barkodunun biçimi (10 haneli saf sayı) yayın kodu
    /// olarak yasak, elle yazılan barkod var olan bir kodla aynı olamıyor
    /// (<c>barcode-shadows-broadcast-code</c>), yayın kodu da var olan bir
    /// barkodla aynı olamıyor (<c>code-shadows-barcode</c>). Bekçiler geriye
    /// dönük DEĞİL: onlardan önce yazılmış veride çakışma hâlâ mümkün, bu
    /// yüzden yukarıdaki öncelik kuralı yaşamaya devam ediyor.</para>
    ///
    /// <para><b>İki arama aynı kutuda buluşuyor ama farklı eşleşme kuralları
    /// kullanıyor:</b> yayın kodu NORMALİZE edilerek aranıyor (büyük harf +
    /// Türkçe katlama), barkod BİREBİR (opak yük, gerekçesi
    /// <c>CatalogReplicaRepository.FindVariantByBarcode</c>'da). Sonuç: kod
    /// tarafı geniş, barkod tarafı dar. Sayaç barkodları saf rakam olduğu
    /// için etkilenmiyor; elle yazılan <c>abc-12</c> barkodu ise kutuya
    /// <c>ABC-12</c> diye yazılırsa eşleşmez.</para>
    /// </summary>
    public BroadcastCodeResolution? Resolve(string? code) => Capture(code).Resolution;

    private BroadcastCodeResolution? ResolveProduct(CatalogBroadcastCode? hit, IDbTransaction tx)
    {
        if (hit is null) return null;

        var product = _repo.GetProductById(hit.ProductId, tx);
        // Kod var ama ürün yok: replika tutarsız (olmaması gereken durum, ama
        // replika UNIQUE/FK kurmadığı için imkânsız değil). Sessizce
        // "bilinmeyen kod" davranışına düşüyoruz — çökmek yerine.
        if (product is null) return null;

        var sellerAxis = AxisIndexOf(product, SellerRole);
        var viewerAxis = AxisIndexOf(product, ViewerRole);

        var variants = _repo.GetVariants(product.Id, tx)
            .Where(v => v.IsActive)
            .Where(v => sellerAxis == 0
                     || Same(AxisValue(v, sellerAxis), hit.SellerAxisValue))
            .ToList();

        var viewerValues = viewerAxis == 0
            ? Array.Empty<string>()
            : variants.Select(v => AxisValue(v, viewerAxis))
                      .Where(v => !string.IsNullOrWhiteSpace(v))
                      .Select(v => v!.Trim())
                      // Sıra varyant sırasından gelir (SortOrder), alfabetik
                      // değil: sunucudaki sıralama tek doğru kaynak.
                      .Distinct(StringComparer.OrdinalIgnoreCase)
                      .ToArray();

        // Hedefin numarası aynı okuma anında (çekmece depoya gitmez). Anahtar
        // şeklin kendisi: satıcı eksenli üründe boş anahtar numara almaz.
        var key = HasSellerAxis(product) ? SearchNormalizer.Normalize(hit.SellerAxisValue) : "";
        var productBarcode = HasSellerAxis(product) && key.Length == 0
            ? null
            : _repo.GetProductBarcodes(product.Id, tx)
                .FirstOrDefault(b => SearchNormalizer.Normalize(b.SellerAxisValue) == key)?.Barcode;

        // Ürün etiketinin kodu hedefin güncel kodu (§5.9), ortak kuyruktan aynı
        // okuma anında: kutuya emekli kod elle yazıldıysa kart ve satış o kodu
        // kullanır, etiket emekli kodu basmaz.
        var currentCode = productBarcode is null
            ? null
            : CodeForTarget(product, hit.SellerAxisValue, tx).Code?.Code ?? hit.Code;

        return new BroadcastCodeResolution(
            product,
            hit.Code,
            hit.SellerAxisValue,
            viewerAxis == 0 ? null : AxisName(product, viewerAxis),
            viewerAxis,
            variants,
            viewerValues,
            productBarcode,
            currentCode);
    }

    /// <summary>
    /// Barkodu (önce beden barkodu, sonra ürün barkodu) hedefin güncel
    /// <see cref="CatalogBroadcastCode"/>'una indirger.
    ///
    /// <para><b>Neden koda indirgeniyor:</b> beden barkodu da ürün barkodu da
    /// bir hedefi (ürün + satıcı ekseni değeri) gösteriyor ama kartın ve
    /// sipariş akışının tamamı bir yayın kodu üzerinden çalışıyor. Barkodu koda
    /// çevirince aşağıdaki gövde — varyant süzme, izleyici ekseni, stok
    /// rozetleri — hiç değişmeden çalışıyor. Ayrı bir çözümleme dalı yazsaydık
    /// yollar zamanla ayrışırdı; iki barkod yolu da bu yüzden ortak kuyruğu
    /// (<see cref="CodeForTarget"/>) kullanıyor. Yöntem bir
    /// <see cref="BarcodeHit"/> döner: hedefin güncel kodu ya da kodsuz
    /// hedefin sebebi.</para>
    ///
    /// <para><b>Pasif varyant reddedilir.</b> <c>FindVariantByBarcode</c>
    /// pasif varyantı da döndürüyor (kararı çağırana bırakıyor) — karar
    /// burada: reddetmek. Kabul etseydik kart açılır ama okutulan kırılım
    /// listede olmazdı (gövde <c>IsActive</c> süzüyor); operatör kart
    /// açıldığı için parçanın satılabilir olduğuna inanıp kodu izleyicilere
    /// söyler, hata ancak yorumdan gelen sipariş varyanta çevrilemediğinde —
    /// yani yayının ortasında, izleyici parçayı çoktan istemişken — ortaya
    /// çıkardı. Boş isabet dönmek (kod yok, sebep yok; kart açılmaz)
    /// operatörü yanlış anda değil, güvenli anda durduruyor.
    /// <c>FindVariantByBarcode</c>'un doc'u tam da bunun bedelini
    /// uyarıyor — "sessizce bulunamadı demek operatörü etiketin bozuk olduğuna
    /// inandırır" — ve o bedel burada BİLEREK kabul ediliyor: yanlış kırılımla
    /// yayına devam etmek, bir etiketi boşuna şüpheli saymaktan pahalı.
    /// Sebep alanı artık var (<see cref="CatalogSaleTarget.Uncoded"/>), ama
    /// pasif beden onu bilerek taşımaz: bugünkü ileti kalır.</para>
    ///
    /// <para><b>Kodu olmayan hedef reddedilir</b> (çözüm <c>null</c>): kart
    /// yayın kodunu gösteriyor, kodu olmayan bir ürünü açmak operatöre
    /// izleyicilere söyleyecek kodu olmayan bir ürün göstermek olurdu. Kart
    /// yine açılmaz, ama sebep <see cref="CatalogSaleTarget.Uncoded"/>'a
    /// yazılır ve kart "yayın kodu yok" der.</para>
    ///
    /// <para><b>İlk eşleşen kod = GÜNCEL kod, sıralamaya bağımlı.</b> Bir
    /// ürünün aynı kırılımında birden çok kod satırı olabilir: kod değişikliği
    /// güncelleme değil YENİ SATIR (eskisi kodu rezerve tutmaya devam eder) ve
    /// emekli satırlar da WPF'e iniyor. Ortak kuyruktaki <c>codes[0]</c> /
    /// <c>FirstOrDefault</c> güncel kodu veriyor çünkü zincirin tamamı öyle
    /// kurulu: sunucu <c>CreatedAt</c> AZALAN gönderir → <c>CatalogSyncService</c>
    /// dizi indeksini <c>SortOrder</c> yapar → <c>GetBroadcastCodes</c>
    /// <c>ORDER BY SortOrder</c> der. <b>O <c>ORDER BY</c> gösterim uğruna
    /// değiştirilirse</b> (ör. <c>ORDER BY Code</c>) burası sessizce EMEKLİ bir
    /// kodu karta yazar; operatör izleyicilere panelde artık görünmeyen bir kod
    /// söyler. Kural teste bağlı: <c>Barkod_emekli_degil_guncel_kodu_verir</c>.</para>
    ///
    /// <para>Satıcı ekseni eşleşmesi C#'ta, <see cref="Same"/> ile: SQLite'ta
    /// Türkçe katlama yok, SQL'de karşılaştırmak "İ/ı" çiftlerini kaçırırdı.</para>
    /// </summary>
    // Beden barkodu ürün barkodundan önce (Claude'un kararı 10). Bulunan pasif beden bugünkü gibi reddedilir, sebep taşımaz.
    private BarcodeHit ResolveByBarcode(string barcode, IDbTransaction tx)
    {
        var variant = _repo.FindVariantByBarcode(barcode, tx);
        if (variant is not null)
        {
            if (!variant.IsActive) return default;
            var product = _repo.GetProductById(variant.ProductId, tx);
            return product is null ? default : CodeForTarget(product, AxisValue(variant, AxisIndexOf(product, SellerRole)), tx);
        }
        var row = _repo.FindProductBarcode(barcode, tx);
        if (row is null) return default;
        var owner = _repo.GetProductById(row.ProductId, tx);
        // Şekil sunucunun SellerAxis tanımıyla; '' satırı satıcı eksenli üründe, değerli satır eksensiz üründe reddedilir.
        if (owner is null || HasSellerAxis(owner) != HasValue(row.SellerAxisValue)) return default;
        return CodeForTarget(owner, row.SellerAxisValue, tx);
    }

    // Ortak kuyruk (§5.8): kod yoksa "yayın kodu yok"; satıcı ekseni yoksa codes[0], varsa Same() ile eşleşen kod.
    private BarcodeHit CodeForTarget(CatalogProduct product, string? sellerValue, IDbTransaction tx)
    {
        var codes = _repo.GetBroadcastCodes(product.Id, tx);
        var sellerAxis = AxisIndexOf(product, SellerRole);
        var code = sellerAxis == 0 ? codes.FirstOrDefault() : codes.FirstOrDefault(c => Same(c.SellerAxisValue, sellerValue));
        return code is not null ? new BarcodeHit(code, null) : new BarcodeHit(null, new UncodedTarget(sellerAxis == 0 ? null : sellerValue));
    }

    private static int AxisIndexOf(CatalogProduct p, int role) =>
        p.Axis1Role == role ? 1 : p.Axis2Role == role ? 2 : 0;

    // Şekil denetimi sunucunun SellerAxis tanımıyla (Domain/Product.cs): eksen adı
    // boş değil ve rolü Satıcı. AxisIndexOf adı yok saydığı için burada kullanılmaz.
    private static bool HasSellerAxis(CatalogProduct p) =>
        (!string.IsNullOrEmpty(p.Axis1Name) && p.Axis1Role == SellerRole)
        || (!string.IsNullOrEmpty(p.Axis2Name) && p.Axis2Role == SellerRole);

    private static bool HasValue(string? sellerValue) => SearchNormalizer.Normalize(sellerValue).Length > 0;

    private readonly record struct BarcodeHit(CatalogBroadcastCode? Code, UncodedTarget? Uncoded);

    internal static string? AxisValue(CatalogVariant v, int axis) =>
        axis == 1 ? v.Axis1Value : axis == 2 ? v.Axis2Value : null;

    private static string? AxisName(CatalogProduct p, int axis) =>
        axis == 1 ? p.Axis1Name : axis == 2 ? p.Axis2Name : null;

    internal static bool Same(string? a, string? b) =>
        SearchNormalizer.Normalize(a) == SearchNormalizer.Normalize(b);
}

/// <summary>
/// Tanınan barkodun hedefi kodsuz: kart "yayın kodu yok" der
/// (<see cref="CatalogSaleTarget.Uncoded"/>).
/// </summary>
/// <param name="SellerAxisValue">
/// Hedefin satıcı ekseni değeri ("Mavi"); ürünün satıcı ekseni yoksa <c>null</c>.
/// </param>
public sealed record UncodedTarget(string? SellerAxisValue);

/// <summary>Çözülmüş yayın kodu; kart ve sipariş akışı bunu paylaşır.</summary>
/// <param name="Code">Operatörün yazdığı kodun kanonik hâli ("Ateş").</param>
/// <param name="ViewerAxisIndex">1, 2 veya 0 (izleyici ekseni yok).</param>
/// <param name="Variants">Satıcı ekseni değerine göre süzülmüş aktif varyantlar.</param>
/// <param name="ViewerAxisValues">Varyant sırasında, tekilleştirilmiş izleyici değerleri.</param>
/// <param name="ProductBarcode">
/// Hedefin (ürün + satıcı ekseni değeri) ürün barkodu numarası, çözümle aynı
/// okuma anında; yoksa <c>null</c>. Çekmece depoya gitmeden bunu okur.
/// </param>
/// <param name="CurrentCode">
/// Hedefin güncel yayın kodu, panelde yazıldığı gibi; ürün etiketi bunu basar.
/// Kutuya emekli bir kod elle yazıldıysa <c>Code</c>'dan ayrılır (kart ve satış
/// yazılan kodu kullanır). Çözümle aynı okuma anında; <c>ProductBarcode</c>
/// <c>null</c> ise <c>null</c>.
/// </param>
public sealed record BroadcastCodeResolution(
    CatalogProduct Product,
    string Code,
    string? SellerAxisValue,
    string? ViewerAxisName,
    int ViewerAxisIndex,
    IReadOnlyList<CatalogVariant> Variants,
    IReadOnlyList<string> ViewerAxisValues,
    string? ProductBarcode = null,
    string? CurrentCode = null)
{
    public bool HasViewerAxis => ViewerAxisIndex != 0;

    public bool HasAnyAxis => Product.Axis1Name is not null || Product.Axis2Name is not null;

    /// <summary>
    /// Sipariş satırına yazılacak varyant kimliği.
    /// <list type="bullet">
    /// <item>Ürünün hiç ekseni yoksa <b>null</b> — stok ürün düzeyinden düşer
    /// (kabul kriteri 11). Replikada tek bir varyant satırı olsa bile bilerek
    /// null: panel de o ürünü "Ürün geneli" kovasında gösteriyor.</item>
    /// <item>Yalnız satıcı ekseni varsa süzme zaten tek varyant bırakır.</item>
    /// <item>İzleyici ekseni varsa değer varyanta çevrilir.</item>
    /// </list>
    /// </summary>
    public string? ResolveVariantId(string? viewerAxisValue)
    {
        if (!HasAnyAxis) return null;

        if (!HasViewerAxis)
            return Variants.Count == 1 ? Variants[0].Id : null;

        if (string.IsNullOrWhiteSpace(viewerAxisValue)) return null;

        return Variants.FirstOrDefault(v =>
            BroadcastCodeResolver.Same(
                BroadcastCodeResolver.AxisValue(v, ViewerAxisIndex), viewerAxisValue))?.Id;
    }
}
