namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// Toplu SMS'te gönderici kimliği beyanı (Ticari İletişim Yönetmeliği m.8/3, m.8/5; spec 2026-12-25 §6.3): her
/// kampanya SMS'ine eklenen kimlik + iletişim satırının kaynağı. Netgsm hesabı başına bir satır; kapsam İYS markasının
/// sahibi.
///
/// <para><b>Neden <see cref="NetgsmAccount"/>'a sütun değil.</b> O satırın <see cref="NetgsmAccount.UpdatedAt"/>'i
/// eşzamanlılık jetonu ve her yazımı ilerletir; Netgsm formunun her kaydı da hesabı önce <c>Failed</c> yapıp İYS'ye
/// yeniden doğrulatır. Kimliği düzeltmek gönderimi kapatmamalı.</para>
///
/// <para><b>Ömrü hesabınki.</b> Hesaba cascade bağlı: ayrılıştan 30 gün sonra hesap silinirken ve KVKK silmesinde
/// (lisans → hesap) gider, amaç bitince kişisel veri kalmaz.</para>
///
/// <para><b>Marka.</b> Satır beyanın yapıldığı <see cref="BrandCode"/>'u taşır. Hesabın markası sonradan değişirse
/// kimlik yok sayılır ve panel yeniden beyan ister: yeni marka başka bir hizmet sağlayıcının olabilir.</para>
///
/// <para>Numaranın yayıncıya ait olduğu doğrulanmaz (yalnız biçim ve kontrol basamağı); beyan yayıncınındır.</para>
/// </summary>
public sealed class SmsSenderIdentity
{
    public Guid NetgsmAccountId { get; set; }
    public NetgsmAccount NetgsmAccount { get; set; } = null!;

    public SmsSenderKind Kind { get; set; }

    /// <summary>Tacirde zorunlu: 16 rakam.</summary>
    public string? MersisNo { get; set; }

    /// <summary>Esnafta zorunlu: ad soyad, girildiği gibi (boşlukları teklenmiş). SMS'te sadeleşmiş hâli görünür
    /// (<c>SmsSenderIdentityRules.FoldName</c>).</summary>
    public string? FullName { get; set; }

    /// <summary>Esnafta VKN seçildiyse: 10 hane, düz metin (değer zaten her SMS'te yayımlanıyor). Seçilmediyse TCKN
    /// <see cref="TcknProtected"/>'da.</summary>
    public string? Vkn { get; set; }

    /// <summary>Esnafta TCKN seçildiyse: müşteri TCKN'leri gibi <c>TcknProtector</c> ile şifreli. Her okuma ve yazma
    /// yeri onu açıkça çağırır (değer dönüştürücüsü yok, gerekçe <c>TcknProtector</c>'da).</summary>
    public string? TcknProtected { get; set; }

    /// <summary>İletişim telefonu (m.8/5), E.164 (+90…). SMS'te başında 0 ile yazılır.</summary>
    public string ContactPhone { get; set; } = "";

    /// <summary>Beyan anında hesabın İYS marka kodu (<see cref="NetgsmAccount.BrandCode"/>).</summary>
    public string BrandCode { get; set; } = "";

    /// <summary>Son beyanın zamanı.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}
