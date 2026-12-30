using System.Drawing;
using System.Drawing.Printing;
using System.Reflection;
using FluentAssertions;
using OrderDeck.Core.Settings;
using OrderDeck.Labeling;
using Xunit;

namespace OrderDeck.Tests.Labeling;

public class BarcodeLabelDocumentTests
{
    [Fact]
    public void Modul_dizisi_sessiz_bolgeyle_cevrelenir()
    {
        var modules = BarcodeLabelDocument.EncodeWithQuietZone("0000000001");

        // Sessiz bölge okuyucunun barkodun NEREDE bittiğini anlamasını
        // sağlıyor; ZXing'in encode'u onu vermiyor, biz ekliyoruz.
        modules.Take(BarcodeLabelDocument.QuietZoneModules)
            .Should().OnlyContain(m => m == false);
        modules.TakeLast(BarcodeLabelDocument.QuietZoneModules)
            .Should().OnlyContain(m => m == false);
    }

    [Fact]
    public void Ilk_cizgi_sessiz_bolgeden_hemen_sonra_baslar()
    {
        var modules = BarcodeLabelDocument.EncodeWithQuietZone("0000000001");

        modules[BarcodeLabelDocument.QuietZoneModules].Should().BeTrue();
    }

    [Fact]
    public void On_haneli_sayi_makul_genislikte()
    {
        var modules = BarcodeLabelDocument.EncodeWithQuietZone("0000000001");

        // Code128-C 10 haneyi 5 çift olarak sıkıştırıyor: start + 5 veri +
        // checksum + stop ≈ 90 modül, + 20 sessiz bölge. 60 mm etikete
        // 0.4 mm modülle (≈44 mm) rahat sığıyor.
        modules.Length.Should().BeInRange(100, 130);
    }

