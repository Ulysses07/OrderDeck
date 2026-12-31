using FluentAssertions;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Catalog;
using OrderDeck.Labeling;
using Xunit;

namespace OrderDeck.Tests.ViewModels;

/// <summary>
/// "Etiket bas" çekmecesinin görünüm modeli. Yazıcıya hiç dokunmuyor —
/// bu yüzden sınanabilen tek şey listelenen satırlar ve üretilen yük.
/// </summary>
public class BarcodeLabelViewModelTests
{
    private static CatalogProduct Elbise() => new(
        "p1", null, "SK00001", "SK00001", "Elbise", 100m, null,
        "Renk", 1, "Beden", 2, null, 0);

    private static CatalogVariant V(string id, string renk, string beden, string barcode) =>
        new(id, "p1", renk, beden, barcode, true, 0);

    private static BarcodeLabelViewModel Yuklu(params CatalogVariant[] variants)
    {
        var sut = new BarcodeLabelViewModel();
        sut.Load(new BroadcastCodeResolution(
            Elbise(), "ATES", "Siyah", "Beden", 2, variants, new[] { "M", "L" }));
        return sut;
    }

    private static string Numara(int n) => n.ToString("D10");
    private static CatalogProduct OrnekElbise() => Elbise() with { Name = "Örnek Elbise" };

    [Fact]
    public void Satir_secimi_degisince_CanPrint_bildirilir()
    {
        // "Bas" düğmesi CanPrint'e BAĞLI; getter'ı okumak yetmiyor, WPF'in
        // haberdar olması gerekiyor. Bildirim kopsaydı operatör son kutunun
        // işaretini kaldırdığında düğme AÇIK kalır, boş iş yazıcıya giderdi —
        // ve testler bunu görmezdi, çünkü getter yine doğru cevap veriyor.
        var sut = Yuklu(V("v1", "Siyah", "M", "0000000001"));
        var bildirildi = false;
        sut.PropertyChanged += (_, a) =>
        {
            if (a.PropertyName == nameof(BarcodeLabelViewModel.CanPrint)) bildirildi = true;
        };

        sut.Rows[0].IsSelected = false;

        bildirildi.Should().BeTrue();
    }

    [Fact]
    public void Adet_sifirsa_basilamaz()
    {
        // Adet kutusu serbest metin: operatör "0" yazabiliyor. Engellemezsek
        // iş BarcodeLabelDocument.Build'a gider ve oradan gelen istisnanın
        // mesajı .NET'in İngilizce metnidir — Türkçe arayüzde anlamsız.
        var sut = Yuklu(V("v1", "Siyah", "M", "0000000001"));

        sut.Copies = 0;

        sut.CanPrint.Should().BeFalse();
    }

    [Fact]
    public void Cozulmus_urunun_varyantlarini_listeler()
    {
        var sut = new BarcodeLabelViewModel();

        sut.Load(new BroadcastCodeResolution(
            Elbise(), "ATES", "Siyah", "Beden", 2,
            new[] { V("v1", "Siyah", "M", "0000000001"),
                    V("v2", "Siyah", "L", "0000000002") },
            new[] { "M", "L" }));

        sut.Rows.Should().HaveCount(2);
        sut.Rows[0].Barcode.Should().Be("0000000001");
    }

    [Fact]
    public void Varsayilan_adet_birdir()
    {
        new BarcodeLabelViewModel().Copies.Should().Be(1);
    }

    [Fact]
    public void Hicbir_satir_secili_degilse_basilamaz()
    {
        var sut = new BarcodeLabelViewModel();
        sut.Load(new BroadcastCodeResolution(
            Elbise(), "ATES", "Siyah", "Beden", 2,
            new[] { V("v1", "Siyah", "M", "0000000001") },
            new[] { "M" }));

        sut.Rows[0].IsSelected = false;

        sut.CanPrint.Should().BeFalse();
    }

