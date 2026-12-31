using FluentAssertions;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Shared.Text;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Catalog;

public class BroadcastCodeResolverTests
{
    // Renk = satıcı ekseni (1), Beden = izleyici ekseni (2).
    private static CatalogProduct Elbise() => new(
        "p1", null, "SK00001", "SK00001", "Elbise", 100m, null,
        "Renk", 1, "Beden", 2, null, 0);

    private static CatalogVariant V(string id, string renk, string beden, bool active = true) =>
        new(id, "p1", renk, beden, null, active, 0);

    private static BroadcastCodeResolver Build(
        CatalogProduct product,
        IReadOnlyList<CatalogVariant> variants,
        IReadOnlyList<CatalogBroadcastCode> codes,
        IReadOnlyList<CatalogProductBarcode>? productBarcodes = null)
        => Build(new[] { product }, variants, codes, productBarcodes);

    /// <summary>
    /// Çok ürünlü kurulum. Tek ürünle kurulan testler bir metnin hangi YOLDAN
    /// (kod mu barkod mu) çözüldüğünü ayırt edemiyor: iki yol da aynı ürüne
    /// varıyor ve sıra ters çevrilse bile sonuç değişmiyor. Yolları ayırmak
    /// için metnin sahiplerinin farklı ürünler olması gerekiyor.
    /// </summary>
    private static BroadcastCodeResolver Build(
        IReadOnlyList<CatalogProduct> products,
        IReadOnlyList<CatalogVariant> variants,
        IReadOnlyList<CatalogBroadcastCode> codes,
        IReadOnlyList<CatalogProductBarcode>? productBarcodes = null)
    {
        // Şema önce göç ettirilmeli: tablolar olmadan her sorgu patlar.
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new CatalogReplicaRepository(db);

        // SortOrder'ı dizideki konumdan veriyoruz — CatalogSyncService de tam
        // olarak bunu yapıyor. Testlerin çoğu sırayı doğruluyor ve GetVariants
        // "ORDER BY SortOrder" diyor; hepsine 0 verseydik sıra SQLite'ın eşitlik
        // durumundaki davranışına kalırdı, ki bu bir sözleşme değil.
        repo.Replace(
            products,
            variants.Select((v, i) => v with { SortOrder = i }).ToList(),
            Array.Empty<CatalogCategory>(),
            codes,
            productBarcodes);
        return new BroadcastCodeResolver(repo);
    }

    private static string Numara(int n) => n.ToString("D10");
    private static CatalogProduct OrnekElbise() => Elbise() with { Name = "Örnek Elbise" };   // Renk satıcı, Beden izleyici
    private static CatalogProduct BedenliElbise() => new(
        "p1", null, "SK00001", "SK00001", "Örnek Elbise", 100m, null, "Beden", 2, null, null, null, 0);
    private static CatalogProduct Eksensiz(string id, string name) => new(
        id, null, "SK" + id, "SK" + id, name, 50m, null, null, null, null, null, null, 0);
    private static CatalogVariant Beden(string id, string beden, bool active = true) => new(id, "p1", beden, null, null, active, 0);
    private static CatalogBroadcastCode Kod(string productId, string? seller, string code, int sortOrder = 0) =>
        new(productId, seller, code, SearchNormalizer.Normalize(code), 0, sortOrder);
    private static CatalogProductBarcode Pb(string productId, string? seller, int n) => new(productId, seller, Numara(n));

    [Fact]
    public void Kod_urunu_ve_satici_ekseni_degerini_cozer()
    {
        var resolver = Build(
            Elbise(),
            new[] { V("v1", "Siyah", "M"), V("v2", "Beyaz", "M") },
            new[] { new CatalogBroadcastCode("p1", "Siyah", "Ateş", "ATES", 0, 0) });

        // Operatör küçük harf + Türkçe karakterle yazıyor.
        var result = resolver.Resolve("ateş");

        result.Should().NotBeNull();
        result!.Product.Name.Should().Be("Elbise");
        result.SellerAxisValue.Should().Be("Siyah");
        result.ViewerAxisName.Should().Be("Beden");
    }

    [Fact]
    public void Varyantlar_satici_ekseni_degerine_gore_suzulur()
    {
        var resolver = Build(
            Elbise(),
            new[] { V("v1", "Siyah", "S"), V("v2", "Siyah", "M"), V("v3", "Beyaz", "S") },
            new[] { new CatalogBroadcastCode("p1", "Siyah", "Ateş", "ATES", 0, 0) });

        var result = resolver.Resolve("Ateş");

        // "ATEŞ" siyah demek; beyaz varyant bu kodun altında hiç görünmemeli,
        // yoksa operatör kartta olmayan bir bedeni seçebilir.
        result!.Variants.Select(v => v.Id).Should().Equal("v1", "v2");
        result.ViewerAxisValues.Should().Equal("S", "M");
    }

