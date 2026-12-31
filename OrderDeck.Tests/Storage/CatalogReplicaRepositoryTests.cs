using FluentAssertions;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

public class CatalogReplicaRepositoryTests
{
    private static CatalogReplicaRepository Make(out IDbConnectionFactory db)
    {
        db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        return new CatalogReplicaRepository(db);
    }

    private static CatalogProduct Product(string id, string code, string name = "Elbise")
        => new(id, null, code, OrderDeck.Shared.Text.SearchNormalizer.Normalize(code),
               name, 199.90m, null, null, null, null, null, null, 1_700_000_000);

    [Fact]
    public void FindByCode_matches_case_and_turkish_letters_insensitively()
    {
        var repo = Make(out _);
        repo.Replace([Product("p1", "GUZEL ELBISE")], [], [], []);

        repo.FindByCode("güzel elbise")!.Id.Should().Be("p1");
        repo.FindByCode("  Güzel   Elbise ")!.Id.Should().Be("p1");
        repo.FindByCode("ISIK 1").Should().BeNull();
    }

    [Fact]
    public void Replace_wipes_rows_that_the_server_no_longer_reports()
    {
        var repo = Make(out _);
        repo.Replace([Product("p1", "A1"), Product("p2", "A2")], [], [], []);

        // Sunucu artık yalnız A2'yi bildiriyor: A1 panelden silinmiş demektir.
        repo.Replace([Product("p2", "A2")], [], [], []);

        repo.FindByCode("A1").Should().BeNull();
        repo.FindByCode("A2").Should().NotBeNull();
    }

    [Fact]
    public void Replace_wipes_variants_and_categories_that_the_server_no_longer_reports()
    {
        var repo = Make(out _);

        // İlk tur: ürün + varyant + kategori hepsi dolu.
        repo.Replace(
            [Product("p1", "A1")],
            [new CatalogVariant("v1", "p1", null, null, null, true, 0)],
            [new CatalogCategory("c1", null, "Erkek", "/c1/", 0, true)],
            []);

        // İkinci tur: sunucu ürünü bildiriyor ama varyant ve kategori listesi boş.
        repo.Replace([Product("p1", "A1")], [], [], []);

        repo.GetVariants("p1").Should().BeEmpty();
        repo.GetCategories().Should().BeEmpty();
    }

    [Fact]
    public void GetVariants_returns_only_that_products_variants_in_sort_order()
    {
        var repo = Make(out _);
        repo.Replace(
            [Product("p1", "A1"), Product("p2", "A2")],
            [
                // "z-first" alfabetik olarak "a-second"'dan sonra gelir ama
                // SortOrder 0 ile önde olmalı — ORDER BY SortOrder'ı test eder.
                new CatalogVariant("z-first",  "p1", "Kırmızı", "S", null, true,  0),
                new CatalogVariant("a-second", "p1", "Kırmızı", "M", null, false, 1),
                new CatalogVariant("v9",       "p2", null, null, null, true, 0),
            ],
            [], []);

        var variants = repo.GetVariants("p1");

        // Sıra SortOrder'a göre: z-first önce, a-second sonra.
        variants.Select(v => v.Id).Should().Equal("z-first", "a-second");
        // IsActive doğru yuvarlak-turlanmalı.
        variants[0].IsActive.Should().BeTrue();
        variants[1].IsActive.Should().BeFalse();
    }

    [Fact]
    public void Replace_round_trips_categories()
    {
        var repo = Make(out _);
        // INSERT sırası PATH sırasının TERSİ — ORDER BY Path yoksa c2 önce gelir.
        repo.Replace(
            [],
            [],
            [
                new CatalogCategory("c2",   null, "Kadın",        "/c2/",     2, false),
                new CatalogCategory("c1a",  "c1", "Gömlek",      "/c1/c1a/", 1, true),
                new CatalogCategory("c1",   null, "Erkek",       "/c1/",     0, true),
            ], []);

        var cats = repo.GetCategories();

        // ORDER BY Path: /c1/ < /c1/c1a/ < /c2/
        cats.Select(c => c.Id).Should().Equal("c1", "c1a", "c2");

        // Tüm alanlar yuvarlak-turlanmalı.
        var erkek = cats.Single(c => c.Id == "c1");
        erkek.Name.Should().Be("Erkek");
        erkek.Path.Should().Be("/c1/");
        erkek.SortOrder.Should().Be(0);
        erkek.ParentCategoryId.Should().BeNull();
        erkek.IsActive.Should().BeTrue();

        var gomlek = cats.Single(c => c.Id == "c1a");
        gomlek.ParentCategoryId.Should().Be("c1");
        gomlek.IsActive.Should().BeTrue();

        // IsActive false olan kategori doğru okunmalı.
        var kadin = cats.Single(c => c.Id == "c2");
        kadin.IsActive.Should().BeFalse();
        kadin.SortOrder.Should().Be(2);
    }