    [Fact]
    public void Secili_satirlar_etikete_cevrilir()
    {
        var sut = new BarcodeLabelViewModel();
        sut.Load(new BroadcastCodeResolution(
            Elbise(), "ATES", "Siyah", "Beden", 2,
            new[] { V("v1", "Siyah", "M", "0000000001"),
                    V("v2", "Siyah", "L", "0000000002") },
            new[] { "M", "L" }));
        sut.Rows[1].IsSelected = false;

        var labels = sut.BuildLabels();

        labels.Should().ContainSingle();
        labels[0].Barcode.Should().Be("0000000001");
        labels[0].ProductName.Should().Be("Elbise");
        labels[0].VariantName.Should().Be("Siyah · M");
    }

    /// <summary>
    /// Barkodsuz varyant sunucuda olamaz, ama WPF replikası bayat olabilir
    /// (senkron turu daha gelmemiş). Boş yükle basılan etiket okunamayan bir
    /// çıktı üretir ve hata ancak ürün rafa gittikten sonra anlaşılır.
    /// </summary>
    [Fact]
    public void Barkodsuz_varyant_listelenmez()
    {
        var sut = new BarcodeLabelViewModel();

        sut.Load(new BroadcastCodeResolution(
            Elbise(), "ATES", "Siyah", "Beden", 2,
            new[] { V("v1", "Siyah", "M", "0000000001"),
                    new CatalogVariant("v2", "p1", "Siyah", "L", null, true, 1),
                    new CatalogVariant("v3", "p1", "Siyah", "XL", "   ", true, 2) },
            new[] { "M", "L", "XL" }));

        sut.Rows.Should().ContainSingle();
        sut.Rows[0].Barcode.Should().Be("0000000001");
    }

    /// <summary>
    /// Operatör arka arkaya iki ürünün etiketini basıyor. İlk ürünün satırları
    /// kalsaydı ikinci basımda YANLIŞ ürüne etiket çıkardı — sessiz ve pahalı
    /// bir hata, çünkü çıktı gözle kusursuz görünür.
    /// </summary>
    [Fact]
    public void Ikinci_yukleme_onceki_urunun_satirlarini_birakmaz()
    {
        var sut = new BarcodeLabelViewModel();
        sut.Load(new BroadcastCodeResolution(
            Elbise(), "ATES", "Siyah", "Beden", 2,
            new[] { V("v1", "Siyah", "M", "0000000001"),
                    V("v2", "Siyah", "L", "0000000002") },
            new[] { "M", "L" }));

        var pantolon = new CatalogProduct(
            "p2", null, "SK00002", "SK00002", "Pantolon", 200m, null,
            "Renk", 1, "Beden", 2, null, 0);
        sut.Load(new BroadcastCodeResolution(
            pantolon, "KAYA", "Mavi", "Beden", 2,
            new[] { new CatalogVariant("v9", "p2", "Mavi", "38", "0000000009", true, 0) },
            new[] { "38" }));

        sut.Rows.Should().ContainSingle();
        sut.Rows[0].Barcode.Should().Be("0000000009");
        sut.ProductName.Should().Be("Pantolon");
        sut.BuildLabels().Should().ContainSingle()
            .Which.ProductName.Should().Be("Pantolon");
    }

