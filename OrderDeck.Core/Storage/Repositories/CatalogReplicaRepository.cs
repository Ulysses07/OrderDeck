using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using OrderDeck.Core.Catalog;
using OrderDeck.Shared.Text;

namespace OrderDeck.Core.Storage.Repositories;

/// <summary>
/// Sunucu kataloğunun yerel salt-okunur replikası. Tek yazarı
/// <c>CatalogSyncService</c>; kullanıcı arayüzü buraya asla yazmaz.
/// </summary>
public sealed class CatalogReplicaRepository
{
    private readonly IDbConnectionFactory _factory;

    public CatalogReplicaRepository(IDbConnectionFactory factory) => _factory = factory;

    // Kartın çözümü ve nesilleri aynı SQLite görüntüsünden okunur. WAL'da okuma
    // yazarı bekletmez. Son onay ise etiketin zaten aldığı yazma kilidiyle okunur.
    internal T ReadSnapshot<T>(Func<IDbTransaction, T> read)
    {
        using var conn = _factory.Open();
        using var tx = ((SqliteConnection)conn).BeginTransaction(deferred: true);
        return read(tx);
    }

    internal static IReadOnlyDictionary<string, long> Generations(IDbTransaction tx, IEnumerable<string> targets) =>
        tx.Connection!.Query<(string Target, long Generation)>(
            "SELECT Target, Generation FROM CatalogSaleGeneration WHERE Target IN @targets",
            new { targets }, tx).ToDictionary(row => row.Target, row => row.Generation);

    internal static string SaleScope(string productId, string? sellerValue) =>
        productId + ":" + SearchNormalizer.Normalize(sellerValue);

    // Çözümleyici satıcı eksenine göre süzer. Başka renge eklenen satırlar
    // bu rengin seçenek sırasını veya barkodun seçtiği ilk kodu değiştirmez.
    // Ürün barkodu da beden barkodu gibi 'barcode:' + ham numaraya bağlanır:
    // kart kod dışı girdide o anahtarı zaten bağlıyor (CatalogSaleTarget).
    private const string SaleFacts = """
        WITH Options AS (
            SELECT v.*, sale_scope(v.ProductId, CASE WHEN p.Axis1Role = 1 THEN v.Axis1Value
                                                     WHEN p.Axis2Role = 1 THEN v.Axis2Value END) AS Scope
            FROM CatalogVariant v JOIN CatalogProduct p ON p.Id = v.ProductId
            WHERE v.IsActive = 1
        ), Codes AS (
            SELECT sale_scope(ProductId, SellerAxisValue) AS Scope, Code, SortOrder
            FROM CatalogBroadcastCode
        )
        SELECT 'code:' || CodeNormalized AS Target, json_array(ProductId, Code, SellerAxisValue) AS Value
        FROM CatalogBroadcastCode
        UNION ALL SELECT 'codes:' || Scope, first_value(Code) OVER (PARTITION BY Scope ORDER BY SortOrder, Code)
        FROM Codes
        UNION ALL SELECT 'product:' || Id, json_array(Axis1Role, Axis1Name, Axis2Role, Axis2Name, DefaultPrice)
        FROM CatalogProduct
        UNION ALL SELECT 'barcode:' || Barcode, json_array(ProductId, Id, Axis1Value, Axis2Value)
        FROM CatalogVariant WHERE IsActive = 1 AND Barcode IS NOT NULL
        UNION ALL SELECT 'variant:' || Id, json_array(ProductId, Axis1Value, Axis2Value)
        FROM CatalogVariant WHERE IsActive = 1
        UNION ALL SELECT 'options:' || Scope, json_array(Id, Axis1Value, Axis2Value,
            row_number() OVER (PARTITION BY Scope ORDER BY SortOrder))
        FROM Options
        UNION ALL SELECT 'barcode:' || Barcode, json_array(ProductId, SellerAxisValue)
        FROM CatalogProductBarcode
        """;

