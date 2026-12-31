using OrderDeck.LicenseServer.Services.Catalog;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Ürün barkodu bayrağı açık <see cref="OperatorPanelApiFactory"/> (tasarım §5.5: <c>ProductBarcodes:Enabled</c>,
/// uygulamada varsayılan kapalı); başka hiçbir varsayılanı değiştirmez. Kapalı davranış düz fabrikalarla sınanır.
/// </summary>
public sealed class ProductBarcodesApiFactory : OperatorPanelApiFactory
{
    protected override IDictionary<string, string?> ExtraConfig =>
        new Dictionary<string, string?>(base.ExtraConfig) { [ProductBarcodeOptions.EnabledKey] = "true" };
}
