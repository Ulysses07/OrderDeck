using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;

namespace OrderDeck.LicenseServer.Services.Push;

/// <summary>
/// Yayıncı bildiriminin (<see cref="INotificationSender.SendToCustomerAsync"/>) panel alıcıları (Y19). Her gönderimde
/// o anki veritabanından seçilir; kayıt anındaki yetki ya da jeton taşınmaz. Kapatılan bölüm, iptal edilen eleman
/// veya kaldırılan bağ sonraki gönderimde, cihaz yeniden kaydolmadan, alıcı dışında kalır.
/// <list type="bullet">
/// <item>Yalnız etkin bağ: pasif satır (Y18, <see cref="PushDevice.RegisteredAsOwner"/> null) ve Android'de
/// <see cref="PushDevice.BindingId"/> bulunmayan satır seçilmez — sahipte de. Tek istisna ilk dağıtım içindir:
/// hesabın hiçbir lisansında kutucuklar açılmamışken (<see cref="License.OperatorSectionsEnabledAt"/> hepsinde boş)
/// pasif satır X'teki gibi her olayı sahip cihazı gibi alır. Göç bütün eski satırları pasif bırakır, bağ göndermeyen
/// eski Android uygulamasının kaydı da pasif yazılır ve cihaz yazımları geçici engel kalkana kadar kapalıdır;
/// istisna olmasa sahiplerin bildirimi o süre boyunca kesilirdi. İstisna yalnız adresi hiçbir hesapta etkin bağlı
/// olmayan pasif satırı kapsar: ortak cihazda başka hesap ya da kullanıcı aynı adrese bağ kurunca (önceki satır
/// pasifleşir, çıkıştaki silme ulaşmamış olabilir) adres onundur ve bu hesabın hiçbir olayı oraya gitmez. Adreste
/// etkin bağ yoksa (yeni kayıt da bağsız, eski panel) X'teki gibi alır. Hesabın herhangi bir lisansı açılınca pasif
/// satır hiçbir olayda seçilmez.</item>
/// <item>Hesap: cihaz bu müşterinin. Sahip cihazı (<c>RegisteredAsOwner = true</c>) her olayı alır.</item>
/// <item>Eleman cihazı ancak S05'in (<c>ValidateOperatorAsync</c>) bugün kabul edeceği bağla: eleman iptal
/// edilmemiş, rolü atanabilir, bağlı lisansı bu hesabın, iptal edilmemiş ve süresi dolmamış.</item>
/// <item>Olayın iş lisansı (<c>licenseId</c>) bu hesabın olmalı; ödeme, havale ve sipariş işleri hesabın bütün
/// lisanslarındadır (plan "Lisans kapsamı"), elemanın bağlı lisansı bunu daraltmaz. Lisanssız olay elemana gitmez.</item>
/// <item>Olayın bölümü maskede açık olmalı: <c>payment</c> ve <c>bank-transfer</c> → ödemeler, <c>orders</c> ve
/// <c>session-started</c> → siparişler. <c>support-request</c> ve bilinmeyen tür yalnız sahibe gider.</item>
/// </list>
/// </summary>
public static class PanelPushAudience
{
    /// <summary>Her iletinin verisinde alıcının hesabı; cihaz bağından yazılır, olay verisinden alınmaz.</summary>
    public const string RecipientCustomerKey = "recipientCustomerId";

    /// <summary>Eleman cihazına giden iletide alıcı eleman; sahipte yok.</summary>
    public const string RecipientOperatorKey = "recipientOperatorId";

    private const string Android = "android";

    /// <summary>Olay türünün elemanda gerektirdiği bölüm; yalnız sahibe giden türde null. Eşleme sıralı ve tamdır.</summary>
    public static PanelSection? RequiredSection(string? type) => type switch
    {
        "payment" or BroadcasterPushTexts.BankTransferType => PanelSection.Payments,
        "orders" or "session-started" => PanelSection.Orders,
        _ => null,
    };

    /// <summary>
    /// Bu gönderimin alıcı cihazları (sınıf özeti). <paramref name="data"/> olayın verisidir; türü ve iş lisansı
    /// buradan okunur, alıcı okunmaz.
    /// </summary>
    public static IQueryable<PushDevice> For(
        LicenseDbContext db, Guid customerId, IReadOnlyDictionary<string, string>? data, DateTimeOffset now)
    {
        // Sahip cihazı ya da açılmamış hesabın pasif satırı (X'in teslimi, sınıf özeti): her olayı alır. Pasif satırın
        // adresi herhangi bir hesapta etkin bağlıysa adres artık o bağın kullanıcısınındır; istisna onu kapsamaz.
        var mine = db.PushDevices.Where(d => d.CustomerId == customerId);
        var owners = mine.Where(d =>
            (d.RegisteredAsOwner == true && d.OperatorId == null && (d.Platform != Android || d.BindingId != null))
            || (d.RegisteredAsOwner == null
                && !db.Licenses.Any(l => l.CustomerId == customerId && l.OperatorSectionsEnabledAt != null)
                && !db.PushDevices.Any(o => o.PushToken == d.PushToken && o.RegisteredAsOwner != null)));

        if (data is null
            || !data.TryGetValue("type", out var type)
            || RequiredSection(type) is not { } section
            || !data.TryGetValue("licenseId", out var rawLicense)
            || !Guid.TryParse(rawLicense, out var licenseId))
            return owners;

        var mask = (int)section;
        var all = (int)PanelSection.All;
        return mine.Where(d =>
            (d.RegisteredAsOwner == true && d.OperatorId == null && (d.Platform != Android || d.BindingId != null))
            || (d.RegisteredAsOwner == null
                && !db.Licenses.Any(l => l.CustomerId == customerId && l.OperatorSectionsEnabledAt != null)
                && !db.PushDevices.Any(o => o.PushToken == d.PushToken && o.RegisteredAsOwner != null))
            || (d.RegisteredAsOwner == false && d.OperatorId != null && (d.Platform != Android || d.BindingId != null)
                && db.Licenses.Any(l => l.Id == licenseId && l.CustomerId == customerId)
                && db.OperatorUsers.Any(o => o.Id == d.OperatorId
                    && o.RevokedAt == null
                    && (o.Role == OperatorRoles.Staff || o.Role == OperatorRoles.Stock)
                    && o.License.CustomerId == customerId
                    && o.License.RevokedAt == null
                    && o.License.ExpiresAt > now
                    && o.SectionMask != null && o.SectionMask >= 0 && o.SectionMask <= all
                    && (o.SectionMask.Value & mask) != 0)));
    }
}