    /// <summary>
    /// Replikayı baştan yazar. <b>Kısmi çağrılmamalı</b>: çağıran, sunucudan
    /// gelen TAM anlık görüntüyü elinde topladıktan sonra bir kez çağırır.
    /// Ağ yarıda koparsa hiç çağrılmaz ve replika eski hâliyle kullanılabilir
    /// kalır — yarım liste yazmak, silinmemiş ürünleri silmek olurdu.
    /// </summary>
    public void Replace(
        IReadOnlyList<CatalogProduct> products,
        IReadOnlyList<CatalogVariant> variants,
        IReadOnlyList<CatalogCategory> categories,
        IReadOnlyList<CatalogBroadcastCode> broadcastCodes,
        IReadOnlyList<CatalogProductBarcode>? productBarcodes = null)
        => TryReplace(products, variants, categories, broadcastCodes, () => true, productBarcodes);

    /// <summary>Son denetim yalnız bellekteki lisans seçimini okur. Değişmişse
    /// eski turun verisi ve satış nesilleri birlikte geri alınır.
    ///
    /// <para><paramref name="productBarcodes"/> verilmezse ürün barkodu tablosu
    /// <b>boş kalır</b> (eski sunucu, kapalı bayrak): silme koşulsuz, yoksa
    /// silinen ve arşivlenen ürünlerin numaraları hayalet kalırdı.</para></summary>
    public bool TryReplace(
        IReadOnlyList<CatalogProduct> products,
        IReadOnlyList<CatalogVariant> variants,
        IReadOnlyList<CatalogCategory> categories,
        IReadOnlyList<CatalogBroadcastCode> broadcastCodes,
        Func<bool> canCommit,
        IReadOnlyList<CatalogProductBarcode>? productBarcodes = null)
    {
        using var conn = _factory.Open();
        ((SqliteConnection)conn).CreateFunction<string, string?, string>("sale_scope", SaleScope, isDeterministic: true);
        using var tx = conn.BeginTransaction();
        conn.Execute($"CREATE TEMP TABLE PreviousSaleFacts AS {SaleFacts}", transaction: tx);

        // Silme sırası önemsiz (FK yok — replikada bütünlüğü sunucu garanti
        // ediyor, yerel cascade kurmak yanlış güven verirdi), ama hepsi AYNI
        // transaction'da: yarı silinmiş bir replika hiç yoktan kötüdür.
        conn.Execute("DELETE FROM CatalogProductBarcode", transaction: tx);
        conn.Execute("DELETE FROM CatalogBroadcastCode", transaction: tx);
        conn.Execute("DELETE FROM CatalogVariant", transaction: tx);
        conn.Execute("DELETE FROM CatalogProduct", transaction: tx);
        conn.Execute("DELETE FROM CatalogCategory", transaction: tx);

        // DefaultPrice decimal olarak doğrudan bağlanıyor (ShipmentRepository'deki
        // gibi ara (double) cast'i YOK). Microsoft.Data.Sqlite decimal'i invariant
        // kültürde TEXT olarak bağlar; kolonun REAL affinity'si bunu sayıya çevirir.
        // Çift dönüşüm (decimal→double→REAL) yuvarlama hatası üretebileceğinden bu
        // yaklaşım bilinçli olarak ShipmentRepository'den farklı tutuluyor.
        if (products.Count > 0)
            conn.Execute(
                """
                INSERT INTO CatalogProduct
                    (Id, CategoryId, Code, CodeNormalized, Name, DefaultPrice,
                     ShelfLocation, Axis1Name, Axis1Role, Axis2Name, Axis2Role,
                     CoverPhotoKey, UpdatedAt)
                VALUES
                    (@Id, @CategoryId, @Code, @CodeNormalized, @Name, @DefaultPrice,
                     @ShelfLocation, @Axis1Name, @Axis1Role, @Axis2Name, @Axis2Role,
                     @CoverPhotoKey, @UpdatedAt)
                """,
                products, tx);

        if (variants.Count > 0)
            conn.Execute(
                """
                INSERT INTO CatalogVariant
                    (Id, ProductId, Axis1Value, Axis2Value, Barcode, IsActive, SortOrder)
                VALUES
                    (@Id, @ProductId, @Axis1Value, @Axis2Value, @Barcode, @IsActive, @SortOrder)
                """,
                variants.Select(v => new
                {
                    v.Id, v.ProductId, v.Axis1Value, v.Axis2Value, v.Barcode,
                    IsActive = v.IsActive ? 1 : 0,
                    v.SortOrder
                }).ToList(), tx);

        if (categories.Count > 0)
            conn.Execute(
                """
                INSERT INTO CatalogCategory
                    (Id, ParentCategoryId, Name, Path, SortOrder, IsActive)
                VALUES
                    (@Id, @ParentCategoryId, @Name, @Path, @SortOrder, @IsActive)
                """,
                categories.Select(c => new
                {
                    c.Id, c.ParentCategoryId, c.Name, c.Path, c.SortOrder,
                    IsActive = c.IsActive ? 1 : 0
                }).ToList(), tx);

        if (broadcastCodes.Count > 0)
            conn.Execute(
                """
                INSERT INTO CatalogBroadcastCode
                    (ProductId, SellerAxisValue, Code, CodeNormalized, CreatedAt, SortOrder)
                VALUES
                    (@ProductId, @SellerAxisValue, @Code, @CodeNormalized, @CreatedAt, @SortOrder)
                """,
                broadcastCodes, tx);

        if (productBarcodes is { Count: > 0 })
            conn.Execute(
                """
                INSERT INTO CatalogProductBarcode (ProductId, SellerAxisValue, Barcode)
                VALUES (@ProductId, @SellerAxisValue, @Barcode)
                """,
                productBarcodes, tx);

        // DELETE + INSERT her turda çalışır. Yalnız gerçekten eklenen, silinen veya
        // değişen hedefler ilerler. Geri alındığında nesil de replikayla geri alınır.
        conn.Execute($"""
            WITH CurrentFacts AS ({SaleFacts}),
                 Removed AS (SELECT * FROM PreviousSaleFacts EXCEPT SELECT * FROM CurrentFacts),
                 Added AS (SELECT * FROM CurrentFacts EXCEPT SELECT * FROM PreviousSaleFacts)
            INSERT INTO CatalogSaleGeneration (Target, Generation)
            SELECT Target, 1 FROM (SELECT Target FROM Removed UNION SELECT Target FROM Added) WHERE true
            ON CONFLICT(Target) DO UPDATE SET Generation = Generation + 1;
            DROP TABLE PreviousSaleFacts;
            """, transaction: tx);
        if (!canCommit()) return false;
        tx.Commit();
        return true;
    }

