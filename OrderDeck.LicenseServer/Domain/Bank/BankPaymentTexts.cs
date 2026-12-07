namespace OrderDeck.LicenseServer.Domain.Bank;

/// <summary>
/// Banka kaynaklı kararların ödemeye yazdığı sabit ret gerekçeleri (<see cref="Payment.RejectReason"/>; banka havalesi spec'i
/// 2026-10-10 §4.4, §11.2; S3b planı Görev 10, Karar 11 d, 13). Gerekçe sabittir: serbest metin, ad ve tutar taşımaz. Shopper ret
/// gerekçesini uygulamada görür (push gövdesi taşımaz, KVKK K-5).
/// </summary>
public static class BankPaymentTexts
{
    /// <summary>Dekont onayında "Aynı ödeme": dekont banka ödemesinin tekrarı sayılıp reddedildi (§4.4). Banka onayının geri alınması
    /// bu gerekçeyle ve "Aynı ödeme" olayının anıyla reddedilmiş dekontu yeniden incelemeye döndürür (§11.2).</summary>
    public const string SameAsBankRejectReason = "Bu ödeme banka havalesiyle zaten onaylandı";

    /// <summary>Banka onayının geri alınmasında banka satırının tek ret metni (§11.2, Karar 13; gerekçe olayda).</summary>
    public const string RevertRejectReason = "Ödeme doğrulanamadı";
}
