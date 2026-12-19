using OrderDeck.LicenseServer.Services.Returns;

namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// İade paketi (iade planı 2026-12-16 G10): elemanın bir kez kaydettiği, aynı müşteriden dönen siparişler. Anahtar
/// <c>(LicenseId, Id)</c>; <see cref="Id"/> istemcinin ürettiği <c>BatchId</c> değeridir, aynı lisansta ikinci kayıt
/// reddedilir. Satırlar siparişte durur (<see cref="Order.ReturnBatchId"/>), değişim notları
/// <see cref="PendingExchange"/>'te. Paket, alacak, notlar, stok özeti ve varsa bildirim niyeti tek SQL işleminde
/// kesinleşir; tutar, özet ve mesaj içeriği kayıttan sonra değişmez. Yalnız gönderim alanları ilerler
/// (<see cref="MessageVersion"/> jetonuyla).
/// </summary>
public sealed class ReturnBatch
{
    public Guid LicenseId { get; set; }

    /// <summary>İstemcinin paket kimliği; yanıt kaybında aynı kimlikle sonuç okunur.</summary>
    public Guid Id { get; set; }

    /// <summary>Asıl müşteri (birleşmiş kopyalar değil): alacak ve notlar ona yazılır.</summary>
    public Guid WpfCustomerId { get; set; }

    /// <summary>Paketi kaydeden eleman; sahip kaydettiyse boş.</summary>
    public Guid? OperatorId { get; set; }

    /// <summary>Kayıt anı (sunucu saati); dönüş ve fire hareketlerinin <c>OccurredAt</c> değeri.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>"Hata bizden mi?" yanıtı; paket başına bir kez sorulur. Evet ise dönüş ücreti kesilmez.</summary>
    public bool OurFault { get; set; }

    /// <summary>Kayıtta gönderilen düzenlenebilir dönüş ücreti; boş = ücret uygulanmadı.</summary>
    public decimal? ShippingFee { get; set; }

    /// <summary>Ücretin okunduğu lisans ayarının sürümü.</summary>
    public int SettingsVersion { get; set; }

    /// <summary><see cref="ReturnTotals.Original"/>: alacağa katılan satırların toplamı.</summary>
    public decimal Original { get; set; }

    /// <summary><see cref="ReturnTotals.ReturnFee"/>: paketten bir kez düşülen ücret.</summary>
    public decimal ReturnFee { get; set; }

    /// <summary><see cref="ReturnTotals.Credit"/>: bakiyeye yazılan alacak.</summary>
    public decimal Credit { get; set; }

    /// <summary>Bu paketin kaynak satırları için kayıtta yazılan dönüş ve fire hareketlerinin miktar toplamı.</summary>
    public int StockDelta { get; set; }

    /// <summary>Kayıtta yazılan miktarı 0 olan <c>Waste</c> hareketlerinin sayısı.</summary>
    public int WasteZeroCount { get; set; }

    /// <summary>Kayıtta yazılan miktarı −1 olan <c>Waste</c> hareketlerinin sayısı.</summary>
    public int WasteMinusOneCount { get; set; }

    /// <summary>Alacağın tek bakiye hareketi; alacak 0 ise boş. Lisans içinde en çok bir pakete bağlanır.</summary>
    public Guid? CreditTransactionId { get; set; }

    // ── Bildirim (G09, G30). Mesajsız pakette hepsi boş kalır.

    /// <summary>Kayıt anında hazırlanan kopyalanabilir metin; gönderim ve kopya aynı içeriği kullanır.</summary>
    public string? MessageText { get; set; }

    /// <summary>Metnin Meta şablon adı.</summary>
    public string? TemplateName { get; set; }

    /// <summary>Şablonun dil kodu.</summary>
    public string? TemplateLanguageCode { get; set; }

    /// <summary>Şablonun sıralı gövde parametreleri.</summary>
    public string[]? TemplateParams { get; set; }

    /// <summary>Kayıt anındaki beklenen hat: <see cref="WhatsAppAccount.Id"/>. Hat yoksa boş.</summary>
    public Guid? SenderAccountId { get; set; }

    /// <summary>Kayıt anındaki beklenen hat: <see cref="WhatsAppAccount.WabaId"/>.</summary>
    public string? SenderWabaId { get; set; }

    /// <summary>Kayıt anındaki beklenen hat: <see cref="WhatsAppAccount.PhoneNumberId"/>.</summary>
    public string? SenderPhoneNumberId { get; set; }

    /// <summary>Gönderim durumu; mesajsız pakette boş.</summary>
    public ReturnMessageStatus? MessageStatus { get; set; }

    /// <summary>Gönderim işinin süreli sahiplenme kimliği.</summary>
    public Guid? MessageClaimId { get; set; }

    /// <summary>Sahiplenmenin sona erdiği an.</summary>
    public DateTimeOffset? MessageClaimExpiresAt { get; set; }

    /// <summary>Dış çağrının başladığı an (<see cref="ReturnMessageStatus.Sending"/>).</summary>
    public DateTimeOffset? MessageSendStartedAt { get; set; }

    /// <summary>Sağlayıcının kabul ettiği iletinin kimliği.</summary>
    public string? ProviderMessageId { get; set; }

    /// <summary>Gönderim alanlarının eşzamanlılık jetonu; her geçişte bir artar.</summary>
    public int MessageVersion { get; set; }
}
