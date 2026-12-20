using System.Linq;
using OrderDeck.Core.Chat;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Overlay.Models;

namespace OrderDeck.Overlay;

/// <summary>
/// Yayın overlay'ine giden adlar — tek yer. Overlay'in JavaScript'i <c>displayName || username</c> yazar: görünen ad
/// boş giderse kullanıcı adına düşer ve YouTube'da bu kanal kimliğidir (<c>UC…</c>), yani kimlik YAYINDA izleyiciye
/// görünür. Bu yüzden kanal kimlikli satırın adı çözülmüş gider (<see cref="CustomerIdentity.NameOf"/>): görünen
/// ad, o yoksa yer tutucu (ortak sözleşme 2026-12-19). Kanal kimliği olmayan satırların yükü değişmez: görünen ad
/// eskisi gibi aynen gider, düşüşü JavaScript yapar.
///
/// <para><b>Ad Soyad düşüşü bilerek YOK.</b> Sözleşmenin üçüncü basamağı (Ad Soyad) operatörün ekranı ve kâğıt
/// içindir; overlay herkese açık yayındır ve kişinin kayıt formundaki gerçek adı izleyiciye gösterilmez. Handle'ı
/// bilinmeyen kanal kimliği burada doğrudan yer tutucuyla görünür.</para>
///
/// <para><c>Username</c> alanı değişmeden gider: animasyonlar kazananı havuzda onunla eşleştirir (kimlik), ekrana
/// basmaz.</para>
/// </summary>
public static class OverlayNames
{
    /// <summary>İzleyiciye giden görünen ad. Kullanıcı adı kanal kimliği değilse (öbür platformlar, yalnız sayı
    /// taşıyan olay) gelen değer AYNEN döner; kanal kimliğiyse çözülmüş ad (handle, yoksa yer tutucu).</summary>
    public static string? ViewerName(string platform, string username, string? displayName)
        => CustomerIdentity.IsYouTubeChannelId(platform, username)
            ? CustomerIdentity.NameOf(platform, username, displayName)
            : displayName;

    public static ChatMessageEvent ForViewers(ChatMessage m)
        => new(m.Id, m.Platform, m.Username, ViewerName(m.Platform, m.Username, m.DisplayName),
            m.AvatarUrl, m.Text, m.ReceivedAt);

    public static GiveawayParticipantEvent ForViewers(GiveawayParticipantEvent e)
        => e with { DisplayName = ViewerName(e.Platform, e.Username, e.DisplayName) };

    public static GiveawayWinnerDto ForViewers(GiveawayWinnerDto w)
        => w with { DisplayName = ViewerName(w.Platform, w.Username, w.DisplayName) };

    public static GiveawayWinnersDrawnEvent ForViewers(GiveawayWinnersDrawnEvent e)
        => e with
        {
            Winners = e.Winners.Select(ForViewers).ToList(),
            AnimationPool = e.AnimationPool.Select(ForViewers).ToList(),
        };
}