    [Fact]
    public void Pasif_varyant_aday_degildir()
    {
        var resolver = Build(
            Elbise(),
            new[] { V("v1", "Siyah", "S"), V("v2", "Siyah", "M", active: false) },
            new[] { new CatalogBroadcastCode("p1", "Siyah", "Ateş", "ATES", 0, 0) });

        var result = resolver.Resolve("Ateş");

        // Panelde kapatılmış varyant yayında seçilebilir olmamalı.
        result!.ViewerAxisValues.Should().Equal("S");
    }

    [Fact]
    public void Eksensiz_urunde_varyant_kimligi_null()
    {
        var kolye = new CatalogProduct(
            "p1", null, "SK00002", "SK00002", "Kolye", 50m, null,
            null, null, null, null, null, 0);

        var resolver = Build(
            kolye,
            new[] { new CatalogVariant("v1", "p1", null, null, null, true, 0) },
            new[] { new CatalogBroadcastCode("p1", null, "Buz", "BUZ", 0, 0) });

        var result = resolver.Resolve("buz");

        result.Should().NotBeNull();
        result!.HasViewerAxis.Should().BeFalse();
        // Kabul kriteri 11 — eksensiz üründe stok ÜRÜNDEN düşer, varyanttan değil.
        result.ResolveVariantId(null).Should().BeNull();
    }

    [Fact]
    public void Yalniz_satici_ekseni_varsa_varyant_kimligi_belirlenir()
    {
        var canta = new CatalogProduct(
            "p1", null, "SK00003", "SK00003", "Çanta", 250m, null,
            "Renk", 1, null, null, null, 0);

        var resolver = Build(
            canta,
            new[]
            {
                new CatalogVariant("v1", "p1", "Siyah", null, null, true, 0),
                new CatalogVariant("v2", "p1", "Beyaz", null, null, true, 1),
            },
            new[] { new CatalogBroadcastCode("p1", "Siyah", "Ateş", "ATES", 0, 0) });

        var result = resolver.Resolve("Ateş");

        result!.HasViewerAxis.Should().BeFalse();
        // Satıcı ekseni süzmesi tek varyant bıraktığı için kimlik belirlidir.
        result.ResolveVariantId(null).Should().Be("v1");
    }

    [Fact]
    public void Izleyici_ekseni_degeri_varyanta_cevrilir()
    {
        var resolver = Build(
            Elbise(),
            new[] { V("v1", "Siyah", "S"), V("v2", "Siyah", "M") },
            new[] { new CatalogBroadcastCode("p1", "Siyah", "Ateş", "ATES", 0, 0) });

        var result = resolver.Resolve("Ateş");

        // Yorumdan gelen değer küçük harfli olabilir; normalize karşılaştırılır.
        result!.ResolveVariantId("m").Should().Be("v2");
        // Katalogda olmayan beden varyanta çevrilemez.
        result.ResolveVariantId("XXL").Should().BeNull();
    }

    [Fact]
    public void Bilinmeyen_kod_null_doner()
    {
        var resolver = Build(
            Elbise(),
            Array.Empty<CatalogVariant>(),
            Array.Empty<CatalogBroadcastCode>());

        resolver.Resolve("yok").Should().BeNull();
        resolver.Resolve(null).Should().BeNull();
    }

    [Fact]
    public void Barkod_urunu_ve_satici_ekseni_degerini_cozer()
    {
        var sut = Build(Elbise(),
            new[]
            {
                V("v1", "Siyah", "M") with { Barcode = "0000000001" },
                V("v2", "Beyaz", "M") with { Barcode = "0000000002" },
            },
            new[]
            {
                new CatalogBroadcastCode("p1", "Siyah", "ATES", "ATES", 0, 0),
                new CatalogBroadcastCode("p1", "Beyaz", "KAR", "KAR", 0, 1),
            });

        var hit = sut.Resolve("0000000002");

        // Okutulan parça Beyaz; kart Beyaz kırılımını açmalı, ilk kodu değil.
        hit!.Product.Id.Should().Be("p1");
        hit.Code.Should().Be("KAR");
        hit.SellerAxisValue.Should().Be("Beyaz");
    }