    /// <summary>
    /// Operatörün yazdığı kodu bulur. İğne saklanan kolonla <b>aynı</b>
    /// fonksiyondan geçiyor: büyük/küçük harf ve Türkçe harf farkı önemsiz,
    /// ardışık boşluklar sadeleşiyor.
    ///
    /// <c>LIMIT 1</c> savunma amaçlı: indeks unique değil (bkz. göç 025), yani
    /// beklenmedik bir çakışmada arama patlamak yerine ilk satırı verir.
    /// İkincil <c>Id</c> anahtarı, aynı Code'u taşıyan iki satırın sırasını
    /// deterministik yapar.
    /// </summary>
    public CatalogProduct? FindByCode(string? code)
    {
        var needle = SearchNormalizer.Normalize(code);
        if (needle.Length == 0) return null;

        using var conn = _factory.Open();
        return conn.Query<ProductRow>(
            $"SELECT {ProductColumns} FROM CatalogProduct WHERE CodeNormalized = @needle "
          + "ORDER BY Code, Id LIMIT 1",
            new { needle })
            .Select(Map).FirstOrDefault();
    }

    /// <summary>
    /// Operatörün kod kutusuna yazdığı <b>yayın kodunu</b> bulur. İğne saklanan
    /// kolonla aynı normalizasyondan geçiyor: büyük/küçük harf ve Türkçe harf
    /// farkı önemsiz, ardışık boşluklar sadeleşir.
    ///
    /// <c>LIMIT 1</c> savunma amaçlı: indeks unique değil (bkz. göç 027).
    /// Beklenmedik bir çakışmada patlamak yerine sunucunun sırasındaki ilk
    /// (= en yeni) kodu verir; <c>ProductId</c> ikincil anahtarı sırayı
    /// deterministik yapar.
    /// </summary>
    public CatalogBroadcastCode? FindBroadcastCode(string? code, IDbTransaction? tx = null)
    {
        var needle = SearchNormalizer.Normalize(code);
        if (needle.Length == 0) return null;

        using var conn = tx is null ? _factory.Open() : null;
        return (tx?.Connection ?? conn!).Query<BroadcastCodeRow>(
            """
            SELECT ProductId, SellerAxisValue, Code, CodeNormalized, CreatedAt, SortOrder
            FROM CatalogBroadcastCode
            WHERE CodeNormalized = @needle
            ORDER BY SortOrder, ProductId LIMIT 1
            """,
            new { needle }, tx)
            .Select(r => new CatalogBroadcastCode(
                r.ProductId, r.SellerAxisValue, r.Code, r.CodeNormalized,
                r.CreatedAt, r.SortOrder))
            .FirstOrDefault();
    }

