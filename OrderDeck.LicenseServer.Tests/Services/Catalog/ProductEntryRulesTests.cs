using System.Text.Json;
using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.Catalog;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Catalog;

/// <summary>
/// Tek ekran ürün kaydının saf kuralları (tasarım §6.1.4 adım 8, §6.1.5, §6.1.11). Sabit retler ve şablonlar
/// tasarımın tablosunun aynısıdır; bu test metinlerin tek kopyasıdır.
/// </summary>
public class ProductEntryRulesTests
{
    private static readonly Guid Lisans = Guid.NewGuid(), Urun = Guid.NewGuid();
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static string Anahtar(string ad) => $"{BroadcastMediaKeys.ProductPhotoPrefix(Lisans, Urun)}{ad}.img";
    private static CompleteProductSize Beden(string? value, int? quantity = null) =>
        quantity is null ? new() { Value = value } : new() { Value = value, Quantity = quantity };
    private static CompleteProductRequest Gecerli() => new()
    {
        ProductId = Urun, Name = "Örnek Elbise Zümrüt", DefaultPrice = 450m, HasSizes = true,
        Sizes = [Beden("S", 3), Beden("M")], BroadcastCode = "NAR", Photos = [new(Anahtar("a"), 800, 800)],
    };
    private static readonly ProductEntryRejection Fiyat = new(400, "invalid-price", "Satış fiyatı 0 ya da üstü olmalı; kuruş en fazla iki hane.", "defaultPrice");
    private static readonly ProductEntryRejection Sekil = new(400, "invalid-size-shape", "Kayıt isteği eksik; ürün kaydedilmedi. Sayfayı yenileyip yeniden dene.");
    private static readonly ProductEntryRejection Adet = new(400, "invalid-quantity", "Adet 0 ile 100.000 arasında bir tam sayı olmalı.");
    private static ProductEntryRejection AitDegil(int i) => new(400, "invalid-photo-key", $"{i + 1}. fotoğraf bu ürüne ait değil. Çıkarıp yeniden ekle.", $"photos[{i}]");