    [Fact]
    public void Yayin_kodu_barkoda_gore_oncelikli()
    {
        // Aynı metin hem yayın kodu hem barkod olabilir: elle yazılan barkod
        // herhangi bir metin olabiliyor ve iki uzay arasında çapraz kontrol yok.
        // Çakışmada yayın kodu kazanır — operatörün ağzından çıkan kod, elindeki
        // parçadan önce gelir.
        //
        // İki metin AYRI ürünlerde: aynı üründe olsalardı iki yol da aynı koda
        // varır, sıra ters çevrilse bile test yeşil kalırdı — yani hiçbir şey
        // sınamazdı. Burada tersine çevirmek sonucu p2'den p1'e kaydırır.
        var canta = new CatalogProduct(
            "p2", null, "SK00002", "SK00002", "Çanta", 50m, null,
            null, null, null, null, null, 0);

        var sut = Build(
            new[] { Elbise(), canta },
            new[]
            {
                V("v1", "Siyah", "M") with { Barcode = "ATES" },
                new CatalogVariant("v9", "p2", null, null, "0000000009", true, 0),
            },
            new[]
            {
                new CatalogBroadcastCode("p1", "Siyah", "GECE", "GECE", 0, 0),
                new CatalogBroadcastCode("p2", null, "ATES", "ATES", 0, 0),
            });

        var hit = sut.Resolve("ATES");

        hit!.Product.Id.Should().Be("p2");
        hit.Code.Should().Be("ATES");
    }

    [Fact]
    public void Eksensiz_urunun_kodu_yoksa_barkodu_reddedilir()
    {
        // Eksensiz dal ortak kuyrukta (CodeForTarget) `codes.FirstOrDefault()`
        // diyor: kod yoksa kart açılmaz, sebep "yayın kodu yok" olur. Dal
        // `codes[0]`'a dönerse burası IndexOutOfRange ile ÇÖKER. Eksenli kardeş
        // test (yukarıdaki Yayin_kodu_olmayan_urunun_barkodu_reddedilir) o dala
        // hiç girmediği için bunu tutmuyor — bu test tutuyor.
        //
        // Senaryo gündelik: operatör eksensiz ürünü açar, sunucu barkodu
        // kendiliğinden atar, ama operatör daha yayın kodu vermemiştir ve
        // etiketi okutur.
        var canta = new CatalogProduct(
            "p2", null, "SK00002", "SK00002", "Çanta", 50m, null,
            null, null, null, null, null, 0);

        var sut = Build(canta,
            new[] { new CatalogVariant("v9", "p2", null, null, "0000000009", true, 0) },
            Array.Empty<CatalogBroadcastCode>());

        sut.Resolve("0000000009").Should().BeNull();
        sut.Capture(Numara(9)).Uncoded.Should().Be(new UncodedTarget(null), "eksensiz hedefin etkin beden barkodu da 'yayın kodu yok' der");
    }

    [Fact]
    public void Barkod_emekli_degil_guncel_kodu_verir()
    {
        // Kod değişikliği güncelleme değil YENİ SATIR; eski satır kodu rezerve
        // tutmaya devam ettiği için silinmiyor ve replikaya da iniyor. Yani
        // "eksensiz ürün = tek kod" yanlış.
        //
        // Kurgu bilerek tuzaklı: emekli satır ÖNCE ekleniyor ve alfabetik olarak
        // da önde ("CANTA" < "CANTA2"). GetBroadcastCodes'un "ORDER BY SortOrder"ı
        // düşerse ya da gösterim uğruna "ORDER BY Code"a çevrilirse bu test kırılır
        // — yoksa operatör izleyicilere panelde artık görünmeyen bir kod söylerdi.
        var canta = new CatalogProduct(
            "p2", null, "SK00002", "SK00002", "Çanta", 50m, null,
            null, null, null, null, null, 0);

        var sut = Build(canta,
            new[] { new CatalogVariant("v9", "p2", null, null, "0000000009", true, 0) },
            new[]
            {
                new CatalogBroadcastCode("p2", null, "CANTA", "CANTA", 100, 1),
                new CatalogBroadcastCode("p2", null, "CANTA2", "CANTA2", 200, 0),
            });

        sut.Resolve("0000000009")!.Code.Should().Be("CANTA2");
    }

