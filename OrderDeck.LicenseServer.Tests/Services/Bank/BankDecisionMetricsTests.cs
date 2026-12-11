using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Karar katmanının ölçümü (<see cref="BankDecisionMetrics"/>; banka havalesi spec'i 2026-10-10 §4.5, §11.4, §16-6; S3c planı Görev 9,
/// Karar 9 a-g): karar katmanı satır sayısı (sürümsüz, hareketin anına göre) ve <see cref="BankDecisionEvent"/> satırlarından
/// <c>RuleVersion</c>'a göre sayaçlar: sorulan, yeniden sorulan, "Evet" ve kolları, "Hayır", "Müşteri ödemesi değil", geri al, otomatik
/// tutar/tutmaz, reeval-sonrası kova, ilk sorunun uyum/çelişkisi ve yanıtsızı, iki <c>OrderSetReliable</c>. Her test taze InMemory
/// deposunda; olaylar ham satırla, <c>DetailsJson</c> üretimin biçiminde (<see cref="JsonSerializerDefaults.Web"/>, küçük harfli adlar).
/// Son test üretimin yazdığı olayları (<see cref="BankServiceGraph.Build"/>) ölçümden geçirir. SQL çevirisi
/// <see cref="BankDecisionLockRelationalTests"/>'tedir.
/// </summary>
public sealed class BankDecisionMetricsTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Karar 9 (a): gölge kutusunun nüfusu (gelen hareket, hareketin <c>OccurredAt</c>'i son 30 gün), <c>Decision ≠ None</c>
    /// satırlar karar değerine göre, enum sırasıyla; satırın eşleştirici sürümü (boş ya da 2) ayrım yapmaz. 31 gün önceki hareket, giden
    /// hareket, <c>None</c> satır ve başka lisansın satırı sayılmaz; <c>ClosedByReceipt</c> burada da görünür.</summary>
    [Fact]
    public async Task Karar_katmani_satirlari_karara_gore_hareketin_anina_gore_surumsuz()
    {
        using var store = new Store();
        var recent = store.Now.AddDays(-2);
        store.AddRow(PaymentMatchDecision.Awaiting, recent, matcherVersion: null);
        store.AddRow(PaymentMatchDecision.Awaiting, recent, matcherVersion: PaymentMatcher.PersonLevelVersion);
        store.AddRow(PaymentMatchDecision.Approved, recent);
        store.AddRow(PaymentMatchDecision.ClosedByReceipt, recent);
        store.AddRow(PaymentMatchDecision.Dismissed, recent, matcherVersion: null);
        store.AddRow(PaymentMatchDecision.None, recent);
        store.AddRow(PaymentMatchDecision.Unmatched, store.Now.AddDays(-31));
        store.AddRow(PaymentMatchDecision.Excluded, recent, direction: BankTransactionDirection.Outgoing);
        store.AddRow(PaymentMatchDecision.Excluded, recent, license: Guid.NewGuid());

        var summary = await store.ComputeAsync();

        summary.DecisionLayer.Should().Equal(
            new BankDecisionLayerCount(PaymentMatchDecision.Awaiting, 2),
            new BankDecisionLayerCount(PaymentMatchDecision.Approved, 1),
            new BankDecisionLayerCount(PaymentMatchDecision.ClosedByReceipt, 1),
            new BankDecisionLayerCount(PaymentMatchDecision.Dismissed, 1));
        summary.Versions.Should().BeEmpty("olay yok");
    }

    /// <summary>Karar 9 (b): olay sayaçları olayın kendi <c>RuleVersion</c>'ıyla gruplu, büyük sürümden küçüğe; pencere olayın
    /// <c>CreatedAt</c>'i (31 gün önceki dışarıda). Karar dışı olaylar (<c>ListViewed</c> hareket Id'siyle de), <c>SameAsBankPayment</c>,
    /// <c>AllocationReversed</c>, S3d'nin kargo olayı (<c>ShipmentBound</c>, <c>TxId</c> boş), <c>TxId</c>'siz karar olayı ve başka
    /// lisansın olayı sayılmaz; yalnız onların sürümü grup açmaz.</summary>
    [Fact]
    public async Task Olay_sayaclari_RuleVersiona_ve_olayin_anina_gore()
    {
        using var store = new Store();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var old = Guid.NewGuid();
        store.Add(
            store.Evaluated(a, "awaiting", ruleVersion: 1),
            store.Evaluated(b, "awaiting", ruleVersion: 2),
            store.Simple(BankDecisionActions.Declined, b, ruleVersion: 2),
            store.Evaluated(old, "awaiting", ruleVersion: 2, at: store.Now.AddDays(-31)),
            store.Simple(BankDecisionActions.Declined, old, ruleVersion: 2, at: store.Now.AddDays(-31)),
            store.Simple(BankDecisionActions.ListViewed, a, ruleVersion: 3),
            store.Simple(BankDecisionActions.SameAsBankPayment, tx: null, ruleVersion: 3),
            store.Simple(BankDecisionActions.AllocationReversed, tx: null, ruleVersion: 3),
            store.Simple(BankDecisionActions.ShipmentBound, tx: null, ruleVersion: 3),
            store.Simple(BankDecisionActions.Declined, tx: null, ruleVersion: 3),
            store.Evaluated(Guid.NewGuid(), "awaiting", ruleVersion: 3, license: Guid.NewGuid()));

        var summary = await store.ComputeAsync();

        summary.Versions.Select(v => (v.RuleVersion, v.Asked, v.Declined)).Should().Equal((2, 1, 1), (1, 1, 0));
    }

    /// <summary>Karar 9 (c), (d): sorulan = <c>Evaluated ∧ decision = awaiting</c>; <c>unmatched</c>, <c>closedbyreceipt</c> ve
    /// <c>excluded</c> soru değildir; <c>decision</c>'sız (S3c'den önceki imajın), bozuk ya da boş <c>DetailsJson</c>'lı
    /// <c>Evaluated</c> "bilinmiyor" (<c>AskedUnknown</c>), sessizce bir kovaya düşmez.</summary>
    [Fact]
    public async Task Sorulan_karar_anahtarindan_anahtarsiz_olay_bilinmiyor()
    {
        using var store = new Store();
        store.Add(
            store.Evaluated(Guid.NewGuid(), "awaiting"),
            store.Evaluated(Guid.NewGuid(), "unmatched"),
            store.Evaluated(Guid.NewGuid(), "closedbyreceipt"),
            store.Evaluated(Guid.NewGuid(), "excluded"),
            store.Evaluated(Guid.NewGuid(), decision: null),
            store.Raw(BankDecisionActions.Evaluated, Guid.NewGuid(), "{\"decision\":"),
            store.Raw(BankDecisionActions.Evaluated, Guid.NewGuid(), json: null));

        var v = await store.VersionAsync();

        (v.Asked, v.AskedUnknown).Should().Be((1, 3));
    }

    /// <summary>Karar 9 (d): "Evet" (<c>proposal</c>), "Başka müşteri"nin üç kırılımı (<c>other-customer</c>, <c>candidate</c>,
    /// <c>manual</c>; toplamı <see cref="BankRuleVersionCounters.OtherCustomer"/>), dekont kolları (<c>receipt-approve</c>,
    /// <c>receipt-link</c>, <c>ReceiptClosed</c>) ayrı; <c>reeval = true</c> <c>Confirmed</c> (pencereden önce yeniden sorulmuş öneri)
    /// ana sayaçlara girmez, <c>ReevalYes</c>'e girer; <c>Reasked</c> = <c>Reevaluated</c> sayısı.</summary>
    [Fact]
    public async Task Evet_baska_musteri_dekont_kollari_ve_reeval_ayri()
    {
        using var store = new Store();
        foreach (var kind in new[] { "proposal", "other-customer", "candidate", "manual", "receipt-approve", "receipt-link" })
            store.Add(store.Confirmed(Guid.NewGuid(), kind));
        store.Add(
            store.ReceiptClosed(Guid.NewGuid()),
            store.Confirmed(Guid.NewGuid(), "proposal", reeval: true),
            store.Reevaluated(Guid.NewGuid()));

        var v = await store.VersionAsync();

        (v.Yes, v.OtherWithProposal, v.OtherCandidate, v.OtherManual, v.OtherCustomer).Should().Be((1, 1, 1, 1, 3));
        (v.ReceiptApprove, v.ReceiptLink, v.ReceiptClosed).Should().Be((1, 1, 1));
        (v.ReevalYes, v.ReevalOther, v.ReevalReceipt, v.Reasked).Should().Be((1, 0, 0, 1));
    }

    /// <summary>Karar 9 (d)'nin tek kuralı: aynı <c>TxId</c>'de kendinden önce <c>Reevaluated</c> olan her karar reeval kovasına gider:
    /// "Hayır" → <c>ReevalDeclined</c>, "Müşteri ödemesi değil" → <c>ReevalDismissed</c>, <c>ReceiptClosed</c> ve <c>receipt-link</c> →
    /// <c>ReevalReceipt</c>, <c>reeval = false</c> <c>candidate</c> ve <c>manual</c> (önerisiz yeniden sorulan satır) → <c>ReevalOther</c>;
    /// hiçbiri ana sayaçlarda değil. <c>Reevaluated</c>'dan ÖNCEKİ "Hayır" ana sayaçtadır; geri al ve bağ kaldırma ayrım almaz.</summary>
    [Fact]
    public async Task Reevaluated_sonrasi_her_karar_reeval_kovasina_gider()
    {
        using var store = new Store();
        var declined = Guid.NewGuid();
        store.Add(
            store.Simple(BankDecisionActions.Declined, declined),
            store.Reevaluated(declined),
            store.Simple(BankDecisionActions.Declined, declined));
        var dismissed = Guid.NewGuid();
        store.Add(store.Reevaluated(dismissed), store.Simple(BankDecisionActions.Dismissed, dismissed));
        var closed = Guid.NewGuid();
        store.Add(store.Reevaluated(closed), store.ReceiptClosed(closed));
        var linked = Guid.NewGuid();
        store.Add(store.Reevaluated(linked), store.Confirmed(linked, "receipt-link"), store.Reverted(linked, "unlink"));
        var candidate = Guid.NewGuid();
        store.Add(store.Reevaluated(candidate), store.Confirmed(candidate, "candidate", confirmsProposal: false));
        var manual = Guid.NewGuid();
        store.Add(store.Reevaluated(manual), store.Confirmed(manual, "manual", confirmsProposal: false));
        var reverted = Guid.NewGuid();
        store.Add(store.Reevaluated(reverted), store.Confirmed(reverted, "proposal"), store.Reverted(reverted, "revert"));

        var v = await store.VersionAsync();

        (v.Declined, v.Dismissed, v.ReceiptClosed, v.ReceiptLink, v.OtherCandidate, v.OtherManual, v.Yes)
            .Should().Be((1, 0, 0, 0, 0, 0, 0), "yalnız yeniden sorulmadan önceki \"Hayır\" ana sayaçta");
        (v.ReevalDeclined, v.ReevalDismissed, v.ReevalReceipt, v.ReevalOther, v.ReevalYes).Should().Be((1, 1, 2, 2, 1));
        (v.Reasked, v.Reverted, v.Unlinked).Should().Be((7, 1, 1), "geri al ve bağ kaldırma reeval ayrımı almaz");
    }

    /// <summary>Karar 9 (d): "Müşteri ödemesi değil" = aynı <c>TxId</c>'de sonrasında <c>Restored</c> olmayan <c>Dismissed</c> (geri
    /// açılan sayılmaz, yeniden reddedilen bir kez sayılır; reeval kovasında da); geri al (<c>Reverted ∧ revert</c>) ve bağ kaldırma
    /// (<c>Reverted ∧ unlink</c>) ayrı.</summary>
    [Fact]
    public async Task Musteri_odemesi_degil_geri_acilani_saymaz_geri_al_ve_bag_kaldirma_ayri()
    {
        using var store = new Store();
        var kept = Guid.NewGuid();
        store.Add(store.Simple(BankDecisionActions.Dismissed, kept));
        var restored = Guid.NewGuid();
        store.Add(store.Simple(BankDecisionActions.Dismissed, restored), store.Simple(BankDecisionActions.Restored, restored));
        var again = Guid.NewGuid();
        store.Add(
            store.Simple(BankDecisionActions.Dismissed, again),
            store.Simple(BankDecisionActions.Restored, again),
            store.Simple(BankDecisionActions.Dismissed, again));
        var revert = Guid.NewGuid();
        store.Add(store.Confirmed(revert, "proposal"), store.Reverted(revert, "revert"));
        var unlink = Guid.NewGuid();
        store.Add(store.Confirmed(unlink, "receipt-link"), store.Reverted(unlink, "unlink"));
        var reevalRestored = Guid.NewGuid();
        store.Add(
            store.Reevaluated(reevalRestored),
            store.Simple(BankDecisionActions.Dismissed, reevalRestored),
            store.Simple(BankDecisionActions.Restored, reevalRestored));

        var v = await store.VersionAsync();

        (v.Dismissed, v.ReevalDismissed).Should().Be((2, 0));
        (v.Reverted, v.Unlinked).Should().Be((1, 1));
    }

    /// <summary>Karar 9 (d): otomatik tutar / tutmaz yalnız sorulan havalede (<c>Evaluated ∧ decision = awaiting</c>,
    /// <c>WouldAutoApprove</c> doğru / yanlış). <c>unmatched</c> ve <c>closedbyreceipt</c>'in yanlışı nöbetçi değerdir, sayılmaz;
    /// <c>excluded</c>'ın boşu sayılmaz; anahtarsız <c>Evaluated</c> sayılmaz (<c>AskedUnknown</c>'da); <c>Reevaluated</c>'ın açık yanlışı
    /// sayılmaz.</summary>
    [Fact]
    public async Task Otomatik_tutar_tutmaz_yalniz_sorulanda_Unmatched_ClosedByReceipt_Excluded_ve_Reevaluated_sayilmaz()
    {
        using var store = new Store();
        store.Add(
            store.Evaluated(Guid.NewGuid(), "awaiting", wouldAuto: true),
            store.Evaluated(Guid.NewGuid(), "awaiting", wouldAuto: false),
            store.Evaluated(Guid.NewGuid(), "unmatched", wouldAuto: false),
            store.Evaluated(Guid.NewGuid(), "closedbyreceipt", wouldAuto: false),
            store.Evaluated(Guid.NewGuid(), "excluded", wouldAuto: null),
            store.Evaluated(Guid.NewGuid(), decision: null, wouldAuto: true),
            store.Reevaluated(Guid.NewGuid(), wouldAuto: false));

        var v = await store.VersionAsync();

        (v.WouldAuto, v.WouldNotAuto).Should().Be((1, 1));
        (v.Asked, v.AskedUnknown, v.Reasked).Should().Be((2, 1, 1));
    }

    /// <summary>Karar 9 (e): uyum kişi düzeyindedir (<c>Confirmed.confirmsProposal</c>) ve beklenti Id kümesiyle ölçülür (sıra önemsiz);
    /// ham <c>WpfCustomerId</c> eşitliği kullanılmaz: <c>Evaluated</c>'ınki öneri satırı (IG), <c>Confirmed</c>'ınki asıl kayıt (TT).
    /// Küme farklıysa çelişki; <c>confirmsProposal</c> anahtarsızsa (S3c'den önceki olay) "bilinmiyor".</summary>
    [Fact]
    public async Task Uyum_kisi_confirmsProposal_ile_beklenti_Id_kumesiyle_ham_WpfCustomerId_degil()
    {
        using var store = new Store();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var proposalRow = Guid.NewGuid();
        var mainRecord = Guid.NewGuid();
        var same = Guid.NewGuid();
        store.Add(
            store.Evaluated(same, "awaiting", customer: proposalRow, expectations: [first, second]),
            store.Confirmed(same, "proposal", customer: mainRecord, expectations: [second, first]));
        var otherSet = Guid.NewGuid();
        store.Add(
            store.Evaluated(otherSet, "awaiting", customer: proposalRow, expectations: [first, second]),
            store.Confirmed(otherSet, "proposal", customer: mainRecord, expectations: [first]));
        var unknown = Guid.NewGuid();
        store.Add(
            store.Evaluated(unknown, "awaiting", customer: proposalRow, expectations: [first]),
            store.Confirmed(unknown, "proposal", customer: proposalRow, confirmsProposal: null, expectations: [first]));

        var v = await store.VersionAsync();

        (v.Agreement, v.Contradiction, v.AgreementUnknown, v.Unanswered).Should().Be((1, 1, 1, 0));
    }

    /// <summary>Karar 9 (e): önerili soruda "Hayır", "Müşteri ödemesi değil" ve başka müşteri çelişkidir; geri alınan onay yeniden
    /// verilse de çelişkidir (§11.4). "Otomatik olurdu" alt kümesi (<c>WouldAutoApprove</c> doğru) ayrıca sayılır. Önerisi soru
    /// sırasında boşalan soru (<c>Evaluated.WpfCustomerId</c> dolu, sonraki "Evet" <c>candidate</c> ya da <c>manual</c>,
    /// <c>confirmsProposal</c> yanlış) çelişkidir.</summary>
    [Fact]
    public async Task Celiski_Hayir_Musteri_odemesi_degil_baska_musteri_ve_geri_alma_yeniden_onaylansa_da()
    {
        using var store = new Store();
        var declined = Guid.NewGuid();
        store.Add(store.Evaluated(declined, "awaiting"), store.Simple(BankDecisionActions.Declined, declined));
        var dismissed = Guid.NewGuid();
        store.Add(store.Evaluated(dismissed, "awaiting"), store.Simple(BankDecisionActions.Dismissed, dismissed));
        var other = Guid.NewGuid();
        store.Add(store.Evaluated(other, "awaiting"), store.Confirmed(other, "other-customer", confirmsProposal: false));
        var reconfirmed = Guid.NewGuid();
        store.Add(
            store.Evaluated(reconfirmed, "awaiting", wouldAuto: true),
            store.Confirmed(reconfirmed, "proposal"),
            store.Reverted(reconfirmed, "revert"),
            store.Confirmed(reconfirmed, "proposal"));
        var agreed = Guid.NewGuid();
        store.Add(store.Evaluated(agreed, "awaiting", wouldAuto: true), store.Confirmed(agreed, "proposal"));
        var clearedCandidate = Guid.NewGuid();
        store.Add(store.Evaluated(clearedCandidate, "awaiting"),
            store.Confirmed(clearedCandidate, "candidate", confirmsProposal: false));
        var clearedManual = Guid.NewGuid();
        store.Add(store.Evaluated(clearedManual, "awaiting"), store.Confirmed(clearedManual, "manual", confirmsProposal: false));

        var v = await store.VersionAsync();

        (v.Agreement, v.Contradiction, v.AgreementUnknown, v.Unanswered).Should().Be((1, 6, 0, 0));
        (v.AutoAgreement, v.AutoContradiction).Should().Be((1, 1), "otomatik olurdu alt kümesi");
    }

    /// <summary>Karar 9 (e): uyum, çelişki ve yanıtsız ilk <c>Evaluated</c>'ın <c>RuleVersion</c>'ıyla gruplanır, kararın sürümüyle
    /// değil; olay sayaçları ("Evet", "Hayır") olayın kendi sürümüyle. Sorusu sürüm 2'de sorulup sürüm 3 imajında yanıtlanan
    /// hareketler: uyum ve çelişki sürüm 2'de, "Evet" ve "Hayır" sürüm 3'te.</summary>
    [Fact]
    public async Task Uyum_celiski_ilk_sorunun_RuleVersioninda_karar_olayi_kendi_surumunde()
    {
        using var store = new Store();
        var agreed = Guid.NewGuid();
        store.Add(store.Evaluated(agreed, "awaiting", ruleVersion: 2), store.Confirmed(agreed, "proposal", ruleVersion: 3));
        var declined = Guid.NewGuid();
        store.Add(store.Evaluated(declined, "awaiting", ruleVersion: 2),
            store.Simple(BankDecisionActions.Declined, declined, ruleVersion: 3));

        var asked = await store.VersionAsync(2);
        var answered = await store.VersionAsync(3);

        (asked.Asked, asked.Agreement, asked.Contradiction, asked.Unanswered, asked.Yes, asked.Declined)
            .Should().Be((2, 1, 1, 0, 0, 0), "uyum ve çelişki ilk sorunun sürümünde");
        (answered.Asked, answered.Agreement, answered.Contradiction, answered.Unanswered, answered.Yes, answered.Declined)
            .Should().Be((0, 0, 0, 0, 1, 1), "olay sayaçları olayın kendi sürümünde");
    }

    /// <summary>Karar 9 (e): "Bu dekontun havalesi" (<c>receipt-link</c>) dekontla kapanan kişiyle ölçülür, beklenti seçmez:
    /// <c>confirmsProposal</c> yanlışsa çelişki, doğruysa uyum (sorunun beklentisi dolu, kararınki boş olsa da);
    /// <c>ReceiptClosed</c> uyum (soru yalnız önerinin kişisinde kapanır).</summary>
    [Fact]
    public async Task Dekontla_kapanan_soru_kisiyle_olculur_beklentiye_bakilmaz_ReceiptClosed_uyum()
    {
        using var store = new Store();
        var expectation = Guid.NewGuid();
        var otherPerson = Guid.NewGuid();
        store.Add(store.Evaluated(otherPerson, "awaiting", expectations: [expectation]),
            store.Confirmed(otherPerson, "receipt-link", confirmsProposal: false));
        var samePerson = Guid.NewGuid();
        store.Add(store.Evaluated(samePerson, "awaiting", expectations: [expectation]),
            store.Confirmed(samePerson, "receipt-link", confirmsProposal: true));
        var closed = Guid.NewGuid();
        store.Add(store.Evaluated(closed, "awaiting", expectations: [expectation]), store.ReceiptClosed(closed));

        var v = await store.VersionAsync();

        (v.Agreement, v.Contradiction, v.AgreementUnknown).Should().Be((2, 1, 0));
    }

    /// <summary>Karar 9 (e): önerisi boş ilk soru uyum/çelişki dışıdır, yanıtsızsa yanıtsızda sayılır; geri açılan ("Müşteri ödemesi
    /// değil" → <c>Restored</c>) ve bağı kaldırılan (<c>receipt-link</c> → <c>Reverted(unlink)</c>) soru yanıtsıza döner. Kesim
    /// hareketin ilk <c>Reevaluated</c>'ında biter: sonraki kararlar ilk sorunun kesimine girmez.</summary>
    [Fact]
    public async Task Onerisiz_ilk_soru_uyum_celiski_disi_yanitsiz_ayri_geri_acilan_ve_bag_kaldirilan_yanitsiza_doner()
    {
        using var store = new Store();
        store.Add(store.Evaluated(Guid.NewGuid(), "awaiting", customer: null));
        var candidate = Guid.NewGuid();
        store.Add(store.Evaluated(candidate, "awaiting", customer: null),
            store.Confirmed(candidate, "candidate", confirmsProposal: false));
        var restored = Guid.NewGuid();
        store.Add(
            store.Evaluated(restored, "awaiting"),
            store.Simple(BankDecisionActions.Dismissed, restored),
            store.Simple(BankDecisionActions.Restored, restored));
        var unlinked = Guid.NewGuid();
        store.Add(
            store.Evaluated(unlinked, "awaiting"),
            store.Confirmed(unlinked, "receipt-link"),
            store.Reverted(unlinked, "unlink"));
        var declinedThenReasked = Guid.NewGuid();
        store.Add(
            store.Evaluated(declinedThenReasked, "awaiting"),
            store.Simple(BankDecisionActions.Declined, declinedThenReasked),
            store.Reevaluated(declinedThenReasked),
            store.Confirmed(declinedThenReasked, "proposal"));
        var restoredThenReasked = Guid.NewGuid();
        store.Add(
            store.Evaluated(restoredThenReasked, "awaiting"),
            store.Simple(BankDecisionActions.Dismissed, restoredThenReasked),
            store.Simple(BankDecisionActions.Restored, restoredThenReasked),
            store.Reevaluated(restoredThenReasked),
            store.Confirmed(restoredThenReasked, "proposal"));

        var v = await store.VersionAsync();

        (v.Unanswered, v.Agreement, v.Contradiction, v.AgreementUnknown).Should().Be((4, 0, 1, 0));
        v.ReevalYes.Should().Be(2, "yeniden sorulduktan sonraki \"Evet\"ler reeval kovasında");
    }

    /// <summary>Karar 9 (e): <c>decision</c>'sız (geri alma penceresinde önceki imajın yazdığı), önerili <c>Evaluated</c>'ın kesimi yine
    /// katlanır: son kararı ya da geri alması varsa "uyum bilinmiyor" (uyum ve çelişkiye değil); kararsız kesim hiçbir kovaya girmez,
    /// <c>AskedUnknown</c>'da görünür.</summary>
    [Fact]
    public async Task Anahtarsiz_sorunun_kararlari_uyum_bilinmiyor_kararsiz_kesim_hicbir_kovada()
    {
        using var store = new Store();
        var tx = Guid.NewGuid();
        store.Add(store.Evaluated(tx, decision: null));

        var undecided = await store.VersionAsync();
        (undecided.Unanswered, undecided.AgreementUnknown, undecided.AskedUnknown, undecided.Agreement, undecided.Contradiction)
            .Should().Be((0, 0, 1, 0, 0), "kararsız kesim hiçbir kovada");

        store.Add(store.Confirmed(tx, "proposal"));
        var decided = await store.VersionAsync();
        (decided.AgreementUnknown, decided.Agreement, decided.Contradiction).Should().Be((1, 0, 0));

        store.Add(store.Reverted(tx, "revert"));
        var reverted = await store.VersionAsync();
        (reverted.AgreementUnknown, reverted.Agreement, reverted.Contradiction, reverted.Unanswered).Should().Be((1, 0, 0, 0));
    }

    /// <summary>Karar 9 (d): <c>Evaluated.OrderSetReliable</c> yalnız sorulan nüfusta (<c>unmatched</c>, <c>closedbyreceipt</c> ve
    /// <c>excluded</c> paydada yok), <c>Confirmed.OrderSetReliable</c> (insanın kümesi) ayrı; ikisinde de doğru / yanlış / boş ayrı.
    /// <c>receipt-link</c> ve reeval-sonrası <c>Confirmed</c> (<c>reeval = true</c> ya da <c>Reevaluated</c>'dan sonra) paydada yok.</summary>
    [Fact]
    public async Task OrderSetReliable_yalniz_sorulanda_Evaluated_ve_Confirmed_ayri_bos_ayri_receipt_link_paydada_yok()
    {
        using var store = new Store();
        store.Add(
            store.Evaluated(Guid.NewGuid(), "awaiting", orderSet: true),
            store.Evaluated(Guid.NewGuid(), "awaiting", orderSet: false),
            store.Evaluated(Guid.NewGuid(), "awaiting", orderSet: null),
            store.Evaluated(Guid.NewGuid(), "unmatched", orderSet: false),
            store.Evaluated(Guid.NewGuid(), "closedbyreceipt", orderSet: true),
            store.Evaluated(Guid.NewGuid(), "excluded", orderSet: false),
            store.Confirmed(Guid.NewGuid(), "proposal", orderSet: true),
            store.Confirmed(Guid.NewGuid(), "other-customer", confirmsProposal: false, orderSet: false),
            store.Confirmed(Guid.NewGuid(), "manual", confirmsProposal: false, orderSet: null),
            store.Confirmed(Guid.NewGuid(), "receipt-link", orderSet: true),
            store.Confirmed(Guid.NewGuid(), "proposal", reeval: true, orderSet: true));
        var reasked = Guid.NewGuid();
        store.Add(store.Reevaluated(reasked), store.Confirmed(reasked, "candidate", confirmsProposal: false, orderSet: false));

        var v = await store.VersionAsync();

        v.EvaluatedOrderSet.Should().Be(new BankTriCount(1, 1, 1));
        v.ConfirmedOrderSet.Should().Be(new BankTriCount(1, 1, 1));
    }

    /// <summary>Karar 9 (d) ve Review Focus 5: türü okunamayan <c>Confirmed</c> (bozuk ya da boş <c>DetailsJson</c>, tanınmayan
    /// <c>kind</c>) hiçbir karar sayacına girmez ve <c>ConfirmedOrderSet</c> paydasına da girmez: <c>receipt-link</c> olup olmadığı
    /// bilinmez, payda karar sayaçlarıyla aynı nüfusa bakar (sessizce bir kovaya düşmez).</summary>
    [Fact]
    public async Task Turu_okunamayan_Confirmed_karar_sayaclarina_ve_ConfirmedOrderSet_paydasina_girmez()
    {
        using var store = new Store();
        store.Add(
            store.Raw(BankDecisionActions.Confirmed, Guid.NewGuid(), "{\"kind\":", orderSet: true, customer: Guid.NewGuid()),
            store.Raw(BankDecisionActions.Confirmed, Guid.NewGuid(), json: null, orderSet: false, customer: Guid.NewGuid()),
            store.Confirmed(Guid.NewGuid(), $"kind-{Guid.NewGuid():N}", orderSet: null));

        var v = await store.VersionAsync();

        (v.Yes, v.OtherCustomer, v.ReceiptApprove, v.ReceiptLink, v.ReevalYes, v.ReevalOther, v.ReevalReceipt)
            .Should().Be((0, 0, 0, 0, 0, 0, 0));
        v.ConfirmedOrderSet.Should().Be(new BankTriCount(0, 0, 0));
    }

    /// <summary>S4 planı Karar 7, Review Focus 5: KVKK silmesi olayın <c>WpfCustomerId</c>'sini boşaltır, olay kalır; ölçüm önerili
    /// soruyu <c>proposed</c> anahtarından okur. Önerili ilk soru (<c>proposed</c> doğru, müşteri boşaltılmış) uyum/çelişki
    /// nüfusundadır: "Evet" (<c>proposal</c>, <c>confirmsProposal</c> doğru, kümeler eşit) uyum, "Hayır" çelişki.</summary>
    [Fact]
    public async Task Onerili_soru_olayin_musterisi_bosalsa_da_uyum_celiskide_sayilir()
    {
        using var store = new Store();
        var agreed = Guid.NewGuid();
        store.Add(store.Evaluated(agreed, "awaiting", customer: null, proposed: true),
            store.Confirmed(agreed, "proposal", confirmsProposal: true));
        var declined = Guid.NewGuid();
        store.Add(store.Evaluated(declined, "awaiting", customer: null, proposed: true),
            store.Simple(BankDecisionActions.Declined, declined));

        var v = await store.VersionAsync();

        (v.Agreement, v.Contradiction, v.AgreementUnknown, v.Unanswered).Should().Be((1, 1, 0, 0));
    }

    /// <summary>S4 planı Karar 7: <c>proposed</c> yanlışsa olayın müşterisi dolu olsa da soru önerisizdir, uyum/çelişki dışı; yanıtsızı
    /// yine yanıtsızda.</summary>
    [Fact]
    public async Task Proposed_false_olayda_musteri_dolu_olsa_da_onerisiz()
    {
        using var store = new Store();
        var confirmed = Guid.NewGuid();
        store.Add(store.Evaluated(confirmed, "awaiting", customer: Guid.NewGuid(), proposed: false),
            store.Confirmed(confirmed, "proposal", confirmsProposal: true));
        var declined = Guid.NewGuid();
        store.Add(store.Evaluated(declined, "awaiting", customer: Guid.NewGuid(), proposed: false),
            store.Simple(BankDecisionActions.Declined, declined));
        store.Add(store.Evaluated(Guid.NewGuid(), "awaiting", customer: Guid.NewGuid(), proposed: false));

        var v = await store.VersionAsync();

        (v.Agreement, v.Contradiction, v.AgreementUnknown, v.Unanswered).Should().Be((0, 0, 0, 1));
    }

    /// <summary>(Koruma) S4 planı Karar 7: <c>proposed</c> anahtarsız olay (S3c imajının yazdığı) bugünkü kuralla okunur: müşteri
    /// doluysa önerili, boşsa önerisiz.</summary>
    [Fact]
    public async Task Proposed_anahtarsiz_olayda_WpfCustomerId_kurali()
    {
        using var store = new Store();
        var withCustomer = Guid.NewGuid();
        store.Add(store.Evaluated(withCustomer, "awaiting", customer: Guid.NewGuid()),
            store.Confirmed(withCustomer, "proposal", confirmsProposal: true));
        var withoutCustomer = Guid.NewGuid();
        store.Add(store.Evaluated(withoutCustomer, "awaiting", customer: null),
            store.Simple(BankDecisionActions.Declined, withoutCustomer));

        var v = await store.VersionAsync();

        (v.Agreement, v.Contradiction, v.AgreementUnknown, v.Unanswered).Should().Be((1, 0, 0, 0));
    }

    /// <summary>Uçtan uca (Review Focus 5 son madde): üretimin yazdığı olaylar (S3c Görev 6'nın iki anahtarı) ölçümün okuduğu
    /// biçimdedir. tx1 kullanıcı adlı → <c>EvaluateAsync</c> <c>Awaiting</c> → aynı kişiye <c>ConfirmAsync</c> (<c>proposal</c>; istek
    /// yok, iki küme boş): sorulan, "Evet" ve uyum. tx2 sinyalsiz → <c>Unmatched</c> → "Müşteri ödemesi değil" → geri aç: soru değil,
    /// geri açılan sayılmaz. Lisans, bağlantı ve anahtar <c>BankPaymentDecisionServiceTests.Kit</c> deseninde; kullanıcı adı ve
    /// özet üretilir.</summary>
    [Fact]
    public async Task Uretimin_yazdigi_olaylar_olcumden_gecer_Evet_uyum_geri_acilan_sayilmaz()
    {
        using var store = new Store();
        store.SeedEnabledLicense();
        var username = $"musteri_{Guid.NewGuid():N}";
        var customer = store.AddCustomer(username);
        var tx1 = store.AddTx($"HAVALE {username}", hash: $"{Guid.NewGuid():N}{Guid.NewGuid():N}");
        var tx2 = store.AddTx("EFT GELEN SIPARIS");
        var actor = new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);
        var ct = CancellationToken.None;

        (await store.WithDecisionsAsync(d => d.EvaluateAsync(tx1, BankDecisionSurface.Sink, ct)))
            .Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul");
        (await store.WithDecisionsAsync(d => d.ConfirmAsync(store.LicenseId, tx1.Id,
                new BankConfirmInput(customer, 1, Guid.NewGuid(), null, null, []), actor, store.TenantId,
                DataDestruction.AdminActor, ct)))
            .Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul");
        (await store.WithDecisionsAsync(d => d.EvaluateAsync(tx2, BankDecisionSurface.Sink, ct)))
            .Should().Be(BankEvaluationOutcome.Unmatched, "ön koşul");
        (await store.WithDecisionsAsync(d => d.DismissAsync(store.LicenseId, tx2.Id, 1, Guid.NewGuid(),
                BankDismissReason.OwnTransfer, null, actor, ct)))
            .Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul");
        (await store.WithDecisionsAsync(d => d.RestoreAsync(store.LicenseId, tx2.Id, 2, Guid.NewGuid(), actor, ct)))
            .Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul");

        var summary = await store.ComputeAsync(now: DateTimeOffset.UtcNow);

        var v = summary.Versions.Should().ContainSingle().Subject;
        v.RuleVersion.Should().Be(BankAutoApproveRule.Version);
        (v.Asked, v.AskedUnknown, v.Yes, v.Agreement, v.AgreementUnknown, v.Unanswered, v.Dismissed)
            .Should().Be((1, 0, 1, 1, 0, 0, 0));
        (v.WouldAuto + v.WouldNotAuto).Should().Be(1);
    }

    /// <summary>Taze InMemory deposu (test başına), olay ve satır kurucuları. Olayların anı sırayla ilerler (5 gün önceden, dakika
    /// dakika): sıra <c>(CreatedAt, Id)</c>'den eşitsiz okunur.</summary>
    private sealed class Store : IDisposable
    {
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"bank-decision-metrics-{Guid.NewGuid():N}";
        private int _tick;

        public Store() => Db = NewDb();

        public Guid LicenseId { get; } = Guid.NewGuid();

        public Guid TenantId { get; } = Guid.NewGuid();

        public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;

        public LicenseDbContext Db { get; }

        /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
        public BankOptions Bank { get; } = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

        /// <summary>Alt sınırı tanımlı satış senkronu ayarı.</summary>
        public SalesSyncOptions Sales { get; } = new() { MinClientVersion = "0.9.11" };

        public void Dispose() => Db.Dispose();

        public LicenseDbContext NewDb() =>
            new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(_name, _root).Options);

        public async Task<BankDecisionSummary> ComputeAsync(DateTimeOffset? now = null)
        {
            await using var db = NewDb();
            return await new BankDecisionMetrics(db).ComputeAsync(LicenseId, 30, now ?? Now, CancellationToken.None);
        }

        public async Task<BankRuleVersionCounters> VersionAsync(int ruleVersion = 1) =>
            (await ComputeAsync()).Versions.Should().ContainSingle(v => v.RuleVersion == ruleVersion).Subject;

        public void Add(params BankDecisionEvent[] events)
        {
            Db.BankDecisionEvents.AddRange(events);
            Db.SaveChanges();
        }

        /// <summary>Ham olay: verilen <c>DetailsJson</c>'la (bozuk ya da boş da olabilir).</summary>
        public BankDecisionEvent Raw(string action, Guid? tx, string? json, int ruleVersion = 1, bool? wouldAuto = null,
            bool? orderSet = null, Guid? customer = null, DateTimeOffset? at = null, Guid? license = null) => new()
        {
            Id = Guid.NewGuid(), LicenseId = license ?? LicenseId, CreatedAt = at ?? Now.AddDays(-5).AddMinutes(++_tick), TxId = tx,
            ActorKind = BankDecisionActorKind.System, Surface = BankDecisionSurface.Sink, Action = action, RuleVersion = ruleVersion,
            WouldAutoApprove = wouldAuto, OrderSetReliable = orderSet, WpfCustomerId = customer, DetailsJson = json,
        };

        /// <summary>İlk değerlendirme: üretimin <c>EvaluationDetails</c> biçimi (<c>decision</c> boşsa anahtar yazılmaz: S3c'den önceki
        /// imaj; <paramref name="proposed"/> boşsa <c>proposed</c> anahtarı yazılmaz: S4'ten önceki imaj). Öneri verilmezse üretilir;
        /// <paramref name="customer"/> açıkça boş geçilirse önerisiz.</summary>
        public BankDecisionEvent Evaluated(Guid tx, string? decision, bool? wouldAuto = false, bool? orderSet = null,
            int ruleVersion = 1, DateTimeOffset? at = null, Guid? license = null, Guid[]? expectations = null,
            bool? proposed = null) =>
            Evaluated(tx, decision, Guid.NewGuid(), wouldAuto, orderSet, ruleVersion, at, license, expectations, proposed);

        public BankDecisionEvent Evaluated(Guid tx, string? decision, Guid? customer, bool? wouldAuto = false,
            bool? orderSet = null, int ruleVersion = 1, DateTimeOffset? at = null, Guid? license = null,
            Guid[]? expectations = null, bool? proposed = null) =>
            Raw(BankDecisionActions.Evaluated, tx, EvaluationJson(decision, expectations ?? [], proposed), ruleVersion, wouldAuto,
                orderSet, customer, at, license);

        /// <summary><c>Unmatched → Awaiting</c>: <c>decision</c> hep <c>awaiting</c>, ölçüm değeri açıkça yanlış.</summary>
        public BankDecisionEvent Reevaluated(Guid tx, bool? wouldAuto = false) =>
            Raw(BankDecisionActions.Reevaluated, tx, EvaluationJson("awaiting", []), wouldAuto: wouldAuto, customer: Guid.NewGuid());

        /// <summary>"Evet": üretimin <c>ConfirmDetails</c> biçimi (<paramref name="confirmsProposal"/> boşsa anahtar yazılmaz).</summary>
        public BankDecisionEvent Confirmed(Guid tx, string kind, bool? confirmsProposal = true, bool reeval = false,
            bool? orderSet = null, Guid? customer = null, Guid[]? expectations = null, int ruleVersion = 1) =>
            Raw(BankDecisionActions.Confirmed, tx, ConfirmJson(kind, confirmsProposal, reeval, expectations ?? []),
                ruleVersion, orderSet: orderSet, customer: customer ?? Guid.NewGuid());

        public BankDecisionEvent ReceiptClosed(Guid tx) =>
            Raw(BankDecisionActions.ReceiptClosed, tx, JsonSerializer.Serialize(
                new { decision = "closedbyreceipt", decisionRevision = 2, memoryId = (Guid?)null, learnedFrom = (string?)null }, Web),
                customer: Guid.NewGuid());

        public BankDecisionEvent Reverted(Guid tx, string kind) =>
            Raw(BankDecisionActions.Reverted, tx, JsonSerializer.Serialize(new
            {
                decision = "unmatched", decisionRevision = 3, paymentStatus = "rejected", kind, allocations = Array.Empty<object>(),
                steps = Array.Empty<Guid>(), reopenedReceipts = Array.Empty<Guid>(), shipmentDecisionKept = false, shipped = false,
                recipientPaysFlagSet = false,
            }, Web));

        /// <summary>Karar ve revizyonu taşıyan insan kararı ("Hayır", "Müşteri ödemesi değil", geri açma) ya da karar dışı olay.</summary>
        public BankDecisionEvent Simple(string action, Guid? tx, int ruleVersion = 1, DateTimeOffset? at = null) =>
            Raw(action, tx, JsonSerializer.Serialize(new { decision = "unmatched", decisionRevision = 2 }, Web), ruleVersion, at: at);

        private static string EvaluationJson(string? decision, Guid[] expectations, bool? proposed = null)
        {
            var picks = expectations.Select(id => new { id, version = 1, remaining = 100m }).ToList();
            return (decision, proposed) switch
            {
                (null, _) => JsonSerializer.Serialize(new { expectations = picks, requested = (decimal?)null,
                    receiptPaymentId = (Guid?)null, gapId = (Guid?)null }, Web),
                (_, null) => JsonSerializer.Serialize(new { decision, expectations = picks, requested = (decimal?)null,
                    receiptPaymentId = (Guid?)null, gapId = (Guid?)null }, Web),
                (_, { } value) => JsonSerializer.Serialize(new { decision, proposed = value, expectations = picks,
                    requested = (decimal?)null, receiptPaymentId = (Guid?)null, gapId = (Guid?)null }, Web),
            };
        }

        private static string ConfirmJson(string kind, bool? confirmsProposal, bool reeval, Guid[] expectations)
        {
            var picks = expectations.Select(id => new { id, version = 1, amount = 100m }).ToList();
            return confirmsProposal is { } value
                ? JsonSerializer.Serialize(new { decision = "approved", decisionRevision = 2, kind, reeval, confirmsProposal = value,
                    memoryId = (Guid?)null, learnedFrom = (string?)null, expectations = picks, amount = 100m,
                    shippingReason = (string?)null, shrunk = (object?)null, difference = (decimal?)null }, Web)
                : JsonSerializer.Serialize(new { decision = "approved", decisionRevision = 2, kind, reeval,
                    memoryId = (Guid?)null, learnedFrom = (string?)null, expectations = picks, amount = 100m }, Web);
        }

        /// <summary>Karar katmanı satırı ve hareketi (kaydeder).</summary>
        public void AddRow(PaymentMatchDecision decision, DateTimeOffset occurredAt,
            int? matcherVersion = PaymentMatcher.PersonLevelVersion,
            BankTransactionDirection direction = BankTransactionDirection.Incoming, Guid? license = null)
        {
            var licenseId = license ?? LicenseId;
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
                BankaKodu = "qnb", Direction = direction, Amount = 100m, Currency = "TL", OccurredAt = occurredAt,
                Description = "EFT GELEN", TransactionCode = "FT", FetchedAt = occurredAt,
            };
            Db.BankTransactions.Add(tx);
            Db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Decision = decision, MatcherVersion = matcherVersion, CreatedAt = occurredAt, UpdatedAt = occurredAt,
            });
            Db.SaveChanges();
        }

        /// <summary>Sorular açık lisans (<c>BankPaymentDecisionServiceTests.Kit</c> deseni): bayrak, <c>Since</c> 3 gün önce,
        /// doğrulanmış bağlantı; kimlik alanları üretilir.</summary>
        public void SeedEnabledLicense()
        {
            Db.Licenses.Add(new License
            {
                Id = LicenseId, CustomerId = TenantId, LicenseKey = $"bm-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = Now, ExpiresAt = Now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = Now.AddDays(-3),
            });
            Db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = Now, UpdatedAt = Now,
            });
            Db.SaveChanges();
        }

        public Guid AddCustomer(string username)
        {
            var id = Guid.NewGuid();
            Db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = LicenseId, Platform = "youtube", Username = username, UpdatedAt = DateTimeOffset.UtcNow,
            });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Gelen hareket, bir saat önce (kaydeder).</summary>
        public BankTransaction AddTx(string description, string? hash = null)
        {
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
                BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = 100m, Currency = "TL", OccurredAt = at,
                Description = description, TransactionCode = "FT", FetchedAt = at,
                CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null,
            };
            Db.BankTransactions.Add(tx);
            Db.SaveChanges();
            return tx;
        }

        /// <summary>Karar servisi kendi bağlamında (<see cref="BankServiceGraph.Build"/>, bu depo ve ayarlarla).</summary>
        public async Task<T> WithDecisionsAsync<T>(Func<BankPaymentDecisionService, Task<T>> call)
        {
            await using var db = NewDb();
            return await call(BankServiceGraph.Build(db, Bank, Sales).Decisions);
        }
    }
}