    public static TheoryData<ProductEntryRejection, ProductEntryRejection> Sabitler => new()
    {
        { ProductEntryRules.NoActiveLicense, new(400, "no-active-license", "Etkin lisans bulunamadı; ürün kaydedilmedi.") },
        { ProductEntryRules.InvalidProductId, new(400, "invalid-product-id", "Kayıt kimliği eksik; ürün kaydedilmedi. Sayfayı yenileyip yeniden dene.", "productId") },
        { ProductEntryRules.ProductExists, new(409, "product-exists", "Bu ürün zaten kaydedilmiş. Fotoğrafı ürün sayfasından ekle.") },
        { ProductEntryRules.CreateInProgress, new(409, "product-create-in-progress", "Bu ürünün kaydı sürüyor. Birkaç saniye sonra “Tekrar dene”ye bas; ürün iki kez açılmaz.") },
        { ProductEntryRules.CreateConflict, new(409, "product-create-conflict", "Bu ürün daha önce kaydedilmiş. Son hâlini ürün sayfasında görüyorsun; değiştirmek istediğin bir şey varsa orada düzelt.") },
        { ProductEntryRules.CreateGone, new(409, "product-create-gone", "Bu ürün kaydedilmiş, sonra silinmiş. Yeniden girmek istersen “Yeniden gir”e bas.") },
        { ProductEntryRules.IdConflict, new(409, "product-id-conflict", "Bu kayıt yapılamadı. Kaydet'e yeniden bas.") },
        { ProductEntryRules.CostForbidden, new(403, "cost-forbidden", "Ürün maliyetini yalnız Raporlar yetkisi olan görebilir ve değiştirebilir.", "cost") },
        { ProductEntryRules.StockForbidden, new(403, "stock-forbidden", "Adet ve yayın kodunu yalnız Stok yetkisi olan girebilir.") },
        { ProductEntryRules.CategoryNotFound, new(400, "category-not-found", "Seçtiğin kategori silinmiş. Başka bir kategori seç.", "categoryId") },
        { ProductEntryRules.CodeShadowsBarcode, new(409, "code-shadows-barcode", "Bu kod bir ürünün barkod numarasıyla aynı. Başka bir kod yaz.", "broadcastCode") },
        { ProductEntryRules.PhotoStorageUnavailable, new(503, "photo-storage-unavailable", "Fotoğraf deposuna şu an ulaşılamıyor; ürün kaydedilmedi. Biraz sonra yeniden dene ya da fotoğrafları çıkarıp kaydet.") },
        { ProductEntryRules.CodeRace, new(409, "code-race", "Aynı anda başka bir ürün de kaydedildi; bu ürün kaydedilmedi. Kaydet'e yeniden bas.") },
        { ProductEntryRules.CounterBusy, new(409, "barcode-counter-busy", "Aynı anda başka bir ürün de kaydedildi; bu ürün kaydedilmedi. Kaydet'e yeniden bas.") },
        { ProductEntryRules.CreateBusy, new(409, "product-create-busy", "Aynı anda başka bir işlem yapıldı; bu ürün kaydedilmedi. Kaydet'e yeniden bas.") },
        { ProductEntryRules.DuplicateSizeUnlocated, new(400, "duplicate-size", "İki beden aynı sayılıyor. Bedenleri kontrol edip birini çıkar.", "sizes") },
        { ProductEntryRules.PhotoKeyUnlocated, new(400, "invalid-photo-key", "Fotoğraflardan biri bu ürüne ait değil. Çıkarıp yeniden ekle.", "photos") },
        { ProductEntryRules.PhotoKeyInvalid(1), AitDegil(1) },
        { ProductEntryRules.PhotoMissing(1), new(400, "photo-missing", "2. fotoğraf bulunamadı. Çıkarıp yeniden ekle.", "photos[1]") },
        { ProductEntryRules.PhotoExpired(1), new(400, "photo-expired", "2. fotoğrafın yüklemesi eskidi. Çıkarıp yeniden ekle.", "photos[1]") },
        { ProductEntryRules.PhotoInvalid(1), new(400, "photo-invalid", "2. fotoğraf eklenemedi: yalnız JPEG, PNG ya da WebP, en fazla 5 MB.", "photos[1]") },
        { ProductEntryRules.DuplicateSize("m", "M", 1), new(400, "duplicate-size", "“m” ile “M” aynı beden sayılıyor. Birini çıkar.", "sizes[1].value") },
        { ProductEntryRules.DuplicateSize("M", "M", 2), new(400, "duplicate-size", "“M” iki kez yazılmış. Birini çıkar.", "sizes[2].value") },
        { ProductEntryRules.CodeTaken("NAR", "NAR", "SK00012 Örnek Elbise Lila", null),
            new(409, "broadcast-code-taken", "“NAR” kodu daha önce “SK00012 Örnek Elbise Lila” ürününe verilmiş. Başka bir kod yaz.", "broadcastCode") },
        { ProductEntryRules.CodeTaken("ATES", "ATEŞ", "SK00012 Örnek Elbise Lila", "Kırmızı"),
            new(409, "broadcast-code-taken", "Yazdığın “ATES”, “ATEŞ” ile aynı sayılıyor; bu kod daha önce “SK00012 Örnek Elbise Lila” (Kırmızı için) ürününe verilmiş. Başka bir kod yaz.", "broadcastCode") },
    };

    [Theory, MemberData(nameof(Sabitler))]
    public void SabitRetler_TabloylaAyni(ProductEntryRejection actual, ProductEntryRejection expected) => actual.Should().Be(expected);

