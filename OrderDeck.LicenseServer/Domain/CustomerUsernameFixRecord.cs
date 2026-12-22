namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// Yazım düzeltmesinin kalıcı, kişisel verisiz kaydı (spec 2026-12-22 §13). Hangi satırın (T) hangisine (R) katıldığını,
/// işlemi kimin yaptığını ve taşınan referans sayılarını tutar; budanmaz. Gönderim listesi
/// (<see cref="CustomerUsernameFixSubmission"/>) form akışının yeniden yazımını ve KVKK silmesinin kanıtını takma ad
/// satırından bağımsız taşır: "Kaldır"dan ve R'nin telefonunun boşalmasından sonra da çalışır.
/// </summary>
public sealed class CustomerUsernameFixRecord
{
    public Guid Id { get; set; }
    public Guid LicenseId { get; set; }

    /// <summary>Yazım hatalı satır (T). Kopya kullanıcı adını ve anahtarını korur; eski anahtar buradan okunur.</summary>
    public Guid WrongCustomerId { get; set; }

    /// <summary>Gerçek satır (R), düzeltme anındaki değer; okuyucular kopya zinciriyle güncel asıl kayda çözer.</summary>
    public Guid RealCustomerId { get; set; }

    /// <summary>İşlemi yapan kiracı (yayıncı hesabı).</summary>
    public Guid ActorCustomerId { get; set; }

    /// <summary>İşlemi yapan eleman; sahip yaptıysa boş.</summary>
    public Guid? ActorOperatorId { get; set; }

    /// <summary>Düzeltmenin anı.</summary>
    public DateTimeOffset At { get; set; }

    // Taşınan referansların sayıları; adlar CustomerIdentityMerger.RepointCounts ile aynı.
    public int Orders { get; set; }
    public int Shipments { get; set; }
    public int Links { get; set; }
    public int BalanceTransactions { get; set; }
    public int Balances { get; set; }
    public int IbanMemories { get; set; }
    public int PaymentMatches { get; set; }
    public int WaConversations { get; set; }
    public int Payments { get; set; }
}
