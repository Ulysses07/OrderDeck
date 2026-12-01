using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Otomatik onay kuralının girdisi (banka havalesi spec'i 2026-10-10 §5.1). Düz alanlardır: eşleştiricinin hesabından, IBAN
/// durumundan, beklentiden ve izlerden eşlemeyi değerlendirme kurar (S3a planı Görev 10). Koşul 1 (lisansın
/// <c>BankAutoApproveEnabled</c> bayrağı ve <c>enabled</c> hâli) girdi değildir.
/// </summary>
/// <param name="HasProposal">Öneri var. Yoksa (yalnız aday) kişiye bağlı koşullar (2-6) hesaplanmaz.</param>
/// <param name="Layer">Önerinin katmanı; koşul 2'ye girmez, yalnız kodunu seçer.</param>
/// <param name="SupportedByIban">Öneriyi IBAN hafızası destekliyor (<c>SupportedByIbanMemory</c>; koşul 2).</param>
/// <param name="TxHashPresent">Havalede karşı IBAN özeti var.</param>
/// <param name="TxHashValid">Özet geçerli IBAN'dan (<c>CounterpartyIbanHashValid</c>).</param>
/// <param name="IbanPersonCount">IBAN'ın onaylı çiftlerinin asıl kayda çevrilip toplandığı kişi sayısı (§2.5).</param>
/// <param name="ProposalHasBankConfirm">Önerinin kişisinin bu IBAN'daki çiftlerinden en az birinin kaynağı
/// <c>BankConfirm</c>.</param>
/// <param name="IbanShared">IBAN durumu <c>Shared</c>.</param>
/// <param name="IbanDisputed">IBAN durumu <c>Disputed</c>.</param>
/// <param name="CustomerCanonical">Önerilen müşteri asıl kayıt: birleştirilmiş, silinmiş ya da KVKK ile temizlenmiş değil
/// (koşul 4).</param>
/// <param name="Amount">§5-5'in tutar kuralı, önerinin kişisinin uygun beklentileri üzerinden
/// (<see cref="PersonExpectations.Amount"/>).</param>
/// <param name="AnyOpenUnreliable">Kişide açık ve süresi geçmemiş güvenilmez kayıt var (§5-5).</param>
/// <param name="RequestedAgainAfterPayment">Ödemeden sonra daha büyük tutarla yinelenmiş istek var (§5-5).</param>
/// <param name="LiveLease">Kişide canlı kira var (§5-5).</param>
/// <param name="SalesSyncReady">Lisansın satış senkronu On ve <c>SalesModeGate</c>'in 1. ve 2. maddesi tutuyor (§5-5).</param>
/// <param name="PendingReceipt">§5-6(a): aynı tutarda, ±2 gün içinde, kişinin ya da müşterisi bilinmeyen bekleyen dekont.</param>
/// <param name="UnlinkedApprovedPayment">§5-6(b): aynı tutarda, ±2 gün içinde, hiçbir harekete bağlanmamış onaylı ödeme.</param>
/// <param name="UnallocatedSinceStream">§5-6(c): kişinin açık beklentilerinden birinin yayınının başlangıcından bu yana
/// tahsissiz onaylı ödeme (<see cref="PersonExpectations.UnallocatedSinceStream"/>).</param>
/// <param name="Age">Havalenin yaşı, <c>now − OccurredAt</c> (koşul 7). Saati çağıran okur.</param>
/// <param name="UnverifiedGapReceipt">Başka bir kişinin doğrulanmamış açık dekont gap'i bu havaleyi tek aday buluyor (koşul 8,
/// §4.4).</param>
/// <param name="CandidateReasons">Adayın kanıttan nedenleri (<c>IbanShared</c>, <c>IbanOtherCustomer</c>); değerlendirme
/// yalnız öneri yokken doldurur. Kural onları olduğu gibi yazar, girdinin nedenini düşürmez.</param>
public sealed record BankRuleInput(
    bool HasProposal,
    PaymentMatchLayer Layer,
    bool SupportedByIban,
    bool TxHashPresent,
    bool TxHashValid,
    int IbanPersonCount,
    bool ProposalHasBankConfirm,
    bool IbanShared,
    bool IbanDisputed,
    bool CustomerCanonical,
    AmountRuleOutcome Amount,
    bool AnyOpenUnreliable,
    bool RequestedAgainAfterPayment,
    bool LiveLease,
    bool SalesSyncReady,
    bool PendingReceipt,
    bool UnlinkedApprovedPayment,
    bool UnallocatedSinceStream,
    TimeSpan Age,
    bool UnverifiedGapReceipt,
    IReadOnlyList<BankAskReason> CandidateReasons);

/// <summary>Kuralın sonucu (<see cref="BankAutoApproveRule.Evaluate"/>).</summary>
/// <param name="Reasons">Sorma nedenleri: ayrık, enum sırasıyla (<see cref="BankAskReasons.Format"/>'ın sırası).</param>
/// <param name="WouldAutoApprove">Ölçüm değeri: öneri var ve neden yok (§11.4; koşul 1 hariç). Karar değildir: S3a hiçbir
/// havaleyi onaylamaz, değer yalnız olaya yazılır.</param>
public sealed record BankRuleResult(IReadOnlyList<BankAskReason> Reasons, bool WouldAutoApprove);

/// <summary>
/// Otomatik onay kuralı (banka havalesi spec'i 2026-10-10 §5.1-5.2; S3a planı Karar 7): koşul 2-8'in tutmayanlarını sorma nedeni
/// olarak verir ve ölçüm değerini (<see cref="BankRuleResult.WouldAutoApprove"/>) hesaplar. Saf: veritabanı, DI ve saat yok;
/// aynı girdi aynı sonucu verir. Metinler <see cref="BankAskReasonTexts"/>'tedir.
/// <para><b>Bütün koşullar her zaman değerlendirilir</b>; ilk tutmayan koşulda durulmaz (§5.1). Nedenler ayrık ve enum
/// sırasıyladır (§5.2'nin sırası).</para>
/// <para><b>Koşul 1 girdi değildir.</b> Lisansın <c>BankAutoApproveEnabled</c> bayrağı ve <c>enabled</c> hâli kurala girmez:
/// bayrak hiçbir zaman neden olarak gösterilmez (§5.2), <see cref="BankRuleResult.WouldAutoApprove"/> koşul 1 hariç hesaplanır
/// (§11.4). Bayrak açık ve kural tutsa da S3a onaylamaz (S6).</para>
/// <para><b>Koşul → kod (Karar 7).</b> 2: IBAN desteği yoksa ad katmanında (<c>NameAmount</c>) <c>NameOnly</c>, öbüründe
/// <c>UsernameOnly</c>; koşul katmana bakmaz, kullanıcı adı ve IBAN birlikte tuttuğunda da tutar. 3: kümede kişi yok ya da
/// önerinin kişisinde <c>BankConfirm</c> çifti yok → <c>IbanNotConfirmed</c>; küme birden çok kişi ya da <c>Shared</c> →
/// <c>IbanShared</c>; <c>Disputed</c> → <c>IbanDisputed</c>; özet yok ya da geçersiz → <c>IbanHashUnverified</c>. 4:
/// <c>CustomerNotCanonical</c>. 5: uygun beklenti yok ya da istenen bilinmiyor → <c>NoExpectation</c>, tek uygun beklenti eşit
/// değil → <c>AmountMismatch</c>, birden çok uygun beklenti, ne tek ne toplam eşit → <c>AmbiguousExpectations</c> (alt küme
/// toplamı aranmaz: üçü de "sor"dur); açık güvenilmez kayıt ya da ödemeden sonra yinelenmiş istek →
/// <c>ExpectationUnreliable</c>; canlı kira → <c>RequestInProgress</c>; senkron hazır değil → <c>SalesSyncNotReady</c>. 6: (a)
/// → <c>PendingReceipt</c>; (b) ve (c) → <c>UnlinkedApprovedPayment</c>. 7: <see cref="MaxAge"/>'den eski → <c>TooOld</c>
/// (tam 3 gün tutar). 8: <c>ReceiptOtherCustomer</c>.</para>
/// <para><b>Öneri yoksa</b> (yalnız aday: §2.4, §4.4) kişiye bağlı koşullar (2-6) hesaplanmaz: nedenler adayınkidir (kanıttan
/// <c>IbanShared</c>, <c>IbanOtherCustomer</c>), 8 tutmuyorsa <c>ReceiptOtherCustomer</c>, 7 tutmuyorsa <c>TooOld</c>;
/// <see cref="BankRuleResult.WouldAutoApprove"/> yanlıştır. <c>IbanOtherCustomer</c> yalnız önerisizde doğar (§2.4): aday
/// nedenlerini değerlendirme yalnız öneri yokken doldurur.</para>
/// <para><see cref="Version"/> olayın <c>RuleVersion</c>'ıdır: kural değişince artar, ölçüm penceresi yeniden başlar (S5
/// artırır, §11.4).</para>
/// </summary>
public static class BankAutoApproveRule
{
    public const int Version = 1;

    /// <summary>Koşul 7: havale en fazla 3 günlük.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(3);

    public static BankRuleResult Evaluate(BankRuleInput input)
    {
        var reasons = new SortedSet<BankAskReason>(input.CandidateReasons);

        if (input.HasProposal)
        {
            // 2: IBAN desteği.
            if (!input.SupportedByIban)
                reasons.Add(input.Layer == PaymentMatchLayer.NameAmount ? BankAskReason.NameOnly : BankAskReason.UsernameOnly);

            // 3: tam olarak bir kişi, onun BankConfirm çifti, geçerli özet, ne Shared ne Disputed.
            if (input.IbanPersonCount < 1 || !input.ProposalHasBankConfirm) reasons.Add(BankAskReason.IbanNotConfirmed);
            if (input.IbanPersonCount > 1 || input.IbanShared) reasons.Add(BankAskReason.IbanShared);
            if (input.IbanDisputed) reasons.Add(BankAskReason.IbanDisputed);
            if (!input.TxHashPresent || !input.TxHashValid) reasons.Add(BankAskReason.IbanHashUnverified);

            // 4: asıl kayıt.
            if (!input.CustomerCanonical) reasons.Add(BankAskReason.CustomerNotCanonical);

            // 5: tutar kuralı, güvenilirlik, canlı kira, senkron.
            if (AmountReason(input.Amount) is { } amount) reasons.Add(amount);
            if (input.AnyOpenUnreliable || input.RequestedAgainAfterPayment) reasons.Add(BankAskReason.ExpectationUnreliable);
            if (input.LiveLease) reasons.Add(BankAskReason.RequestInProgress);
            if (!input.SalesSyncReady) reasons.Add(BankAskReason.SalesSyncNotReady);

            // 6: çift ödeme izi.
            if (input.PendingReceipt) reasons.Add(BankAskReason.PendingReceipt);
            if (input.UnlinkedApprovedPayment || input.UnallocatedSinceStream) reasons.Add(BankAskReason.UnlinkedApprovedPayment);
        }

        // 7 ve 8 kişiye bağlı değil: önerisizde de değerlendirilir.
        if (input.Age > MaxAge) reasons.Add(BankAskReason.TooOld);
        if (input.UnverifiedGapReceipt) reasons.Add(BankAskReason.ReceiptOtherCustomer);

        return new BankRuleResult([.. reasons], WouldAutoApprove: input.HasProposal && reasons.Count == 0);
    }

    /// <summary>§5-5'in tutar kuralının kodu: tek eşit ya da toplam eşit kapanır (neden yok); tanınmayan sonuç sorulur.</summary>
    private static BankAskReason? AmountReason(AmountRuleOutcome outcome) => outcome switch
    {
        AmountRuleOutcome.SingleEqual or AmountRuleOutcome.AllSumEqual => null,
        AmountRuleOutcome.Mismatch => BankAskReason.AmountMismatch,
        AmountRuleOutcome.Ambiguous => BankAskReason.AmbiguousExpectations,
        _ => BankAskReason.NoExpectation,
    };
}