    [Fact]
    public void CoverPhotoKeys_lists_every_live_key_once()
    {
        var repo = Make(out _);
        repo.Replace(
            [
                // Aynı anahtar iki ayrı üründe — DISTINCT olmadan iki kez dönerdi.
                Product("p1", "A1") with { CoverPhotoKey = "lic/products/shared/k.img" },
                Product("p2", "A2") with { CoverPhotoKey = "lic/products/shared/k.img" },
                // Fotoğrafsız ürün listede olmamalı.
                Product("p3", "A3"),
            ],
            [], [], []);

        var keys = repo.CoverPhotoKeys();

        // Aynı anahtar tam olarak bir kez dönmeli.
        keys.Should().Equal("lic/products/shared/k.img");
    }

    [Fact]
    public void FindByCode_picks_the_same_row_every_time_when_the_code_repeats()
    {
        var repo = Make(out _);
        // Replika indeksi bilerek UNIQUE değil (bkz. göç 025): beklenmedik bir
        // çakışma bütün senkron transaction'ını düşürmesin. Bedeli, aynı kodu
        // taşıyan iki satırın mümkün olması — arama yine de KARARLI dönmeli,
        // yoksa aynı yorum yayının iki anında iki farklı ürüne eşleşir.
        // "z-dup" alfabetik olarak sonra gelir ama Code eşit olduğu için sırayı
        // Id belirler: ORDER BY Code, Id → "a-dup".
        repo.Replace(
            [Product("z-dup", "A1"), Product("a-dup", "A1")],
            [], [], []);

        repo.FindByCode("A1")!.Id.Should().Be("a-dup");
    }

    [Fact]
    public void FindByCode_round_trips_default_price()
    {
        var repo = Make(out _);
        var product = Product("p1", "A1") with { DefaultPrice = 199.95m };
        repo.Replace([product], [], [], []);

        var found = repo.FindByCode("A1");

        found!.DefaultPrice.Should().Be(199.95m);
    }

    [Fact]
    public void FindBroadcastCode_normalize_edilmis_iğneyle_bulur()
    {
        var repo = Make(out _);
        var product = new CatalogProduct(
            "p1", null, "SK00001", "SK00001", "Elbise", 100m, null,
            "Renk", 1, "Beden", 2, null, 0);

        repo.Replace(
            new[] { product },
            Array.Empty<CatalogVariant>(),
            Array.Empty<CatalogCategory>(),
            new[] { new CatalogBroadcastCode("p1", "Siyah", "Ateş", "ATES", 0, 0) });

        // Operatör küçük harf + Türkçe karakterle yazıyor; iğne aynı
        // normalizasyondan geçtiği için bulunmalı.
        var hit = repo.FindBroadcastCode("ateş");

        hit.Should().NotBeNull();
        hit!.ProductId.Should().Be("p1");
        hit.SellerAxisValue.Should().Be("Siyah");
        hit.Code.Should().Be("Ateş");
    }

