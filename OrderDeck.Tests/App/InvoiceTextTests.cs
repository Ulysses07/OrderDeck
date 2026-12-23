using FluentAssertions;
using OrderDeck.App.Formatting;
using OrderDeck.Core.Customers;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.App;

/// <summary>
/// Müşteri kartının fatura satırı (spec 2026-12-23 §8; plan Görev 10): tür, unvan, vergi no, vergi dairesi, varsa
/// e-Fatura beyanı ve fatura adresi tek satırda, " · " ile. Tür adı prototipin kart satırından: 10 haneli vergi no
/// "Kurumsal (şirket)", 11 haneli "Kurumsal (şahıs şirketi)", blok yoksa "Bireysel". Beyan yoksa "Hayır" yazılmaz
/// (prototipten bilinçli sapma, Görev 12 Step 5). Daire adı zaten "Vergi Dairesi" ile ya da ayrı sözcük olarak "V.D." /
/// "VD" ile bitiyorsa ek tekrarlanmaz; daire boşsa daire bölümü yazılmaz.
/// </summary>
public sealed class InvoiceTextTests
{
    private const string Title = "Örnek Tekstil Ltd. Şti.";

    private static InvoiceBlock SameAddress(string taxNumber, string taxOffice = "Kadıköy") => new(
        Title, taxNumber, taxOffice, EInvoiceDeclared: false, AddressSameAsShipping: true,
        City: null, District: null, Address: null);

    [Fact]
    public void Sirket_satiri_birebir()
    {
        // 0 ile başlayan VKN: satırda metin olarak, baştaki sıfırıyla.
        var vkn = TestVkn.StartingWithZero();

        InvoiceText.CardLine(SameAddress(vkn)).Should().Be(
            $"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · Kadıköy Vergi Dairesi"
            + " · Fatura adresi: kargo adresiyle aynı");
    }

    [Fact]
    public void Sahis_sirketi_ayri_adres_ve_beyan_birebir()
    {
        var tckn = TestTckn.NewValid();
        var block = new InvoiceBlock(Title, tckn, "Konak", EInvoiceDeclared: true, AddressSameAsShipping: false,
            City: "İzmir", District: "Bornova", Address: "Atatürk Cd. No 1");

        InvoiceText.CardLine(block).Should().Be(
            $"Kurumsal (şahıs şirketi) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {tckn} · Konak Vergi Dairesi"
            + " · e-Fatura mükellefi (beyan) · Fatura adresi: Atatürk Cd. No 1, Bornova / İzmir");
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
                $"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · {office}"
                + " · Fatura adresi: kargo adresiyle aynı",
                $"\"{office}\" zaten daire adıyla bitiyor");
    }

    [Fact]
    public void Kisaltmayla_biten_daire_adina_ek_yazilmaz()
    {
        var vkn = TestVkn.NewValid();

        // Sonu ayrı bir sözcük olarak "V.D." ya da "VD" (harf duyarsız) olan daire eki taşır.
        foreach (var office in new[] { "Kadıköy V.D.", "Kadıköy VD", "kadıköy v.d.", "Kadıköy vd" })
            InvoiceText.CardLine(SameAddress(vkn, office)).Should().Be(
                $"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · {office}"
                + " · Fatura adresi: kargo adresiyle aynı",
                $"\"{office}\" kısaltmayla bitiyor");

        // Ayrı sözcük değil (öncesinde boşluk yok): ek yazılır.
        InvoiceText.CardLine(SameAddress(vkn, "Kadıköy-VD")).Should().Be(
            $"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · Kadıköy-VD Vergi Dairesi"
            + " · Fatura adresi: kargo adresiyle aynı");
    }

    [Fact]
    public void Daire_bossa_daire_bolumu_ayraciyla_yazilmaz()
    {
        var vkn = TestVkn.NewValid();

        InvoiceText.CardLine(SameAddress(vkn, "")).Should().Be(
            $"Kurumsal (şirket) · Örnek Tekstil Ltd. Şti. · VKN/TCKN {vkn} · Fatura adresi: kargo adresiyle aynı");
    }

    [Fact]
    public void KindLabel_uc_tur()
    {
        InvoiceText.KindLabel(null).Should().Be("Bireysel");
        InvoiceText.KindLabel(SameAddress(TestVkn.NewValid())).Should().Be("Kurumsal (şirket)");
        InvoiceText.KindLabel(SameAddress(TestTckn.NewValid())).Should().Be("Kurumsal (şahıs şirketi)");
    }
}
