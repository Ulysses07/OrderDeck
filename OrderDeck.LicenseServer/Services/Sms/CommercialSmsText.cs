namespace OrderDeck.LicenseServer.Services.Sms;

/// <summary>
/// Gönderime hazır ticari SMS metni: ibare, gövde, kimlik satırı ve ret satırı
/// eklenmiş hâli. Yalnız <see cref="CampaignSmsText.Compose"/> üretir; yapıcı
/// <c>internal</c> olduğu için sunucu derlemesi dışında kimse kuramaz.
/// </summary>
public sealed class CommercialSmsText
{
    internal CommercialSmsText(string value) => Value = value;

    public string Value { get; }
}