    /// <summary>Yayın kodundan gelen kimlikle ürünü çeker.</summary>
    public CatalogProduct? GetProductById(string productId, IDbTransaction? tx = null)
    {
        using var conn = tx is null ? _factory.Open() : null;
        return (tx?.Connection ?? conn!).Query<ProductRow>(
            $"SELECT {ProductColumns} FROM CatalogProduct WHERE Id = @productId LIMIT 1",
            new { productId }, tx)
            .Select(Map).FirstOrDefault();
    }

    public IReadOnlyList<CatalogVariant> GetVariants(string productId, IDbTransaction? tx = null)
    {
        using var conn = tx is null ? _factory.Open() : null;
        return (tx?.Connection ?? conn!).Query<VariantRow>(
            """
            SELECT Id, ProductId, Axis1Value, Axis2Value, Barcode, IsActive, SortOrder
            FROM CatalogVariant
            WHERE ProductId = @productId
            ORDER BY SortOrder
            """,
            new { productId }, tx)
            .Select(r => new CatalogVariant(
                r.Id, r.ProductId, r.Axis1Value, r.Axis2Value,
                r.Barcode, r.IsActive == 1, r.SortOrder))
            .ToList();
    }

    /// <summary>
    /// Barkodu birebir eşleşen varyant, yoksa <c>null</c>.
    ///
    /// <para><b>Normalize EDİLMEZ</b> (yayın kodunun aksine): barkod yükü opak
    /// bir dizgi, okutucu onu karakteri karakterine üretiyor. Normalize etmek
    /// "AB12" ile "ab12"yi aynı sayardı — bunlar farklı iki varyant olabilir
    /// ve okutma yanlış ürünü açardı. Yalnız baştaki/sondaki boşluk kırpılır:
    /// okutucular klavye taklidi yapıyor ve sonda bir Enter/boşluk bırakabiliyor.</para>
    ///
    /// <para><c>ORDER BY Id LIMIT 1</c>: benzersizliğin sahibi sunucu, replikada
    /// indeks UNIQUE değil (gerekçesi göç 031'de) — yani çift satır mümkün.
    /// O durumda sorgu patlamak yerine tek satır döndürür, ama <b>her seferinde
    /// AYNI satırı</b>: sırasız <c>LIMIT 1</c> hangi satırın döneceğini SQLite'ın
    /// plan seçimine bırakırdı ve aynı fiziksel etiket iki ayrı anda iki farklı
    /// ürünü açabilirdi. <c>Id</c> birincil anahtar olduğu için tek başına tam
    /// sıra veriyor; kardeş sorgular (<see cref="FindByCode"/>,
    /// <see cref="FindBroadcastCode"/>) anlamlı bir kolonla sıraladıklarından
    /// tekilleştirici ikinci anahtara ihtiyaç duyuyor, burada öyle bir kolon yok
    /// (<c>Barcode</c> zaten <c>WHERE</c>'de sabit).</para>
    ///
    /// <para><b>Pasif varyant da döner</b> — <c>IsActive</c> burada süzülmez.
    /// Sebep: elde tutulan fiziksel etiket bir gerçek, pasifleştirilmiş olması
    /// onu yok saymayı değil, ne yapılacağına ÇAĞIRANIN karar vermesini
    /// gerektirir (sessizce "bulunamadı" demek operatörü etiketin bozuk
    /// olduğuna inandırırdı). <paramref name="activeOnly"/> yalnız satış araması
    /// içindir (<see cref="SearchForSale"/>, plan 2026-12-18 W06): pasif beden
    /// satılamaz, aynı barkodlu pasif ikiz etkin bedenin önüne geçmemeli.</para>
    /// </summary>
    public CatalogVariant? FindVariantByBarcode(string? barcode, IDbTransaction? tx = null, bool activeOnly = false)
    {
        var needle = (barcode ?? string.Empty).Trim();
        if (needle.Length == 0) return null;

        using var conn = tx is null ? _factory.Open() : null;
        return (tx?.Connection ?? conn!).Query<VariantRow>(
            """
            SELECT Id, ProductId, Axis1Value, Axis2Value, Barcode, IsActive, SortOrder
            FROM CatalogVariant
            WHERE Barcode = @needle AND (@activeOnly = 0 OR IsActive = 1)
            ORDER BY Id LIMIT 1
            """,
            new { needle, activeOnly }, tx)
            .Select(r => new CatalogVariant(
                r.Id, r.ProductId, r.Axis1Value, r.Axis2Value,
                r.Barcode, r.IsActive == 1, r.SortOrder))
            .FirstOrDefault();
    }

