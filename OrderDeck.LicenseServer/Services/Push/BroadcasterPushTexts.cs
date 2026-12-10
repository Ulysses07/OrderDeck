namespace OrderDeck.LicenseServer.Services.Push;

/// <summary>Yayıncıya (tenant'ın bütün cihazlarına, <see cref="INotificationSender.SendToCustomerAsync"/>) giden bildirimlerden
/// bu sınıftakilerin metinleri tek yerde. Gövde Google FCM'ye ve kilit ekranına gider: bu sınıftaki metinlere ödeyen adı, tutar
/// ve uyarı kodu YAZILMAZ, yalnız sayı (KVKK planı karar 9; banka havalesi spec'i 2026-10-10 §6, §12). Ayrıntı uygulamada.
/// <para>Yayıncıya giden bildirimlerin hepsi burada değil, hepsi de arınmış değil: "Yeni sipariş"
/// (<c>LicensesSessionsSyncController.BuildOrderNotification</c>) gövdesinde toplam tutar, destek talebi
/// (<c>ShopperAuthController</c>) gövdesinde müşterinin adı hâlâ var; onlar ayrı bir KVKK işi.</para></summary>
public static class BroadcasterPushTexts
{
    /// <summary>"Yeni dekont" bildiriminin başlığı: WPF senkronu (<c>LicensesPaymentsSyncController</c>) ve uygulamadan
    /// yükleme (<c>ShopperPaymentSubmissionService</c>) aynı metni kullanır.</summary>
    public const string NewReceiptTitle = "Yeni dekont";

    /// <summary>"Yeni dekont" bildiriminin gövdesi: tek dekontta "Yeni dekont", çokta "{n} yeni dekont". İki dekont yolu bu
    /// fonksiyonu çağırır (biri değişip öbürü unutulmasın).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> 1'den küçükse (bildirilecek dekont yok).</exception>
    public static string NewReceiptBody(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        return count == 1 ? "Yeni dekont" : $"{count} yeni dekont";
    }
}
