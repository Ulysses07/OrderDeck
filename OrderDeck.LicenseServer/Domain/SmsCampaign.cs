namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// Yayıncının toplu SMS gönderimi. Oluşturulduğunda alıcılar
/// (<see cref="SmsCampaignRecipient"/>) snapshot'lanır; gönderim Hangfire
/// job'ında arka planda, yayıncının kendi Netgsm kimlikleriyle yapılır
/// (ücretlendirme Netgsm tarafında — dahili kredi yok, §1.4).
/// </summary>
public sealed class SmsCampaign
{
    public Guid Id { get; set; }
    public Guid LicenseId { get; set; }
    public License License { get; set; } = null!;

    public string MessageBody { get; set; } = "";

    /// <summary>Mesajın segment sayısı (GSM-7 / UCS-2'ye göre hesaplanır).</summary>
    public int SegmentsPerMessage { get; set; }

    public int RecipientCount { get; set; }

    /// <summary>"pending" | "sending" | "paused" | "completed" | "failed".
    /// "paused": kurulum admin tarafından kapatıldı; kalan alıcılar "pending"
    /// kalır, rezervasyon iade EDİLMEZ — kampanya devam ettirilebilir.</summary>
    public string Status { get; set; } = "pending";

    /// <summary>
    /// F08 (denetim 2026-09-09): gönderim job'ının sahiplik damgası
    /// (concurrency token). Job kampanyayı üstlenirken CAS ile yazar ve her
    /// alıcı kaydında tazeler (lease kalp atışı). Süreç ölürse damga bayatlar;
    /// <see cref="Services.Sms.SmsCampaignRecoveryJob"/> bayat "sending"
    /// kampanyayı yeniden kuyruğa alır — kaldığı yerden devam eder,
    /// gönderilmişi tekrar göndermez.
    /// </summary>
    public DateTimeOffset? ClaimedAt { get; set; }

    /// <summary>
    /// F09 (denetim 2026-09-09): istemcinin gönderim eylemi başına ürettiği
    /// idempotency anahtarı. WPF, resilience handler'ın (5xx/ağ retry'ı)
    /// yeniden gönderdiği istekte aynı anahtarı taşır; (LicenseId,
    /// ClientRequestId) üstünde filtreli unique index çift kampanya + çift
    /// kredi rezervini DB seviyesinde engeller. Eski istemciler null gönderir
    /// (korumasız ama kırılmaz).
    /// </summary>
    public Guid? ClientRequestId { get; set; }

    /// <summary>
    /// Kampanya açılırken doğrulanmış hesabın gönderici başlığından
    /// (<see cref="NetgsmAccount.Header"/>) kopyalanır; ret sayfası kişiye bu
    /// adı gösterir. Canlı hesap satırı okunmaz: başlık değişebilir, hesap
    /// satırı ayrılıştan 30 gün sonra silinir, alıcı satırı ve kodu ise 3 yıl
    /// yaşar. Null: bu sütundan önce açılmış kampanya.
    /// </summary>
    public string? SenderHeader { get; set; }

    /// <summary>
    /// Mesajın başına eklenen nitelik ibaresi (m.8/6), kampanya açılırken kopyalanır. Null: bu sütundan önce açılmış
    /// kampanya. Kopyası boş kampanya gönderilmez (spec 2026-12-25 §6.2).
    /// </summary>
    public string? NatureLabel { get; set; }

    /// <summary>
    /// Gövdeden sonra eklenen kimlik + iletişim satırı (m.8/3, m.8/5), kampanya açılırken
    /// <see cref="SmsSenderIdentity"/>'den kurulup kopyalanır. Gönderim yalnız kopyayı okur: kimlik sonradan değişse de
    /// kampanya önizlenen metinle biter. Düz metin: değer zaten her SMS'te yayımlanıyor ve kopya m.13/2 kaydının
    /// parçası, kampanya satırıyla yaşar. Null: bu sütundan önce açılmış kampanya; kopyası boş kampanya gönderilmez.
    /// </summary>
    public string? SenderIdentityLine { get; set; }

    /// <summary>
    /// Kampanya açılırken doğrulanmış hesabın İYS marka kodu (<see cref="NetgsmAccount.BrandCode"/>);
    /// <see cref="SenderIdentityLine"/> bu marka için çözüldü. Beyan markaya bağlı (spec 2026-12-25 §6.3): yeni marka
    /// başka bir hizmet sağlayıcının olabilir. Hesap sonradan başka markayla yeniden kaydedilirse kopya o markada
    /// geçersizdir; gönderim işi hesabın bugünkü markasıyla karşılaştırır ve kampanyayı duraklatır, yoksa SMS bugünkü
    /// başlık ve İYS markasıyla eski markanın MERSİS/VKN satırını taşıyarak çıkardı. Null: bu sütundan önce açılmış
    /// kampanya; gönderilmez.
    /// </summary>
    public string? SenderBrandCode { get; set; }

    public Guid CreatedByCustomerId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
