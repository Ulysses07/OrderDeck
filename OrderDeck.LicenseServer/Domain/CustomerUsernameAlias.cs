namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// Yanlış yazılmış adın kalıcı takma adı (yazım düzeltmesi, spec 2026-12-22 §9). Düzeltmede yazım hatalı satır (T)
/// gerçek satırın (R) kopyası olur; bu satır T'nin yazımını R'ye bağlar ki yanlış yazım elle yazılan kaynaklardan
/// (kayıt formu, Shopper kaydı ve katılması) yeniden asıl kayıt olarak doğmasın. Sohbet ve yorum kaynakları takma ada
/// hiç bakmaz (S5): eski yazıma eşit bir sohbet adı gerçekten başka bir hesaptır.
///
/// <para>Kimlik ve kişisel veri taşımaz: yalnız anahtar, Id'ler ve zamanlar. Çakışma alanları bile telefon ya da ad
/// kopyalamaz. Satır silinmez; "Kaldır" yalnız <see cref="RemovedAt"/>'i işaretler ve yalnız bundan sonra gelen yeni
/// kaynakların bağlanmasını durdurur. Lisans, platform ve anahtar başına en çok bir kaldırılmamış satır olur (süzgeçli
/// tekil indeks, <c>CustomerUsernameAliasIndex</c>).</para>
/// </summary>
public sealed class CustomerUsernameAlias
{
    public Guid Id { get; set; }
    public Guid LicenseId { get; set; }

    /// <summary>T'nin platformu (projeksiyondaki küçük harfli değer).</summary>
    public string Platform { get; set; } = "";

    /// <summary>T'nin kimlik anahtarı: <see cref="WpfCustomerProjection.IdentityKeyOf"/>(<see cref="Username"/>).
    /// Anahtar kuralı değişirse anahtar onarımı bunu da yeniden hesaplar; T'nin kendi satırı yeniden yazılmaz.</summary>
    public string IdentityKey { get; set; } = "";

    /// <summary>T'nin ham kullanıcı adı; kartta "eski yazım" gösterimi için.</summary>
    public string Username { get; set; } = "";

    /// <summary>Yazım hatalı satır (T); düzeltmeden sonra kopyadır.</summary>
    public Guid SourceCustomerId { get; set; }

    /// <summary>Gerçek satır (R), düzeltme anındaki değer. Okuyucular kopya zinciriyle güncel asıl kayda çözer: R
    /// sonradan başka bir kayda birleşirse takma ad onu izler.</summary>
    public Guid TargetCustomerId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>İşlemi yapan kiracı (yayıncı hesabı).</summary>
    public Guid CreatedByCustomerId { get; set; }

    /// <summary>İşlemi yapan eleman; sahip yaptıysa boş.</summary>
    public Guid? CreatedByOperatorId { get; set; }

    /// <summary>"Kaldır" anı. Doluysa takma ad yeni kaynakları bağlamaz; düzeltme kaydının gönderim listesi ve kimlik
    /// kuralı bundan etkilenmez.</summary>
    public DateTimeOffset? RemovedAt { get; set; }

    /// <summary>Kaldıran eleman; sahip kaldırdıysa ya da kaldırılmadıysa boş.</summary>
    public Guid? RemovedByOperatorId { get; set; }

    /// <summary>Eski yazımla, R'ninkinden farklı telefonla gelen son form gönderiminin alınış zamanı (S5 kural 3).</summary>
    public DateTimeOffset? ConflictSeenAt { get; set; }

    /// <summary>O gönderimin Id'si (<see cref="IntakeFormSubmission.Id"/>); yabancı anahtar yok.</summary>
    public Guid? ConflictSubmissionId { get; set; }
}
