using System;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Customers;

/// <summary>
/// Kişi düzeyi fatura bloğu kuralı (spec 2026-12-23 §8): kartın ve Dönem Raporu'nun TEK kuralı. Blok, kişinin
/// silinmemiş satırları arasında damgası en yeni olandan BÜTÜN okunur; damgalı boş blok kaldırılmış demektir.
/// </summary>
public sealed class InvoiceBlockRuleTests
{
    private const string Title = "Örnek Tekstil Ltd. Şti.";

    private static InvoiceBlock Company(string title = Title) =>
        new(title, TestVkn.NewValid(), "Kadıköy", EInvoiceDeclared: false, AddressSameAsShipping: true,
            City: null, District: null, Address: null);

    private static InvoiceBlockCandidate Candidate(string id, InvoiceBlock? block, long? changedAt) =>
        new(id, GroupId: "g1", block, changedAt);

    [Fact]
    public void En_yeni_damgali_blok_butun_secilir()
    {
        var older = new InvoiceBlock(Title, TestVkn.NewValid(), "Kadıköy", EInvoiceDeclared: true,
            AddressSameAsShipping: false, City: "İzmir", District: "Konak", Address: "Atatürk Cd. 1");
        var newer = new InvoiceBlock("Deneme Ticaret A.Ş.", TestTckn.NewValid(), "Beşiktaş", EInvoiceDeclared: false,
            AddressSameAsShipping: true, City: null, District: null, Address: null);
        var candidates = new[] { Candidate("a", older, 100), Candidate("b", newer, 200) };

        InvoiceBlockRule.PickForPerson(candidates).Should().Be(newer);
        InvoiceBlockRule.PickForPerson(new[] { candidates[1], candidates[0] }).Should().Be(newer,
            "giriş sırası değil damga belirler");
        InvoiceBlockRule.PickCandidate(candidates)!.CustomerId.Should().Be("b");

        // Alan alan karışmaz: eski bloğun ayrı fatura adresi ve beyanı yeni bloğa sızmaz.
        var picked = InvoiceBlockRule.PickForPerson(candidates)!;
        picked.City.Should().BeNull();
        picked.District.Should().BeNull();
        picked.Address.Should().BeNull();
        picked.EInvoiceDeclared.Should().BeFalse();
        picked.TaxOffice.Should().Be("Beşiktaş");
    }

    [Fact]
    public void Damgali_bos_blok_kaldirmadir_eski_dolu_bloga_dusmez()
    {
        var candidates = new[]
        {
            Candidate("a", Company(), 100),   // eski dolu blok
            Candidate("b", null, 200),        // damgalı boş: "Şirket faturasını kaldır"
            Candidate("c", Company(), null),  // damgasız dolu blok
        };

        InvoiceBlockRule.PickForPerson(candidates).Should().BeNull("kaldırma bir değerdir");
        InvoiceBlockRule.PickCandidate(candidates)!.CustomerId.Should().Be("b");
    }

    [Fact]
    public void Damgasiz_dolu_blok_yalniz_damgali_aday_yokken_secilir()
    {
        var unstamped = Company("Deneme Ticaret A.Ş.");
        var stamped = Company();

        InvoiceBlockRule.PickForPerson(new[] { Candidate("a", unstamped, null) }).Should().Be(unstamped);
        InvoiceBlockRule.PickForPerson(new[] { Candidate("a", unstamped, null), Candidate("b", stamped, 1) })
            .Should().Be(stamped, "damgalı aday, damgası ne kadar eski olursa olsun, damgasızdan önce");
        InvoiceBlockRule.PickForPerson(new[] { Candidate("a", unstamped, null), Candidate("b", null, 1) })
            .Should().BeNull("damgalı boş blok da damgalı adaydır: kaldırılmış blok damgasız doldurmayla geri gelmez");
    }