    public static TheoryData<string, Func<CompleteProductRequest, CompleteProductRequest>, ProductEntryRejection> Retler => new()
    {
        { "ad boş", r => r with { Name = "  " }, new(400, "missing-name", "Ürün adını yaz.", "name") },
        { "ad uzun", r => r with { Name = new string('Ö', 201) }, new(400, "name-too-long", "Ürün adı en fazla 200 harf olabilir.", "name") },
        { "ad fiyattan önce", r => r with { Name = "", DefaultPrice = -1m }, new(400, "missing-name", "Ürün adını yaz.", "name") },
        { "fiyat yok", r => r with { DefaultPrice = null }, new(400, "missing-price", "Satış fiyatını yaz.", "defaultPrice") },
        { "fiyat eksi", r => r with { DefaultPrice = -1m }, Fiyat },
        { "maliyet eksi", r => r with { Cost = -0.01m }, new(400, "invalid-cost", "Alış maliyeti 0 ya da üstü olmalı; kuruş en fazla iki hane.", "cost") },
        { "raf uzun", r => r with { ShelfLocation = new string('R', 41) }, new(400, "shelf-too-long", "Raf en fazla 40 harf olabilir.", "shelfLocation") },
        { "hasSizes yok", r => r with { HasSizes = null }, Sekil },
        { "bedenli, dizi yok", r => r with { Sizes = null }, Sekil },
        { "bedenli, quantity dolu", r => r with { Quantity = 2 }, Sekil },
        { "bedenli, boş öğe", r => r with { Sizes = [Beden("S"), null] }, Sekil },
        { "bedensiz, dizi var", r => r with { HasSizes = false, Sizes = [] }, Sekil },
        { "bedenli, boş dizi", r => r with { Sizes = [] }, new(400, "sizes-empty", "En az bir beden ekle ya da “Bu ürünün bedeni yok”a dokun.", "sizes") },
        { "201 beden", r => r with { Sizes = Enumerable.Range(1, 201).Select(i => (CompleteProductSize?)Beden($"B{i}")).ToList() },
            new(400, "too-many-sizes", "Bir ürüne en fazla 200 beden eklenebilir.", "sizes") },
        { "boş beden tekrardan önce", r => r with { Sizes = [Beden(" "), Beden("m"), Beden("M")] }, new(400, "missing-size", "Beden adı boş olamaz.", "sizes[0].value") },
        { "uzun beden", r => r with { Sizes = [Beden("S"), Beden(new string('X', 61))] }, new(400, "size-too-long", "Beden adı en fazla 60 harf olabilir.", "sizes[1].value") },
        { "farklı yazım", r => r with { Sizes = [Beden("m"), Beden("M"), Beden(" M ")] }, new(400, "duplicate-size", "“m” ile “M” aynı beden sayılıyor. Birini çıkar.", "sizes[1].value") },
        { "aynı yazım", r => r with { Sizes = [Beden("M"), Beden(" M ")] }, new(400, "duplicate-size", "“M” iki kez yazılmış. Birini çıkar.", "sizes[1].value") },
        { "Türkçe I", r => r with { Sizes = [Beden("Kısa"), Beden("KISA")] }, new(400, "duplicate-size", "“Kısa” ile “KISA” aynı beden sayılıyor. Birini çıkar.", "sizes[1].value") },
        { "adet üst", r => r with { Sizes = [Beden("S", 100_001)] }, Adet with { Field = "sizes[0].quantity" } },
        { "bedensiz adet eksi", r => r with { HasSizes = false, Sizes = null, Quantity = -1 }, Adet with { Field = "quantity" } },
        { "beden koddan önce", r => r with { Sizes = [Beden("S"), Beden("s")], BroadcastCode = "---" }, new(400, "duplicate-size", "“S” ile “s” aynı beden sayılıyor. Birini çıkar.", "sizes[1].value") },
        { "kod boşluk", r => r with { BroadcastCode = "   " }, new(400, "missing-code", "Yayın kodu yalnız boşluktan oluşamaz.", "broadcastCode") },
        { "kod uzun", r => r with { BroadcastCode = new string('K', 33) }, new(400, "code-too-long", "Yayın kodu en fazla 32 harf olabilir.", "broadcastCode") },
        { "kod harfsiz", r => r with { BroadcastCode = "---" }, new(400, "invalid-code", "Kodda en az bir harf ya da rakam olmalı.", "broadcastCode") },
        { "kod barkod", r => r with { BroadcastCode = BarcodeAllocator.Format(12) }, new(400, "reserved-barcode-format", "10 haneli sayılar barkod numarasıdır; yayın kodu olamaz. Harf kullan, ör. NAR.", "broadcastCode") },
        { "5 fotoğraf", r => r with { Photos = Enumerable.Range(0, 5).Select(i => (CompleteProductPhoto?)new CompleteProductPhoto(Anahtar($"f{i}"), null, null)).ToList() },
            new(400, "too-many-photos", "En fazla 4 fotoğraf eklenebilir.", "photos") },
        { "önek dışı", r => r with { Photos = [new(Anahtar("a"), null, null), new($"{BroadcastMediaKeys.ProductPhotoPrefix(Lisans, Guid.NewGuid())}b.img", null, null)] }, AitDegil(1) },
        { "istekte tekrar", r => r with { Photos = [new(Anahtar("a"), null, null), new(Anahtar("a"), null, null)] }, AitDegil(1) },
        { "uzun anahtar", r => r with { Photos = [new(Anahtar(new string('a', 512)), null, null)] }, AitDegil(0) },
        { "boş öğe", r => r with { Photos = [null] }, AitDegil(0) },
    };

