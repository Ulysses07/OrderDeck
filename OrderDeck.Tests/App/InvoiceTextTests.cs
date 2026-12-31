using System.Windows;
using System.Windows.Controls;
using FluentAssertions;
using OrderDeck.App.Formatting;
using OrderDeck.Core.Customers;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.App;

/// <summary>
/// Müşteri kartının fatura satırı (spec 2026-12-23 §8; plan Görev 10): tür, unvan, vergi no, vergi dairesi, varsa
/// e-Fatura beyanı ve fatura adresi tek satırda, " · " ile (ilk boşluğu bölünmez: kaydırılan satır "·" ile başlamaz). Tür
/// adı prototipin kart satırından: 10 haneli vergi no
/// "Kurumsal (şirket)", 11 haneli "Kurumsal (şahıs şirketi)", blok yoksa "Bireysel". Beyan yoksa "Hayır" yazılmaz
/// (prototipten bilinçli sapma, Görev 12 Step 5). Daire adı "Vergi Dairesi"ni ayrı sözcük olarak herhangi bir yerde taşıyorsa
/// ya da ayrı sözcük olarak "V.D." / "VD" ile bitiyorsa ek tekrarlanmaz. Boş parça (unvan, daire, ayrı fatura adresinin il,
/// ilçe ya da adresi) ayracıyla birlikte yazılmaz.
/// </summary>
public sealed class InvoiceTextTests
{
    private const string Title = "Örnek Tekstil Ltd. Şti.";

    private static InvoiceBlock SameAddress(string taxNumber, string taxOffice = "Kadıköy") => new(
        Title, taxNumber, taxOffice, EInvoiceDeclared: false, AddressSameAsShipping: true,
        City: null, District: null, Address: null);

    /// <summary>Kartın ayracı: bölünmez boşluk (U+00A0), "·", düz boşluk. Beklenen satırlar okunaklı " · " ile yazılır, bu
    /// yardımcı ayraçları kartınkine çevirir (parçaların kendisinde " · " geçmez).</summary>
    private const string CardSeparator = "\u00A0· ";

    private static string Card(string readable) => readable.Replace(" · ", CardSeparator);

    [Fact]
    public void Sirket_satiri_birebir()
    {
        // 0 ile başlayan VKN: satırda metin olarak, baştaki sıfırıyla.
        var vkn = TestVkn.StartingWithZero();

        InvoiceText.CardLine(SameAddress(vkn)).Should().Be(
            Card($"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · Kadıköy Vergi Dairesi"
            + " · Fatura adresi: kargo adresiyle aynı"));
    }

    [Fact]
    public void Sahis_sirketi_ayri_adres_ve_beyan_birebir()
    {
        var tckn = TestTckn.NewValid();
        var block = new InvoiceBlock(Title, tckn, "Konak", EInvoiceDeclared: true, AddressSameAsShipping: false,
            City: "İzmir", District: "Bornova", Address: "Atatürk Cd. No 1");

        InvoiceText.CardLine(block).Should().Be(
            Card($"Kurumsal (şahıs şirketi) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {tckn} · Konak Vergi Dairesi"
            + " · e-Fatura mükellefi (beyan) · Fatura adresi: Atatürk Cd. No 1, Bornova / İzmir"));
    }

    [Fact]
    public void Vergi_Dairesi_ile_biten_daire_adi_tekrarlanmaz()
    {
        var vkn = TestVkn.NewValid();

        // Türkçe harf duyarsız: büyük harfli yazımda "İ", küçük harflide "i". İngilizce klavyeyle büyük harf ("I"):
        // Türkçe kuralda "I", "ı"nın büyüğüdür; değişmez kültürün kuralıyla eşleşir.
        foreach (var office in new[]
                 {
                     "Kadıköy Vergi Dairesi", "KADIKÖY VERGİ DAİRESİ", "kadıköy vergi dairesi", "KADIKOY VERGI DAIRESI",
                 })
            InvoiceText.CardLine(SameAddress(vkn, office)).Should().Be(
                Card($"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · {office}"
                + " · Fatura adresi: kargo adresiyle aynı"),
                $"\"{office}\" zaten daire adıyla bitiyor");
    }