    [Fact]
    public void Yayin_kodu_olmayan_urunun_barkodu_reddedilir()
    {
        var sut = Build(Elbise(),
            new[] { V("v1", "Siyah", "M") with { Barcode = "0000000001" } },
            Array.Empty<CatalogBroadcastCode>());

        // Kart bir YAYIN KODU gösteriyor; kodu olmayan ürünü açmak, operatöre
        // izleyicilere söyleyeceği kodu olmayan bir ürün göstermek olurdu.
        sut.Resolve("0000000001").Should().BeNull();
    }

    [Fact]
    public void Barkodun_satici_degerine_kod_yoksa_reddedilir()
    {
        var sut = Build(Elbise(),
            new[] { V("v1", "Beyaz", "M") with { Barcode = "0000000002" } },
            new[] { new CatalogBroadcastCode("p1", "Siyah", "ATES", "ATES", 0, 0) });

        // Beyaz kırılımının kodu yok. "ATES"e düşmek yanlış rengi açardı.
        sut.Resolve("0000000002").Should().BeNull();
    }

    [Fact]
    public void Eksensiz_urunde_barkod_tek_koda_coz()
    {
        var product = new CatalogProduct(
            "p2", null, "SK00002", "SK00002", "Çanta", 50m, null,
            null, null, null, null, null, 0);
        var sut = Build(product,
            new[] { new CatalogVariant("v9", "p2", null, null, "0000000009", true, 0) },
            new[] { new CatalogBroadcastCode("p2", null, "CANTA", "CANTA", 0, 0) });

        sut.Resolve("0000000009")!.Code.Should().Be("CANTA");
    }

    [Fact]
    public void Pasif_varyantin_barkodu_reddedilir()
    {
        var sut = Build(Elbise(),
            new[]
            {
                V("v1", "Siyah", "S") with { Barcode = "0000000001" },
                V("v2", "Siyah", "M", active: false) with { Barcode = "0000000002" },
            },
            new[] { new CatalogBroadcastCode("p1", "Siyah", "ATES", "ATES", 0, 0) });

        // Aktif kardeşi okutmak kartı açar...
        sut.Resolve("0000000001")!.Code.Should().Be("ATES");
        // ...ama pasif parçanın etiketi açmaz: kart açılsaydı operatör satışta
        // olmayan bir kırılımı okutmuş olduğunu göremezdi (bkz. karar notu).
        sut.Resolve("0000000002").Should().BeNull();
    }

    [Fact]
    public void Urun_barkodu_hedefin_kartini_butun_bedenlerle_acar_cok_renkte_kendi_rengini()
    {
        var tek = Build(BedenliElbise(), [Beden("v1", "S"), Beden("v2", "M")], [Kod("p1", null, "ATEŞ")], [Pb("p1", null, 7101)]);
        var hit = tek.Resolve(Numara(7101))!;
        hit.Code.Should().Be("ATEŞ");
        hit.ViewerAxisValues.Should().Equal("S", "M");
        hit.ProductBarcode.Should().Be(Numara(7101));
        tek.Resolve("ates")!.ProductBarcode.Should().Be(Numara(7101), "kodla açılan kart da hedefin numarasını taşır");

        var renkli = Build(OrnekElbise(), [V("v1", "Kırmızı", "M"), V("v2", "Mavi", "M"), V("v3", "Mavi", "L")],
            [Kod("p1", "Kırmızı", "ATEŞ"), Kod("p1", "Mavi", "DENİZ", 1)], [Pb("p1", "Kırmızı", 7102), Pb("p1", "Mavi", 7103)]);
        var mavi = renkli.Resolve(Numara(7103))!;
        mavi.Code.Should().Be("DENİZ");
        mavi.SellerAxisValue.Should().Be("Mavi");
        mavi.Variants.Select(v => v.Id).Should().Equal("v2", "v3");
        mavi.ProductBarcode.Should().Be(Numara(7103));
        renkli.Resolve(Numara(7102))!.Code.Should().Be("ATEŞ");
    }

    [Fact]
    public void Yayin_kodu_ve_beden_barkodu_urun_barkodundan_once()
    {
        var sut = Build([BedenliElbise(), Eksensiz("p2", "Örnek Çanta")],
            [Beden("v1", "S"), new CatalogVariant("v9", "p2", null, null, Numara(7104), true, 0)],
            [Kod("p1", null, "ATEŞ"), Kod("p2", null, "ÇANTA"), Kod("p2", null, Numara(7105), 1)],
            [Pb("p1", null, 7104), Pb("p1", null, 7105)]);

        sut.Resolve(Numara(7104))!.Product.Id.Should().Be("p2", "beden barkodu ürün barkodundan önce");
        sut.Resolve(Numara(7105))!.Product.Id.Should().Be("p2", "yayın kodu her şeyden önce");
    }