    [Theory, MemberData(nameof(Retler))]
    public void Denetim_IlkHataAlanSirasiyla(string durum, Func<CompleteProductRequest, CompleteProductRequest> degistir, ProductEntryRejection beklenen)
        => ProductEntryRules.Validate(degistir(Gecerli()), Lisans).Should().Be(beklenen, durum);

    [Fact]
    public void Denetim_GecerliGovdelerRetAlmaz()
    {
        foreach (var r in new[] { Gecerli(), Gecerli() with { HasSizes = false, Sizes = null, Quantity = 0 }, Gecerli() with { HasSizes = false, Sizes = null },
                     Gecerli() with { Cost = null, BroadcastCode = null, Photos = null } })
            ProductEntryRules.Validate(r, Lisans).Should().BeNull();
    }

    [Fact]
    public void Denetim_SinirdakiDegerlerKabul()
    {
        var onek = BroadcastMediaKeys.ProductPhotoPrefix(Lisans, Urun);
        var tamAnahtar = onek + new string('a', CatalogLimits.PhotoObjectKey - onek.Length - ".img".Length) + ".img";
        tamAnahtar.Should().HaveLength(CatalogLimits.PhotoObjectKey);
        foreach (var (durum, govde) in new (string, CompleteProductRequest)[]
        {
            ("ad 200", Gecerli() with { Name = new string('Ö', CatalogLimits.ProductName) }),
            ("raf 40", Gecerli() with { ShelfLocation = new string('R', CatalogLimits.ShelfLocation) }),
            ("beden 60", Gecerli() with { Sizes = [Beden("S"), Beden(new string('X', CatalogLimits.AxisValue))] }),
            ("200 beden", Gecerli() with { Sizes = Enumerable.Range(1, CatalogLimits.MaxBulkVariants).Select(i => (CompleteProductSize?)Beden($"B{i}")).ToList() }),
            ("4 fotoğraf", Gecerli() with { Photos = Enumerable.Range(0, CatalogLimits.MaxProductPhotos).Select(i => (CompleteProductPhoto?)new CompleteProductPhoto(Anahtar($"f{i}"), null, null)).ToList() }),
            ("512 anahtar", Gecerli() with { Photos = [new(tamAnahtar, null, null)] }),
            ("kod 32", Gecerli() with { BroadcastCode = new string('K', CatalogLimits.BroadcastCode) }),
            ("beden adedi üst", Gecerli() with { Sizes = [Beden("S", ProductEntryRules.MaxQuantity)] }),
            ("bedensiz adet üst", Gecerli() with { HasSizes = false, Sizes = null, Quantity = ProductEntryRules.MaxQuantity }),
        })
            ProductEntryRules.Validate(govde, Lisans).Should().BeNull(durum);
    }

    [Fact]
    public void Fiyat_SifirKabul_UcHaneVeTavanRet()
    {
        foreach (var kabul in new[] { 0m, 450.5m, 450.50m, ProductEntryRules.MoneyCeiling - 0.01m })
            ProductEntryRules.Validate(Gecerli() with { DefaultPrice = kabul, Cost = kabul }, Lisans).Should().BeNull();
        foreach (var ret in new[] { 1.234m, ProductEntryRules.MoneyCeiling })
        {
            ProductEntryRules.Validate(Gecerli() with { DefaultPrice = ret }, Lisans).Should().Be(Fiyat);
            ProductEntryRules.Validate(Gecerli() with { Cost = ret }, Lisans)!.Title.Should().Be("invalid-cost");
        }
    }

    [Fact]
    public void Json_AlanVarligiAyriTutulur()
    {
        var bos = JsonSerializer.Deserialize<CompleteProductRequest>("{}", Web)!;
        (bos.CostSpecified, bos.QuantitySpecified, bos.BroadcastCodeSpecified).Should().Be((false, false, false));
        var nulls = JsonSerializer.Deserialize<CompleteProductRequest>(
            """{"cost":null,"quantity":null,"broadcastCode":null,"sizes":[{"value":"M","quantity":null},{"value":"L"}]}""", Web)!;
        (nulls.CostSpecified, nulls.QuantitySpecified, nulls.BroadcastCodeSpecified).Should().Be((true, true, true));
        nulls.Sizes!.Select(s => s!.QuantitySpecified).Should().Equal(true, false);
        (ProductEntryRules.HasStockFields(bos), ProductEntryRules.HasStockFields(nulls)).Should().Be((false, true));
    }