    [Fact]
    public void Vergi_Dairesi_adin_icinde_sozcuk_olarak_gecerse_ek_yazilmaz()
    {
        var vkn = TestVkn.NewValid();

        // Resmî ad "… Vergi Dairesi Müdürlüğü" (büyük mükelleflerde "… Vergi Dairesi Başkanlığı"): ek adın ortasında, ayrı
        // sözcük olarak. Türkçe büyük harfli yazım Türkçe kuralla, İngilizce klavyeyle büyük harf değişmez kültürle eşleşir.
        foreach (var office in new[]
                 {
                     "Kadıköy Vergi Dairesi Müdürlüğü", "KADIKÖY VERGİ DAİRESİ MÜDÜRLÜĞÜ", "KADIKOY VERGI DAIRESI MUDURLUGU",
                     "Büyük Mükellefler Vergi Dairesi Başkanlığı",
                 })
            InvoiceText.CardLine(SameAddress(vkn, office)).Should().Be(
                Card($"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · {office}"
                + " · Fatura adresi: kargo adresiyle aynı"),
                $"\"{office}\" daire adını sözcük olarak taşıyor");

        // Başka bir sözcüğün parçası olarak geçen "Vergi Dairesi" eki taşımaz: ek yazılır.
        InvoiceText.CardLine(SameAddress(vkn, "Kadıköy Vergi Dairesinin Şubesi")).Should().Be(
            Card($"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · Kadıköy Vergi Dairesinin Şubesi Vergi Dairesi"
            + " · Fatura adresi: kargo adresiyle aynı"));
    }

    [Fact]
    public void Kisaltmayla_biten_daire_adina_ek_yazilmaz()
    {
        var vkn = TestVkn.NewValid();

        // Sonu ayrı bir sözcük olarak "V.D." ya da "VD" (harf duyarsız) olan daire eki taşır.
        foreach (var office in new[] { "Kadıköy V.D.", "Kadıköy VD", "kadıköy v.d.", "Kadıköy vd" })
            InvoiceText.CardLine(SameAddress(vkn, office)).Should().Be(
                Card($"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · {office}"
                + " · Fatura adresi: kargo adresiyle aynı"),
                $"\"{office}\" kısaltmayla bitiyor");

        // Ayrı sözcük değil (öncesinde boşluk yok): ek yazılır.
        InvoiceText.CardLine(SameAddress(vkn, "Kadıköy-VD")).Should().Be(
            Card($"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · Kadıköy-VD Vergi Dairesi"
            + " · Fatura adresi: kargo adresiyle aynı"));
    }

    [Fact]
    public void Daire_bossa_daire_bolumu_ayraciyla_yazilmaz()
    {
        var vkn = TestVkn.NewValid();

        InvoiceText.CardLine(SameAddress(vkn, "")).Should().Be(
            Card($"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · Fatura adresi: kargo adresiyle aynı"));
    }

    [Fact]
    public void Unvan_bossa_unvan_bolumu_ayraciyla_yazilmaz()
    {
        // Eksik blok kartta da görünür (Dönem Raporu onu "Eksik" sayar). NULL unvan kolonu (FromColumns "" yapar) boş ayraç
        // basmaz.
        var vkn = TestVkn.NewValid();
        var block = InvoiceBlock.FromColumns(null, vkn, "Kadıköy", eInvoiceDeclared: false, addressSameAsShipping: true,
            city: null, district: null, address: null)!;

        InvoiceText.CardLine(block).Should().Be(
            Card($"Kurumsal (şirket) · VKN/TCKN {vkn} · Kadıköy Vergi Dairesi · Fatura adresi: kargo adresiyle aynı"));
    }

    [Fact]
    public void Ayri_fatura_adresinin_eksik_parcasi_bos_ayrac_basmaz()
    {
        // Ayrı fatura adresinde yalnız dolu parçalar birleştirilir ("{adres}, {ilçe} / {il}" düzeni); hiçbiri yoksa adres
        // bölümü yazılmaz.
        var vkn = TestVkn.NewValid();
        var head = $"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · Kadıköy Vergi Dairesi";
        foreach (var (city, district, address, tail) in new (string?, string?, string?, string)[]
                 {
                     ("İzmir", null, "Atatürk Cd. No 1", " · Fatura adresi: Atatürk Cd. No 1, İzmir"),
                     (null, "Bornova", "Atatürk Cd. No 1", " · Fatura adresi: Atatürk Cd. No 1, Bornova"),
                     ("İzmir", "Bornova", null, " · Fatura adresi: Bornova / İzmir"),
                     (null, null, "Atatürk Cd. No 1", " · Fatura adresi: Atatürk Cd. No 1"),
                     (null, null, null, ""),
                 })
            InvoiceText.CardLine(new InvoiceBlock(Title, vkn, "Kadıköy", EInvoiceDeclared: false,
                    AddressSameAsShipping: false, City: city, District: district, Address: address))
                .Should().Be(Card(head + tail), $"il {city ?? "yok"}, ilçe {district ?? "yok"}, adres {address ?? "yok"}");
    }

