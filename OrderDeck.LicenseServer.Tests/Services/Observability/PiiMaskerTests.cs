using FluentAssertions;
using OrderDeck.LicenseServer.Services.Observability;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Observability;

public sealed class PiiMaskerTests
{
    // ── MaskEmail ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData("ahmet@example.com", "a***@e***.com")]
    [InlineData("a@example.com", "a***@e***.com")]
    [InlineData("ornek.musteri@example.org", "o***@e***.org")]
    [InlineData("test@example.net", "t***@e***.net")]
    public void MaskEmail_masks_local_and_domain_preserving_tld(string input, string expected)
    {
        PiiMasker.MaskEmail(input).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("noatsign")]
    [InlineData("@nolocal.com")]
    [InlineData("trailing@")]
    public void MaskEmail_returns_stars_for_invalid_input(string? input)
    {
        PiiMasker.MaskEmail(input).Should().Be("***");
    }

    [Fact]
    public void MaskEmail_handles_domain_without_dot()
    {
        // Edge: "user@localhost" — no TLD. Should still mask, not crash.
        PiiMasker.MaskEmail("user@localhost").Should().Be("u***@l***");
    }

    // ── MaskPhone ─────────────────────────────────────────────────────────

    // Numara her koşuda üretilir: {0} operatör kodu, {1} 3 hane, {2} ve {3} ikişer hane.
    [Theory]
    [InlineData("+90 {0} {1} {2} {3}")]
    [InlineData("0{0}{1}{2}{3}")]
    [InlineData("({0}) {1}-{2}{3}")]
    public void MaskPhone_keeps_last_four_digits(string format)
    {
        var n = TestPhone.NewNational();
        var input = string.Format(format, n[..3], n[3..6], n[6..8], n[8..]);

        PiiMasker.MaskPhone(input).Should().Be("***" + n[^4..]);
    }

    [Fact]
    public void MaskPhone_keeps_last_four_digits_of_short_input()
        => PiiMasker.MaskPhone("12345").Should().Be("***2345");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("12")]
    public void MaskPhone_returns_stars_for_short_or_invalid_input(string? input)
    {
        PiiMasker.MaskPhone(input).Should().Be("***");
    }

    // ── Son 2 karakter (yazım düzeltme spec 2026-12-22 §13) ──────────────

    [Fact]
    public void Son_iki_hane_gorunur()
    {
        var national = TestPhone.NewNational();
        PiiMasker.PhoneLast2("+90" + national).Should().Be("*** ** " + national[^2..]);
        PiiMasker.PhoneLast2($"0 ({national[..3]}) {national[3..6]} {national[6..8]} {national[8..]}")
            .Should().Be("*** ** " + national[^2..], "yalnız rakamlar sayılır");

        var tckn = TestTckn.NewValid();
        PiiMasker.TcknLast2(tckn).Should().Be("*** ** " + tckn[^2..]);
        PiiMasker.TcknLast2($" {tckn} ").Should().Be("*** ** " + tckn[^2..]);
    }

    [Fact]
    public void Epostada_yerel_bolumun_son_iki_karakteri_gorunur()
    {
        PiiMasker.EmailLast2("ornek42@example.com").Should().Be("***42@***.com");
        PiiMasker.EmailLast2(" ornek.hesap@mail.example.org ").Should().Be("***ap@***.org");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Bos_deger_null(string? value)
    {
        PiiMasker.PhoneLast2(value).Should().BeNull();
        PiiMasker.TcknLast2(value).Should().BeNull();
        PiiMasker.EmailLast2(value).Should().BeNull();
    }

    [Fact]
    public void Uc_karakterden_kisa_deger_tamamen_yildiz()
    {
        PiiMasker.PhoneLast2("12").Should().Be("***");
        PiiMasker.PhoneLast2("abc").Should().Be("***", "rakamsız değerde gösterilecek hane yok");
        PiiMasker.TcknLast2("12").Should().Be("***");
        PiiMasker.EmailLast2("ab@example.com").Should().Be("***@***.com");
        PiiMasker.EmailLast2("ornek").Should().Be("***", "biçimi bozuk adreste hiçbir karakter görünmez");
    }

    // ── MaskName ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Örnek Müşteri", "Ö*** M***")]
    [InlineData("Burak", "B***")]
    [InlineData("Örnek Ara Müşteri", "Ö*** A*** M***")]
    [InlineData("  Foo  Bar  ", "F*** B***")]
    public void MaskName_masks_each_word_with_first_letter(string input, string expected)
    {
        PiiMasker.MaskName(input).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MaskName_returns_stars_for_empty_input(string? input)
    {
        PiiMasker.MaskName(input).Should().Be("***");
    }
}
