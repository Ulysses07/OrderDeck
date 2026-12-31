using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Catalog;

/// <summary>
/// Ürün barkodunun görünürlük bayrağı (tasarım §5.5): <c>ProductBarcodes:Enabled</c>, varsayılan kapalı. Okuma
/// hoşgörülü: yalnız <c>bool.TryParse</c>'ın <c>true</c> okuduğu değer açar; okunamayan değer kapalı sayılır, okuma
/// atmaz ve açılışta anahtarın adıyla tek uyarı yazılır.
/// </summary>
public class ProductBarcodeOptionsTests
{
    [Theory]
    [InlineData("true", true)] [InlineData("True", true)] [InlineData("false", false)] [InlineData(null, false)]
    [InlineData("", false)] [InlineData("evet", false)] [InlineData("1", false)]
    public void Okuma_YalnizTrueAcar(string? raw, bool acik) => ProductBarcodeOptions.ReadEnabled(raw).Should().Be(acik);

    [Theory]
    [InlineData("evet", true)] [InlineData("1", true)] [InlineData("true", false)] [InlineData("False", false)] [InlineData("", false)] [InlineData(null, false)]
    public void Okunamayan_YazilmisAmaTrueFalseDegil(string? raw, bool okunamaz) => ProductBarcodeOptions.IsUnreadable(raw).Should().Be(okunamaz);

    [Fact]
    public async Task OkunamayanDeger_KapaliSayilir_AcilistaTekUyari()
    {
        await using var factory = new UnreadableFactory();
        factory.Services.GetRequiredService<IOptions<ProductBarcodeOptions>>().Value.Enabled.Should().BeFalse();
        factory.Log.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains(ProductBarcodeOptions.EnabledKey)).Should().ContainSingle();
    }

    /// <summary>Kayıt gerçekten anahtarı okur: <c>IOptions</c> kayıtsız da varsayılan (kapalı) örnek döndürürdü, yalnız
    /// kapalı yol sınansaydı kayıt silinse de testler geçerdi. Bayrağı açık fabrika açık okur.</summary>
    [Fact]
    public async Task AcikFabrika_AcikOkur()
    {
        await using var factory = new ProductBarcodesApiFactory();
        factory.Services.GetRequiredService<IOptions<ProductBarcodeOptions>>().Value.Enabled.Should().BeTrue();
    }

    /// <summary>Anahtar yoksa belgelenmiş varsayılan: kapalı, uyarı yok.</summary>
    [Fact]
    public async Task AnahtarYok_KapaliUyarisiz()
    {
        await using var factory = new AbsentFactory();
        factory.Services.GetRequiredService<IOptions<ProductBarcodeOptions>>().Value.Enabled.Should().BeFalse();
        factory.Log.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains(ProductBarcodeOptions.EnabledKey)).Should().BeEmpty();
    }

    private sealed class UnreadableFactory : ApiFactory
    {
        public LogRecorderProvider Log { get; } = new();
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?> { [ProductBarcodeOptions.EnabledKey] = "evet" };
        protected override void ConfigureWebHost(IWebHostBuilder builder) { base.ConfigureWebHost(builder); builder.ConfigureLogging(l => l.AddProvider(Log)); }
    }

    /// <summary>Günlüğü kaydeden fabrika, anahtar yazılmaz.</summary>
    private sealed class AbsentFactory : ApiFactory
    {
        public LogRecorderProvider Log { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder) { base.ConfigureWebHost(builder); builder.ConfigureLogging(l => l.AddProvider(Log)); }
    }
}
