namespace OrderDeck.LicenseServer.Domain.Bank;

/// <summary>
/// <see cref="BankDecisionEvent.Action"/>'ın adları (banka havalesi spec'i 2026-10-10 §2.6, §11.1; S3a). Ad = değer: dize
/// saklanır, yazılmış ad değişmez (geri alınan imaj bilmediği adı düşmeden okur). Her PR kendi adını ekler;
/// <see cref="Reverted"/>'i geri alma ve bağ kaldırma yazar (S3b), S3a imajı da okur ("Hayır" denmiş ya da onayı geri alınmış
/// satıra dokunulmaz, spec §3).
/// </summary>
public static class BankDecisionActions
{
    /// <summary>Hareketin ilk değerlendirmesi: karar ve kuralın ölçüm değerleri (<c>WouldAutoApprove</c>,
    /// <c>OrderSetReliable</c>, <c>RuleVersion</c>).</summary>
    public const string Evaluated = nameof(Evaluated);

    /// <summary><c>Unmatched → Awaiting</c> yeniden değerlendirmesi; <see cref="Evaluated"/>'ın <c>DetailsJson</c> biçimiyle.</summary>
    public const string Reevaluated = nameof(Reevaluated);

    /// <summary>"Hayır": havale önerilen müşterinin değil.</summary>
    public const string Declined = nameof(Declined);

    /// <summary>"Müşteri ödemesi değil" (gerekçe <c>ReasonCode</c>'da).</summary>
    public const string Dismissed = nameof(Dismissed);

    /// <summary>"Müşteri ödemesi değil" geri alındı.</summary>
    public const string Restored = nameof(Restored);

    /// <summary>Onay geri alındı ya da dekont bağı kaldırıldı (spec §11.2, §11.3; <c>DetailsJson.kind</c> <c>revert</c> ya da
    /// <c>unlink</c>).</summary>
    public const string Reverted = nameof(Reverted);

    /// <summary>Havale listesi açıldı ve en az bir satır döndü (okuma denetimi, spec §6, §12).</summary>
    public const string ListViewed = nameof(ListViewed);

    /// <summary>İnsan havaleyi onayladı ("Evet", "Başka müşteri", aday seçimi, elle eşleme ve dekont kolları; spec §2.6, §6
    /// <c>confirm</c>): <c>DetailsJson</c> en az <c>{decision, decisionRevision}</c> (aynı isteğin yanıtı buradan).</summary>
    public const string Confirmed = nameof(Confirmed);

    /// <summary>Dekont onayı aynı tutarlı tek soruyu kapattı (spec §4.4, §11.4).</summary>
    public const string ReceiptClosed = nameof(ReceiptClosed);

    /// <summary>Dekont onayında "Aynı ödeme": dekont banka ödemesinin tekrarı sayılıp reddedildi (spec §4.4). <c>TxId</c> boş:
    /// hareketin kararı değildir.</summary>
    public const string SameAsBankPayment = nameof(SameAsBankPayment);

    /// <summary>Tek tahsis geri alındı (spec §6 <c>allocations/{id}/reverse</c>). <c>TxId</c> boş.</summary>
    public const string AllocationReversed = nameof(AllocationReversed);

    /// <summary>Hareketin kararını yazan olaylar (S3b planı Karar 19): <c>already-decided</c>'ın kararın anı ve Onaylananlar'ın
    /// onaylayanı yalnız bunlardan okunur. <c>TxId</c> taşıyan karar dışı olay (ör. <see cref="ListViewed"/>, ileride eklenen ya da
    /// geri dönülen imajın bilmediği ad) karar anını değiştirmez. Sorguda <c>ToArray()</c> ile kullanılır.</summary>
    public static readonly IReadOnlySet<string> DecisionActions = new HashSet<string>(StringComparer.Ordinal)
    {
        Evaluated,
        Reevaluated,
        Declined,
        Dismissed,
        Restored,
        Confirmed,
        ReceiptClosed,
        Reverted,
    };
}
