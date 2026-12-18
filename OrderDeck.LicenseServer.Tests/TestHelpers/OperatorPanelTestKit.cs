using OrderDeck.LicenseServer.Services.Auth;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Davetle eleman hazırlayan testlerin ortak parçaları (Y07). Seçim dizisi gönderen davet bağlı lisansın kutucuklarını
/// açar; o lisansın elemanı giriş, yenileme ve panel isteklerinde güncel panel başlığı ister. Başlık her testte
/// açıkça gönderilir; fabrika hiçbir isteği kendiliğinden güncel göstermez, yalnız eşiği bağlar.
/// </summary>
public static class OperatorPanelTestKit
{
    public const string ConfigKey = "OperatorPanel:MinClientVersion";

    /// <summary>Testlerde kutucuklu lisansın panel alt sürümü; aynı değer başlıkta güncel sayılır.</summary>
    public const string MinPanel = "3.4.0";

    /// <summary>
    /// Göçteki elemanı canlandıran açık seçim: eski <c>stock</c> yalnız katalog ve stok, eski <c>staff</c> (veya
    /// rolsüz) dokuz bölüm. Yeni davette bu eşleme kendiliğinden uygulanmaz; seçim açıkça gönderilir.
    /// </summary>
    public static string[] MigratedPermissions(string? role) =>
        role == OperatorRoles.Stock
            ? PanelSections.Keys(PanelSection.Catalog | PanelSection.Stock)
            : PanelSections.Keys(PanelSection.All);

    /// <summary>İstemcinin bütün isteklerine güncel panel başlığını ekler (giriş, yenileme ve panel istekleri).</summary>
    public static HttpClient WithCurrentPanel(this HttpClient client)
    {
        client.DefaultRequestHeaders.Remove(OperatorPanelVersion.Header);
        client.DefaultRequestHeaders.TryAddWithoutValidation(OperatorPanelVersion.Header, MinPanel);
        return client;
    }
}

/// <summary>Kutucuklu lisansın panel eşiğini bağlayan <see cref="ApiFactory"/>; başka hiçbir varsayılanı değiştirmez.</summary>
public class OperatorPanelApiFactory : ApiFactory
{
    protected override IDictionary<string, string?> ExtraConfig =>
        new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };
}