    [Fact]
    public void Urun_satiri_once_ve_secili_beden_satirlari_secili_degil()
    {
        var sut = new BarcodeLabelViewModel();
        sut.Load(new BroadcastCodeResolution(OrnekElbise(), "ATEŞ", "Kırmızı", "Beden", 2,
            new[] { V("v1", "Kırmızı", "M", Numara(7901)), V("v2", "Kırmızı", "L", Numara(7902)) },
            new[] { "M", "L" }, ProductBarcode: Numara(7903)));

        sut.Rows.Select(r => (r.Barcode, r.Display, r.IsSelected)).Should().Equal(
            (Numara(7903), "Ürün etiketi · Kırmızı", true),
            (Numara(7901), "Kırmızı · M", false),
            (Numara(7902), "Kırmızı · L", false));
        sut.CanPrint.Should().BeTrue();
        sut.BuildLabels().Should().Equal(new BarcodeLabelDocument.Label(Numara(7903), "Örnek Elbise", "", "ATEŞ"));

        // Kod yalnız ürün satırında: beden satırı elle seçilince beden etiketi
        // olarak basılır (kod değil beden, 26 mm kapısı).
        sut.Rows.Select(r => r.BroadcastCode).Should().Equal("ATEŞ", null, null);
        sut.Rows[0].IsSelected = false;
        sut.CanPrint.Should().BeFalse();
        sut.Rows[1].IsSelected = true;
        sut.CanPrint.Should().BeTrue();
        sut.BuildLabels().Should().Equal(new BarcodeLabelDocument.Label(Numara(7901), "Örnek Elbise", "Kırmızı · M"));
    }

    [Fact]
    public void Urun_barkodu_yoksa_bugunku_satirlar_eksensizde_tek_urun_satiri()
    {
        var kolye = new CatalogProduct("p2", null, "SK00002", "SK00002", "Örnek Kolye", 50m, null,
            null, null, null, null, null, 0);
        var otomatik = new[] { new CatalogVariant("v9", "p2", null, null, Numara(7904), true, 0) };
        var sut = new BarcodeLabelViewModel();

        sut.Load(new BroadcastCodeResolution(OrnekElbise(), "ATEŞ", "Kırmızı", "Beden", 2,
            new[] { V("v1", "Kırmızı", "M", Numara(7901)), V("v2", "Kırmızı", "L", Numara(7902)) }, new[] { "M", "L" }));
        sut.Rows.Should().HaveCount(2).And.OnlyContain(r => r.IsSelected, "ürün barkodu yoksa bugünkü davranış");

        sut.Load(new BroadcastCodeResolution(kolye, "BUZ", null, null, 0, otomatik, Array.Empty<string>()));
        sut.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Barcode = Numara(7904), Display = "", IsSelected = true });

        sut.Load(new BroadcastCodeResolution(kolye, "BUZ", null, null, 0, otomatik, Array.Empty<string>(), Numara(7905)));
        sut.Rows.Should().ContainSingle("otomatik varyant satırı gizli: aynı ürünün adsız ikinci etiketi olmaz")
            .Which.Should().BeEquivalentTo(new { Barcode = Numara(7905), Display = "Ürün etiketi", IsSelected = true });
    }

    [Fact]
    public void Urun_etiketi_kodu_Turkce_buyuk_harfle_basar()
    {
        BroadcastCodeResolution Cozum(string kod) => new(OrnekElbise(), kod, "Kırmızı", "Beden", 2,
            Array.Empty<CatalogVariant>(), Array.Empty<string>(), Numara(7906));
        var sut = new BarcodeLabelViewModel();

        sut.Load(Cozum("iğne"));
        sut.BuildLabels().Single().BroadcastCode.Should().Be("İĞNE", "Türkçe kural: i → İ");
        sut.Load(Cozum("Ateş"));
        sut.BuildLabels().Single().BroadcastCode.Should().Be("ATEŞ", "katlanmış CodeNormalized değil");
    }

    [Fact]
    public void Urun_etiketi_kartin_kodu_yerine_hedefin_guncel_kodunu_basar()
    {
        // Kutuya emekli kod elle yazıldı: kart "Ateş"le açık, hedefin güncel kodu "Kor" (§5.9).
        var sut = new BarcodeLabelViewModel();
        sut.Load(new BroadcastCodeResolution(OrnekElbise(), "Ateş", "Kırmızı", "Beden", 2,
            Array.Empty<CatalogVariant>(), Array.Empty<string>(), Numara(7907), CurrentCode: "Kor"));

        sut.Rows[0].BroadcastCode.Should().Be("KOR");
        sut.BuildLabels().Should().Equal(new BarcodeLabelDocument.Label(Numara(7907), "Örnek Elbise", "", "KOR"));
    }
}
