using ClosedXML.Excel;
using FluentAssertions;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Settings;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.App;

/// <summary>
/// Dönem Raporu Excel'inin iki sayfası (spec 2026-12-23 §8; plan Görev 11), ClosedXML ile bellekte. e-Fatura sayfasında
/// şirket satırı: 24 vergi no (0 ile başlamıyorsa sayı; başlıyorsa metin hücre, sıfır korunur), 25 unvanın tamamı, 26 boş,
/// 28–30 fatura adresi ayrıysa fatura adresi, 35 vergi dairesi; şablonun 138 başlığı değişmez. Detay sayfasında bugünkü
/// sütunlar yerinde, beş fatura sütunu sona eklenir.
/// </summary>
public sealed class PeriodReportSheetsTests
{
    private const string Title = "Örnek Tekstil Ltd. Şti.";

    private static readonly EInvoiceSheetOptions Options = new(
        NumberPrefix: "", StartNumber: null, NumberDigits: 12, DefaultTckn: new EInvoiceSettings().DefaultTckn,
        ItemName: "MUHTELİF TEKSTİL ÜRÜNLERİ", VatRate: 10m);

    /// <summary>0 ile başlamayan geçerli VKN.</summary>
    private static string Vkn() => TestVkn.FromFirstNine(
        [Random.Shared.Next(1, 10), .. Enumerable.Range(0, 8).Select(_ => Random.Shared.Next(0, 10))]);

    private static InvoiceBlock SameAddress(string taxNumber, bool eInvoiceDeclared = false) => new(
        Title, taxNumber, "Kadıköy", eInvoiceDeclared, AddressSameAsShipping: true,
        City: null, District: null, Address: null);