    [Fact]
    public void Replace_eski_yayin_kodlarini_siler()
    {
        var repo = Make(out _);
        var product = new CatalogProduct(
            "p1", null, "SK00001", "SK00001", "Elbise", 100m, null,
            null, null, null, null, null, 0);

        repo.Replace(new[] { product }, Array.Empty<CatalogVariant>(), Array.Empty<CatalogCategory>(),
            new[] { new CatalogBroadcastCode("p1", null, "Ateş", "ATES", 0, 0) });
        repo.Replace(new[] { product }, Array.Empty<CatalogVariant>(), Array.Empty<CatalogCategory>(),
            new[] { new CatalogBroadcastCode("p1", null, "Buz", "BUZ", 0, 0) });

        // Sunucuda silinen kod yerelde hayalet kalırsa yayında YANLIŞ ÜRÜNE
        // eşleşir — bu testin tek amacı o hayaleti yakalamak.
        repo.FindBroadcastCode("ateş").Should().BeNull();
        repo.FindBroadcastCode("buz").Should().NotBeNull();
    }

    [Fact]
    public void GetProductById_bulamayinca_null_doner()
    {
        var repo = Make(out _);
        repo.GetProductById("yok").Should().BeNull();
    }

    // Eksen değerleri null: yanındaki <see cref="Product"/> yardımcısı da eksensiz
    // ürün kuruyor (Axis1Name/Axis2Name null). "Siyah"/"M" yazmak, ürünün eksen
    // TANIMLAMADIĞI halde varyantın eksen DEĞERİ taşıdığı, üretimde olamayacak bir
    // kurgu üretirdi. Barkod aramasının eksenle işi yok; sabit kurgu ucuz.
    private static CatalogVariant Variant(string id, string productId, string barcode) =>
        new(id, productId, null, null, barcode, true, 0);

    [Fact]
    public void Barkod_varyanti_bulur()
    {
        var repo = Make(out _);
        repo.Replace(
            new[] { Product("p1", "SK00001") },
            new[] { Variant("v1", "p1", barcode: "0000000007") },
            Array.Empty<CatalogCategory>(),
            Array.Empty<CatalogBroadcastCode>());

        repo.FindVariantByBarcode("0000000007")!.Id.Should().Be("v1");
    }

    [Fact]
    public void Barkod_aramasi_bosluklari_kirpar()
    {
        var repo = Make(out _);
        repo.Replace(
            new[] { Product("p1", "SK00001") },
            new[] { Variant("v1", "p1", barcode: "0000000007") },
            Array.Empty<CatalogCategory>(),
            Array.Empty<CatalogBroadcastCode>());

        // Okutucu klavye taklidi yapıyor; başa/sona boşluk düşebiliyor.
        repo.FindVariantByBarcode("  0000000007  ")!.Id.Should().Be("v1");
    }

    [Fact]
    public void Barkod_aramasi_harf_duyarli()
    {
        var repo = Make(out _);
        repo.Replace(
            new[] { Product("p1", "SK00001") },
            new[] { Variant("v1", "p1", barcode: "AB12") },
            Array.Empty<CatalogCategory>(),
            Array.Empty<CatalogBroadcastCode>());

        // Yük opak: "ab12" BAŞKA bir barkod olabilir. Normalize etmek,
        // yanlış ürünü açmaya yol açardı.
        repo.FindVariantByBarcode("ab12").Should().BeNull();
    }

    [Fact]
    public void Barkod_ayni_barkod_tekrarlarsa_hep_ayni_satiri_secer()
    {
        var repo = Make(out _);
        // Replika indeksi bilerek UNIQUE değil (bkz. göç 031): senkron sırasında
        // bir barkodun varyanttan varyanta devri geçici bir çakışma üretebilir ve
        // UNIQUE olsaydı INSERT düşüp katalog senkronu sessizce ölürdü. Bedeli,
        // aynı barkodu taşıyan iki satırın mümkün olması — okutma yine de KARARLI
        // dönmeli, yoksa AYNI fiziksel etiket iki ayrı anda iki farklı ürünü açar.
        // "z-dup" INSERT sırasında önde: sıralama olmasa sorgu onu döndürürdü,
        // Id tekil olduğu için ORDER BY Id → "a-dup".
        repo.Replace(
            new[] { Product("p1", "SK00001"), Product("p2", "SK00002") },
            new[]
            {
                Variant("z-dup", "p1", barcode: "0000000007"),
                Variant("a-dup", "p2", barcode: "0000000007"),
            },
            Array.Empty<CatalogCategory>(),
            Array.Empty<CatalogBroadcastCode>());

        repo.FindVariantByBarcode("0000000007")!.Id.Should().Be("a-dup");
    }

