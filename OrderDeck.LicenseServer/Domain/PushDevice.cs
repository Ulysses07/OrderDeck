namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// Registered mobile device for OrderDeck Panel push notifications. A customer
/// may have multiple devices (yayıncı kendi telefonu + çalışan telefonu); fan-out
/// sends to every active row. Stale tokens are pruned by FCM/APNS feedback or
/// by the unregister endpoint (DELETE /api/panel/devices/{token}).
/// </summary>
public sealed class PushDevice
{
    /// <summary>Bağ alanlarının tutarlılık koşulu (pasif: üçü boş; sahip: eleman boş; eleman: eleman dolu).</summary>
    public const string PrincipalCheck = "CK_PushDevices_Principal";

    /// <summary>Etkin satırlarda teslim adresinin tekil indeksi; tekil ihlal (2601) eşzamanlı kaydı ayırır.</summary>
    public const string BoundTokenIndex = "IX_PushDevices_PushToken_Bound";

    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public Customer Customer { get; set; } = null!;

    /// <summary>Capacitor Device.getId() — stable per install, app reset değil.</summary>
    public string DeviceId { get; set; } = "";

    /// <summary>"ios" or "android" (lowercase).</summary>
    public string Platform { get; set; } = "";

    /// <summary>APNS device token (iOS) veya FCM token (Android). Plaintext —
    /// FCM/APNS'e ham olarak iletilmesi gerekir, hash'lenmez.</summary>
    public string PushToken { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>
    /// Kaydı yapan doğrulanmış oturum: <c>true</c> lisans sahibi (<see cref="OperatorId"/> boş), <c>false</c>
    /// eleman (<see cref="OperatorId"/> dolu). <c>null</c> satır pasiftir — göçten önce yazılmış ya da
    /// <see cref="BindingId"/> göndermeyen eski Android panelinin kaydı. Pasif satır hiçbir oturuma bağlı değildir,
    /// bildirim almaz ve yeniden kayıt olmadan etkinleşmez. Aynı teslim adresinde (<see cref="PushToken"/>) en çok
    /// bir etkin satır olur (<c>IX_PushDevices_PushToken_Bound</c>).
    /// </summary>
    public bool? RegisteredAsOwner { get; set; }

    /// <summary>Kaydı yapan eleman; sahip kaydında ve pasif satırda null. Kullanıcı yalnız doğrulamadan gelir.</summary>
    public Guid? OperatorId { get; set; }

    /// <summary>
    /// Güncel Android panelinin her kayıtta ürettiği rastgele bağ. Kaldırmada cihaz kimliği ve adresle birlikte
    /// kurulumun kendi kaydını kanıtlar; okuma veya kayıt hakkı vermez. Yanıta ve günlüğe yazılmaz. Android'de boşsa
    /// satır pasiftir.
    /// </summary>
    public Guid? BindingId { get; set; }
}
