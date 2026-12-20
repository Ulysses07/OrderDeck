using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using OrderDeck.Core.Chat;
using OrderDeck.Core.Customers;

namespace OrderDeck.App.ViewModels;

/// <summary>
/// UI-side wrapper around <see cref="ChatMessage"/> that adds <see cref="IsSenderBlacklisted"/>
/// for red-highlight binding in the live chat panel.
/// </summary>
public sealed partial class ChatMessageViewModel : ObservableObject
{
    public ChatMessage Message { get; }

    [ObservableProperty] private bool _isSenderBlacklisted;

    /// <summary>
    /// Gönderenin kaydı var (telefonu kayıtlı; kişi düzeyinde, bkz. <c>CustomerRepository.GetChatSenderMarks</c>):
    /// adının sağında "Kayıtlı" rozeti çizilir. Gözlemlenebilir, çünkü yayın sırasında form dolduran kişinin
    /// ekrandaki satırları sonradan döner.
    /// </summary>
    [ObservableProperty] private bool _isSenderRegistered;

    public string Platform => Message.Platform;
    public string Username => Message.Username;
    public string Text     => Message.Text;
    /// <summary>Satırda görünen ad (<see cref="CustomerIdentity.NameOf"/>): görünen ad boşsa (boş dize dahil —
    /// YouTube adı gelmeyen mesajda boş dize verir) tanıtıcı; kanal kimliğinin kendisi hiçbir zaman.</summary>
    public string Display  => CustomerIdentity.NameOf(Message.Platform, Message.Username, Message.DisplayName);

    /// <summary>Adın ipucunda ve kara listeye alma kutusunda gösterilen tanıtıcı
    /// (<see cref="CustomerIdentity.HandleOf"/>): öbür platformlarda eskisi gibi ham kullanıcı adı, kanal kimlikli
    /// YouTube satırında handle. Kimlik <see cref="Username"/>'dir ve değişmez.</summary>
    public string Handle => CustomerIdentity.HandleOf(Message.Platform, Message.Username, Message.DisplayName);

    /// <summary>
    /// Drives which moderation items the chat context menu shows. A message
    /// only ever belongs to one platform, so showing the YouTube and Facebook
    /// blocks at the same time just gives the operator dead entries.
    /// </summary>
    public bool IsYouTube => string.Equals(Platform, "youtube", System.StringComparison.OrdinalIgnoreCase);
    public bool IsFacebook => string.Equals(Platform, "facebook", System.StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Satırın sağındaki hesap etiketi: yorumun geldiği Instagram hesabı. <see cref="ChatMessage.SourceAccount"/>
    /// gösterime hazır gelir ve AYNEN kullanılır: "@" kulvar etiketinde hazır gelir (etiketi kulvarı açan hesap
    /// döngüsü kurar; kapı da arayüz de eklemez); burada eklenseydi kullanıcı adı çözülemeyen hesabın Sayfa adı da
    /// "@" alırdı. Alan boşken null: tek Sayfada ve öbür platformlarda etiket çizilmez, satır eskisi gibi kalır.
    /// </summary>
    public string? AccountTag => string.IsNullOrWhiteSpace(Message.SourceAccount) ? null : Message.SourceAccount;

    /// <summary>
    /// Etiketin ipucu: tam hesap adı (uzun ad satırda kırpılır) ve yorumun Meta damgasının yerel saat karşılığı.
    /// Ofset yorumun anındaki yerel ofsettir, sabit bir sayı değil. Etiket yoksa null.
    /// </summary>
    public string? AccountTooltip => AccountTag is { } tag
        ? FormatAccountTooltip(tag, Message.ReceivedAt,
            TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeSeconds(Message.ReceivedAt)))
        : null;

    /// <summary>İpucu metni; saat <paramref name="unixSeconds"/> anının <paramref name="utcOffset"/> ofsetindeki
    /// karşılığıdır. Ofset parametredir ki saat çevrimi makinenin saat diliminden bağımsız sınanabilsin.</summary>
    internal static string FormatAccountTooltip(string sourceAccount, long unixSeconds, TimeSpan utcOffset) =>
        $"Instagram: {sourceAccount} · "
        + DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToOffset(utcOffset).ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public ChatMessageViewModel(ChatMessage message, bool isSenderBlacklisted, bool isSenderRegistered = false)
    {
        Message = message;
        IsSenderBlacklisted = isSenderBlacklisted;
        IsSenderRegistered = isSenderRegistered;
    }
}
