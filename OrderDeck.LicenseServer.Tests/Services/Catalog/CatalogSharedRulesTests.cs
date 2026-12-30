using FluentAssertions;
using OrderDeck.LicenseServer.Services.Catalog;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Catalog;

public class CatalogSharedRulesTests
{
    [Theory]
    [InlineData(null, BroadcastCodeFormat.Blank, "")]
    [InlineData("   ", BroadcastCodeFormat.Blank, "")]
    [InlineData("---", BroadcastCodeFormat.NoLetterOrDigit, "---")]
    [InlineData(" nar ", BroadcastCodeFormat.Valid, "nar")]
    public void YayinKoduBicimi_KirpilmisKodVeSonuc(string? raw, BroadcastCodeFormat expected, string code)
    {
        BroadcastCodeRules.CheckFormat(raw, out var trimmed).Should().Be(expected);
        trimmed.Should().Be(code);
    }

    [Fact]
    public void YayinKoduBicimi_UzunlukVeBarkodBicimi()
    {
        BroadcastCodeRules.CheckFormat(new string('K', 33), out _).Should().Be(BroadcastCodeFormat.TooLong);
        BroadcastCodeRules.CheckFormat($" {new string('K', 32)} ", out var trimmed).Should().Be(BroadcastCodeFormat.Valid);
        trimmed.Should().HaveLength(32);
        BroadcastCodeRules.CheckFormat(BarcodeAllocator.Format(12), out _).Should().Be(BroadcastCodeFormat.ReservedBarcode);
        BroadcastCodeRules.CheckFormat("K" + BarcodeAllocator.Format(12)[1..], out _).Should().Be(BroadcastCodeFormat.Valid);
    }
}