    [Fact]
    public void Damgasiz_bos_satir_aday_degildir()
    {
        var block = Company();
        var candidates = new[] { Candidate("a", null, null), Candidate("b", block, null) };

        InvoiceBlockRule.PickCandidate(candidates)!.CustomerId.Should().Be("b",
            "bloğu hiç olmamış satır kaldırma sayılmaz (Id sırası onu öne alırdı)");
        InvoiceBlockRule.PickForPerson(candidates).Should().Be(block);
        InvoiceBlockRule.PickCandidate(new[] { Candidate("a", null, null) }).Should().BeNull();
        InvoiceBlockRule.PickForPerson(Array.Empty<InvoiceBlockCandidate>()).Should().BeNull();
    }

    [Fact]
    public void Esit_damgada_Id_sirasi_belirler()
    {
        var x = Company("Deneme Ticaret A.Ş.");
        var y = Company();

        InvoiceBlockRule.PickForPerson(new[] { Candidate("b", x, 100), Candidate("a", y, 100) }).Should().Be(y);
        InvoiceBlockRule.PickForPerson(new[] { Candidate("b", x, null), Candidate("a", y, null) }).Should().Be(y,
            "damgasız adaylar arasında da Id sırası");
        InvoiceBlockRule.PickCandidate(new[] { Candidate("a", y, 100), Candidate("B", x, 100) })!.CustomerId
            .Should().Be("B", "ordinal: büyük harf küçükten önce (kültür sırası \"a\"yı öne alırdı)");
    }

    [Theory]
    [InlineData("eksik unvan", false)]
    [InlineData("eksik daire", false)]
    [InlineData("9 haneli no", false)]
    [InlineData("rakam dışı karakterli no", false)]
    [InlineData("ayrı adreste eksik ilçe", false)]
    [InlineData("tam şirket", true)]
    [InlineData("tam şahıs", true)]
    [InlineData("tam şirket ayrı adresle", true)]
    public void IsComplete(string scenario, bool expected)
    {
        var company = Company();
        var block = scenario switch
        {
            "eksik unvan" => company with { Title = "" },
            "eksik daire" => company with { TaxOffice = "  " },
            "9 haneli no" => company with { TaxNumber = company.TaxNumber[..9] },
            "rakam dışı karakterli no" => company with { TaxNumber = company.TaxNumber[..9] + "a" },
            "ayrı adreste eksik ilçe" => company with
            {
                AddressSameAsShipping = false, City = "İzmir", District = null, Address = "Atatürk Cd. 1",
            },
            "tam şirket" => company,
            "tam şahıs" => company with { TaxNumber = TestTckn.NewValid() },
            "tam şirket ayrı adresle" => company with
            {
                AddressSameAsShipping = false, City = "İzmir", District = "Konak", Address = "Atatürk Cd. 1",
            },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
        };

        block.IsComplete.Should().Be(expected, scenario);
        if (expected)
            block.IsSoleProprietor.Should().Be(scenario == "tam şahıs", "tür vergi nosunun uzunluğundan: 11 hane şahıs şirketi");
    }

    [Fact]
    public void FromColumns_vergi_nosu_bossa_null_bayraklar_varsayilanla()
    {
        InvoiceBlock.FromColumns(Title, null, "Kadıköy", true, false, "İzmir", "Konak", "Atatürk Cd. 1")
            .Should().BeNull("vergi nosu boş blok boştur — öbür parçalar dolu olsa da");
        InvoiceBlock.FromColumns(Title, "", "Kadıköy", null, null, null, null, null).Should().BeNull();
        InvoiceBlock.FromColumns(Title, "   ", "Kadıköy", null, null, null, null, null).Should().BeNull();

        var vkn = TestVkn.NewValid();
        InvoiceBlock.FromColumns($"  {Title} ", $" {vkn} ", " Kadıköy ", null, null, null, null, null)
            .Should().Be(new InvoiceBlock(Title, vkn, "Kadıköy", EInvoiceDeclared: false, AddressSameAsShipping: true,
                City: null, District: null, Address: null), "metinler kırpılır; beyan yoksa hayır, adres bayrağı yoksa aynı");
        InvoiceBlock.FromColumns(null, vkn, null, true, false, " İzmir ", "Konak", "  ")
            .Should().Be(new InvoiceBlock("", vkn, "", EInvoiceDeclared: true, AddressSameAsShipping: false,
                City: "İzmir", District: "Konak", Address: null), "boş metin null değil \"\"; boş adres parçası null");
    }
}