    /// <summary>
    /// Numarası birebir eşleşen ürün barkodu satırı, yoksa <c>null</c>.
    ///
    /// <para>Beden barkodu gibi <b>normalize edilmez</b>, yalnız baştaki/sondaki
    /// boşluk kırpılır (gerekçe <see cref="FindVariantByBarcode"/>'da). Baştaki
    /// sıfırları düşmüş numara eşleşmez.</para>
    ///
    /// <para><c>ORDER BY ProductId, SellerAxisValue LIMIT 1</c>: replikada UNIQUE
    /// yok (göç 057), çift satır mümkün; aynı etiket her okumada aynı hedefi
    /// açmalı.</para>
    /// </summary>
    public CatalogProductBarcode? FindProductBarcode(string? barcode, IDbTransaction? tx = null)
    {
        var needle = (barcode ?? string.Empty).Trim();
        if (needle.Length == 0) return null;

        using var conn = tx is null ? _factory.Open() : null;
        // Üç kolon da TEXT: Dapper kaydı doğrudan kurar, ara satır sınıfı gerekmez.
        return (tx?.Connection ?? conn!).Query<CatalogProductBarcode>(
            """
            SELECT ProductId, SellerAxisValue, Barcode
            FROM CatalogProductBarcode
            WHERE Barcode = @needle
            ORDER BY ProductId, SellerAxisValue LIMIT 1
            """,
            new { needle }, tx)
            .FirstOrDefault();
    }

