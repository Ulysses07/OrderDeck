namespace OrderDeck.LicenseServer.Domain.Bank;

/// <summary>
/// <see cref="BankDecisionEvent.Action"/>'ın adları (banka havalesi spec'i 2026-10-10 §2.6, §11.1; S3a). Ad = değer: dize
/// saklanır, yazılmış ad değişmez (geri alınan imaj bilmediği adı düşmeden okur). Her PR kendi adını ekler;
/// <see cref="Reverted"/>'i S3b yazar, S3a okur ("Hayır" denmiş ya da onayı geri alınmış satıra dokunulmaz, spec §3).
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

    /// <summary>Onay geri alındı (S3b yazar).</summary>
    public const string Reverted = nameof(Reverted);

    /// <summary>Havale listesi açıldı ve en az bir satır döndü (okuma denetimi, spec §6, §12).</summary>
    public const string ListViewed = nameof(ListViewed);
}