    [Fact]
    public void Bos_barkod_null_doner()
    {
        var repo = Make(out _);
        repo.FindVariantByBarcode("   ").Should().BeNull();
    }

    [Fact]
    public void Urunun_yayin_kodlari_sirayla_doner()
    {
        var repo = Make(out _);
        repo.Replace(
            new[] { Product("p1", "SK00001") },
            Array.Empty<CatalogVariant>(),
            Array.Empty<CatalogCategory>(),
            new[]
            {
                new CatalogBroadcastCode("p1", "Siyah", "ATES", "ATES", 0, 1),
                new CatalogBroadcastCode("p1", null, "KAR", "KAR", 0, 0),
            });

        repo.GetBroadcastCodes("p1").Select(c => c.Code)
            .Should().Equal("KAR", "ATES");
    }

    // ── yayın dışı satışın ürün araması (plan 2026-12-18 W06) ─────────────

    [Fact]
    public void YerelArama_KodAdBarkod()
    {
        var repo = Make(out _);
        var shirt = new CatalogProduct("p-shirt", null, "SK00101", "SK00101", "Kışlık Gömlek", 450m, null,
            "Beden", 2, null, null, null, 0);
        repo.Replace(
            [shirt, Product("p-mug", "SK00202", "Kupa"), Product("p-scarf", "SK00303", "Atkı")],
            [
                new CatalogVariant("v-m", "p-shirt", "M", null, "8690000000101", true, 0),
                new CatalogVariant("v-xl", "p-shirt", "XL", null, "8690000000118", true, 1),
                new CatalogVariant("v-s", "p-shirt", "S", null, "8690000000125", false, 2),
                new CatalogVariant("v-mug", "p-mug", null, null, null, true, 0),
            ],
            [], []);

        // SK kodu: büyük/küçük harf önemsiz, parça da bulur.
        repo.SearchForSale("sk00202").Select(p => p.Id).Should().Equal("p-mug");
        // Türkçe harfli ad: yazılan da saklanan da aynı normalleştiriciden geçer.
        repo.SearchForSale("kışlık gömlek").Select(p => p.Id).Should().Equal("p-shirt");
        repo.SearchForSale("KISLIK").Select(p => p.Id).Should().Equal("p-shirt");
        var found = repo.SearchForSale("gomlek").Should().ContainSingle().Subject;
        found.DefaultPrice.Should().Be(450m);
        found.Axis1Name.Should().Be("Beden");
        // Tam barkod: ham (yalnız kırpılır), yalnız etkin varyant; parça barkod bulmaz.
        repo.SearchForSale("8690000000118").Select(p => p.Id).Should().Equal("p-shirt");
        repo.SearchForSale("  8690000000118 ").Select(p => p.Id).Should().Equal("p-shirt");
        repo.SearchForSale("869000000011").Should().BeEmpty("barkod parça eşleşmez");
        repo.SearchForSale("8690000000125").Should().BeEmpty("pasif bedenin barkodu satılmaz");
        // Çok sonuç: kod sırasıyla, sınırlı.
        repo.SearchForSale("SK00").Select(p => p.Id).Should().Equal("p-shirt", "p-mug", "p-scarf");
        repo.SearchForSale("SK00", take: 2).Select(p => p.Id).Should().Equal("p-shirt", "p-mug");
        repo.SearchForSale("k").Should().BeEmpty("iki karakterden kısa iğne aramaz");
        repo.SearchForSale("yok yok").Should().BeEmpty();
    }

    // ── ürün barkodu (tasarım 2026-12-28-urun-barkodu §5.8) ─────────────

    private static string Numara(int n) => n.ToString("D10");
    private static CatalogProductBarcode Pb(string productId, string? seller, int n) => new(productId, seller, Numara(n));