    /// <summary>
    /// Ürünün yayın kodları, sunucunun verdiği sırayla.
    ///
    /// <para>Barkod okutma yolu için: barkod varyanta, varyant ürüne çözülüyor
    /// ama akışın geri kalanı bir YAYIN KODU bekliyor.</para>
    ///
    /// <para><b>Sıra ne DEĞİL:</b> panelde elle dizilmiş bir sıra yok — böyle
    /// bir özellik hiç yapılmadı. <c>SortOrder</c> senkron sırasında dizi
    /// indeksinden atanıyor (<c>CatalogSyncService</c>) ve sunucu kodları
    /// <c>CreatedAt</c>'e göre AZALAN gönderiyor
    /// (<c>LicensesWpfCatalogPullController</c>). Yani <c>SortOrder = 0</c>
    /// <b>en son eklenen kod</b> demek.</para>
    ///
    /// <para><b>Çağırana uyarı — eksen:</b> eksenli üründe ilk kodu almak
    /// yanlış; her eksen değerinin kendi kodu var, çağıran
    /// <c>SellerAxisValue</c> üzerinden eşleştirmeli.</para>
    ///
    /// <para><b>Çağırana uyarı — emekli kodlar:</b> tek bir kırılımın da
    /// birden çok satırı olabilir. Kod değişikliği güncelleme değil YENİ
    /// SATIR; eski satır kodu rezerve tutmaya devam ettiği için silinmiyor ve
    /// buraya da iniyor. Sıralama sayesinde ilk satır GÜNCEL olan; "eksensiz
    /// ürün = tek kod" diye düşünen çağıran yanılır.</para>
    /// </summary>
    public IReadOnlyList<CatalogBroadcastCode> GetBroadcastCodes(string productId, IDbTransaction? tx = null)
    {
        using var conn = tx is null ? _factory.Open() : null;
        return (tx?.Connection ?? conn!).Query<BroadcastCodeRow>(
            """
            SELECT ProductId, SellerAxisValue, Code, CodeNormalized, CreatedAt, SortOrder
            FROM CatalogBroadcastCode
            WHERE ProductId = @productId
            ORDER BY SortOrder, Code
            """,
            new { productId }, tx)
            .Select(r => new CatalogBroadcastCode(
                r.ProductId, r.SellerAxisValue, r.Code, r.CodeNormalized,
                r.CreatedAt, r.SortOrder))
            .ToList();
    }

    /// <summary>
    /// Ürünün ürün barkodu satırları. Sıra <c>SellerAxisValue, Barcode</c>
    /// (NULL önce): çözümleyicinin seçimi her okumada aynı satırı versin.
    /// </summary>
    public IReadOnlyList<CatalogProductBarcode> GetProductBarcodes(string productId, IDbTransaction? tx = null)
    {
        using var conn = tx is null ? _factory.Open() : null;
        return (tx?.Connection ?? conn!).Query<CatalogProductBarcode>(
            """
            SELECT ProductId, SellerAxisValue, Barcode
            FROM CatalogProductBarcode
            WHERE ProductId = @productId
            ORDER BY SellerAxisValue, Barcode
            """,
            new { productId }, tx)
            .ToList();
    }

    /// <summary><see cref="SearchForSale"/>'in en kısa iğnesi (normalleştirilmiş hâliyle; sunucunun satış araması
    /// gibi).</summary>
    public const int MinSaleQueryLength = 2;

    /// <summary>
    /// Müşteri kartının "Ürün ekle" araması (plan 2026-12-18 W06; panelin satış aramasıyla aynı dar alan, D12): SK
    /// kodu ya da ürün adı <see cref="SearchNormalizer.Normalize"/>'dan geçmiş iğneyi içerir, ya da etkin bir varyantın
    /// ya da bir hedefin ürün barkodu yazılanla birebir aynıdır.
    ///
    /// <para>Kod ve ad bellekte süzülür: SQLite'ta Türkçe harf katlaması yok, adın normalleştirilmiş kopyası da
    /// saklanmıyor. Barkod <b>normalize edilmez</b>, yalnız kırpılır (<see cref="FindVariantByBarcode"/> ile aynı
    /// gerekçe). Pasif varyantın barkodu ürünü getirmez: o beden satılamaz. Replikada arşivli ürün yoktur (sunucu
    /// göndermez).</para>
    ///
    /// <para>Sıra: barkodla bulunan önce, sonra SK kodu ve <c>Id</c> (kararlı). İğne
    /// <see cref="MinSaleQueryLength"/>'ten kısaysa boş döner.</para>
    /// </summary>
    public IReadOnlyList<CatalogProduct> SearchForSale(string query, int take = 20)
    {
        var needle = SearchNormalizer.Normalize(query);
        if (needle.Length < MinSaleQueryLength || take <= 0) return [];
        var barcode = (query ?? string.Empty).Trim();

        using var conn = _factory.Open();
        var byBarcode = conn.Query<string>(
            """
            SELECT ProductId FROM CatalogVariant WHERE IsActive = 1 AND Barcode = @barcode
            UNION SELECT ProductId FROM CatalogProductBarcode WHERE Barcode = @barcode
            """,
            new { barcode }).ToHashSet(StringComparer.Ordinal);
        return conn.Query<ProductRow>($"SELECT {ProductColumns} FROM CatalogProduct")
            .Select(Map)
            .Where(p => byBarcode.Contains(p.Id)
                        || SearchNormalizer.Normalize(p.Code).Contains(needle, StringComparison.Ordinal)
                        || SearchNormalizer.Normalize(p.Name).Contains(needle, StringComparison.Ordinal))
            .OrderBy(p => byBarcode.Contains(p.Id) ? 0 : 1)
            .ThenBy(p => p.Code, StringComparer.Ordinal)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .Take(take)
            .ToList();
    }