    /// <summary>Kargo adresi Moda Cad. 5, Kadıköy / İstanbul olan kişinin bir günlük faturası.</summary>
    private static PeriodInvoiceRow Invoice(string personKey, string fullName, InvoiceBlock? block, string? tckn = null) =>
        new(personKey, "2026-07-01", new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.FromHours(3)), fullName, tckn,
            OrderCount: 1, TotalAmount: 100m, Address: "Moda Cad. 5", City: "İstanbul", District: "Kadıköy",
            Email: null, Invoice: block);

    private static PeriodCustomerRow Person(string personKey, string fullName, InvoiceBlock? block) =>
        new(personKey, fullName, Tckn: null, Phone: null, Address: null, City: null, District: null, Email: null,
            Accounts: $"instagram/{personKey}", DisplayLabel: fullName, AccountCount: 1, DayCount: 1, OrderCount: 1,
            TotalAmount: 100m, Invoice: block);

    private static IXLWorksheet InvoiceSheet(XLWorkbook wb, params PeriodInvoiceRow[] rows)
    {
        var ws = wb.Worksheets.Add("e-Fatura");
        PeriodReportSheets.WriteInvoices(ws, rows, Options);
        return ws;
    }

    /// <summary>Detay satırının beş fatura sütunu (14–18).</summary>
    private static IEnumerable<string> InvoiceColumns(IXLWorksheet ws, int row)
        => Enumerable.Range(14, 5).Select(c => ws.Cell(row, c).GetString());

    [Fact]
    public void e_Fatura_sirket_satiri_dogru_sutunlarda()
    {
        var vkn = Vkn();
        var tckn = TestTckn.NewValid();
        var company = new InvoiceBlock(Title, vkn, "Konak", EInvoiceDeclared: false, AddressSameAsShipping: false,
            City: "İzmir", District: "Bornova", Address: "Atatürk Cd. No 1");
        using var wb = new XLWorkbook();

        var ws = InvoiceSheet(wb,
            Invoice("c1", "Örnek Müşteri", company, tckn: TestTckn.NewValid()),
            Invoice("c2", "Deneme Kişi", null, tckn: tckn));

        // Şirket satırı.
        ws.Cell(2, 24).DataType.Should().Be(XLDataType.Number);
        ws.Cell(2, 24).GetDouble().Should().Be(long.Parse(vkn));
        ws.Cell(2, 25).GetString().Should().Be(Title);
        ws.Cell(2, 26).GetString().Should().BeEmpty();
        ws.Cell(2, 28).GetString().Should().Be("İzmir");
        ws.Cell(2, 29).GetString().Should().Be("Bornova");
        ws.Cell(2, 30).GetString().Should().Be("Atatürk Cd. No 1");
        ws.Cell(2, 35).GetString().Should().Be("Konak");
        // Bloğu olmayan satır bugünkü gibi: TCKN sayı, ad son boşluktan bölünür, kargo adresi, daire boş.
        ws.Cell(3, 24).DataType.Should().Be(XLDataType.Number);
        ws.Cell(3, 24).GetDouble().Should().Be(long.Parse(tckn));
        ws.Cell(3, 25).GetString().Should().Be("Deneme");
        ws.Cell(3, 26).GetString().Should().Be("Kişi");
        ws.Cell(3, 28).GetString().Should().Be("İstanbul");
        ws.Cell(3, 29).GetString().Should().Be("Kadıköy");
        ws.Cell(3, 30).GetString().Should().Be("Moda Cad. 5");
        ws.Cell(3, 35).DataType.Should().Be(XLDataType.Blank, "bloğu olmayan satırda 35 bugünkü gibi hiç yazılmaz");
    }

    [Fact]
    public void Sifirla_baslayan_VKN_24te_metin_ve_sifir_korunur()
    {
        var vkn = TestVkn.StartingWithZero();
        using var stream = new MemoryStream();
        using (var wb = new XLWorkbook())
        {
            var cell = InvoiceSheet(wb, Invoice("c1", "Örnek Müşteri", SameAddress(vkn))).Cell(2, 24);
            cell.DataType.Should().Be(XLDataType.Text);
            cell.Style.NumberFormat.Format.Should().Be("@");
            wb.SaveAs(stream);
        }

        // Kaydedilen dosyada da metin, baştaki sıfırıyla.
        stream.Position = 0;
        using var saved = new XLWorkbook(stream);
        var savedCell = saved.Worksheet("e-Fatura").Cell(2, 24);
        savedCell.DataType.Should().Be(XLDataType.Text);
        savedCell.GetText().Should().Be(vkn);
    }

    [Fact]
    public void Detay_bes_fatura_sutununu_sona_ekler()
    {
        var vkn = TestVkn.StartingWithZero();
        var ownerTckn = TestTckn.NewValid();
        var people = new[]
        {
            Person("c1", "Örnek Müşteri", SameAddress(vkn, eInvoiceDeclared: true)),
            Person("c2", "Örnek Sahip", SameAddress(ownerTckn) with { TaxOffice = "Konak" }),
            Person("c3", "Deneme Kişi", null),
        };
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Detay");

        PeriodReportSheets.WriteDetail(ws, people, invoiceCount: 3, new DateTime(2026, 7, 1), new DateTime(2026, 7, 31));

        Enumerable.Range(1, 19).Select(c => ws.Cell(7, c).GetString()).Should().Equal(
            "#", "Ad Soyad", "TCKN", "Telefon", "Adres", "İl", "İlçe", "E-posta",
            "Platform / Kullanıcı", "Alışveriş Günü", "Sipariş Adedi", "Toplam Tutar (TL)", "Fatura Bilgisi",
            "Fatura Türü", "Firma Adı", "VKN/TCKN", "Vergi Dairesi", "e-Fatura Beyanı", "");
        InvoiceColumns(ws, 8).Should().Equal("Kurumsal (şirket)", Title, vkn, "Kadıköy", "Evet");
        InvoiceColumns(ws, 9).Should().Equal("Kurumsal (şahıs şirketi)", Title, ownerTckn, "Konak", "Hayır");
        InvoiceColumns(ws, 10).Should().Equal("Bireysel", "", "", "", "");
        ws.Cell(8, 16).DataType.Should().Be(XLDataType.Text, "vergi no metin: baştaki sıfır korunur");
        ws.Cell(8, 16).Style.NumberFormat.Format.Should().Be("@");
        // Bugünkü sütunlar yerinde.
        ws.Cell(8, 2).GetString().Should().Be("Örnek Müşteri");
        ws.Cell(8, 13).GetString().Should().Be("Tam");
        ws.Cell(5, 2).GetDouble().Should().Be(3);
    }

    [Fact]
    public void Sablon_basliklari_degismez()
    {
        EInvoiceTemplate.Headers.Should().HaveCount(138);
        EInvoiceTemplate.BuyerTaxOffice.Should().Be(35);
        EInvoiceTemplate.Headers[EInvoiceTemplate.BuyerTaxOffice - 1].Should().Be("Alıcı Vergi Dairesi");
        // Bu işin yazdığı öbür sütunlar.
        EInvoiceTemplate.Headers[EInvoiceTemplate.BuyerTckn - 1].Should().Be("Alıcı VKN/TCKN");
        EInvoiceTemplate.Headers[EInvoiceTemplate.BuyerFirstName - 1]
            .Should().Be("Alıcı Ünvan/Adı | Yabancı Alıcı Ünvan/Adı | Turist Adı");
        EInvoiceTemplate.Headers[EInvoiceTemplate.BuyerLastName - 1]
            .Should().Be("Alıcı Soyadı | Yabancı Alıcı Soyadı | Turist Soyadı ");
        EInvoiceTemplate.Headers[EInvoiceTemplate.BuyerCity - 1].Should().Be("Alıcı Şehir | Yabancı Şehir | Turist Şehir");
        EInvoiceTemplate.Headers[EInvoiceTemplate.BuyerDistrict - 1].Should().Be("Alıcı İlçe | Yabancı İlçe | Turist İlçe");
        EInvoiceTemplate.Headers[EInvoiceTemplate.BuyerStreet - 1].Should().Be("Alıcı Sokak | Yabancı Sokak | Turist Sokak");

        using var wb = new XLWorkbook();
        var ws = InvoiceSheet(wb);

        Enumerable.Range(1, 139).Select(c => ws.Cell(1, c).GetString())
            .Should().Equal(EInvoiceTemplate.Headers.Append(""));
    }
}
