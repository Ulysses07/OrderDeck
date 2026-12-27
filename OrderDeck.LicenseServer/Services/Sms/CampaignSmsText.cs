using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Sms;

/// <summary>Ticari SMS'in ret satırı dışındaki parçaları.</summary>
public sealed record CampaignSmsParts(string NatureLabel, string Body, string IdentityLine);

/// <summary>
/// Ticari kampanya SMS metnini kuran TEK giriş
/// (spec docs/superpowers/specs/2026-12-25-sms-kampanya-m8-icerik-design.md).
/// Metin: <c>Kampanya: {gövde}</c>, satır sonu, kimlik satırı, satır sonu, ret
/// satırı. Ret satırını <see cref="SmsOptOutLinks"/> ekler. Önizleme, segment
/// hesabı ve giden metin aynı yerden kurulduğu için ayrışmaz.
/// </summary>
public sealed class CampaignSmsText(SmsOptOutLinks links)
{
    /// <summary>Mesajın başındaki nitelik ibaresi (m.8/6).</summary>
    public const string NatureLabel = "Kampanya";

    /// <summary>Kampanyaya kopyalanmış parçalar. Kopyalardan biri boşsa null:
    /// böyle bir kampanya gönderilmez.</summary>
    public static CampaignSmsParts? PartsOf(SmsCampaign campaign)
        => string.IsNullOrWhiteSpace(campaign.NatureLabel) || string.IsNullOrWhiteSpace(campaign.SenderIdentityLine)
            ? null
            : new CampaignSmsParts(campaign.NatureLabel, campaign.MessageBody, campaign.SenderIdentityLine);

    /// <exception cref="ArgumentException">İbare ya da kimlik satırı boş.</exception>
    public CommercialSmsText Compose(CampaignSmsParts parts, string optOutCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parts.NatureLabel);
        ArgumentException.ThrowIfNullOrWhiteSpace(parts.IdentityLine);
        return new(links.Compose(Content(parts), optOutCode));
    }

    /// <summary>Giden metnin, yer tutucu ret koduyla, aynı uzunluktaki hâli.</summary>
    public string Preview(CampaignSmsParts parts) => links.ComposePreview(Content(parts));

    public int SegmentsFor(CampaignSmsParts parts) => links.SegmentsFor(Content(parts));

    /// <summary>Kimlik beyanı henüz yokken segment sayısı: ibare, gövde ve ret
    /// satırı.</summary>
    public int SegmentsWithoutIdentity(string body) => links.SegmentsFor(Labelled(NatureLabel, body));

    private static string Labelled(string natureLabel, string body) => $"{natureLabel}: {body}";

    private static string Content(CampaignSmsParts parts)
        => Labelled(parts.NatureLabel, parts.Body) + "\n" + parts.IdentityLine;
}