    public IReadOnlyList<CatalogCategory> GetCategories()
    {
        using var conn = _factory.Open();
        return conn.Query<CategoryRow>(
            """
            SELECT Id, ParentCategoryId, Name, Path, SortOrder, IsActive
            FROM CatalogCategory ORDER BY Path
            """)
            .Select(r => new CatalogCategory(
                r.Id, r.ParentCategoryId, r.Name, r.Path, r.SortOrder, r.IsActive == 1))
            .ToList();
    }

    /// <summary>Önbellekte tutulması gereken canlı fotoğraf anahtarları.</summary>
    public IReadOnlyList<string> CoverPhotoKeys()
    {
        using var conn = _factory.Open();
        return conn.Query<string>(
            "SELECT DISTINCT CoverPhotoKey FROM CatalogProduct "
          + "WHERE CoverPhotoKey IS NOT NULL AND CoverPhotoKey <> '' ORDER BY CoverPhotoKey")
            .ToList();
    }

    private const string ProductColumns =
        "Id, CategoryId, Code, CodeNormalized, Name, DefaultPrice, ShelfLocation, "
      + "Axis1Name, Axis1Role, Axis2Name, Axis2Role, CoverPhotoKey, UpdatedAt";

    private static CatalogProduct Map(ProductRow r) => new(
        r.Id, r.CategoryId, r.Code, r.CodeNormalized, r.Name, r.DefaultPrice,
        r.ShelfLocation, r.Axis1Name, r.Axis1Role, r.Axis2Name, r.Axis2Role,
        r.CoverPhotoKey, r.UpdatedAt);

    // SQLite INTEGER -> Int64 döner; Dapper bunu record kurucusunun int
    // parametresine bağlayamaz. Daraltma bu ara sınıflarda yapılıyor
    // (bkz. ShipmentRepository.Row — repodaki yerleşik kural).
    private sealed class ProductRow
    {
        public string Id { get; init; } = "";
        public string? CategoryId { get; init; }
        public string Code { get; init; } = "";
        public string CodeNormalized { get; init; } = "";
        public string Name { get; init; } = "";
        public decimal DefaultPrice { get; init; }
        public string? ShelfLocation { get; init; }
        public string? Axis1Name { get; init; }
        public int? Axis1Role { get; init; }
        public string? Axis2Name { get; init; }
        public int? Axis2Role { get; init; }
        public string? CoverPhotoKey { get; init; }
        public long UpdatedAt { get; init; }
    }

    private sealed class VariantRow
    {
        public string Id { get; init; } = "";
        public string ProductId { get; init; } = "";
        public string? Axis1Value { get; init; }
        public string? Axis2Value { get; init; }
        public string? Barcode { get; init; }
        public int IsActive { get; init; }
        public int SortOrder { get; init; }
    }

    private sealed class BroadcastCodeRow
    {
        public string ProductId { get; init; } = "";
        public string? SellerAxisValue { get; init; }
        public string Code { get; init; } = "";
        public string CodeNormalized { get; init; } = "";
        public long CreatedAt { get; init; }
        public int SortOrder { get; init; }
    }

    private sealed class CategoryRow
    {
        public string Id { get; init; } = "";
        public string? ParentCategoryId { get; init; }
        public string Name { get; init; } = "";
        public string Path { get; init; } = "";
        public int SortOrder { get; init; }
        public int IsActive { get; init; }
    }
}