    [Fact]
    public void Json_StokAlanlariTekTekSayilir()
    {
        bool Stoklu(string json) => ProductEntryRules.HasStockFields(JsonSerializer.Deserialize<CompleteProductRequest>(json, Web)!);
        new[]
        {
            Stoklu("""{"sizes":[{"value":"M","quantity":null}]}"""), Stoklu("""{"broadcastCode":null}"""), Stoklu("""{"quantity":0}"""),
            Stoklu("""{"cost":5,"sizes":[{"value":"M"}]}"""),
        }.Should().Equal(true, true, true, false);
        new int?[] { 0, null, 3 }.Select(q => ProductEntryRules.MovementCount(Gecerli() with { HasSizes = false, Sizes = null, Quantity = q }))
            .Should().Equal(0, 0, 1);
    }

    [Fact]
    public void Ozet_AnlamiAyniGovdelerAyniOzet()
    {
        var a = Gecerli() with { Name = " Örnek Elbise Zümrüt ", DefaultPrice = 450.00m, ShelfLocation = "", Sizes = [Beden("S", 3), Beden("M", 0)] };
        var b = Gecerli() with { ProductId = Guid.NewGuid(), ShelfLocation = null, Sizes = [Beden("S", 3), Beden("M")] };
        ProductEntryRules.Digest(a).Should().HaveCount(32).And.Equal(ProductEntryRules.Digest(b));
        var yok = JsonSerializer.Deserialize<CompleteProductRequest>("""{"name":"Ö","defaultPrice":1,"hasSizes":false}""", Web)!;
        var bos = JsonSerializer.Deserialize<CompleteProductRequest>(
            """{"name":"Ö","defaultPrice":1.0,"hasSizes":false,"cost":null,"quantity":null,"sizes":null,"broadcastCode":"","photos":[]}""", Web)!;
        ProductEntryRules.Digest(yok).Should().Equal(ProductEntryRules.Digest(bos));
    }

    [Fact]
    public void Ozet_BozukSekildeAtmaz()
    {
        var bozuklar = new[] { Gecerli() with { Sizes = null }, Gecerli() with { Sizes = [null] }, Gecerli() with { Photos = [null] } };
        foreach (var bozuk in bozuklar)
        {
            FluentActions.Invoking(() => ProductEntryRules.Digest(bozuk)).Should().NotThrow();
            FluentActions.Invoking(() => ProductEntryRules.HasStockFields(bozuk)).Should().NotThrow();
        }
        bozuklar.Select(ProductEntryRules.MovementCount).Should().Equal(0, 0, 1);
    }

    [Fact]
    public void Ozet_FarkliIcerikFarkliOzet()
    {
        var temel = ProductEntryRules.Digest(Gecerli());
        foreach (var degisik in new[]
        {
            Gecerli() with { Cost = 10m }, Gecerli() with { Sizes = [Beden("M"), Beden("S", 3)] }, Gecerli() with { Sizes = [Beden("S", 4), Beden("M")] },
            Gecerli() with { Sizes = [Beden("s", 3), Beden("M")] }, Gecerli() with { BroadcastCode = "nar" }, Gecerli() with { Photos = [] },
            Gecerli() with { HasSizes = false, Sizes = null, Quantity = 3 },
            Gecerli() with { Name = "Örnek Elbise Lila" }, Gecerli() with { DefaultPrice = 451m }, Gecerli() with { CategoryId = Guid.NewGuid() },
            Gecerli() with { ShelfLocation = "A-3" }, Gecerli() with { Photos = [new(Anahtar("b"), 800, 800)] },
            Gecerli() with { Photos = [new(Anahtar("a"), 801, 800)] }, Gecerli() with { Photos = [new(Anahtar("a"), 800, null)] },
            Gecerli() with { Quantity = 3 }, Gecerli() with { HasSizes = false },
        })
            ProductEntryRules.Digest(degisik).Should().NotEqual(temel);
        // Sonucu belirsiz kayıttan sonra bedensiz kartın adedi düzeltilip aynı kimlikle gönderilirse tekrar sayılmamalı.
        var bedensiz = Gecerli() with { HasSizes = false, Sizes = null, Quantity = 3 };
        ProductEntryRules.Digest(bedensiz with { Quantity = 4 }).Should().NotEqual(ProductEntryRules.Digest(bedensiz));
    }
}