    [Fact]
    public void UrunBarkodu_kirpilarak_birebir_bulunur_tekrarda_hep_ayni_satir()
    {
        var repo = Make(out _);
        repo.Replace([Product("p1", "SK00001", "Örnek Elbise"), Product("p2", "SK00002", "Örnek Etek")], [], [], [],
            [Pb("p2", null, 7301), Pb("p1", "Mavi", 7302), Pb("p1", "Kırmızı", 7303), Pb("p2", null, 7304), Pb("p1", null, 7304)]);

        repo.FindProductBarcode($"  {Numara(7301)} ").Should().Be(Pb("p2", null, 7301));
        repo.FindProductBarcode(Numara(7301)[1..]).Should().BeNull("parça eşleşmez");
        repo.FindProductBarcode("   ").Should().BeNull();
        repo.FindProductBarcode(Numara(7304))!.ProductId.Should().Be("p1", "çift satırda her seferinde aynı satır");
        repo.GetProductBarcodes("p1").Select(b => b.Barcode).Should().Equal(Numara(7304), Numara(7303), Numara(7302));
    }

    [Fact]
    public void UrunBarkodu_ilk_anahtarda_esitlikte_sira_ikinci_anahtardan()
    {
        // Satırlar beklenen sıranın tersiyle yazılıyor: ikinci anahtar düşerse
        // sıra yazılış sırasına kalır ve test kırılır.
        var repo = Make(out _);
        repo.Replace([Product("p1", "SK00001", "Örnek Elbise")], [], [], [],
            [Pb("p1", "Kırmızı", 7309), Pb("p1", "Kırmızı", 7308), Pb("p1", "Mavi", 7310), Pb("p1", null, 7310)]);

        repo.GetProductBarcodes("p1").Select(b => b.Barcode)
            .Should().Equal(Numara(7310), Numara(7308), Numara(7309), Numara(7310));
        repo.FindProductBarcode(Numara(7310)).Should().Be(Pb("p1", null, 7310), "aynı üründe satıcı değeri sırası");
    }

    [Fact]
    public void SatisAramasi_urun_barkoduyla_bulunani_one_alir()
    {
        // p0 adıyla (SK sırasında önde), p1 ürün barkoduyla bulunuyor.
        var repo = Make(out _);
        repo.Replace([Product("p0", "SK00000", $"Örnek Kupa {Numara(7311)}"), Product("p1", "SK00001", "Örnek Elbise")],
            [], [], [], [Pb("p1", null, 7311)]);

        repo.SearchForSale(Numara(7311)).Select(p => p.Id).Should().Equal("p1", "p0");
    }

    [Fact]
    public void UrunBarkodlari_ayni_islemde_silinip_yeniden_yazilir()
    {
        var repo = Make(out _);
        var urun = Product("p1", "SK00001", "Örnek Elbise");
        repo.Replace([urun], [], [], [], [Pb("p1", null, 7305)]);

        repo.TryReplace([urun], [], [], [], () => false, [Pb("p1", null, 7306)]).Should().BeFalse();
        repo.FindProductBarcode(Numara(7305)).Should().NotBeNull("geri alınan tur eski satırı silmez");
        repo.FindProductBarcode(Numara(7306)).Should().BeNull();

        repo.Replace([urun], [], [], []);
        repo.FindProductBarcode(Numara(7305)).Should().BeNull("parametresiz tur tabloyu boşaltır: hayalet numara kalmaz");
    }

    [Fact]
    public void UrunBarkodu_satiri_gidip_gelince_satis_nesli_ilerler()
    {
        var repo = Make(out _);
        var urun = Product("p1", "SK00001", "Örnek Elbise");
        IReadOnlyList<CatalogProductBarcode> satir = [Pb("p1", null, 7307)];
        repo.Replace([urun], [], [], [], satir);
        var resolver = new BroadcastCodeResolver(repo);
        var once = resolver.Capture(Numara(7307));

        repo.Replace([urun], [], [], [], satir);
        once.Matches(resolver.Capture(Numara(7307)), [], allOptions: false)
            .Should().BeTrue("aynı satır yeniden yazılınca nesil ilerlemez");

        repo.Replace([urun], [], [], []);
        repo.Replace([urun], [], [], [], satir);
        once.Matches(resolver.Capture(Numara(7307)), [], allOptions: false)
            .Should().BeFalse("ürün barkodu satırı değişti: eski onay geçmez");
    }
}