    [Fact]
    public void Bos_yuk_reddedilir()
    {
        var act = () => BarcodeLabelDocument.EncodeWithQuietZone("");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Sayac_barkodu_60mm_etikete_sigar()
    {
        var act = () => BarcodeLabelDocument.EncodeForLabel("0000000001", 60);

        act.Should().NotThrow();
    }

    [Fact]
    public void Elle_yazilan_barkodun_siniri_sekiz_karakter()
    {
        // Sayaç barkodu Code128-C ile çift çift sıkışıyor; ELLE yazılan harfli
        // barkod sıkışmıyor (karakter başına 11 modül) ve 60 mm'ye ancak 8
        // karakter giriyor. Sunucu 64 karaktere izin verdiği için sınır gerçek.
        // Sığmayanı kırpmak, stop deseni ve checksum'ı olmayan — gözle
        // kusursuz görünen — bir etiket basardı; bu yüzden patlıyoruz.
        var sekiz = () => BarcodeLabelDocument.EncodeForLabel("ABCDEFGH", 60);
        var dokuz = () => BarcodeLabelDocument.EncodeForLabel("ABCDEFGHI", 60);

        sekiz.Should().NotThrow();
        dokuz.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Kisa_etiket_reddedilir()
    {
        // Genişlik taşması patlarken YÜKSEKLİK taşması sessizdi: düzen dikeyde
        // ~26 mm istiyor, ayarlar 10 mm'ye izin veriyor. Kâğıt kısa olduğunda
        // çizgilerin altı ve insan-okur satır yazıcı tarafından KIRPILIR —
        // etiket gözle neredeyse doğru görünür ama okuyucu ötmez ve elle
        // yazacak numara da yoktur. Genişlikte reddedilen hata sınıfının
        // aynısı; burada da patlamalı.
        var kisa = () => BarcodeLabelDocument.EnsureLabelHeightFits(20);
        var yeterli = () => BarcodeLabelDocument.EnsureLabelHeightFits(30);

        kisa.Should().Throw<ArgumentException>();
        yeterli.Should().NotThrow();
    }

    [Fact]
    public void Varsayilan_etiket_yuksekligi_barkod_duzenine_yetiyor()
    {
        // Kullanıcı hiç ayara dokunmadan barkod bastığında iş görmeli.
        // Düzen sabitleri büyütülürse bu test varsayılanla birlikte
        // güncellenmesi gerektiğini söyler. Ürün etiketi çekmecede varsayılan
        // seçili geldiği için ölçü onun daha yüksek bütçesi.
        new AppSettings().LabelHeightMm
            .Should().BeGreaterThanOrEqualTo((int)Math.Ceiling(BarcodeLabelDocument.MinProductLabelHeightMm));
    }

    [Fact]
    public void Belge_kurulurken_yukseklik_yaziciya_dokunmadan_denetlenir()
    {
        // Denetim Build'in EN BAŞINDA: yazıcı seçilmeden, sayfa boyutu
        // kurulmadan patlıyor. Sonraya kalsaydı hata çekmece kapandıktan
        // sonra, kâğıt sarılırken çıkardı.
        var act = () => BarcodeLabelDocument.Build(
            new[] { new BarcodeLabelDocument.Label("0000000001", "Elbise", "Siyah / M") },
            copies: 1, printerName: null, widthMm: 60, heightMm: 15,
            fontFamily: "Arial");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void MmToHundredths_LabelPrintDocument_ile_ayni()
    {
        // İki belge aynı yazıcıya, aynı kâğıda basıyor. Ölçü dönüşümü
        // ayrışsaydı biri kâğıda otururken diğeri kayardı.
        BarcodeLabelDocument.MmToHundredths(60)
            .Should().Be(LabelPrintDocument.MmToHundredths(60));
    }

    // ── Ürün etiketi (ürün barkodu, 0.9.16) ─────────────────────────────
    // Ad, büyük yayın kodu, çizgiler, numara; beden satırı yok. Kod kesilmez:
    // punto küçülür, en küçük puntoda da sığmazsa basım durur. Yükseklik kapısı
    // basılacak etiketlerden hesaplanır. Sayfa gerçek yazıcı olmadan 60 × 30 mm,
    // 203 dpi'lik bir bit eşlemeye çizilir.

    [Fact]
    public void Urun_etiketi_28_5_beden_etiketi_26_mm_ister()
    {
        BarcodeLabelDocument.MinLabelHeightMm.Should().Be(26f);
        BarcodeLabelDocument.MinProductLabelHeightMm.Should().Be(28.5f);
        BarcodeLabelDocument.RequiredHeightMm([BedenEtiketi()]).Should().Be(26f);
        BarcodeLabelDocument.RequiredHeightMm([BedenEtiketi(), UrunEtiketi("ATEŞ")]).Should().Be(28.5f);
    }

    [Fact]
    public void Yukseklik_28_beden_etiketi_gecer_urun_etiketi_reddedilir()
    {
        var beden = () => Belge(BedenEtiketi(), heightMm: 28).Dispose();
        var urun = () => Belge(UrunEtiketi("ATEŞ"), heightMm: 28);
        var urun29 = () => Belge(UrunEtiketi("ATEŞ"), heightMm: 29).Dispose();

        beden.Should().NotThrow("beden etiketi bugünkü gibi 26 mm ister");
        urun.Should().Throw<ArgumentException>().Which.Message.Should().Contain("Ayarlar'dan etiket yüksekliğini büyüt");
        urun29.Should().NotThrow();
    }

    [Fact]
    public void Uzun_kod_kesilmez_punto_kuculur_sigmazsa_basilmaz()
    {
        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);

        BarcodeLabelDocument.FitBroadcastCodeFontMm(g, "ATEŞ", "Arial", 58f).Should().Be(BarcodeLabelDocument.BroadcastCodeMaxFontMm);
        BarcodeLabelDocument.FitBroadcastCodeFontMm(g, new string('W', 16), "Arial", 58f).Should()
            .BeLessThan(BarcodeLabelDocument.BroadcastCodeMaxFontMm).And.BeGreaterThanOrEqualTo(BarcodeLabelDocument.BroadcastCodeMinFontMm);
        BarcodeLabelDocument.FitBroadcastCodeFontMm(g, new string('W', 32), "Arial", 58f).Should().BeNull();
        var sigmayan = () => Belge(UrunEtiketi(new string('W', 32)));
        sigmayan.Should().Throw<ArgumentException>().Which.Message
            .Should().Be("Yayın kodu etikete sığmıyor; daha kısa bir kod ver ya da etiket genişliğini büyüt.");

        // Küçülen punto çizime de ulaşmalı: Build'in seçtiği puntoyla çizilen
        // 16 harflik kod 1 mm'lik sağ kenarın içinde biter. En büyük puntoyla
        // çizilseydi etiketin sağ kenarından taşar, kâğıtta kesik basılırdı.
        using var uzun = IlkSayfa(UrunEtiketi(new string('W', 16)));
        MurekkepVar(uzun, fromMm: 5.5, toMm: 11.5).Should().BeTrue("kod satırı çizilir");
        MurekkepVar(uzun, fromMm: 5.5, toMm: 11.5, xFromMm: 59).Should().BeFalse("kod 1 mm'lik sağ kenara taşmaz");
    }

    [Fact]
    public void Urun_etiketi_cizimi_butcede_kod_satiri_dolu_beden_satiri_yok()
    {
        using var urun = IlkSayfa(UrunEtiketi("ATEŞ"));
        using var adli = IlkSayfa(UrunEtiketi("ATEŞ") with { VariantName = "Kırmızı · M" });
        using var beden = IlkSayfa(BedenEtiketi());

        SonMurekkepMm(urun).Should().BeInRange(26.5, 28.5, "kod satırı çizgileri ve numarayı 6 mm aşağı iter");
        MurekkepVar(urun, fromMm: 5.5, toMm: 11.5).Should().BeTrue("ad satırının altında büyük kod satırı");
        // Kısa kod Build'in seçtiği en büyük puntoyla çizilmeli. Bu ızgarada
        // kalın Arial "ATEŞ" 5 mm puntoda ≈ 4,5 mm, 4 mm'de ≈ 3,6 mm, ad
        // puntosu olan 3 mm'de ≈ 2,6 mm mürekkep bırakıyor.
        MurekkepYuksekligiMm(urun, fromMm: 5.5, toMm: 11.5).Should()
            .BeGreaterThanOrEqualTo(3.8, "kod etiketin büyük çapası: ad puntosuyla değil, sığan en büyük puntoyla çizilir");
        AyniPikseller(urun, adli).Should().BeTrue("ürün etiketinde beden satırı yok");
        SonMurekkepMm(beden).Should().BeLessThanOrEqualTo(26);
    }

    private const double MmPerPixel = 25.4 / 203;

    private static string Numara(int n) => n.ToString("D10");

    private static BarcodeLabelDocument.Label UrunEtiketi(string kod) => new(Numara(7801), "Örnek Elbise", "", kod);

    private static BarcodeLabelDocument.Label BedenEtiketi() => new(Numara(7802), "Örnek Elbise", "Kırmızı · M");

    private static PrintDocument Belge(BarcodeLabelDocument.Label label, int heightMm = 30) =>
        BarcodeLabelDocument.Build([label], copies: 1, printerName: null, widthMm: 60, heightMm, fontFamily: "Arial");

    /// <summary>
    /// İlk sayfayı 60 × 30 mm'lik, 203 dpi'lik (yazıcının ızgarası) bir bit
    /// eşlemeye çizer; <c>LabelPrintDocumentTests.RenderFirstPage</c> kalıbı.
    /// </summary>
    private static Bitmap IlkSayfa(BarcodeLabelDocument.Label label)
    {
        using var doc = Belge(label);
        var bmp = new Bitmap(480, 240);
        bmp.SetResolution(203f, 203f);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        var bounds = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var args = new PrintPageEventArgs(g, bounds, bounds, new PageSettings());
        typeof(PrintDocument)
            .GetMethod("OnPrintPage", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(doc, new object[] { args });
        return bmp;
    }

    private static bool Murekkep(Bitmap bmp, int x, int y) => bmp.GetPixel(x, y).R < 128;

    /// <summary>Mürekkep düşen en alt satırın alt kenarı (mm); mürekkep yoksa 0.</summary>
    private static double SonMurekkepMm(Bitmap bmp)
    {
        for (var y = bmp.Height - 1; y >= 0; y--)
            for (var x = 0; x < bmp.Width; x++)
                if (Murekkep(bmp, x, y))
                    return (y + 1) * MmPerPixel;
        return 0;
    }

    /// <summary>
    /// <paramref name="fromMm"/>–<paramref name="toMm"/> satır bandında, soldan
    /// <paramref name="xFromMm"/>'den başlayarak mürekkep var mı.
    /// </summary>
    private static bool MurekkepVar(Bitmap bmp, double fromMm, double toMm, double xFromMm = 0)
    {
        var from = Math.Max(0, (int)Math.Floor(fromMm / MmPerPixel));
        var to = Math.Min(bmp.Height, (int)Math.Ceiling(toMm / MmPerPixel));
        var left = Math.Max(0, (int)Math.Ceiling(xFromMm / MmPerPixel));
        for (var y = from; y < to; y++)
            for (var x = left; x < bmp.Width; x++)
                if (Murekkep(bmp, x, y))
                    return true;
        return false;
    }

    /// <summary>
    /// <paramref name="fromMm"/>–<paramref name="toMm"/> satır bandında mürekkebin
    /// ilk satırından son satırına yükseklik (mm); mürekkep yoksa 0.
    /// </summary>
    private static double MurekkepYuksekligiMm(Bitmap bmp, double fromMm, double toMm)
    {
        var from = Math.Max(0, (int)Math.Floor(fromMm / MmPerPixel));
        var to = Math.Min(bmp.Height, (int)Math.Ceiling(toMm / MmPerPixel));
        int? first = null, last = null;
        for (var y = from; y < to; y++)
            for (var x = 0; x < bmp.Width; x++)
                if (Murekkep(bmp, x, y))
                {
                    first ??= y;
                    last = y;
                    break;
                }
        return first is null ? 0 : (last!.Value - first.Value + 1) * MmPerPixel;
    }

    private static bool AyniPikseller(Bitmap a, Bitmap b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return false;
        for (var y = 0; y < a.Height; y++)
            for (var x = 0; x < a.Width; x++)
                if (a.GetPixel(x, y).ToArgb() != b.GetPixel(x, y).ToArgb())
                    return false;
        return true;
    }
}