    [Fact]
    public void Kodsuz_hedef_reddedilir_ve_yayin_kodu_yok_sebebini_tasir()
    {
        var sut = Build([OrnekElbise(), Eksensiz("p2", "Örnek Kolye")],
            [V("v1", "Kırmızı", "M"), V("v2", "Mavi", "M") with { Barcode = Numara(7108) },
             V("v3", "Kırmızı", "L", active: false) with { Barcode = Numara(7109) }],
            [Kod("p1", "Kırmızı", "ATEŞ")], [Pb("p1", "Mavi", 7106), Pb("p2", null, 7107)]);

        var mavi = sut.Capture(Numara(7106));
        mavi.Resolution.Should().BeNull();
        mavi.Uncoded.Should().Be(new UncodedTarget("Mavi"));
        mavi.Code.Should().Be(Numara(7106), "çözülmeyen metin ham hâliyle akar");
        sut.Capture(Numara(7107)).Uncoded.Should().Be(new UncodedTarget(null));
        sut.Capture(Numara(7108)).Uncoded.Should().Be(new UncodedTarget("Mavi"), "etkin beden barkodunun hedefi kodsuz");
        sut.Capture(Numara(7109)).Uncoded.Should().BeNull("pasif beden barkodu bugünkü iletiyi korur");
        sut.Capture("Z999").Uncoded.Should().BeNull();
    }

    [Fact]
    public void Sekli_uymayan_urun_barkodu_reddedilir_adsiz_eksen_satici_sayilmaz()
    {
        var adsiz = Eksensiz("p3", "Örnek Şal") with { Axis1Role = 1 };   // rol Satıcı ama ad yok: sunucuya göre satıcı ekseni yok
        var sut = Build([OrnekElbise(), Eksensiz("p2", "Örnek Kolye"), adsiz], [],
            [Kod("p1", null, "ATEŞ"), Kod("p2", null, "BUZ"), Kod("p3", null, "KAR")],
            [Pb("p1", null, 7110), Pb("p2", "Kırmızı", 7111), Pb("p3", null, 7112)]);

        foreach (var reddedilen in new[] { Numara(7110), Numara(7111) })
        {
            var t = sut.Capture(reddedilen);
            t.Resolution.Should().BeNull();
            t.Uncoded.Should().BeNull();
        }
        sut.Resolve(Numara(7112))!.Code.Should().Be("KAR", "şekil AxisIndexOf ile değil sunucunun tanımıyla ölçülür");
        sut.Resolve(Numara(7112))!.ProductBarcode.Should().Be(Numara(7112), "çekmecenin anahtarı da aynı tanımla: '' satırı numarasını taşır");
        sut.Resolve("ates")!.ProductBarcode.Should().BeNull("şekli uymayan satır çekmeceye de çıkmaz");
    }

    [Fact]
    public void Urun_barkodu_satici_degerini_yazimdan_bagimsiz_eslestirir()
    {
        // Tel ham yazımı taşır: numara satırı "KIRMIZI", kod satırı "Kırmızı" olabilir.
        var sut = Build(OrnekElbise(), [V("v1", "Kırmızı", "M")], [Kod("p1", "Kırmızı", "ATEŞ")], [Pb("p1", "KIRMIZI", 7116)]);

        sut.Resolve("ates")!.ProductBarcode.Should().Be(Numara(7116), "çekmece ürün etiketini kaybetmez");
        sut.Resolve(Numara(7116))!.Code.Should().Be("ATEŞ");
    }

    [Fact]
    public void Butun_bedenleri_pasif_hedef_kod_yazilmis_gibi_acilir()
    {
        var sut = Build(BedenliElbise(), [Beden("v1", "S", active: false), Beden("v2", "M", active: false)],
            [Kod("p1", null, "ATEŞ")], [Pb("p1", null, 7113)]);

        var hit = sut.Resolve(Numara(7113))!;
        hit.Code.Should().Be("ATEŞ");
        hit.Variants.Should().BeEmpty();
    }

    [Fact]
    public void Replikada_urunu_olmayan_urun_barkodu_katalogda_yok()
    {
        var sut = Build(BedenliElbise(), [], [Kod("p1", null, "ATEŞ")], [Pb("p-arsiv", null, 7114)]);

        var t = sut.Capture(Numara(7114));
        t.Resolution.Should().BeNull();
        t.Uncoded.Should().BeNull();
    }