    /// <summary>Ayraç "·"yu önceki parçaya bağlar (Görev 12 uçtan uca turu: kaydırılan satır "·" ile başlıyordu): her "·"nın
    /// önünde bölünmez boşluk, ardında düz boşluk var; satırda düz boşluk + "·" yok. Bütün parçaları dolu satırda ayraç sayısı
    /// parça sayısının bir eksiği.</summary>
    [Fact]
    public void Ayrac_onceki_parcaya_bolunmez_boslukla_baglanir()
    {
        var block = new InvoiceBlock(Title, TestTckn.NewValid(), "Konak", EInvoiceDeclared: true, AddressSameAsShipping: false,
            City: "İzmir", District: "Bornova", Address: "Atatürk Cd. No 1");

        var line = InvoiceText.CardLine(block);

        var dots = Enumerable.Range(0, line.Length).Where(i => line[i] == '·').ToList();
        dots.Should().HaveCount(5, "altı parça: tür, unvan, vergi no, daire, beyan, fatura adresi");
        dots.Should().AllSatisfy(i =>
        {
            line[i - 1].Should().Be('\u00A0', "ayraçtan önce bölünmez boşluk: satır \"·\"dan önce kırılmaz");
            line[i + 1].Should().Be(' ', "ayraçtan sonra düz boşluk: satır ayraçtan sonra kırılır");
        });
        line.Should().NotContain(" ·", "düz boşluk + \"·\" kaydırılan satırı ayraçla başlatırdı");
    }

    /// <summary>Kartın metin kutusu satırı kaydırır (ReadField, TextWrapping Wrap): WPF'in gerçek satır kırmasıyla, geniş bir
    /// genişlik aralığında hiçbir kaydırılmış satır "·" ile başlamaz. Metin kutusu satır bilgisini yalnız bir pencerede
    /// verir (pencere dışı yerleşimde LineCount -1): ekran dışında, görev çubuğuna girmeyen, odak almayan pencere
    /// (PrintedLabelsPanelLayoutTests deseni). Ölçümün boş olmadığı karşı denemeyle bağlı: aynı satır düz " · " ayracıyla
    /// yazılınca aynı aralıkta en az bir satır "·" ile başlıyor (eski kusur).</summary>
    [Fact]
    public void Kaydirilan_satir_ayracla_baslamaz()
    {
        var block = new InvoiceBlock(Title, TestTckn.NewValid(), "Konak", EInvoiceDeclared: true, AddressSameAsShipping: false,
            City: "İzmir", District: "Bornova", Address: "Atatürk Cd. No 1");
        var line = InvoiceText.CardLine(block);
        var plain = line.Replace(CardSeparator, " · ");
        var fixedStarts = new List<string>();
        var plainStarts = new List<string>();
        var measured = 0;

        var error = ThemeTestHost.RunOnSta(() =>
        {
            var box = new TextBox
            {
                TextWrapping = TextWrapping.Wrap, FontSize = 13, IsReadOnly = true,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            };
            var window = new Window
            {
                Content = box, Width = 900, Height = 600, Left = -10000, Top = -10000,
                ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None,
            };
            window.Show();
            try
            {
                for (var width = 120; width <= 720; width += 4)
                {
                    var a = WrappedLines(box, line, width);
                    var b = WrappedLines(box, plain, width);
                    measured += a.Count + b.Count;
                    fixedStarts.AddRange(a.Skip(1));
                    plainStarts.AddRange(b.Skip(1));
                }
            }
            finally
            {
                window.Close();
            }
        });

        error.Should().BeNull();
        measured.Should().BeGreaterThan(300, "her genişlikte satırlar ölçüldü");
        plainStarts.Should().Contain(s => s.StartsWith('·'),
            "karşı deneme: düz ayraçla kaydırılan bir satır \"·\" ile başlıyordu (ölçüm kusuru görüyor)");
        fixedStarts.Should().NotBeEmpty("dar genişliklerde satır kaydırıldı")
            .And.NotContain(s => s.StartsWith('·'), "bölünmez boşluklu ayraçla hiçbir satır \"·\" ile başlamaz");
    }

    /// <summary>Penceredeki metin kutusunun <paramref name="text"/>'i <paramref name="width"/> genişlikte kaydırdığı satırlar.</summary>
    private static List<string> WrappedLines(TextBox box, string text, double width)
    {
        box.Text = text;
        box.Width = width;
        box.UpdateLayout();
        box.LineCount.Should().BePositive("yerleşim satırları hesapladı");
        return Enumerable.Range(0, box.LineCount).Select(box.GetLineText).ToList();
    }

    [Fact]
    public void KindLabel_uc_tur()
    {
        InvoiceText.KindLabel(null).Should().Be(Card("Bireysel"));
        InvoiceText.KindLabel(SameAddress(TestVkn.NewValid())).Should().Be(Card("Kurumsal (şirket)"));
        InvoiceText.KindLabel(SameAddress(TestTckn.NewValid())).Should().Be(Card("Kurumsal (şahıs şirketi)"));
    }
}
