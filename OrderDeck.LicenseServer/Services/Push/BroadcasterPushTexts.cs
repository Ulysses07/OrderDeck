namespace OrderDeck.LicenseServer.Services.Push;

/// <summary>Yayıncıya (tenant'ın bütün cihazlarına, <see cref="INotificationSender.SendToCustomerAsync"/>) giden bildirimlerden
/// bu sınıftakilerin metinleri tek yerde: "Yeni dekont" (WPF senkronu ve uygulamadan yükleme) ve "Banka havalesi"
/// (<c>BankTransferNotifier</c>: koşuda yeni doğan havale soruları). Gövde Google FCM'ye ve kilit ekranına gider: bu sınıftaki
/// metinlere ödeyen adı, tutar ve uyarı kodu YAZILMAZ, yalnız sayı (KVKK planı karar 9; banka havalesi spec'i 2026-10-10 §6, §12).
/// Ayrıntı uygulamada.
/// <para>Yayıncıya giden bildirimlerin hepsi burada değil, hepsi de arınmış değil: "Yeni sipariş"
/// (<c>LicensesSessionsSyncController.BuildOrderNotification</c>) gövdesinde toplam tutar, destek talebi
/// (<c>ShopperAuthController</c>) gövdesinde müşterinin adı hâlâ var; onlar ayrı bir KVKK işi.</para></summary>
public static class BroadcasterPushTexts
{
    /// <summary>"Yeni dekont" bildiriminin başlığı: WPF senkronu (<c>LicensesPaymentsSyncController</c>) ve uygulamadan
    /// yükleme (<c>ShopperPaymentSubmissionService</c>) aynı metni kullanır.</summary>
    public const string NewReceiptTitle = "Yeni dekont";

    /// <summary>"Yeni dekont" bildiriminin gövdesi: "{n} yeni dekont", tek dekontta da ("1 yeni dekont"; başlığı tekrarlamasın,
    /// sahip kararı, S3c PR'ı soru 1). İki dekont yolu bu
    /// fonksiyonu çağırır (biri değişip öbürü unutulmasın).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> 1'den küçükse (bildirilecek dekont yok).</exception>
    public static string NewReceiptBody(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        return $"{count} yeni dekont";
    }

    /// <summary>Banka havalesi bildiriminin başlığı (spec §6 "Yayıncıya push"; S3c planı Karar 4-5).</summary>
    public const string BankTransferTitle = "Banka havalesi";

    /// <summary>Banka havalesi bildiriminin gövdesi: "{count} havale onay bekliyor"; sayı koşuda bu lisansta yeni doğan
    /// sorulardır, bekleyen toplam değil (S3c planı Karar 4). Ad ve tutar yok.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> 1'den küçükse (bildirilecek soru yok).</exception>
    public static string BankTransferBody(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        return $"{count} havale onay bekliyor";
    }

    /// <summary>Banka havalesi bildiriminin data'sındaki <c>type</c>; data'da yanında yalnız <c>licenseId</c> durur.</summary>
    public const string BankTransferType = "bank-transfer";
}