    [Fact]
    public void Urun_barkodu_kod_degisince_guncel_kodla_acilir()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new CatalogReplicaRepository(db);
        var sut = new BroadcastCodeResolver(repo);
        repo.Replace([BedenliElbise()], [Beden("v1", "M")], [], [Kod("p1", null, "ATEŞ")], [Pb("p1", null, 7115)]);
        sut.Resolve(Numara(7115))!.Code.Should().Be("ATEŞ");

        // Kod değişikliği yeni satırdır: emekli ATEŞ replikada kalır, önce yazılır ve alfabetik önde
        // (Barkod_emekli_degil_guncel_kodu_verir kalıbı).
        repo.Replace([BedenliElbise()], [Beden("v1", "M")], [],
            [Kod("p1", null, "ATEŞ", sortOrder: 1), Kod("p1", null, "KOR", sortOrder: 0)], [Pb("p1", null, 7115)]);
        sut.Resolve(Numara(7115))!.Code.Should().Be("KOR", "aynı etiket emekli kodu karta çıkarmaz");
    }

    [Fact]
    public void Elle_yazilan_emekli_kodda_urun_etiketi_guncel_kodu_tasir()
    {
        // Kod değişikliği yeni satırdır: emekli ATEŞ replikada kalır ve kutuya elle yazılınca yine eşleşir
        // (Urun_barkodu_kod_degisince_guncel_kodla_acilir kalıbı). p2'nin de kodu değişti ama numarası yok.
        var sut = Build([BedenliElbise(), Eksensiz("p2", "Örnek Kolye")], [Beden("v1", "M")],
            [Kod("p1", null, "ATEŞ", sortOrder: 1), Kod("p1", null, "KOR", sortOrder: 0),
             Kod("p2", null, "BUZ", sortOrder: 1), Kod("p2", null, "KAR", sortOrder: 0)],
            [Pb("p1", null, 7117)]);

        var elle = sut.Resolve("ateş")!;
        elle.Code.Should().Be("ATEŞ", "kart yazılan kodu gösterir, satış da onu kaydeder");
        elle.CurrentCode.Should().Be("KOR", "ürün etiketi hedefin güncel kodunu basar (§5.9)");
        sut.Resolve(Numara(7117))!.CurrentCode.Should().Be("KOR");
        sut.Resolve("buz")!.CurrentCode.Should().BeNull("numarası olmayan hedefte ürün etiketi yok");
    }

    [Fact]
    public void Elle_yazilan_emekli_kodda_urun_etiketi_satici_degerinin_guncel_kodunu_tasir()
    {
        // Satıcı eksenli üründe güncel kod hedefin kendi renginden seçilir. Sıra bilerek kurgulu:
        // ürünün ilk kodu Mavi'nin DENİZ'i, Kırmızı'nın güncel kodu KOR, emekli ATEŞ en sonda.
        // Satıcı değeri geçirilmezse geri dönüş ATEŞ'i, değer yok sayılırsa DENİZ'i basardı.
        var sut = Build(OrnekElbise(), [V("v1", "Kırmızı", "M"), V("v2", "Mavi", "M")],
            [Kod("p1", "Mavi", "DENİZ", sortOrder: 0), Kod("p1", "Kırmızı", "KOR", sortOrder: 1),
             Kod("p1", "Kırmızı", "ATEŞ", sortOrder: 2)],
            [Pb("p1", "Kırmızı", 7118)]);

        var elle = sut.Resolve("ateş")!;
        elle.Code.Should().Be("ATEŞ", "kart yazılan kodu gösterir");
        elle.SellerAxisValue.Should().Be("Kırmızı");
        elle.ProductBarcode.Should().Be(Numara(7118));
        elle.CurrentCode.Should().Be("KOR", "hedefin (ürün + Kırmızı) güncel kodu; öbür rengin kodu değil");
    }

    [Fact]
    public void Urun_barkodu_bastaki_sifirlari_dusmus_numarayla_eslesmez()
    {
        var sut = Build(BedenliElbise(), [], [Kod("p1", null, "ATEŞ")], [Pb("p1", null, 57)]);

        var kisa = sut.Capture("57");
        kisa.Resolution.Should().BeNull();
        kisa.Uncoded.Should().BeNull("katalogda yok: başka bir ürün de açılmaz");
        sut.Resolve(Numara(57))!.Code.Should().Be("ATEŞ");
    }
}
