namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// Yanlış yazılmış adın kalıcı takma adı (yazım düzeltmesi, spec 2026-12-22 §9). Düzeltmede yazım hatalı satır (T)
/// gerçek satırın (R) kopyası olur; bu satır T'nin yazımını R'ye bağlar ki yanlış yazım elle yazılan kaynaklardan
/// (kayıt formu, Shopper kaydı ve katılması) yeniden asıl kayıt olarak doğmasın. Sohbet ve yorum kaynakları takma ada
/// hiç bakmaz (S5): eski yazıma eşit bir sohbet adı gerçekten başka bir hesaptır.
///
/// <para>Kişisel veri olarak yalnız T'nin kullanıcı adını ve ondan türeyen anahtarı taşır; bunlar KVKK silmesinden
/// sonra da kopyadaki gibi kalır (§13). Telefon, ad ve adres kopyalanmaz; çakışma alanları da yalnız zaman ve gönderim
/// Id'sidir. Satır silinmez; "Kaldır" yalnız <see cref="RemovedAt"/>'i işaretler ve yalnız bundan sonra gelen yeni
/// kaynakların bağlanmasını durdurur. Lisans, platform ve anahtar başına en çok bir kaldırılmamış satır olur (süzgeçli
/// tekil indeks, <c>CustomerUsernameAliasIndex</c>).</para>
/// </summary>
public sealed class CustomerUsernameAlias
{
    public Guid Id { get; set; }
    public Guid LicenseId { get; set; }

    /// <summary>T'nin platformu (projeksiyondaki küçük harfli değer).</summary>
    public string Platform { get; set; } = "";

    private string _username = "";

    /// <summary>T'nin ham kullanıcı adı; kartta "eski yazım" gösterimi için. Yazımı <see cref="IdentityKey"/>'i de
    /// türetir (projeksiyonla aynı desen).</summary>
    public string Username
    {
        get => _username;
        set
        {
            _username = value;
            IdentityKey = WpfCustomerProjection.IdentityKeyOf(value);
        }
    }

    /// <summary>T'nin kimlik anahtarı: <see cref="WpfCustomerProjection.IdentityKeyOf"/>(<see cref="Username"/>), yazım
    /// yalnız <see cref="Username"/> setter'ından. Elle verilemez: boş ya da T'nin satırından kopyalanmış, onarım bekleyen
    /// eski bir anahtar takma adı hiçbir aramanın bulamayacağı bir değerle doğururdu. Düzeltme T'nin <c>Username</c> ve
    /// <c>IdentityKey</c>'ini yeniden yazmaz; anahtar kuralı değişirse anahtar onarımı projeksiyondaki gibi bunu da
    /// yeniden hesaplar (spec §9 #10).</summary>
    public string IdentityKey { get; private set; } = "";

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
