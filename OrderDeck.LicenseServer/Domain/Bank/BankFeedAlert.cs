namespace OrderDeck.LicenseServer.Domain.Bank;

/// <summary>Besleme bekçisinin (<c>bank-feed-watchdog</c>) uyarı nedeni. DB'de dize (en çok 16): admin SQL'inde "Stale" okunur.</summary>
public enum BankFeedAlertReason
{
    /// <summary>Son banka verisi yok ya da bayatlık eşiğinden eski.</summary>
    Stale = 0,

    /// <summary>Takılı hareket var.</summary>
    Stuck = 1,

    /// <summary>Obifin bağlantısında kalıcı hata (bağlantı Failed ya da doğrulanmamış).</summary>
    Connection = 2,
}

/// <summary>
/// Bekçinin kalıcı tekilleştirmesi (banka havalesi spec'i 2026-10-10 §14 "Gözlem"; S3c planı Karar 8): lisans × neden başına
/// son gönderim anı. Aynı lisans ve neden için son gönderimden <c>RepeatAfter − RepeatSlack</c> (23,5 saat; kural ve payın
/// gerekçesi <c>BankFeedWatchdogJob</c> özetinde) geçmeden yeniden yazılmaz; deploy ve yeniden başlatma sıfırlamaz. Durum düzelince satır kalır. Kişisel veri yok (yalnız lisans Id'si, neden kodu ve an); lisansa kaskadla bağlı,
/// lisansla gider.
/// </summary>
public sealed class BankFeedAlert
{
    public Guid LicenseId { get; set; }
    public License License { get; set; } = null!;
    public BankFeedAlertReason Reason { get; set; }

    /// <summary>Bu lisans ve neden için son uyarı e-postasının gönderildiği an (gönderimden sonra yazılır).</summary>
    public DateTimeOffset LastSentAt { get; set; }
}
