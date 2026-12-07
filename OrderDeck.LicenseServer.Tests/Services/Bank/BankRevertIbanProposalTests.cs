using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Bir kararın IBAN izini saran yollar (geri alma, bağ kaldırma, hareketi silinmiş onayın geri alınması; "Evet"in ve "Bu dekontun
/// havalesi"nin elle kararı ezmesi) sildikleri IBAN bağından türeyen öbür önerileri boşaltır (son inceleme bulguları B3 ve C1;
/// kontrolcü kararı: tasarım §3'ün "<c>Awaiting</c> satırın önerisini değiştirmez" kuralına dördüncü istisna, ezme kollarını da kapsar;
/// metni <c>docs(bank)</c> işinde; boşaltma izi saran ilkelin içinde). "Evet" C için çift öğretir; aynı özetin öbür havalesi (tetikle
/// yeniden değerlendirilen ya da sonradan ilk kez değerlendirilen) C'yi "IBAN hafızası" ile, uyarısız önerir. Onay geri alınınca
/// (dekont bağı kaldırılınca, hareketi silinmiş onay geri alınınca da) çift silinir; öneri satırda kalsaydı bayat ekrandan verilen
/// "Evet" C'ye ikinci, yanlış bir banka ödemesi yazardı. Elle eşlemenin D için öğrettiği çift de, "Evet" ya da "Bu dekontun havalesi"
/// elle kararı başka müşteriye çevirerek ezince silinir; ondan türeyen D önerisi aynı biçimde bayat kalırdı. Aynı kayıtta KVKK
/// silmesinin kuralı uygulanır (<see cref="BankSubjectScrub.IbanDerivedProposal"/>; kalan bağın kişileri <see cref="IbanBondPersons"/>'ın
/// sayımıyla, silinen çift sayılmaz): öneri boşalır, nedenler önerisiz alt kümeye iner, revizyon +1; bayat "Evet" 409 <c>stale</c>,
/// yazım yok. Önerilen kişinin aynı özete başka bir bağı kalıyorsa (olağan kopyadaki bağ) öneri ve revizyon değişmez; aynı müşteriye
/// verilen "Evet" izi sarmaz, kural koşmaz. Önerisiz soruya dokunulmaz: IBAN'dan türeyen kanıtı, ondan doğan neden ve revizyonu kalır
/// (tanım testi; KVKK'nın önerisiz kolu geri almada koşmaz). InMemory, üretimdeki grafikle (<see cref="BankServiceGraph"/>); lisans
/// <c>enabled</c> tohumlanır (bayrak, <c>Since</c>, bağlantı, geçerli üretilmiş banka anahtarı). Kimlikler, özetler ve kullanıcı adları
/// üretilir.
/// </summary>
public sealed class BankRevertIbanProposalTests
{
    /// <summary>Tetikle yeniden değerlendirilen kol (S3b planı Karar 24): T2 eşleşmeyen, önerisiz; T1'e C için "Evet" C/H çiftini
    /// öğretir, commit sonrası tetik T2'yi C önerisiyle soruya döndürür. T1 geri alınınca çift silinir ve T2'nin önerisi aynı kayıtta
    /// boşalır, revizyon +1. T2'ye eski revizyonla "Evet" 409 <c>stale</c>: banka ödemesi, olay ve çift yazılmaz. Düzeltmeden önce öneri
    /// kalıyor, "Evet" C'ye ikinci banka ödemesini yazıyordu.</summary>
    [Fact]
    public async Task Geri_alma_tetikle_soruya_donen_ayni_ozetin_IBAN_onerisini_bosaltir_bayat_Evet_409()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var customer = kit.AddCustomer();
        var hash = NewHash();
        var confirmed = kit.AddTx(now.AddMinutes(-30), hash);
        var asked = kit.AddTx(now.AddHours(-2), hash);
        foreach (var tx in new[] { confirmed, asked }) kit.AddUnmatchedRow(tx);
        (await kit.ConfirmAsync(confirmed.Id, customer, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok);
        var before = await kit.RowAsync(asked.Id);
        ShouldBeIbanQuestion(before, customer, "ön koşul: Evet'in tetiği aynı özetin eşleşmeyen satırını C önerisiyle soruya döndürdü");

        (await kit.RevertAsync(confirmed.Id, revision: 2)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        (await kit.BondsAsync(hash)).Should().BeEmpty("ön koşul: Evet'in öğrettiği çift silindi");
        await ShouldBeClearedAsync(kit, asked, before);
        await StaleConfirmShouldNotWriteAsync(kit, asked, customer, before.DecisionRevision, hash);
    }

    /// <summary>Tetiksiz kol: T1'e "Evet" C/H çiftini öğrettikten sonra gelen yeni havale (T3) ilk değerlendirmesinde C'yi "IBAN
    /// hafızası" ile önerir. T1 geri alınınca T3'ün önerisi boşalır, revizyon +1; eski revizyonla "Evet" 409 <c>stale</c>, yazım
    /// yok.</summary>
    [Fact]
    public async Task Geri_alma_Evetten_sonra_ilk_kez_degerlendirilen_havalenin_IBAN_onerisini_bosaltir()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var customer = kit.AddCustomer();
        var hash = NewHash();
        var confirmed = kit.AddTx(now.AddHours(-2), hash);
        kit.AddUnmatchedRow(confirmed);
        (await kit.ConfirmAsync(confirmed.Id, customer, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok);
        var later = kit.AddTx(now.AddMinutes(-30), hash, amount: 250m);
        (await kit.EvaluateAsync(later)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: yeni havale soru");
        var before = await kit.RowAsync(later.Id);
        ShouldBeIbanQuestion(before, customer, "ön koşul: yeni havale C'yi Evet'in öğrettiği çiftten önerir");

        (await kit.RevertAsync(confirmed.Id, revision: 2)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        (await kit.BondsAsync(hash)).Should().BeEmpty("ön koşul: Evet'in öğrettiği çift silindi");
        await ShouldBeClearedAsync(kit, later, before);
        await StaleConfirmShouldNotWriteAsync(kit, later, customer, before.DecisionRevision, hash);
    }

    /// <summary>Korunan kol: C'nin aynı özete başka bir bağı kalıyor (C'nin olağan kopyasındaki bağ; zincir asıl kayda varır,
    /// <see cref="IbanBondPersons"/> onu C'ye sayar). T1'e C için "Evet" C'nin satırına ayrı çift öğretir, tetik T2'yi C önerisiyle soruya
    /// döndürür. T1 geri alınınca öğrettiği çift silinir ama kalan bağ C'yi destekler: T2'nin önerisi, nedenleri ve revizyonu
    /// değişmez (eşleştirici aynı bağla aynı öneriyi yeniden üretirdi).</summary>
    [Fact]
    public async Task Geri_alma_kisinin_kalan_bagi_onerisini_destekliyorsa_oneri_ve_revizyon_degismez()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var customer = kit.AddCustomer();
        var copy = kit.AddCustomer(mergedInto: customer);
        var hash = NewHash();
        var kept = kit.AddBond(copy, hash, IbanMemorySource.HumanApproval, now.AddDays(-5));
        var confirmed = kit.AddTx(now.AddMinutes(-30), hash);
        var asked = kit.AddTx(now.AddHours(-2), hash);
        foreach (var tx in new[] { confirmed, asked }) kit.AddUnmatchedRow(tx);
        (await kit.ConfirmAsync(confirmed.Id, customer, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok);
        (await kit.BondsAsync(hash)).Select(b => (b.WpfCustomerId, b.SourceBankTransactionId)).Should().BeEquivalentTo(new[]
        {
            (copy, (Guid?)null), (customer, (Guid?)confirmed.Id),
        }, "ön koşul: Evet C'nin satırına ayrı çift öğretti, kopyadaki bağ duruyor");
        var before = await kit.RowAsync(asked.Id);
        ShouldBeIbanQuestion(before, customer, "ön koşul: tetik T2'yi C önerisiyle soruya döndürdü");

        (await kit.RevertAsync(confirmed.Id, revision: 2)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        (await kit.BondsAsync(hash)).Select(b => b.Id).Should().Equal(new[] { kept }, "öğretilen çift silindi, kopyadaki bağ kalır");
        (await kit.RowAsync(asked.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction),
            "kalan bağ C'yi destekliyor: öneri, nedenler ve revizyon değişmez");
    }

    /// <summary>Bağ kaldırma kolu (tasarım §11.3, Karar 14): T1 "Bu dekontun havalesi" ile kapandı, gölge öğrenme C/H çiftini öğretti
    /// (<c>HumanApproval</c>). Sonra gelen havale C'yi o çiftten önerir. Bağ kaldırılınca çift silinir, yeni havalenin önerisi boşalır,
    /// revizyon +1; eski revizyonla "Evet" 409 <c>stale</c>, yazım yok.</summary>
    [Fact]
    public async Task Bag_kaldirma_sildigi_ciftten_turemis_oneriyi_bosaltir()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var customer = kit.AddCustomer();
        var hash = NewHash();
        var linked = kit.AddTx(now.AddHours(-3), hash);
        kit.AddUnmatchedRow(linked);
        var receipt = kit.AddApprovedReceipt(customer, linked.Amount, linked.OccurredAt.AddMinutes(10));
        (await kit.ConfirmAsync(linked.Id, customer, revision: 1, receipt.Id, PaymentStatus.Approved)).Decision
            .Should().Be(PaymentMatchDecision.ClosedByReceipt, "ön koşul: Bu dekontun havalesi");
        (await kit.BondsAsync(hash)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            WpfCustomerId = customer, LearnedFrom = IbanMemorySource.HumanApproval, SourceBankTransactionId = (Guid?)linked.Id,
        }, "ön koşul: gölge öğrenme çifti öğretti");
        var later = kit.AddTx(now.AddMinutes(-30), hash, amount: 250m);
        (await kit.EvaluateAsync(later)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: yeni havale soru");
        var before = await kit.RowAsync(later.Id);
        ShouldBeIbanQuestion(before, customer, "ön koşul: yeni havale C'yi dekont bağının öğrettiği çiftten önerir");

        (await kit.RevertAsync(linked.Id, revision: 2)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        (await kit.RowAsync(linked.Id)).Decision.Should().Be(PaymentMatchDecision.Unmatched, "ön koşul: bağ kaldırıldı");
        (await kit.BondsAsync(hash)).Should().BeEmpty("ön koşul: bağın öğrettiği çift silindi");
        await ShouldBeClearedAsync(kit, later, before);
        await StaleConfirmShouldNotWriteAsync(kit, later, customer, before.DecisionRevision, hash);
    }

    /// <summary>Hareketi silinmiş onay kolu (S3b planı Karar 15; geri almanın ortak gövdesi): T1'e "Evet" C/H çiftini öğretti, tetik T2'yi
    /// C önerisiyle soruya döndürdü; T1 ve karar satırı silinir (silme yolunun yerine: öğretilen çift hareketle silinmez, FK yok). Geri
    /// alma ödeme yolundan çifti imha kaydıyla siler; T2'nin önerisi aynı kayıtta boşalır, revizyon +1.</summary>
    [Fact]
    public async Task Hareketi_silinmis_onayin_geri_almasi_sildigi_ciftten_turemis_oneriyi_bosaltir()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var customer = kit.AddCustomer();
        var hash = NewHash();
        var confirmed = kit.AddTx(now.AddMinutes(-30), hash);
        var asked = kit.AddTx(now.AddHours(-2), hash);
        foreach (var tx in new[] { confirmed, asked }) kit.AddUnmatchedRow(tx);
        (await kit.ConfirmAsync(confirmed.Id, customer, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok);
        var before = await kit.RowAsync(asked.Id);
        ShouldBeIbanQuestion(before, customer, "ön koşul: tetik T2'yi C önerisiyle soruya döndürdü");
        await kit.DeleteTransactionAsync(confirmed.Id);
        (await kit.BondsAsync(hash)).Should().ContainSingle("ön koşul: öğretilen çift hareketle silinmez");

        var reply = await kit.RevertAsync(confirmed.Id, revision: null);

        (reply.Kind, reply.Decision, reply.PaymentStatus).Should().Be(
            (BankDecisionReplyKind.Ok, (PaymentMatchDecision?)null, (PaymentStatus?)PaymentStatus.Rejected),
            "ön koşul: ödeme yolundan geri alındı");
        (await kit.BondsAsync(hash)).Should().BeEmpty("ön koşul: öğretilen çift imha kaydıyla silindi");
        await ShouldBeClearedAsync(kit, asked, before);
    }

    /// <summary>Önerisiz soruya dokunulmaz (tanım testi): KVKK'nın önerisiz kolu (önerisiz satırın IBAN'dan türeyen kanıtının
    /// boşalması) geri almada koşmaz. Özet D ve E'ye bağlı. Kullanıcı adsız T4 önerisiz sorudur: kanıtı <c>iban-memory-shared:2</c>,
    /// nedeni <c>IbanShared</c>. Açıklaması U'nun kullanıcı adını taşıyan T5'in IBAN'ı U'da değil: kanıtı
    /// <c>conflict:username=…,iban-memory</c>, nedeni <c>IbanOtherCustomer</c>. T1'e C için "Evet" C/H çiftini öğretir; ardından gelen T6
    /// ilk değerlendirmesinde özeti üç kişide görür (<c>iban-memory-shared:3</c>: kanıtı silinecek çifte dayanır). Geri alma C/H'yi
    /// siler; üç sorunun kanıtı, nedeni ve revizyonu değişmez (açık ekran bayat sayılmaz). Önerisiz soruda yanlış banka ödemesi tehlikesi
    /// yok (yayıncı kişiyi kendisi seçer); kalan bağların yine doğurduğu uyarı silinseydi paylaşımlı IBAN'da en gerekli yerde kaybolur,
    /// satırın nedenleri özet durumuyla (<c>Shared</c> kalır) çelişirdi. Bedeli T6: kanıtı silinen kişiyi de sayar, uyarı fazla kalır
    /// (temkinli yön; soru yeniden değerlendirilmez). Önceki kural (KVKK'nınki aynen) üçünün kanıtını ve nedenini boşaltıp revizyonu
    /// artırıyordu.</summary>
    [Fact]
    public async Task Geri_alma_onerisiz_sorunun_IBAN_kanitina_nedenine_ve_revizyonuna_dokunmaz()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var username = $"u_{Guid.NewGuid():N}";
        kit.AddCustomer(username: username);
        var bonded = new[] { kit.AddCustomer(), kit.AddCustomer() };
        var customer = kit.AddCustomer();
        var hash = NewHash();
        foreach (var person in bonded) kit.AddBond(person, hash, IbanMemorySource.HumanApproval, now.AddDays(-5));
        var shared = kit.AddTx(now.AddHours(-3), hash, amount: 250m);
        var conflict = kit.AddTx(now.AddHours(-2), hash, amount: 300m, description: $"HAVALE {username}");
        foreach (var tx in new[] { shared, conflict })
            (await kit.EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: önerisiz, adaylı soru");
        var confirmed = kit.AddTx(now.AddMinutes(-30), hash);
        kit.AddUnmatchedRow(confirmed);
        (await kit.ConfirmAsync(confirmed.Id, customer, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok);
        var late = kit.AddTx(now.AddMinutes(-10), hash, amount: 350m);
        (await kit.EvaluateAsync(late)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: önerisiz, adaylı soru");
        var asked = new[]
        {
            (Tx: shared, Evidence: "iban-memory-shared:2", Reason: BankAskReason.IbanShared),
            (Tx: conflict, Evidence: $"conflict:username={BankTextNormalizer.UsernameKey(username)},iban-memory",
                Reason: BankAskReason.IbanOtherCustomer),
            (Tx: late, Evidence: "iban-memory-shared:3", Reason: BankAskReason.IbanShared),
        };
        var before = new Dictionary<Guid, PaymentMatch>();
        foreach (var (tx, evidence, reason) in asked)
        {
            before[tx.Id] = await kit.RowAsync(tx.Id);
            before[tx.Id].Should().BeEquivalentTo(new
            {
                Decision = PaymentMatchDecision.Awaiting,
                Status = PaymentMatchStatus.NoProposal,
                ProposedWpfCustomerId = (Guid?)null,
                Evidence = evidence,
                AskReasons = reason.ToString(),
            }, $"ön koşul: önerisiz soru, {reason} kanıttan doğar (Evet'in tetiği soruya dokunmaz)");
        }

        (await kit.RevertAsync(confirmed.Id, revision: 2)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        (await kit.BondsAsync(hash)).Select(b => b.WpfCustomerId).Should().BeEquivalentTo(bonded,
            "ön koşul: öğretilen C/H silindi; kalan bağlar özeti D ile E arasında ortak kılar, IBAN U'da değil");
        (await kit.Db.BankIbanStates.AsNoTracking().SingleAsync(s => s.LicenseId == kit.LicenseId && s.IbanHash == hash))
            .Shared.Should().BeTrue("ön koşul: geri alma Shared'i indirmez");
        foreach (var (tx, _, reason) in asked)
            (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(before[tx.Id], o => o.Excluding(m => m.BankTransaction),
                $"önerisiz soruya dokunulmaz: kanıt, {reason} ve revizyon kalır");
    }

    /// <summary>"Evet"in ezme kolu (son inceleme bulgusu C1; S3b planı Karar 2): T1 değerlendirmeden önce D'ye elle eşlenmiş eşleşmeyen
    /// satırdır (karar anı dolu, dekontsuz), elle eşleme D/H çiftini öğretmiş. Sonra gelen T2 ilk değerlendirmesinde D'yi "IBAN
    /// hafızası" ile önerir. T1'e C için "Evet" elle kararı ezer: izi kaldırma kuralıyla sarılır, D/H silinir, C/H öğretilir; T2'nin
    /// önerisi aynı kayıtta boşalır, revizyon +1. T2'ye eski revizyonla "Evet" 409 <c>stale</c>: D'ye banka ödemesi, olay ve çift
    /// yazılmaz. Düzeltmeden önce öneri kalıyor, bayat ekranın "Evet"i D'ye yanlış bir banka ödemesi yazıyordu.</summary>
    [Fact]
    public async Task Evet_elle_karari_ezince_silinen_cifte_dayanan_oneriyi_bosaltir_bayat_Evet_409()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var manual = kit.AddCustomer();
        var chosen = kit.AddCustomer();
        var hash = NewHash();
        var overridden = kit.AddTx(now.AddHours(-2), hash);
        kit.AddManualUnmatchedRow(overridden, manual);
        var later = kit.AddTx(now.AddMinutes(-30), hash, amount: 250m);
        (await kit.EvaluateAsync(later)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: yeni havale soru");
        var before = await kit.RowAsync(later.Id);
        ShouldBeIbanQuestion(before, manual, "ön koşul: yeni havale D'yi elle eşlemenin öğrettiği çiftten önerir");

        (await kit.ConfirmAsync(overridden.Id, chosen, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        (await kit.BondsAsync(hash)).Select(b => (b.WpfCustomerId, b.LearnedFrom, b.SourceBankTransactionId)).Should().Equal(
            new[] { (chosen, IbanMemorySource.BankConfirm, (Guid?)overridden.Id) },
            "ön koşul: elle kararın öğrettiği D/H silindi, C/H öğretildi");
        await ShouldBeClearedAsync(kit, later, before);
        await StaleConfirmShouldNotWriteAsync(kit, later, manual, before.DecisionRevision, hash);
    }

    /// <summary>"Bu dekontun havalesi"nin ezme kolu (son inceleme bulgusu C1; S3b planı Karar 2, 10): kurulum "Evet"in ezme kolununki.
    /// T1'e müşterisi C olan onaylı, hiçbir harekete bağlanmamış aday dekontla "Bu dekontun havalesi" elle kararı ezer: D/H silinir,
    /// gölge öğrenme C/H'yi öğretir (<c>HumanApproval</c>); T2'nin önerisi aynı kayıtta boşalır, revizyon +1; eski revizyonla "Evet" 409
    /// <c>stale</c>, yazım yok.</summary>
    [Fact]
    public async Task Bu_dekontun_havalesi_elle_karari_ezince_silinen_cifte_dayanan_oneriyi_bosaltir_bayat_Evet_409()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var manual = kit.AddCustomer();
        var chosen = kit.AddCustomer();
        var hash = NewHash();
        var overridden = kit.AddTx(now.AddHours(-2), hash);
        kit.AddManualUnmatchedRow(overridden, manual);
        var later = kit.AddTx(now.AddMinutes(-30), hash, amount: 250m);
        (await kit.EvaluateAsync(later)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: yeni havale soru");
        var before = await kit.RowAsync(later.Id);
        ShouldBeIbanQuestion(before, manual, "ön koşul: yeni havale D'yi elle eşlemenin öğrettiği çiftten önerir");
        var receipt = kit.AddApprovedReceipt(chosen, overridden.Amount, overridden.OccurredAt.AddMinutes(10));

        (await kit.ConfirmAsync(overridden.Id, chosen, revision: 1, receipt.Id, PaymentStatus.Approved)).Decision
            .Should().Be(PaymentMatchDecision.ClosedByReceipt, "ön koşul: Bu dekontun havalesi");

        (await kit.BondsAsync(hash)).Select(b => (b.WpfCustomerId, b.LearnedFrom, b.SourceBankTransactionId)).Should().Equal(
            new[] { (chosen, IbanMemorySource.HumanApproval, (Guid?)overridden.Id) },
            "ön koşul: elle kararın öğrettiği D/H silindi, gölge öğrenme C/H'yi öğretti");
        await ShouldBeClearedAsync(kit, later, before);
        await StaleConfirmShouldNotWriteAsync(kit, later, manual, before.DecisionRevision, hash);
    }

    /// <summary>Ezme kolunun korunan kolu (koruma): D'nin aynı özete başka bir bağı da var (D'nin olağan kopyasında, başka bir havaleden,
    /// T0'dan öğrenilmiş; zincir asıl kayda varır, <see cref="IbanBondPersons"/> onu D'ye sayar). T1'e C için "Evet" elle kararın
    /// öğrettiği D/H'yi siler, ama kalan bağ D'yi destekler: T2'nin önerisi, nedenleri ve revizyonu değişmez (eşleştirici aynı bağla
    /// aynı öneriyi yeniden üretirdi).</summary>
    [Fact]
    public async Task Evet_elle_karari_ezince_kisinin_kalan_bagi_onerisini_destekliyorsa_oneri_ve_revizyon_degismez()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var manual = kit.AddCustomer();
        var copy = kit.AddCustomer(mergedInto: manual);
        var chosen = kit.AddCustomer();
        var hash = NewHash();
        var teaching = kit.AddTx(now.AddDays(-5), hash);
        kit.AddBond(copy, hash, IbanMemorySource.ManualMatch, now.AddDays(-5), sourceTx: teaching.Id);
        var overridden = kit.AddTx(now.AddHours(-2), hash);
        kit.AddManualUnmatchedRow(overridden, manual);
        var later = kit.AddTx(now.AddMinutes(-30), hash, amount: 250m);
        (await kit.EvaluateAsync(later)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: yeni havale soru");
        var before = await kit.RowAsync(later.Id);
        ShouldBeIbanQuestion(before, manual, "ön koşul: yeni havale D'yi IBAN hafızasıyla önerir");

        (await kit.ConfirmAsync(overridden.Id, chosen, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        (await kit.BondsAsync(hash)).Select(b => (b.WpfCustomerId, b.SourceBankTransactionId)).Should().BeEquivalentTo(new[]
        {
            (copy, (Guid?)teaching.Id), (chosen, (Guid?)overridden.Id),
        }, "ön koşul: elle kararın öğrettiği D/H silindi, kopyadaki bağ kalır, C/H öğretildi");
        (await kit.RowAsync(later.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction),
            "kalan bağ D'yi destekliyor: öneri, nedenler ve revizyon değişmez");
    }

    /// <summary>Aynı müşteri (koruma; S3b planı Karar 2): T1'e D için "Evet" elle kararı başka müşteriye çevirmez, ize dokunulmaz: D/H
    /// silinmez, "Evet"in kuralıyla yükselir. Bağ silinmediği için kural koşmaz: T2'nin önerisi, nedenleri ve revizyonu değişmez.</summary>
    [Fact]
    public async Task Evet_ayni_musteriye_verilince_iz_sarilmaz_oneri_ve_revizyon_degismez()
    {
        using var kit = new Kit();
        var now = DateTimeOffset.UtcNow;
        var manual = kit.AddCustomer();
        var hash = NewHash();
        var overridden = kit.AddTx(now.AddHours(-2), hash);
        kit.AddManualUnmatchedRow(overridden, manual);
        var later = kit.AddTx(now.AddMinutes(-30), hash, amount: 250m);
        (await kit.EvaluateAsync(later)).Should().Be(BankEvaluationOutcome.Awaiting, "ön koşul: yeni havale soru");
        var before = await kit.RowAsync(later.Id);
        ShouldBeIbanQuestion(before, manual, "ön koşul: yeni havale D'yi elle eşlemenin öğrettiği çiftten önerir");

        (await kit.ConfirmAsync(overridden.Id, manual, revision: 1)).Kind.Should().Be(BankDecisionReplyKind.Ok);

        (await kit.BondsAsync(hash)).Select(b => (b.WpfCustomerId, b.LearnedFrom, b.SourceBankTransactionId)).Should().Equal(
            new[] { (manual, IbanMemorySource.BankConfirm, (Guid?)overridden.Id) },
            "ön koşul: aynı müşteride iz sarılmaz, çift yükselir");
        (await kit.RowAsync(later.Id)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction),
            "bağ silinmedi: öneri, nedenler ve revizyon değişmez");
    }

    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Satır C'yi "IBAN hafızası" ile öneren sorudur (karar anı ve dekont boş).</summary>
    private static void ShouldBeIbanQuestion(PaymentMatch row, Guid customer, string because) =>
        row.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)customer,
            Layer = PaymentMatchLayer.IbanMemory,
            SupportedByIbanMemory = true,
            DecidedAt = (DateTimeOffset?)null,
            PaymentId = (Guid?)null,
        }, because);

    /// <summary>KVKK'nın kuralı soruya yazdı: öneri, katman, güven, IBAN desteği ve kanıt boş, <c>NoProposal</c>; nedenler önerisiz alt
    /// kümede (yalnız dekont ve yaş nedenleri kalır); revizyon +1; satır soru kalır, karar anı ve dekont boş.</summary>
    private static async Task ShouldBeClearedAsync(Kit kit, BankTransaction tx, PaymentMatch before) =>
        (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = before.DecisionRevision + 1,
            Status = PaymentMatchStatus.NoProposal,
            ProposedWpfCustomerId = (Guid?)null,
            Layer = PaymentMatchLayer.None,
            Confidence = 0m,
            SupportedByIbanMemory = false,
            Evidence = (string?)null,
            AskReasons = BankAskReasons.Format(BankAskReasons.Parse(before.AskReasons)
                .Where(r => r is BankAskReason.ReceiptOtherCustomer or BankAskReason.TooOld)),
            DecidedAt = (DateTimeOffset?)null,
            PaymentId = (Guid?)null,
        }, "silinen bağdan türeyen öneri boşalır: soru önerisiz sorulur, bayat ekranın revizyonu tutmaz");

    /// <summary>Bayat ekrandan (öneri boşalmadan önceki revizyonla) önerilmiş kişiye "Evet": 409 <c>stale</c>; banka ödemesi, karar olayı
    /// ve çift yazılmaz (özetin bağları aynı kalır).</summary>
    private static async Task StaleConfirmShouldNotWriteAsync(Kit kit, BankTransaction tx, Guid customer, int shownRevision,
        string hash)
    {
        var events = (await kit.EventsAsync(tx.Id)).Count;
        var bonds = await kit.BondsAsync(hash);

        (await kit.ConfirmAsync(tx.Id, customer, shownRevision)).Kind.Should().Be(BankDecisionReplyKind.Stale,
            "bayat ekranın Evet'i silinen bağın kişisine yanlış bir banka ödemesi yazmaz");

        (await kit.BankPaymentsAsync(tx.Id)).Should().BeEmpty("banka ödemesi yazılmaz");
        (await kit.EventsAsync(tx.Id)).Should().HaveCount(events, "karar olayı yazılmaz");
        (await kit.BondsAsync(hash)).Should().BeEquivalentTo(bonds, o => o.Excluding(m => m.License), "çift yazılmaz");
    }

    /// <summary>
    /// <c>enabled</c> lisans (bayrak, <c>Since</c> 60 gün önce, <c>Verified</c> bağlantı, geçerli üretilmiş banka anahtarı; otomatik
    /// onay kapalı) ve tek InMemory deposu. <see cref="Db"/> tohum ve izlemesiz doğrulama içindir; her karar kendi bağlamında, üretimdeki
    /// grafikle koşar (<see cref="BankServiceGraph"/>).
    /// </summary>
    private sealed class Kit : IDisposable
    {
        private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);

        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"revert-iban-proposal-{Guid.NewGuid():N}";

        public Kit()
        {
            Db = NewDb();
            var now = DateTimeOffset.UtcNow;
            Db.Licenses.Add(new License
            {
                Id = LicenseId, CustomerId = OwnerId, LicenseKey = $"rip-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = true, BankQuestionsSince = now.AddDays(-60),
            });
            Db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
            Db.SaveChanges();
        }

        public Guid LicenseId { get; } = Guid.NewGuid();

        /// <summary>Kiracı (lisans sahibi).</summary>
        public Guid OwnerId { get; } = Guid.NewGuid();

        /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
        public BankOptions Bank { get; } = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

        public LicenseDbContext Db { get; }

        public void Dispose() => Db.Dispose();

        private LicenseDbContext NewDb() =>
            new(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(_name, _root).Options);

        /// <summary>Sink değerlendirmesi kendi bağlamında.</summary>
        public async Task<BankEvaluationOutcome> EvaluateAsync(BankTransaction tx)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Decisions.EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None);
        }

        /// <summary>"Evet" kendi bağlamında (sahip, panel; istek seçimi boş, istek kimliği üretilir); dekont verilirse dekont kolu.</summary>
        public async Task<BankDecisionReply> ConfirmAsync(Guid txId, Guid customer, int revision, Guid? receipt = null,
            PaymentStatus? receiptStatus = null)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Decisions.ConfirmAsync(LicenseId, txId,
                new BankConfirmInput(customer, revision, Guid.NewGuid(), receipt, receiptStatus, []), OwnerAtPanel, OwnerId,
                DataDestruction.AdminActor, CancellationToken.None);
        }

        /// <summary>Geri alma ya da bağ kaldırma kendi bağlamında (sahip, panel, gerekçe yanlış müşteri; istek kimliği üretilir).</summary>
        public async Task<BankRevertReply> RevertAsync(Guid txId, int? revision)
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank).Decisions.RevertAsync(LicenseId, txId, BankRevertReason.WrongCustomer,
                revision, Guid.NewGuid(), OwnerAtPanel, DataDestruction.AdminActor, CancellationToken.None);
        }

        public Task<PaymentMatch> RowAsync(Guid txId) =>
            Db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == txId);

        public Task<List<CustomerIbanMemory>> BondsAsync(string hash) =>
            Db.CustomerIbanMemories.AsNoTracking().Where(m => m.LicenseId == LicenseId && m.IbanHash == hash).ToListAsync();

        /// <summary>Hareketi onaylatan banka satırları.</summary>
        public Task<List<Payment>> BankPaymentsAsync(Guid txId) =>
            Db.Payments.AsNoTracking().Where(p => p.BankTransactionId == txId && p.Source == PaymentSource.Bank).ToListAsync();

        public Task<List<BankDecisionEvent>> EventsAsync(Guid txId) =>
            Db.BankDecisionEvents.AsNoTracking().Where(e => e.TxId == txId).ToListAsync();

        /// <summary>Müşteri kaydı (kaydeder); <paramref name="mergedInto"/> verilirse onun olağan kopyası. Kullanıcı adı verilmezse
        /// üretilir.</summary>
        public Guid AddCustomer(Guid? mergedInto = null, string? username = null)
        {
            var id = Guid.NewGuid();
            Db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = LicenseId, Platform = "youtube", Username = username ?? $"u_{Guid.NewGuid():N}",
                MergedIntoId = mergedInto, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-10),
            });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Gelen havale (kaydeder): çekim anı işlem anı, özet geçerli IBAN'dan, dışlanmamış kod, TL.</summary>
        public BankTransaction AddTx(DateTimeOffset occurredAt, string hash, decimal amount = 100m, string description = "EFT GELEN")
        {
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
                BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL",
                OccurredAt = occurredAt, Description = description, TransactionCode = "FT", FetchedAt = occurredAt,
                CounterpartyIbanHash = hash, CounterpartyIbanHashValid = true, CounterpartyIbanMasked = "TR.. **** 1234",
            };
            Db.BankTransactions.Add(tx);
            Db.SaveChanges();
            return tx;
        }

        /// <summary>Karar katmanındaki eşleşmeyen satır (kaydeder): öneri yok, kişi düzeyi sürüm, revizyon 1, jeton çekim anı.</summary>
        public void AddUnmatchedRow(BankTransaction tx)
        {
            Db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Evidence = "no-signal", MatcherVersion = PaymentMatcher.PersonLevelVersion,
                Decision = PaymentMatchDecision.Unmatched, DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink,
                CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
            });
            Db.SaveChanges();
        }

        /// <summary>IBAN bağı (kaydeder), kurulma ve son doğrulama anı <paramref name="at"/>; öğreten havale
        /// <paramref name="sourceTx"/> (verilmezse yok). Id'si döner.</summary>
        public Guid AddBond(Guid customer, string hash, IbanMemorySource source, DateTimeOffset at, Guid? sourceTx = null)
        {
            var id = Guid.NewGuid();
            Db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = id, LicenseId = LicenseId, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR..", LearnedFrom = source,
                SourceBankTransactionId = sourceTx, CreatedAt = at, LastConfirmedAt = at,
            });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Değerlendirmeden önce yöneticinin elle eşlediği, değerlendirmenin karar katmanına aldığı eşleşmeyen satır (kaydeder;
        /// S3b planı Karar 2): <c>Unmatched</c>, önerisiz (<c>ManualOnly</c>), gerçek müşteri <paramref name="customer"/>, karar anı
        /// (işlem anından 20 dakika sonra) ve IBAN işareti (işlem anı) dolu, dekont yok, revizyon 1; elle eşlemenin öğrettiği çift
        /// (<c>ManualMatch</c>, öğreten havale bu hareket, kurulma anı karar anı, son doğrulama işlem anı).</summary>
        public void AddManualUnmatchedRow(BankTransaction tx, Guid customer)
        {
            var decidedAt = tx.OccurredAt.AddMinutes(20);
            Db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.ManualOnly,
                Layer = PaymentMatchLayer.None, Evidence = "no-signal", MatcherVersion = PaymentMatcher.PersonLevelVersion,
                ActualWpfCustomerId = customer, DecidedAt = decidedAt, IbanConfirmedAt = tx.OccurredAt,
                Decision = PaymentMatchDecision.Unmatched, DecisionRevision = 1, DecidedVia = BankDecisionSurface.Sink,
                CreatedAt = tx.FetchedAt, UpdatedAt = decidedAt,
            });
            Db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = tx.LicenseId, WpfCustomerId = customer, IbanHash = tx.CounterpartyIbanHash!,
                IbanMasked = "TR..", LearnedFrom = IbanMemorySource.ManualMatch, SourceBankTransactionId = tx.Id,
                CreatedAt = decidedAt, LastConfirmedAt = tx.OccurredAt,
            });
            Db.SaveChanges();
        }

        /// <summary>Düz onayla onaylanmış, hiçbir harekete bağlanmamış dekont (kaydeder; <c>ReceiptHuman</c>).</summary>
        public Payment AddApprovedReceipt(Guid customer, decimal amount, DateTimeOffset paidAt)
        {
            var receipt = new Payment
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, WpfCustomerId = customer, PayerName = "", Amount = amount, PaidAt = paidAt,
                ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved, ApprovalSource = PaymentApprovalSource.ReceiptHuman,
                ApprovedAt = paidAt.AddMinutes(5), CreatedAt = paidAt, UpdatedAt = paidAt.AddMinutes(5),
            };
            Db.Payments.Add(receipt);
            Db.SaveChanges();
            return receipt;
        }

        /// <summary>Silme yolunun yerine (saklama işi, hesap reddi, "Kaldır ve sil"): hareketi ve karar satırını taze bağlamda siler;
        /// ödeme, olaylar ve IBAN bağı kalır (FK yok).</summary>
        public async Task DeleteTransactionAsync(Guid txId)
        {
            await using var db = NewDb();
            db.PaymentMatches.RemoveRange(await db.PaymentMatches.Where(m => m.BankTransactionId == txId).ToListAsync());
            db.BankTransactions.RemoveRange(await db.BankTransactions.Where(t => t.Id == txId).ToListAsync());
            await db.SaveChangesAsync();
        }
    }
}
