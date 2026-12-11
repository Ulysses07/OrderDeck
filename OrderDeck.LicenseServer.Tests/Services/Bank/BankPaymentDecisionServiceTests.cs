using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// Havalenin ilk değerlendirmesi (<see cref="BankPaymentDecisionService.EvaluateAsync"/>; banka havalesi spec'i 2026-10-10 §3
/// "İlk değerlendirme", §2.5, §2.6, §5.1; S3a planı Görev 10, Karar 1-5, 7, 9, 19): hâl ve birebir gölge yol, karar yolunun tek
/// kaydı (satır, karar, IBAN durumu, olay), sorma nedenleri ve <c>Evaluated</c> olayının ölçüm değerleri, idempotens,
/// <c>LastTransferAt</c>, bir kez yeniden deneme ve taramanın 1b'si. Karar 4'ün (1) (karar katmanındaki satıra dokunulmaz), (7)
/// (öneri ya da aday: <c>Awaiting</c>) ve (8) (<c>Unmatched</c>) dalları; Görev 11'in dalları: (2) dışlanan hareket, (3) açıklaması
/// silinmiş satır, (4) önceden dekonta bağlanmış satır (tasarım §3, §4.4: doğrulanmış bağ kapanır, doğrulanmamış bağ çözülür ve
/// sorulur), (5) değerlendirmeden önce yönetici kararı ve (6) gap planı (doğrulanmış tek aday bağlanır, doğrulanmamış aday sorulur).
/// Tohum S2b'nin "okuyucu önce" deseni: lisans <c>BankQuestionsEnabled</c>, <c>Since</c> hareketten önce, bağlantı <c>Verified</c>,
/// geçerli (üretilmiş) banka anahtarı. InMemory: işlem, uygulama kilidi ve tekil indeks yok; onlar
/// <see cref="BankEvaluationRelationalTests"/>'te.
/// </summary>
public sealed class BankPaymentDecisionServiceTests
{
    /// <summary>Bayrak kapalı, hareket <c>Since</c>'ten eski ya da bağlantı durdurulmuş (Karar 1): bugünkü satır yazılır, karar ve
    /// olay yazılmaz. <c>BankIbanState</c> yaratılmaz; var olan satırın <c>LastTransferAt</c>'i ilk ikisinde ilerler,
    /// durdurulmuş bağlantıda ilerlemez (KVKK K-6).</summary>
    [Theory]
    [InlineData("bayrak-kapali")]
    [InlineData("since-oncesi")]
    [InlineData("durdurulmus")]
    public async Task Golge_yol_birebir_karar_ve_olay_yazmaz(string hal)
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = hal switch
        {
            "bayrak-kapali" => new Kit(flag: false),
            "since-oncesi" => new Kit(since: now.AddDays(1)),
            _ => new Kit(connection: ObifinConnectionStatus.Disabled),
        };
        var customer = kit.AddCustomer("ornek_musteri34");
        var seededHash = NewHash();
        var seededAt = now.AddDays(-5);
        kit.AddIbanState(seededHash, seededAt);
        var seeded = kit.AddTx("HAVALE ornek_musteri34", now.AddHours(-2), hash: seededHash);
        var unseeded = kit.AddTx("HAVALE ornek_musteri34", now.AddHours(-1), hash: NewHash());

        foreach (var tx in new[] { seeded, unseeded })
            (await kit.EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.Shadow);

        (await kit.RowsAsync()).Should().HaveCount(2).And.AllSatisfy(row => row.Should().BeEquivalentTo(new
        {
            // Bugünkü satır: eşleştiricinin kullanıcı adı önerisi, kişi düzeyi sürüm.
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)customer,
            Layer = PaymentMatchLayer.UsernameInDescription,
            Confidence = PaymentMatcher.UsernameConfidence,
            Evidence = "username=ornekmusteri34",
            MatcherVersion = (int?)PaymentMatcher.PersonLevelVersion,
            Decision = PaymentMatchDecision.None,
            DecisionRevision = 0,
            AskReasons = (string?)null,
            DecidedVia = (BankDecisionSurface?)null,
        }));
        (await kit.EventsAsync()).Should().BeEmpty("gölge yol olay yazmaz");
        var state = (await kit.Db.BankIbanStates.AsNoTracking().ToListAsync())
            .Should().ContainSingle("gölge yol IBAN durumu yaratmaz").Subject;
        state.IbanHash.Should().Be(seededHash);
        state.LastTransferAt.Should().Be(hal == "durdurulmus" ? seededAt : seeded.OccurredAt,
            "var olan satırın son havalesi gölgede de ilerler; durdurulmuş bağlantının verisi işlenmez");
    }

    /// <summary>Kullanıcı adı önerisi, geçerli özet, IBAN bağı yok, istek yok, satış senkronu Off: <c>Awaiting</c>, revizyon 1,
    /// nedenler enum sırasıyla, karar anı boş (Karar 5). Olay <c>Evaluated</c>, sistem; ölçüm değerleri Karar 9 ve 19'la: öneri var
    /// ama seçim boş, <c>OrderSetReliable</c> yanlış. Satır ve olay tek SaveChanges'te.</summary>
    [Fact]
    public async Task Oneri_Awaiting_revizyon_1_nedenler_ve_olay_tek_kayitta()
    {
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var tx = kit.AddTx("HAVALE ornek_musteri34", hash: NewHash());
        var saves = new SaveRecorder();

        (await kit.EvaluateAsync(tx, BankDecisionSurface.Sink, saves)).Should().Be(BankEvaluationOutcome.Awaiting);

        saves.Saves.Should().Equal(new[] { (Matches: 1, Events: 1) }, "satır ve olay tek SaveChanges'te yazılır");
        var row = (await kit.RowsAsync()).Should().ContainSingle().Subject;
        row.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = 1,
            AskReasons = "UsernameOnly,IbanNotConfirmed,NoExpectation,SalesSyncNotReady",
            DecidedVia = (BankDecisionSurface?)BankDecisionSurface.Sink,
            DecidedAt = (DateTimeOffset?)null,
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)customer,
            Layer = PaymentMatchLayer.UsernameInDescription,
            MatcherVersion = (int?)PaymentMatcher.PersonLevelVersion,
            PaymentId = (Guid?)null,
            ActualWpfCustomerId = (Guid?)null,
        });
        var evaluated = (await kit.EventsAsync()).Should().ContainSingle().Subject;
        evaluated.Should().BeEquivalentTo(new
        {
            LicenseId = kit.LicenseId,
            TxId = (Guid?)tx.Id,
            Action = BankDecisionActions.Evaluated,
            ActorKind = BankDecisionActorKind.System,
            Surface = BankDecisionSurface.Sink,
            WpfCustomerId = (Guid?)customer,
            RuleVersion = 1,
            WouldAutoApprove = (bool?)false,
            OrderSetReliable = (bool?)false,
            AskReasons = row.AskReasons,
            ExpectationId = (Guid?)null,
            PaymentId = (Guid?)null,
            OperatorId = (Guid?)null,
            RequestId = (Guid?)null,
            ReasonCode = (string?)null,
        });
        var details = ReadDetails(evaluated);
        details.Names.Should().Equal("decision", "proposed", "expectations", "requested", "receiptPaymentId", "gapId");
        details.Decision.Should().Be("awaiting", "olay satırın vardığı kararı taşır (S3c planı Karar 9 c)");
        details.Expectations.Should().BeEmpty("istek yok, kural seçmedi");
        (details.Requested, details.ReceiptPaymentId, details.GapId).Should().Be(((decimal?)null, (Guid?)null, (Guid?)null));
    }

    /// <summary>Olayın <c>decision</c>'ı (S3c planı Karar 9 c; ölçümün soru nüfusu): <c>Evaluated</c> satırın vardığı kararı küçük
    /// harfle, <c>DetailsJson</c>'ın ilk anahtarı olarak yazar. Dört hâl: dışlanan hareket (kod <c>CCP</c>, varsayılan dışlama
    /// listesi), sinyalsiz hareket (<c>no-signal</c>), önceden doğrulanmış dekont bağı ve kullanıcı adı önerisi. Kullanıcı adı
    /// üretilir.</summary>
    [Theory]
    [InlineData("excluded")]
    [InlineData("unmatched")]
    [InlineData("closedbyreceipt")]
    [InlineData("awaiting")]
    public async Task Evaluated_olayi_satirin_vardigi_karari_yazar(string hal)
    {
        using var kit = new Kit();
        var username = $"musteri_{Guid.NewGuid():N}";
        var customer = kit.AddCustomer(username);
        BankTransaction tx;
        BankEvaluationOutcome expected;
        switch (hal)
        {
            case "excluded":
                tx = kit.AddTx($"POS {username}", hash: NewHash(), code: "CCP");
                expected = BankEvaluationOutcome.Excluded;
                break;
            case "unmatched":
                tx = kit.AddTx("EFT GELEN SIPARIS");
                expected = BankEvaluationOutcome.Unmatched;
                break;
            case "closedbyreceipt":
                tx = kit.AddTx($"HAVALE {username}", amount: 460m, hash: NewHash());
                await kit.ApproveAsync(kit.AddReceipt(customer, 460m, tx.OccurredAt.AddMinutes(10)));
                (await kit.RowAsync(tx.Id)).Status.Should().Be(PaymentMatchStatus.ConfirmedByHuman,
                    "ön koşul: onay işinin doğrulanmış bağı");
                expected = BankEvaluationOutcome.ClosedByReceipt;
                break;
            default:
                tx = kit.AddTx($"HAVALE {username}", hash: NewHash());
                expected = BankEvaluationOutcome.Awaiting;
                break;
        }

        (await kit.EvaluateAsync(tx)).Should().Be(expected, hal);

        (await kit.RowAsync(tx.Id)).Decision.ToString().ToLowerInvariant().Should().Be(hal, "ön koşul: satırın kararı");
        var details = ReadDetails(await kit.EventAsync(tx.Id));
        details.Names.Should().Equal(new[] { "decision", "proposed", "expectations", "requested", "receiptPaymentId", "gapId" },
            hal);
        details.Decision.Should().Be(hal, "olay satırın vardığı kararı küçük harfle taşır");
    }

    /// <summary>Öneri ve aday yok (kanıt <c>no-signal</c>, <c>ambiguous:2</c>, <c>ambiguous-name:2</c>): <c>Unmatched</c>; olayda
    /// <c>WouldAutoApprove</c> yanlış (kural tutamaz), <c>OrderSetReliable</c> boş (öneri yok; Karar 9, 19).</summary>
    [Fact]
    public async Task Oneri_ve_aday_yoksa_Unmatched()
    {
        using var kit = new Kit();
        kit.AddCustomer("ornek_alici1");
        kit.AddCustomer("ornek_alici2");
        kit.AddCustomer("isim_katmani1", fullName: "Deneme Kisi");
        kit.AddCustomer("isim_katmani2", fullName: "Deneme Kisi");
        var cases = new[]
        {
            (Tx: kit.AddTx("EFT GELEN SIPARIS"), Evidence: "no-signal"),
            (Tx: kit.AddTx("HAVALE ornek_alici1 ornek_alici2"), Evidence: "ambiguous:2"),
            (Tx: kit.AddTx("EFT DENEME KISI"), Evidence: "ambiguous-name:2"),
        };

        foreach (var (tx, _) in cases)
            (await kit.EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.Unmatched);

        var rows = (await kit.RowsAsync()).ToDictionary(m => m.BankTransactionId);
        var events = (await kit.EventsAsync()).ToDictionary(e => e.TxId!.Value);
        foreach (var (tx, evidence) in cases)
        {
            rows[tx.Id].Should().BeEquivalentTo(new
            {
                Decision = PaymentMatchDecision.Unmatched,
                DecisionRevision = 1,
                Status = PaymentMatchStatus.NoProposal,
                ProposedWpfCustomerId = (Guid?)null,
                Evidence = evidence,
                AskReasons = (string?)null,
                DecidedVia = (BankDecisionSurface?)BankDecisionSurface.Sink,
            }, evidence);
            events[tx.Id].Should().BeEquivalentTo(new
            {
                Action = BankDecisionActions.Evaluated,
                WouldAutoApprove = (bool?)false,
                OrderSetReliable = (bool?)null,
                WpfCustomerId = (Guid?)null,
                ExpectationId = (Guid?)null,
                AskReasons = (string?)null,
            }, evidence);
            var details = ReadDetails(events[tx.Id]);
            details.Expectations.Should().BeEmpty(evidence);
            details.Requested.Should().BeNull(evidence);
        }
    }

    /// <summary>Önerisiz ama adaylı havale (tasarım §2.4): kullanıcı adsız ortak IBAN (<c>iban-memory-shared:2</c>) ⇒
    /// <c>IbanShared</c>, kullanıcı adı ile IBAN'ın çelişkisi (<c>conflict:</c>) ⇒ <c>IbanOtherCustomer</c>; ikisi de
    /// <c>Awaiting</c>, kişiye bağlı koşullar hesaplanmaz, <c>WouldAutoApprove</c> yanlış.</summary>
    [Fact]
    public async Task Ortak_IBAN_ve_celiski_adaylarla_Awaiting()
    {
        using var kit = new Kit();
        var named = kit.AddCustomer("ornek_musteri34");
        var other = kit.AddCustomer("mehmet_k");
        var shared = NewHash();
        kit.AddBond(named, shared);
        kit.AddBond(other, shared);
        var othersOnly = NewHash();
        kit.AddBond(other, othersOnly);
        var sharedTx = kit.AddTx("EFT GELEN", hash: shared);
        var conflictTx = kit.AddTx("HAVALE ornek_musteri34", hash: othersOnly);

        (await kit.EvaluateAsync(sharedTx)).Should().Be(BankEvaluationOutcome.Awaiting);
        (await kit.EvaluateAsync(conflictTx)).Should().Be(BankEvaluationOutcome.Awaiting);

        foreach (var (tx, evidence, reason) in new[]
                 {
                     (sharedTx, "iban-memory-shared:2", nameof(BankAskReason.IbanShared)),
                     (conflictTx, "conflict:username=ornekmusteri34,iban-memory", nameof(BankAskReason.IbanOtherCustomer)),
                 })
        {
            (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(new
            {
                Decision = PaymentMatchDecision.Awaiting,
                DecisionRevision = 1,
                Status = PaymentMatchStatus.NoProposal,
                ProposedWpfCustomerId = (Guid?)null,
                Evidence = evidence,
                AskReasons = reason,
            }, evidence);
            (await kit.EventAsync(tx.Id)).Should().BeEquivalentTo(new
            {
                WouldAutoApprove = (bool?)false,
                OrderSetReliable = (bool?)null,
                WpfCustomerId = (Guid?)null,
                AskReasons = reason,
            }, evidence);
        }
    }

    /// <summary>Lisansın otomatik onay bayrağı açık ve kural tutuyor (IBAN'ı öneriyi destekliyor, <c>BankConfirm</c> bağı, havaleye
    /// eşit tek uygun beklenti, satış senkronu On ve hazır): yine <c>Awaiting</c> (S3a onaylamaz, S6), neden yok, olayda
    /// <c>WouldAutoApprove</c> ve <c>OrderSetReliable</c> doğru, beklenti kuralın kendi seçimi (<c>RulePick</c>); ödeme yazılmaz.
    /// Tek uygun beklentiden farklı tutar: <c>AmountMismatch</c>, istenen olayın <c>requested</c>'ında (metnin X'i, Karar 7).
    /// İstekten önce, yayın başladıktan sonra onaylanmış tahsissiz ödeme (§5-6(c)): <c>UnlinkedApprovedPayment</c>.</summary>
    [Fact]
    public async Task Otomatik_onay_bayragi_acik_ve_kural_tutsa_da_Awaiting()
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit(mode: SalesSyncMode.On, autoApprove: true);
        var customer = kit.AddCustomer("ornek_musteri34");
        var hash = NewHash();
        kit.AddBond(customer, hash, IbanMemorySource.BankConfirm);
        var stream = kit.AddStream(now.AddHours(-3));
        // Üç sipariş 100'den, istekte kargo kapalı: istenen ve kalan 300.
        var record = kit.AddLease(customer, stream,
            [kit.AddOrder(customer, stream), kit.AddOrder(customer, stream), kit.AddOrder(customer, stream)], now.AddHours(-2));
        var equal = kit.AddTx("HAVALE ornek_musteri34", amount: 300m, hash: hash);

        (await kit.EvaluateAsync(equal)).Should().Be(BankEvaluationOutcome.Awaiting, "bayrak açık ve kural tutsa da S3a onaylamaz");

        (await kit.RowAsync(equal.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            AskReasons = (string?)null,
            PaymentId = (Guid?)null,
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)customer,
            SupportedByIbanMemory = true,
        });
        var evaluated = await kit.EventAsync(equal.Id);
        (evaluated.WouldAutoApprove, evaluated.OrderSetReliable, evaluated.ExpectationId, evaluated.WpfCustomerId)
            .Should().Be(((bool?)true, (bool?)true, (Guid?)record, (Guid?)customer));
        var details = ReadDetails(evaluated);
        details.Expectations.Should().Equal((record, 1, 300m));
        details.Requested.Should().BeNull("tutar kuralı tek eşiti seçti");
        (await kit.Db.Payments.AsNoTracking().CountAsync()).Should().Be(0, "S3a ödeme yazmaz");

        var mismatch = kit.AddTx("HAVALE ornek_musteri34", amount: 250m, hash: hash);
        (await kit.EvaluateAsync(mismatch)).Should().Be(BankEvaluationOutcome.Awaiting);
        (await kit.RowAsync(mismatch.Id)).AskReasons.Should().Be(nameof(BankAskReason.AmountMismatch));
        var mismatchEvent = await kit.EventAsync(mismatch.Id);
        (mismatchEvent.WouldAutoApprove, mismatchEvent.ExpectationId).Should().Be(((bool?)false, (Guid?)null));
        var mismatchDetails = ReadDetails(mismatchEvent);
        mismatchDetails.Requested.Should().Be(300m, "AmountMismatch metninin X'i olaydan okunur");
        mismatchDetails.Expectations.Should().BeEmpty("kural seçmedi");

        kit.AddApprovedPayment(customer, amount: 500m, approvedAt: now.AddHours(-2.5));
        var afterPayment = kit.AddTx("HAVALE ornek_musteri34", amount: 300m, hash: hash);
        (await kit.EvaluateAsync(afterPayment)).Should().Be(BankEvaluationOutcome.Awaiting);
        (await kit.RowAsync(afterPayment.Id)).AskReasons.Should().Be(nameof(BankAskReason.UnlinkedApprovedPayment));
        // İstek "ödenmiş görünüyor": varsayılan seçim boş (OrderSetReliable yanlış), tutar kuralı yine onu seçer; olay kuralın
        // seçimini yazar (uyum ölçümü onu son insan kararıyla karşılaştırır, §11.4), varsayılan seçimi değil.
        var afterPaymentEvent = await kit.EventAsync(afterPayment.Id);
        (afterPaymentEvent.WouldAutoApprove, afterPaymentEvent.OrderSetReliable, afterPaymentEvent.ExpectationId)
            .Should().Be(((bool?)false, (bool?)false, (Guid?)record));
        ReadDetails(afterPaymentEvent).Expectations.Should().Equal((record, 1, 300m));
    }

    /// <summary>Aynı hareket sink'e yeniden gelir (§15 idempotens): karar katmanındaki satıra ikinci değerlendirme dokunmaz (Karar
    /// 4(1)); tek olay, revizyon 1.</summary>
    [Fact]
    public async Task Karar_katmanindaki_satira_ikinci_degerlendirme_dokunmaz()
    {
        using var kit = new Kit();
        kit.AddCustomer("ornek_musteri34");
        var tx = kit.AddTx("HAVALE ornek_musteri34");
        await using var sp = kit.Provider();
        using var sink = new MatchingBankTransactionSink(sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MatchingBankTransactionSink>.Instance);

        await sink.OnNewIncomingAsync(tx, CancellationToken.None);
        var first = (await kit.RowsAsync()).Should().ContainSingle().Subject;
        await sink.OnNewIncomingAsync(tx, CancellationToken.None);

        (first.Decision, first.DecisionRevision, first.DecidedVia)
            .Should().Be((PaymentMatchDecision.Awaiting, 1, (BankDecisionSurface?)BankDecisionSurface.Sink));
        (await kit.RowsAsync()).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(first, o => o.Excluding(m => m.BankTransaction), "ikinci değerlendirme dokunmaz");
        (await kit.EventsAsync()).Should().ContainSingle();
    }

    /// <summary><c>LastTransferAt</c> (tasarım §2.5, Karar 1): karar yolunda kaydın içinde <c>max(eski, min(OccurredAt, now))</c>;
    /// özeti geçersiz harekette de ilerler, eski havaleyle geri gitmez, ileri tarih değerlendirme anına kırpılır; satırı olmayan
    /// özete satır yaratılmaz.</summary>
    [Fact]
    public async Task LastTransferAt_ilerler_geri_gitmez_ileri_tarih_kirpilir_satir_yaratilmaz()
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit(since: now.AddDays(-10));
        var hash = NewHash();
        kit.AddIbanState(hash, now.AddDays(-5));
        var newer = kit.AddTx("EFT GELEN", now.AddDays(-1), hash: hash, hashValid: false);
        var older = kit.AddTx("EFT GELEN", now.AddDays(-3), hash: hash);
        var future = kit.AddTx("EFT GELEN", now.AddDays(2), hash: hash);
        var unknown = kit.AddTx("EFT GELEN", now.AddHours(-1), hash: NewHash());

        await kit.EvaluateAsync(newer);
        (await kit.StateAsync(hash)).LastTransferAt.Should().Be(newer.OccurredAt, "ilerler, özet geçersiz olsa da");
        await kit.EvaluateAsync(older);
        (await kit.StateAsync(hash)).LastTransferAt.Should().Be(newer.OccurredAt, "geri gitmez");
        var before = DateTimeOffset.UtcNow;
        await kit.EvaluateAsync(future);
        var after = DateTimeOffset.UtcNow;
        (await kit.StateAsync(hash)).LastTransferAt.Should().BeOnOrAfter(before)
            .And.BeOnOrBefore(after, "ileri tarih değerlendirme anına kırpılır");
        await kit.EvaluateAsync(unknown);

        (await kit.Db.BankIbanStates.AsNoTracking().CountAsync()).Should().Be(1, "satırı olmayan özete satır yaratılmaz");
        (await kit.RowsAsync()).Should().HaveCount(4)
            .And.OnlyContain(m => m.Decision == PaymentMatchDecision.Unmatched, "dördü de karar yolunda");
    }

    /// <summary>Kayıt iki kez jetonla çakışır (Karar 3): bir kez temiz izleyiciyle yeniden denenir, ikincide hiçbir şey yazılmaz
    /// (<see cref="BankEvaluationOutcome.GaveUp"/>); uyarı logunun özellikleri yalnız hareket Id'si, hata türü ve SQL numarası
    /// (jetonda boş; tasarım §12, S3b planı Karar 4). Ardından taramanın 1b'si satırsız hareketi değerlendirir: hareket 1. aşamanın
    /// 30 günlük penceresinin dışında.</summary>
    [Fact]
    public async Task Iki_cakismada_hicbir_sey_yazilmaz_GaveUp_log_yalniz_Id()
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit(since: now.AddDays(-60));
        kit.AddCustomer("ornek_musteri34");
        var tx = kit.AddTx("HAVALE ornek_musteri34", now.AddDays(-40));
        var conflicts = new ConcurrencyConflicts(times: 2);
        var log = new StateRecorder<BankPaymentDecisionService>();

        await using (var sp = kit.Provider(s => s.AddSingleton<ILogger<BankPaymentDecisionService>>(log), conflicts))
        await using (var scope = sp.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>()
                    .EvaluateAsync(tx, BankDecisionSurface.Sink, CancellationToken.None))
                .Should().Be(BankEvaluationOutcome.GaveUp);

        conflicts.Thrown.Should().Be(2, "bir kez yeniden denenir");
        (await kit.RowsAsync()).Should().BeEmpty("ikinci başarısızlıkta hiçbir şey yazılmaz");
        (await kit.EventsAsync()).Should().BeEmpty();
        var warning = log.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle().Subject;
        warning.Exception.Should().BeNull("istisnanın iletisi değer taşıyabilir");
        warning.Properties.Where(p => p.Key != "{OriginalFormat}").ToDictionary(p => p.Key, p => p.Value)
            .Should().BeEquivalentTo(new Dictionary<string, object?>
            {
                ["TransactionId"] = tx.Id,
                ["ErrorType"] = nameof(DbUpdateConcurrencyException),
                ["SqlNumber"] = null,
            });

        (await kit.SweepAsync()).Should().Be(0, "1. aşama 30 günden eski hareketi seçmez");
        var row = (await kit.RowsAsync()).Should().ContainSingle().Subject;
        (row.Decision, row.DecidedVia).Should().Be((PaymentMatchDecision.Awaiting, (BankDecisionSurface?)BankDecisionSurface.Sweep));
        (await kit.EventsAsync()).Should().ContainSingle().Which.Surface.Should().Be(BankDecisionSurface.Sweep);
    }

    /// <summary>Kilitlenme kurbanı (1205; S3b planı Karar 4, iskelet ortak), kayıttaki iki biçimiyle: prod'un varsayılan yürütme
    /// stratejisinin sardığı <c>InvalidOperationException → DbUpdateException { Inner: 1205 }</c> (<c>sarili</c>; inceleme bulgusu:
    /// süzgeç bu biçimi tanımıyordu) ve sarmalamayan stratejinin <c>DbUpdateException { Inner: 1205 }</c>'i (<c>ciplak</c>). İkisi de
    /// ilk değerlendirmede de <c>Unmatched → Awaiting</c>'de de bir kez yeniden denenir, ikincide hiçbir şey yazılmaz. İki yolun
    /// çakışma logu (bilgi ve uyarı) hata türünü ve SQL numarasını taşır: çıplak biçimde tür adı tekil indeks ihlalinde (2601/2627) ve
    /// 547'de de aynıdır (<c>DbUpdateException</c>), 1205'i onlardan numara ayırır; sarılı biçimde numara iç istisnadan okunur.
    /// İleti ve istisna yazılmaz (tasarım §12). InMemory'de strateji sarmaz, sarılı biçim kancadan hazır gelir; gerçek strateji hattı
    /// <see cref="BankDecisionDeadlockRelationalTests"/>'te.</summary>
    [Theory]
    [InlineData("sarili")]
    [InlineData("ciplak")]
    public async Task Kilitlenme_kurbani_1205_iki_degerlendirme_yolunda_yeniden_denenir_log_SQL_numarasini_tasir(string bicim)
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit();
        var customer = kit.AddCustomer("ornek_musteri34");
        var hash = NewHash();
        var evaluated = kit.AddTx("HAVALE ornek_musteri34");
        var unmatched = kit.AddTx("EFT GELEN", now.AddHours(-2), hash: hash);
        (await kit.EvaluateAsync(unmatched)).Should().Be(BankEvaluationOutcome.Unmatched, "ön koşul: kullanıcı adı ve IBAN bağı yok");
        // Bağ sonradan gelir: yeniden değerlendirme öneri bulur, satırı soruya döndürüp olay yazmak ister.
        kit.AddBond(customer, hash, IbanMemorySource.BankConfirm);
        var rows = await kit.RowsAsync();
        Func<Exception> save = () => new DbUpdateException("test: kilitlenme kurbanı",
            SqlExceptionFactory.Create(1205, "Transaction was deadlocked and has been chosen as the deadlock victim."));
        var deadlocks = new ConcurrencyConflicts(times: 4,
            bicim == "sarili" ? () => new InvalidOperationException("test: geçici hata", save()) : save);
        var log = new StateRecorder<BankPaymentDecisionService>();

        await using (var sp = kit.Provider(s => s.AddSingleton<ILogger<BankPaymentDecisionService>>(log), deadlocks))
        {
            await using (var scope = sp.CreateAsyncScope())
                (await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>()
                        .EvaluateAsync(evaluated, BankDecisionSurface.Sink, CancellationToken.None))
                    .Should().Be(BankEvaluationOutcome.GaveUp);
            await using (var scope = sp.CreateAsyncScope())
                (await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>()
                        .ReevaluateUnmatchedAsync(unmatched.Id, BankDecisionSurface.Sweep, CancellationToken.None))
                    .Should().BeFalse("iki denemede de düştü");
        }

        deadlocks.Thrown.Should().Be(4, "her yol 1205'i bir kez yeniden dener");
        (await kit.RowsAsync()).Should().BeEquivalentTo(rows, o => o.Excluding(m => m.BankTransaction),
            "ikinci başarısızlıkta hiçbir şey yazılmaz");
        (await kit.EventsAsync()).Should().ContainSingle("yalnız ön koşulun olayı").Which.TxId.Should().Be(unmatched.Id);
        log.Entries.Select(e => e.Level)
            .Should().Equal(LogLevel.Information, LogLevel.Warning, LogLevel.Information, LogLevel.Warning);
        log.Entries.Should().OnlyContain(e => e.Exception == null, "istisnanın iletisi değer taşıyabilir");
        log.Entries.Select(e => e.Properties.Where(p => p.Key != "{OriginalFormat}").ToDictionary(p => p.Key, p => p.Value))
            .Should().BeEquivalentTo(new[] { evaluated.Id, evaluated.Id, unmatched.Id, unmatched.Id }
                .Select(id => new Dictionary<string, object?>
                {
                    ["TransactionId"] = id,
                    ["ErrorType"] = bicim == "sarili" ? nameof(InvalidOperationException) : nameof(DbUpdateException),
                    ["SqlNumber"] = 1205,
                }), o => o.WithStrictOrdering());
    }

    /// <summary>Taramanın 1b'si (<see cref="BankEvaluationQueue.Pending"/>): <c>enabled</c> lisansta <c>Since</c>'ten yeni, satırı
    /// olmayan ya da <c>None</c> satırlı hareketi 30 günden eski olsa da değerlendirir (<c>LookbackDays</c> yalnız 1. aşamada);
    /// çekimi <c>FetchGrace</c>'ten yeni hareket sink'in sırasındadır, <c>Since</c>'ten eski hareket gölgede kalır.</summary>
    [Fact]
    public async Task Tarama_karar_bekleyen_None_satirini_30_gunden_eski_olsa_da_secer_FetchGrace_bekler()
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit(since: now.AddDays(-60));
        kit.AddCustomer("ornek_musteri34");
        // Bayrak arada kapalıyken gölgede yazılmış None satır (Since sıfırlanmaz, §3) ve satırsız hareket.
        var oldWithRow = kit.AddTx("HAVALE ornek_musteri34", now.AddDays(-40));
        kit.AddShadowRow(oldWithRow);
        var oldWithoutRow = kit.AddTx("EFT GELEN", now.AddDays(-45));
        var freshlyFetched = kit.AddTx("HAVALE ornek_musteri34", now.AddHours(-1), fetchedAt: now.AddMinutes(-1));
        kit.AddShadowRow(freshlyFetched);
        var beforeSince = kit.AddTx("HAVALE ornek_musteri34", now.AddDays(-61));
        kit.AddShadowRow(beforeSince);

        (await kit.SweepAsync()).Should().Be(0, "1. aşama satırı olan ve 30 günden eski hareketi seçmez");

        var rows = (await kit.RowsAsync()).ToDictionary(m => m.BankTransactionId);
        (rows[oldWithRow.Id].Decision, rows[oldWithRow.Id].DecidedVia)
            .Should().Be((PaymentMatchDecision.Awaiting, (BankDecisionSurface?)BankDecisionSurface.Sweep));
        (rows[oldWithoutRow.Id].Decision, rows[oldWithoutRow.Id].DecidedVia)
            .Should().Be((PaymentMatchDecision.Unmatched, (BankDecisionSurface?)BankDecisionSurface.Sweep));
        rows[freshlyFetched.Id].Decision.Should().Be(PaymentMatchDecision.None, "FetchGrace dolmadan seçilmez");
        rows[beforeSince.Id].Decision.Should().Be(PaymentMatchDecision.None, "Since'ten eski hareket karar katmanına girmez");
        (await kit.EventsAsync()).Select(e => e.TxId).Should().BeEquivalentTo(new Guid?[] { oldWithRow.Id, oldWithoutRow.Id });
    }

    /// <summary>Dışlanan hareket (Karar 4(2); tasarım §3): kodu dışlama listesinde (CCP) ya da para birimi TL/TRY değil (USD).
    /// Açıklamadan bağımsız (kullanıcı adı geçse de öneri yok): <c>Excluded</c>, kanıt <c>excluded:{neden}</c>; olay yazılır, nedenler
    /// boş, <c>WouldAutoApprove</c> boş (Karar 19), beklenti, dekont ve gap alanları boş. IBAN durumunun son havalesi bu değerlendirmede
    /// de ilerler (Karar 1). Değerlendirmeden önce yönetici elle eşlemiş dışlanan harekette (elle eşleme dışlanan kodu kabul eder) hesap
    /// insan kararının üstüne yazılmaz: karar <c>Excluded</c>, kararın alanları ve durumu kalır.</summary>
    [Fact]
    public async Task Dislanan_hareket_Excluded()
    {
        using var kit = new Kit();
        kit.AddCustomer("ornek_musteri34");
        var chosen = kit.AddCustomer("mehmet_k");
        var hash = NewHash();
        kit.AddIbanState(hash, DateTimeOffset.UtcNow.AddDays(-5));
        var pos = kit.AddTx("POS ornek_musteri34", hash: hash, code: "CCP");
        var usd = kit.AddTx("HAVALE ornek_musteri34", currency: "USD");
        var manual = kit.AddTx("POS TAHSILAT", amount: 120m, code: "CCP");
        await kit.ManualMatchAsync(manual.Id, chosen);
        var manualBefore = await kit.RowAsync(manual.Id);
        (manualBefore.Status, manualBefore.ActualWpfCustomerId, manualBefore.Evidence)
            .Should().Be((PaymentMatchStatus.ManualOnly, (Guid?)chosen, "excluded:CCP"), "ön koşul: yönetici kararı");

        (await kit.EvaluateAsync(pos)).Should().Be(BankEvaluationOutcome.Excluded);
        (await kit.EvaluateAsync(usd)).Should().Be(BankEvaluationOutcome.Excluded);
        (await kit.EvaluateAsync(manual)).Should().Be(BankEvaluationOutcome.Excluded);

        var manualRow = await kit.RowAsync(manual.Id);
        manualRow.Should().BeEquivalentTo(manualBefore, o => o.Excluding(m => m.BankTransaction).Excluding(m => m.Decision)
            .Excluding(m => m.DecisionRevision).Excluding(m => m.DecidedVia).Excluding(m => m.UpdatedAt),
            "hesap insan kararının üstüne yazılmaz");
        (manualRow.Decision, manualRow.AskReasons).Should().Be((PaymentMatchDecision.Excluded, (string?)null));
        (await kit.EventAsync(manual.Id)).WouldAutoApprove.Should().BeNull();

        foreach (var (tx, evidence) in new[] { (pos, "excluded:CCP"), (usd, "excluded:currency") })
        {
            (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(new
            {
                Decision = PaymentMatchDecision.Excluded,
                DecisionRevision = 1,
                AskReasons = (string?)null,
                DecidedVia = (BankDecisionSurface?)BankDecisionSurface.Sink,
                DecidedAt = (DateTimeOffset?)null,
                Status = PaymentMatchStatus.NoProposal,
                ProposedWpfCustomerId = (Guid?)null,
                Layer = PaymentMatchLayer.None,
                Evidence = evidence,
                MatcherVersion = (int?)PaymentMatcher.PersonLevelVersion,
            }, evidence);
            var evaluated = await kit.EventAsync(tx.Id);
            evaluated.Should().BeEquivalentTo(new
            {
                Action = BankDecisionActions.Evaluated,
                ActorKind = BankDecisionActorKind.System,
                RuleVersion = BankAutoApproveRule.Version,
                WouldAutoApprove = (bool?)null,
                OrderSetReliable = (bool?)null,
                AskReasons = (string?)null,
                WpfCustomerId = (Guid?)null,
                ExpectationId = (Guid?)null,
            }, evidence);
            var details = ReadDetails(evaluated);
            details.Expectations.Should().BeEmpty(evidence);
            (details.Requested, details.ReceiptPaymentId, details.GapId)
                .Should().Be(((decimal?)null, (Guid?)null, (Guid?)null), evidence);
        }
        (await kit.StateAsync(hash)).LastTransferAt.Should().Be(pos.OccurredAt, "dışlanan havale de bir değerlendirmedir");
    }

    /// <summary>Açık bir dekont gap'i havaleyi tek aday buluyor (Karar 4(6); tasarım §4.4). Dekont başka kişinin ve gönderen adı
    /// açıklamada yok: bağ doğrulanmamış, kurulmaz; gap açık kalır, satır <c>Awaiting</c>, <c>PaymentId</c> boş, koşul 8 tutmaz
    /// (<c>ReceiptOtherCustomer</c>), dekont olayın <c>receiptPaymentId</c>'sinde, gap'i <c>gapId</c>'de. Öneri dekontun kişisiyse bağ
    /// doğrulanmıştır: bağ, gap kapanışı ve IBAN (<c>HumanApproval</c>) kararla aynı kayıtta, <c>ClosedByReceipt</c>,
    /// <c>WouldAutoApprove</c> yanlış (Karar 19), <c>OrderSetReliable</c> öneri dolu olsa da boş (kural hesaplanmaz); dekont satırın
    /// kendisinde, olayın dekont alanları boş.</summary>
    [Fact]
    public async Task Dogrulanmamis_tek_aday_gap_baglanmaz_ReceiptOtherCustomer()
    {
        using var kit = new Kit();
        var named = kit.AddCustomer("ornek_musteri34");
        var other = kit.AddCustomer("mehmet_k");
        var paidAt = DateTimeOffset.UtcNow.AddHours(-3);
        // Onay anında aday hareket yoktu: gap açık.
        var othersReceipt = kit.AddReceipt(other, 480m, paidAt);
        await kit.ApproveAsync(othersReceipt);
        var othersGap = await kit.GapAsync(othersReceipt.Id);
        othersGap.ResolvedAt.Should().BeNull("ön koşul: gap açık");
        var unverified = kit.AddTx("HAVALE ornek_musteri34", paidAt.AddHours(1), amount: 480m);

        (await kit.EvaluateAsync(unverified)).Should().Be(BankEvaluationOutcome.Awaiting);

        var asked = await kit.RowAsync(unverified.Id);
        asked.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = 1,
            PaymentId = (Guid?)null,
            ActualWpfCustomerId = (Guid?)null,
            DecidedAt = (DateTimeOffset?)null,
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)named,
        });
        BankAskReasons.Parse(asked.AskReasons).Should().Contain(BankAskReason.ReceiptOtherCustomer);
        (await kit.GapAsync(othersReceipt.Id)).Should().BeEquivalentTo(othersGap, o => o.Excluding(g => g.License),
            "doğrulanmamış bağ kurulmaz, gap açık kalır");
        var askedEvent = await kit.EventAsync(unverified.Id);
        (askedEvent.WouldAutoApprove, askedEvent.WpfCustomerId).Should().Be(((bool?)false, (Guid?)named));
        var askedDetails = ReadDetails(askedEvent);
        (askedDetails.ReceiptPaymentId, askedDetails.GapId).Should().Be(((Guid?)othersReceipt.Id, (Guid?)othersGap.Id));
        (await kit.Db.CustomerIbanMemories.AsNoTracking().CountAsync()).Should().Be(0);

        var hash = NewHash();
        var ownReceipt = kit.AddReceipt(named, 490m, paidAt);
        await kit.ApproveAsync(ownReceipt);
        var ownGap = await kit.GapAsync(ownReceipt.Id);
        var verified = kit.AddTx("HAVALE ornek_musteri34", paidAt.AddHours(1), amount: 490m, hash: hash);

        (await kit.EvaluateAsync(verified)).Should().Be(BankEvaluationOutcome.ClosedByReceipt);

        var closed = await kit.RowAsync(verified.Id);
        closed.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.ClosedByReceipt,
            DecisionRevision = 1,
            AskReasons = (string?)null,
            DecidedVia = (BankDecisionSurface?)BankDecisionSurface.Sink,
            PaymentId = (Guid?)ownReceipt.Id,
            ActualWpfCustomerId = (Guid?)named,
            Status = PaymentMatchStatus.ConfirmedByHuman,
            ProposedWpfCustomerId = (Guid?)named,
        });
        closed.DecidedAt.Should().NotBeNull("dekont bağının anı (Karar 5)");
        closed.IbanConfirmedAt.Should().NotBeNull("bağı doğrulayan karar işaretlenir");
        var resolvedGap = await kit.GapAsync(ownReceipt.Id);
        (resolvedGap.Id, resolvedGap.ResolvedBankTransactionId).Should().Be((ownGap.Id, (Guid?)verified.Id));
        resolvedGap.ResolvedAt.Should().NotBeNull();
        var bond = await kit.Db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        (bond.WpfCustomerId, bond.IbanHash, bond.LearnedFrom, bond.SourceBankTransactionId)
            .Should().Be((named, hash, IbanMemorySource.HumanApproval, (Guid?)verified.Id));
        var closedEvent = await kit.EventAsync(verified.Id);
        (closedEvent.WouldAutoApprove, closedEvent.AskReasons, closedEvent.WpfCustomerId)
            .Should().Be(((bool?)false, (string?)null, (Guid?)named));
        closedEvent.OrderSetReliable.Should().BeNull("kural hesaplanmaz: öneri dolu olsa da ölçüm değeri boş, Karar 9 soran dallarda");
        var closedDetails = ReadDetails(closedEvent);
        (closedDetails.ReceiptPaymentId, closedDetails.GapId)
            .Should().Be(((Guid?)null, (Guid?)null), "doğrulanmış dekont satırın kendisinde");
    }

    /// <summary>Önceden dekonta bağlanmış <c>None</c> satır (Karar 4(4); tasarım §3, §4.4): sink düşmüş, onay işinin gölge yolu satırı
    /// kendisi yazıp bağlamış (<see cref="Kit.ApproveAsync"/>; prod'da bayrak kapalıyken kurulmuş bağ ya da işin iki plan okuması
    /// arasındaki yarışın kalıntısı: S3b'den beri <c>enabled</c> lisansta iş <c>Since</c>'ten yeni tek adayı önce karar servisine
    /// sorar, S3b planı Karar 12). Öneri dekontun kişisi (<c>ConfirmedByHuman</c>): bağ doğrulanmış, <c>ClosedByReceipt</c>, alanlar
    /// aynı, dekont gap'e
    /// dönmez. Başka kişinin dekontu yalnız tutar ve zamanla (<c>Contradicted</c>): aynı kayıtta bağ çözülür (dekont, gerçek müşteri,
    /// karar anı ve IBAN işareti boş, dekont <c>UnlinkedByAdmin</c> gap'iyle açık), hesap yazılır, satır <c>Awaiting</c>; dekont olayın
    /// <c>receiptPaymentId</c>'sinde, gap'i <c>gapId</c>'de, nedenlerde <c>ReceiptOtherCustomer</c>. Tutar ve zaman bağı IBAN
    /// öğretmediği için IBAN işareti orada zaten boştur; işaretin boşalmasını plan dışı bir kol sınar: yönetici elle eşlemiş (öneri yok,
    /// <c>ManualOnly</c>; IBAN öğretildi, karar işaretli), sayfanın denetim satırı yazılamamış, onay işi aynı müşterinin dekontunu
    /// iliştirmiş. Bağ doğrulanmış değildir (durum, gönderen adı ve denetim tutmaz): çözülür, işaret de boşalır. Yeni hesap orada
    /// dekontun kişisini önerir: koşul 8 tutar, çözülen dekont §5-6(b)'nin izidir (<c>UnlinkedApprovedPayment</c>; kaydedilmiş hâl onu
    /// hâlâ bu satıra bağlı gösterse de). Gap çözümüyle kurulmuş bağı da plan dışı bir kol (koruma) sınar: dekont onayda adaysız
    /// kalmış (<c>NoCandidate</c> gap'i), başka kişinin havalesi bayrak kapalıyken gölgede tek aday olarak bağlanmış; çözme var olan
    /// gap'i yeniden açar (aynı Id, nedeni değişmez, ikinci gap yok), olayın <c>gapId</c>'si o gap. Hiçbir yolda <c>PaymentId</c>'li
    /// <c>Awaiting</c> satır yok.</summary>
    [Fact]
    public async Task Onceden_dogrulanmis_bag_ClosedByReceipt_dogrulanmamis_bag_cozulur_Awaiting()
    {
        using var kit = new Kit();
        var named = kit.AddCustomer("ornek_musteri34");
        var other = kit.AddCustomer("mehmet_k");
        var confirmed = kit.AddTx("HAVALE ornek_musteri34", amount: 460m, hash: NewHash());
        var ownReceipt = kit.AddReceipt(named, 460m, confirmed.OccurredAt.AddMinutes(10));
        await kit.ApproveAsync(ownReceipt);
        var amountOnly = kit.AddTx("HAVALE ornek_musteri34", amount: 470m);
        var othersReceipt = kit.AddReceipt(other, 470m, amountOnly.OccurredAt.AddMinutes(10));
        await kit.ApproveAsync(othersReceipt);
        var confirmedBefore = await kit.RowAsync(confirmed.Id);
        confirmedBefore.Should().BeEquivalentTo(new
        {
            PaymentId = (Guid?)ownReceipt.Id,
            ActualWpfCustomerId = (Guid?)named,
            Status = PaymentMatchStatus.ConfirmedByHuman,
            Decision = PaymentMatchDecision.None,
        }, "ön koşul: onay işinin doğrulanmış bağı");
        confirmedBefore.IbanConfirmedAt.Should().NotBeNull("ön koşul: bağ IBAN'ı öğretti");
        (await kit.RowAsync(amountOnly.Id)).Should().BeEquivalentTo(new
        {
            PaymentId = (Guid?)othersReceipt.Id,
            ActualWpfCustomerId = (Guid?)other,
            Status = PaymentMatchStatus.Contradicted,
            Decision = PaymentMatchDecision.None,
        }, "ön koşul: yalnız tutar ve zamanla bağ");

        (await kit.EvaluateAsync(confirmed)).Should().Be(BankEvaluationOutcome.ClosedByReceipt);
        (await kit.EvaluateAsync(amountOnly)).Should().Be(BankEvaluationOutcome.Awaiting);

        var closed = await kit.RowAsync(confirmed.Id);
        closed.Should().BeEquivalentTo(confirmedBefore, o => o.Excluding(m => m.BankTransaction).Excluding(m => m.Decision)
            .Excluding(m => m.DecisionRevision).Excluding(m => m.DecidedVia).Excluding(m => m.UpdatedAt), "bağın alanları aynı");
        (closed.Decision, closed.DecisionRevision, closed.DecidedVia)
            .Should().Be((PaymentMatchDecision.ClosedByReceipt, 1, (BankDecisionSurface?)BankDecisionSurface.Sink));
        var closedEvent = await kit.EventAsync(confirmed.Id);
        (closedEvent.WouldAutoApprove, closedEvent.AskReasons).Should().Be(((bool?)false, (string?)null));
        (await kit.Db.PaymentMatchGaps.AsNoTracking().AnyAsync(g => g.PaymentId == ownReceipt.Id))
            .Should().BeFalse("doğrulanmış bağın dekontu gap'e dönmez");

        var resolved = await kit.RowAsync(amountOnly.Id);
        resolved.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            DecisionRevision = 1,
            DecidedVia = (BankDecisionSurface?)BankDecisionSurface.Sink,
            PaymentId = (Guid?)null,
            ActualWpfCustomerId = (Guid?)null,
            DecidedAt = (DateTimeOffset?)null,
            IbanConfirmedAt = (DateTimeOffset?)null,
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)named,
        });
        BankAskReasons.Parse(resolved.AskReasons).Should().Contain(BankAskReason.ReceiptOtherCustomer);
        var gap = await kit.GapAsync(othersReceipt.Id);
        (gap.Reason, gap.ResolvedAt, gap.ResolvedBankTransactionId)
            .Should().Be((PaymentMatchGapReason.UnlinkedByAdmin, (DateTimeOffset?)null, (Guid?)null));
        var resolvedEvent = await kit.EventAsync(amountOnly.Id);
        (resolvedEvent.WpfCustomerId, resolvedEvent.AskReasons).Should().Be(((Guid?)named, resolved.AskReasons));
        var details = ReadDetails(resolvedEvent);
        (details.ReceiptPaymentId, details.GapId).Should().Be(((Guid?)othersReceipt.Id, (Guid?)gap.Id));

        // Plan dışı kol (inceleme): yalnız tutar ve zamanla kurulan bağ IBAN öğretmez, yukarıda karar işareti zaten boştu. İşaretin
        // boşalmasını bu kol sınar: sink düşmüşken yönetici elle eşledi (öneri yok, ManualOnly; IBAN öğretildi, karar işaretli),
        // sayfanın BankMatchManual denetimi yazılamadı, onay işi aynı müşterinin dekontunu iliştirdi.
        var unaudited = kit.AddTx("EFT GELEN", amount: 480m, hash: NewHash());
        await kit.ManualMatchAsync(unaudited.Id, other);
        var unauditedReceipt = kit.AddReceipt(other, 480m, unaudited.OccurredAt.AddMinutes(10));
        await kit.ApproveAsync(unauditedReceipt);
        var unauditedBefore = await kit.RowAsync(unaudited.Id);
        unauditedBefore.Should().BeEquivalentTo(new
        {
            PaymentId = (Guid?)unauditedReceipt.Id,
            ActualWpfCustomerId = (Guid?)other,
            Status = PaymentMatchStatus.ManualOnly,
            Decision = PaymentMatchDecision.None,
        }, "ön koşul: dekont denetimi yazılamamış yönetici kararına iliştirildi");
        unauditedBefore.IbanConfirmedAt.Should().NotBeNull("ön koşul: elle eşleme IBAN'ı öğretti, karar işaretli");

        (await kit.EvaluateAsync(unaudited)).Should().Be(BankEvaluationOutcome.Awaiting);

        (await kit.RowAsync(unaudited.Id)).Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            PaymentId = (Guid?)null,
            ActualWpfCustomerId = (Guid?)null,
            DecidedAt = (DateTimeOffset?)null,
            IbanConfirmedAt = (DateTimeOffset?)null,
        }, "denetimsiz karar doğrulama değildir: bağ çözülür, kararın IBAN işareti de boşalır");
        (await kit.GapAsync(unauditedReceipt.Id)).Reason.Should().Be(PaymentMatchGapReason.UnlinkedByAdmin);
        (await kit.RowsAsync()).Should().NotContain(m => m.Decision == PaymentMatchDecision.Awaiting && m.PaymentId != null,
            "PaymentId'si dolu satır hiçbir yolda soru olmaz");
        // Koşul 6(b) (inceleme): yeni hesap elle eşlemenin öğrettiği bağdan dekontun kişisini önerir, koşul 8 tutar. Çözülen dekont
        // commit'ten sonra aynı kişinin bağsız onaylı ödemesidir; kaydedilmiş hâl onu hâlâ bu satıra bağlı gösterse de iz sayılır.
        var unauditedRow = await kit.RowAsync(unaudited.Id);
        unauditedRow.ProposedWpfCustomerId.Should().Be(other, "ön koşul: yeni hesap dekontun kişisini önerir");
        BankAskReasons.Parse(unauditedRow.AskReasons).Should().NotContain(BankAskReason.ReceiptOtherCustomer, "dekont önerinin kişisinin")
            .And.Contain(BankAskReason.UnlinkedApprovedPayment, "aynı kayıtta çözülen dekont kişinin bağsız onaylı ödemesi olur (§5-6(b))");

        // Plan dışı kol (inceleme, koruma): gap çözümüyle kurulmuş bağ. Yukarıdaki bağlar onay anında kuruldu, dekontların gap'i
        // yoktu, çözme yeni UnlinkedByAdmin gap'i yazdı. Burada dekont onayda adaysız kalır (NoCandidate gap'i), başka kişinin aynı
        // tutarlı havalesi bayrak kapalıyken gölgede gelir, gap çözümü onu tek aday bulup yalnız tutar ve zamanla bağlar. Bayrak
        // açılınca çözme var olan gap'i yeniden açar; olayın gapId'si izleyicideki o (değişmiş) gap'tir.
        var gapReceipt = kit.AddReceipt(other, 490m, DateTimeOffset.UtcNow.AddHours(-3));
        await kit.ApproveAsync(gapReceipt);
        var openGap = await kit.GapAsync(gapReceipt.Id);
        (openGap.Reason, openGap.ResolvedAt).Should().Be((PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null),
            "ön koşul: onayda aday yoktu");
        kit.DisableQuestions();
        var gapLinked = kit.AddTx("HAVALE ornek_musteri34", gapReceipt.PaidAt.AddHours(1), amount: 490m);
        (await kit.EvaluateAsync(gapLinked)).Should().Be(BankEvaluationOutcome.Shadow);
        (await kit.RowAsync(gapLinked.Id)).Should().BeEquivalentTo(new
        {
            PaymentId = (Guid?)gapReceipt.Id,
            ActualWpfCustomerId = (Guid?)other,
            Status = PaymentMatchStatus.Contradicted,
            Decision = PaymentMatchDecision.None,
        }, "ön koşul: gölgenin gap çözümü yalnız tutar ve zamanla bağladı");
        var gapResolved = await kit.GapAsync(gapReceipt.Id);
        (gapResolved.Id, gapResolved.ResolvedBankTransactionId).Should().Be((openGap.Id, (Guid?)gapLinked.Id), "ön koşul: gap çözüldü");
        kit.EnableQuestions();

        (await kit.EvaluateAsync(gapLinked)).Should().Be(BankEvaluationOutcome.Awaiting);

        var unlinked = await kit.RowAsync(gapLinked.Id);
        unlinked.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            PaymentId = (Guid?)null,
            ActualWpfCustomerId = (Guid?)null,
            DecidedAt = (DateTimeOffset?)null,
            Status = PaymentMatchStatus.Proposed,
            ProposedWpfCustomerId = (Guid?)named,
        }, "gap çözümünün doğrulanmamış bağı da çözülür");
        BankAskReasons.Parse(unlinked.AskReasons).Should().Contain(BankAskReason.ReceiptOtherCustomer);
        (await kit.Db.PaymentMatchGaps.AsNoTracking().CountAsync(g => g.PaymentId == gapReceipt.Id))
            .Should().Be(1, "var olan gap yeniden açılır, ikinci gap yazılmaz");
        var reopened = await kit.GapAsync(gapReceipt.Id);
        (reopened.Id, reopened.Reason, reopened.ResolvedAt, reopened.ResolvedBankTransactionId).Should().Be(
            (openGap.Id, PaymentMatchGapReason.NoCandidate, (DateTimeOffset?)null, (Guid?)null),
            "aynı gap açılır, nedeni değişmez");
        var reopenedDetails = ReadDetails(await kit.EventAsync(gapLinked.Id));
        (reopenedDetails.ReceiptPaymentId, reopenedDetails.GapId).Should().Be(((Guid?)gapReceipt.Id, (Guid?)openGap.Id),
            "olayın gap'i yeniden açılan gap");
    }

    /// <summary>Açıklaması silinmiş <c>None</c> satır (Karar 4(3); tasarım §3, §12): önerisi hesaplanmaz. Dekonta bağlıysa
    /// <c>ClosedByReceipt</c>, bağın alanları kalır (bağ yalnız tutar ve zamanla kurulmuş olsa da: dal (4)'ten önce gelir); değilse
    /// <c>Unmatched</c> ve gölgeden kalan öneri boşalır (decline kuralı: öneri, katman, güven, kanıt ve IBAN desteği; silinen metnin
    /// izi kalmaz). Satırı olmayan hareket de önerisiz <c>Unmatched</c> olur: IBAN hafızası öneri üretebilirdi, okunmaz.</summary>
    [Fact]
    public async Task Aciklamasi_silinmis_None_satir_bagliysa_ClosedByReceipt_degilse_Unmatched_oneri_bosalir()
    {
        using var kit = new Kit(flag: false);
        var named = kit.AddCustomer("ornek_musteri34");
        var other = kit.AddCustomer("mehmet_k");
        var hash = NewHash();
        kit.AddBond(named, hash);
        // Bayrak kapalıyken gölgede yazılmış, IBAN destekli kullanıcı adı önerisi.
        var proposed = kit.AddTx("HAVALE ornek_musteri34", amount: 410m, hash: hash);
        (await kit.EvaluateAsync(proposed)).Should().Be(BankEvaluationOutcome.Shadow);
        // Gölgede yazılmış satır, ardından başka kişinin dekontuna yalnız tutar ve zamanla bağlanmış.
        var linked = kit.AddTx("HAVALE ornek_musteri34", amount: 420m);
        (await kit.EvaluateAsync(linked)).Should().Be(BankEvaluationOutcome.Shadow);
        var receipt = kit.AddReceipt(other, 420m, linked.OccurredAt.AddMinutes(10));
        await kit.ApproveAsync(receipt);
        // Satırı olmayan hareket (sink düşmüş).
        var rowless = kit.AddTx("EFT GELEN", amount: 430m, hash: hash);
        (await kit.RowAsync(proposed.Id)).Should().BeEquivalentTo(new
        {
            Status = PaymentMatchStatus.Proposed, ProposedWpfCustomerId = (Guid?)named, SupportedByIbanMemory = true,
        }, "ön koşul: gölgenin önerisi");
        var linkedBefore = await kit.RowAsync(linked.Id);
        linkedBefore.Should().BeEquivalentTo(new
        {
            PaymentId = (Guid?)receipt.Id, ActualWpfCustomerId = (Guid?)other, Status = PaymentMatchStatus.Contradicted,
        }, "ön koşul: yalnız tutar ve zamanla bağ");
        foreach (var tx in new[] { proposed, linked, rowless }) kit.PurgeDescription(tx);
        kit.EnableQuestions();

        (await kit.EvaluateAsync(proposed)).Should().Be(BankEvaluationOutcome.Unmatched);
        (await kit.EvaluateAsync(linked)).Should().Be(BankEvaluationOutcome.ClosedByReceipt);
        (await kit.EvaluateAsync(rowless)).Should().Be(BankEvaluationOutcome.Unmatched);

        foreach (var (tx, because) in new[] { (proposed, "gölgenin önerisi boşalır"), (rowless, "satırsız hareketin önerisi yok") })
        {
            (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(new
            {
                Decision = PaymentMatchDecision.Unmatched,
                DecisionRevision = 1,
                AskReasons = (string?)null,
                Status = PaymentMatchStatus.NoProposal,
                ProposedWpfCustomerId = (Guid?)null,
                Layer = PaymentMatchLayer.None,
                Confidence = 0m,
                Evidence = (string?)null,
                SupportedByIbanMemory = false,
            }, because);
            (await kit.EventAsync(tx.Id)).Should().BeEquivalentTo(new
            {
                WouldAutoApprove = (bool?)false,
                OrderSetReliable = (bool?)null,
                WpfCustomerId = (Guid?)null,
                AskReasons = (string?)null,
            }, because);
        }
        var closed = await kit.RowAsync(linked.Id);
        closed.Should().BeEquivalentTo(linkedBefore, o => o.Excluding(m => m.BankTransaction).Excluding(m => m.Decision)
            .Excluding(m => m.DecisionRevision).Excluding(m => m.DecidedVia).Excluding(m => m.UpdatedAt), "bağın alanları kalır");
        (closed.Decision, closed.AskReasons).Should().Be((PaymentMatchDecision.ClosedByReceipt, (string?)null));
        (await kit.EventAsync(linked.Id)).WouldAutoApprove.Should().BeFalse("ClosedByReceipt'te kural tutamaz (Karar 19)");
        (await kit.Db.PaymentMatchGaps.AsNoTracking().CountAsync()).Should().Be(0, "dekont gap'e dönmez");
    }

    /// <summary>Karar anı dolu, dekontu yok (Karar 4(5)): pencerede, değerlendirmeden önce yönetici elle eşlemiş (öneri başka kişi,
    /// <c>ManualOnly</c>, IBAN öğretildi). <c>Unmatched</c>; kararın ve önerinin alanları aynı (gerçek müşteri, karar anı, IBAN
    /// işareti, durum); uyarı logu yalnız hareket Id'siyle (§12).</summary>
    [Fact]
    public async Task DecidedAt_dolu_PaymentId_bos_None_satir_Unmatched_alanlar_kalir()
    {
        using var kit = new Kit();
        var proposed = kit.AddCustomer("ornek_musteri34");
        var chosen = kit.AddCustomer("mehmet_k");
        var tx = kit.AddTx("HAVALE ornek_musteri34", hash: NewHash());
        await kit.ManualMatchAsync(tx.Id, chosen);
        var before = await kit.RowAsync(tx.Id);
        before.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.None,
            Status = PaymentMatchStatus.ManualOnly,
            ProposedWpfCustomerId = (Guid?)proposed,
            ActualWpfCustomerId = (Guid?)chosen,
            PaymentId = (Guid?)null,
        }, "ön koşul: değerlendirmeden önce yönetici kararı");
        before.DecidedAt.Should().NotBeNull("ön koşul");
        before.IbanConfirmedAt.Should().NotBeNull("ön koşul: elle eşleme IBAN'ı öğretti");
        var log = new StateRecorder<BankPaymentDecisionService>();

        await using (var sp = kit.Provider(s => s.AddSingleton<ILogger<BankPaymentDecisionService>>(log)))
        await using (var scope = sp.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>()
                    .EvaluateAsync(tx, BankDecisionSurface.Sweep, CancellationToken.None))
                .Should().Be(BankEvaluationOutcome.Unmatched);

        var row = await kit.RowAsync(tx.Id);
        row.Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction).Excluding(m => m.Decision)
            .Excluding(m => m.DecisionRevision).Excluding(m => m.DecidedVia).Excluding(m => m.UpdatedAt), "alanlar kalır");
        (row.Decision, row.DecisionRevision, row.AskReasons, row.DecidedVia).Should().Be(
            (PaymentMatchDecision.Unmatched, 1, (string?)null, (BankDecisionSurface?)BankDecisionSurface.Sweep));
        (await kit.EventAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            WouldAutoApprove = (bool?)false,
            OrderSetReliable = (bool?)null,
            AskReasons = (string?)null,
            ExpectationId = (Guid?)null,
            WpfCustomerId = (Guid?)proposed,
        });
        var warning = log.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle().Subject;
        warning.Properties.Where(p => p.Key != "{OriginalFormat}").ToDictionary(p => p.Key, p => p.Value)
            .Should().BeEquivalentTo(new Dictionary<string, object?> { ["TransactionId"] = tx.Id }, "uyarı yalnız kimlik taşır");
        (await kit.Db.CustomerIbanMemories.AsNoTracking().SingleAsync()).WpfCustomerId.Should().Be(chosen, "kararın bağı kalır");
    }

    /// <summary>Elle eşlenmiş satıra aynı müşterinin dekontu iliştirilmiş (Karar 12, 4(4)): bayrak kapalıyken yönetici elle eşler
    /// (öneri başka kişi, <c>ManualOnly</c>; <c>BankMatchManual</c> denetimi, IBAN <c>ManualMatch</c> ile öğretilir), onay işi aynı
    /// müşterinin dekontunu iliştirir. Bayrak açılınca <c>ClosedByReceipt</c>: karar ve öğrettiği bağ kalır, gap yok. Elle eşlemenin
    /// ardından <c>BankMatchUnmatch</c> denetimi ve onay işinin önerisiz satıra yalnız tutar ve zamanla kurduğu bağ doğrulanmış değildir:
    /// çözülür, satır sorulur (önerisiz: <c>ReceiptOtherCustomer</c>).</summary>
    [Fact]
    public async Task Elle_eslenip_ayni_musterinin_dekontu_ilistirilen_satir_ClosedByReceipt_karar_ve_bag_kalir()
    {
        var now = DateTimeOffset.UtcNow;
        using var kit = new Kit(flag: false);
        kit.AddCustomer("ornek_musteri34");
        var chosen = kit.AddCustomer("mehmet_k");
        var attached = kit.AddTx("HAVALE ornek_musteri34", amount: 440m, hash: NewHash());
        (await kit.EvaluateAsync(attached)).Should().Be(BankEvaluationOutcome.Shadow);
        await kit.ManualMatchAsync(attached.Id, chosen);
        kit.AddAudit(attached.Id, AuditEvents.BankMatchManual, now.AddMinutes(-30));
        var receipt = kit.AddReceipt(chosen, 440m, attached.OccurredAt.AddMinutes(10));
        await kit.ApproveAsync(receipt);
        var before = await kit.RowAsync(attached.Id);
        before.Should().BeEquivalentTo(new
        {
            PaymentId = (Guid?)receipt.Id,
            ActualWpfCustomerId = (Guid?)chosen,
            Status = PaymentMatchStatus.ManualOnly,
            Decision = PaymentMatchDecision.None,
        }, "ön koşul: dekont yönetici kararına iliştirildi");
        before.IbanConfirmedAt.Should().NotBeNull("ön koşul: elle eşleme IBAN'ı öğretti");
        var bondBefore = await kit.Db.CustomerIbanMemories.AsNoTracking().SingleAsync();
        bondBefore.LearnedFrom.Should().Be(IbanMemorySource.ManualMatch, "ön koşul");

        var relinked = kit.AddTx("EFT GELEN", amount: 450m);
        (await kit.EvaluateAsync(relinked)).Should().Be(BankEvaluationOutcome.Shadow);
        await kit.ManualMatchAsync(relinked.Id, chosen);
        kit.AddAudit(relinked.Id, AuditEvents.BankMatchManual, now.AddMinutes(-40));
        await kit.UnmatchAsync(relinked.Id);
        kit.AddAudit(relinked.Id, AuditEvents.BankMatchUnmatch, now.AddMinutes(-35));
        var laterReceipt = kit.AddReceipt(chosen, 450m, relinked.OccurredAt.AddMinutes(10));
        await kit.ApproveAsync(laterReceipt);
        (await kit.RowAsync(relinked.Id)).Should().BeEquivalentTo(new
        {
            PaymentId = (Guid?)laterReceipt.Id,
            ActualWpfCustomerId = (Guid?)chosen,
            ProposedWpfCustomerId = (Guid?)null,
            Status = PaymentMatchStatus.ManualOnly,
        }, "ön koşul: kaldırmadan sonra önerisiz satıra tutar ve zaman bağı");
        kit.EnableQuestions();

        (await kit.EvaluateAsync(attached)).Should().Be(BankEvaluationOutcome.ClosedByReceipt);
        (await kit.EvaluateAsync(relinked)).Should().Be(BankEvaluationOutcome.Awaiting);

        var closed = await kit.RowAsync(attached.Id);
        closed.Should().BeEquivalentTo(before, o => o.Excluding(m => m.BankTransaction).Excluding(m => m.Decision)
            .Excluding(m => m.DecisionRevision).Excluding(m => m.DecidedVia).Excluding(m => m.UpdatedAt),
            "yönetici kararı ve dekont bağı kalır");
        closed.Decision.Should().Be(PaymentMatchDecision.ClosedByReceipt);
        (await kit.Db.CustomerIbanMemories.AsNoTracking().SingleAsync())
            .Should().BeEquivalentTo(bondBefore, o => o.Excluding(m => m.License), "kararın öğrettiği bağ kalır");
        (await kit.Db.PaymentMatchGaps.AsNoTracking().AnyAsync(g => g.PaymentId == receipt.Id)).Should().BeFalse("gap yok");

        var resolved = await kit.RowAsync(relinked.Id);
        resolved.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            PaymentId = (Guid?)null,
            ActualWpfCustomerId = (Guid?)null,
            DecidedAt = (DateTimeOffset?)null,
            Status = PaymentMatchStatus.NoProposal,
            AskReasons = nameof(BankAskReason.ReceiptOtherCustomer),
        }, "denetimden sonra kaldırma: bağ doğrulanmamış");
        var gap = await kit.GapAsync(laterReceipt.Id);
        (gap.Reason, gap.ResolvedAt).Should().Be((PaymentMatchGapReason.UnlinkedByAdmin, (DateTimeOffset?)null));
        var details = ReadDetails(await kit.EventAsync(relinked.Id));
        (details.ReceiptPaymentId, details.GapId).Should().Be(((Guid?)laterReceipt.Id, (Guid?)gap.Id));
    }

    /// <summary>Yöneticinin kaldırdığı doğrulanmış dekont bağı değerlendirmede geri kurulmaz (bağdaştırıcının sınıf özeti, "Kaldırma
    /// dekontu ölçümden düşürmez": admin'in kaldırdığı bağ kendiliğinden geri gelmez; tasarım §3, §4.4). Bayrak kapalıyken (kill switch:
    /// havale o sırada yalnız Banka Eşleştirme sayfasından yönetilir, S3a planı Karar 12) özetli havale gölgede yazılır, açıklamadaki
    /// kullanıcı adı dekontun müşterisini önerir; onay işi dekontu doğrulanmış bağla bağlar ve IBAN'ı öğretir. Yönetici bağı kaldırır,
    /// sayfa denetim satırını kaldırmadan sonra yazar: IBAN bağı silinir, dekont gap'e döner. Bayrak açılınca taramanın 1b'si satırı
    /// seçer; gap planı havaleyi tek aday bulur ve öneri dekontun kişisidir, ama hareketin son elle eşleme/kaldırma denetimi kaldırma:
    /// bağ kurulmaz, gap açık kalır, IBAN yeniden öğretilmez. Dekont doğrulanmamış gibi sorulur: <c>Awaiting</c>,
    /// <c>ReceiptOtherCustomer</c>, dekont olayın <c>receiptPaymentId</c>'sinde, gap'i <c>gapId</c>'de, <c>WouldAutoApprove</c> yanlış.</summary>
    [Fact]
    public async Task Yoneticinin_kaldirdigi_dogrulanmis_dekont_bagi_bayrak_acilinca_kurulmaz_sorulur()
    {
        using var kit = new Kit(flag: false);
        var named = kit.AddCustomer("ornek_musteri34");
        var tx = kit.AddTx("HAVALE ornek_musteri34", amount: 455m, hash: NewHash());
        (await kit.EvaluateAsync(tx)).Should().Be(BankEvaluationOutcome.Shadow, "ön koşul: bayrak kapalı, satır gölgede yazılır");
        var receipt = kit.AddReceipt(named, 455m, tx.OccurredAt.AddMinutes(10));
        await kit.ApproveAsync(receipt);
        (await kit.RowAsync(tx.Id)).Should().BeEquivalentTo(new
        {
            PaymentId = (Guid?)receipt.Id,
            ActualWpfCustomerId = (Guid?)named,
            Status = PaymentMatchStatus.ConfirmedByHuman,
            Decision = PaymentMatchDecision.None,
        }, "ön koşul: onay işinin doğrulanmış bağı");
        (await kit.Db.CustomerIbanMemories.AsNoTracking().AnyAsync(m => m.SourceBankTransactionId == tx.Id))
            .Should().BeTrue("ön koşul: doğrulanmış bağ IBAN'ı öğretti");

        await kit.UnmatchAsync(tx.Id);
        kit.AddAudit(tx.Id, AuditEvents.BankMatchUnmatch, DateTimeOffset.UtcNow);
        (await kit.Db.CustomerIbanMemories.AsNoTracking().AnyAsync(m => m.SourceBankTransactionId == tx.Id))
            .Should().BeFalse("ön koşul: kaldırma IBAN bağını sildi");
        var gap = await kit.GapAsync(receipt.Id);
        (gap.ResolvedAt, gap.ResolvedBankTransactionId).Should().Be(((DateTimeOffset?)null, (Guid?)null),
            "ön koşul: dekont gap'e döndü");
        kit.EnableQuestions();

        await kit.SweepAsync();

        var row = await kit.RowAsync(tx.Id);
        row.Should().BeEquivalentTo(new
        {
            Decision = PaymentMatchDecision.Awaiting,
            PaymentId = (Guid?)null,
            ActualWpfCustomerId = (Guid?)null,
            DecidedAt = (DateTimeOffset?)null,
            ProposedWpfCustomerId = (Guid?)named,
        }, "yöneticinin kaldırdığı bağ kendiliğinden geri gelmez; öneri yine dekontun kişisi");
        row.Status.Should().NotBe(PaymentMatchStatus.ConfirmedByHuman, "bağ kurulmadı");
        BankAskReasons.Parse(row.AskReasons).Should().Contain(BankAskReason.ReceiptOtherCustomer, "dekont doğrulanmamış gibi sorulur");
        var stillOpen = await kit.GapAsync(receipt.Id);
        (stillOpen.ResolvedAt, stillOpen.ResolvedBankTransactionId).Should().Be(((DateTimeOffset?)null, (Guid?)null),
            "gap açık kalır");
        (await kit.Db.CustomerIbanMemories.AsNoTracking().AnyAsync(m => m.SourceBankTransactionId == tx.Id))
            .Should().BeFalse("kaldırmanın sildiği IBAN bağı yeniden öğretilmez");
        var evaluated = (await kit.EventsAsync()).Should().ContainSingle().Subject;
        (evaluated.Action, evaluated.WouldAutoApprove).Should().Be((BankDecisionActions.Evaluated, (bool?)false));
        var details = ReadDetails(evaluated);
        (details.ReceiptPaymentId, details.GapId).Should().Be(((Guid?)receipt.Id, (Guid?)gap.Id),
            "dekont aday, onu tutan gap olayda");
    }

    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Olayın <c>DetailsJson</c>'ı: özellik adları (telin biçimi), karar (S3c; anahtarsızsa boş), beklentiler, istenen, dekont
    /// ve gap.</summary>
    private static Details ReadDetails(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var root = document.RootElement;
        static Guid? GuidOrNull(JsonElement x) => x.ValueKind == JsonValueKind.Null ? null : x.GetGuid();
        return new Details(
            root.EnumerateObject().Select(p => p.Name).ToList(),
            root.TryGetProperty("decision", out var decision) ? decision.GetString() : null,
            root.GetProperty("expectations").EnumerateArray()
                .Select(x => (x.GetProperty("id").GetGuid(), x.GetProperty("version").GetInt32(), x.GetProperty("remaining").GetDecimal()))
                .ToList(),
            root.GetProperty("requested") is { ValueKind: JsonValueKind.Number } requested ? requested.GetDecimal() : null,
            GuidOrNull(root.GetProperty("receiptPaymentId")),
            GuidOrNull(root.GetProperty("gapId")));
    }

    private sealed record Details(
        IReadOnlyList<string> Names,
        string? Decision,
        IReadOnlyList<(Guid Id, int Version, decimal Remaining)> Expectations,
        decimal? Requested,
        Guid? ReceiptPaymentId,
        Guid? GapId);

    /// <summary>Her SaveChanges'te eklenmeyi bekleyen eşleşme satırı ve olay sayısını kaydeder.</summary>
    private sealed class SaveRecorder : SaveChangesInterceptor
    {
        public List<(int Matches, int Events)> Saves { get; } = new();

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            Saves.Add((tracker.Entries<PaymentMatch>().Count(e => e.State == EntityState.Added),
                tracker.Entries<BankDecisionEvent>().Count(e => e.State == EntityState.Added)));
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Olay yazan ilk <paramref name="times"/> kaydı düşürür: varsayılan jeton çakışması (satır okunduktan sonra değişti),
    /// <paramref name="error"/> verilirse onun ürettiği hata (ör. kayıttaki kilitlenme kurbanı).</summary>
    private sealed class ConcurrencyConflicts(int times, Func<Exception>? error = null) : SaveChangesInterceptor
    {
        public int Thrown { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Thrown < times
                && eventData.Context!.ChangeTracker.Entries<BankDecisionEvent>().Any(e => e.State == EntityState.Added))
            {
                Thrown++;
                throw error?.Invoke() ?? new DbUpdateConcurrencyException("test: satır okunduktan sonra değişti");
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Günlük satırlarını düzey, yapılandırılmış özellikler ve istisnayla toplar.</summary>
    private sealed class StateRecorder<T> : ILogger<T>
    {
        public List<(LogLevel Level, IReadOnlyList<KeyValuePair<string, object?>> Properties, Exception? Exception)> Entries { get; }
            = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel,
                state is IEnumerable<KeyValuePair<string, object?>> properties ? properties.ToList() : [], exception));
    }

    /// <summary>
    /// Lisans (bayrak, <c>Since</c>, satış senkronu kipi, otomatik onay bayrağı), Obifin bağlantısı ve geçerli banka anahtarı; tek
    /// InMemory deposu. <see cref="Db"/> tohum ve doğrulama içindir (doğrulama izlemesiz okur); her değerlendirme kendi bağlamında,
    /// üretimdeki grafikle koşar (<see cref="BankServiceGraph"/>). Kimlikler, özetler ve anahtar üretilir.
    /// </summary>
    private sealed class Kit : IDisposable
    {
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"bank-decisions-{Guid.NewGuid():N}";

        public Kit(bool flag = true, DateTimeOffset? since = null,
            ObifinConnectionStatus connection = ObifinConnectionStatus.Verified, SalesSyncMode mode = SalesSyncMode.Off,
            bool autoApprove = false)
        {
            Db = NewDb();
            var now = DateTimeOffset.UtcNow;
            Db.Licenses.Add(new License
            {
                Id = LicenseId, CustomerId = Guid.NewGuid(), LicenseKey = $"bd-{Guid.NewGuid():N}", SkuCode = "STD",
                ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30), BankQuestionsEnabled = flag,
                BankQuestionsSince = since ?? now.AddDays(-3), BankAutoApproveEnabled = autoApprove, SalesSyncMode = mode,
            });
            Db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = connection, CreatedAt = now, UpdatedAt = now,
            });
            Db.SaveChanges();
        }

        public Guid LicenseId { get; } = Guid.NewGuid();

        /// <summary>Geçerli banka anahtarı: 32 bayttan uzun, üretilir.</summary>
        public BankOptions Bank { get; } = new() { HashKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}" };

        /// <summary>Alt sınırı tanımlı satış senkronu ayarı (§5-5'in 1. maddesi; etkinleştirme ve kopya yok).</summary>
        public SalesSyncOptions Sales { get; } = new() { MinClientVersion = "0.9.11" };

        public LicenseDbContext Db { get; }

        public void Dispose() => Db.Dispose();

        public LicenseDbContext NewDb(params IInterceptor[] interceptors)
        {
            var options = new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(_name, _root);
            if (interceptors.Length > 0) options.AddInterceptors(interceptors);
            return new LicenseDbContext(options.Options);
        }

        /// <summary>Üretimin değerlendirme kayıtları (<see cref="BankServiceGraph.AddTo"/>) bu depo ve ayarlarla.</summary>
        public ServiceProvider Provider(Action<IServiceCollection>? configure = null, params IInterceptor[] interceptors)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<LicenseDbContext>(o =>
            {
                o.UseInMemoryDatabase(_name, _root);
                if (interceptors.Length > 0) o.AddInterceptors(interceptors);
            });
            BankServiceGraph.AddTo(services);
            services.Configure<BankOptions>(o => o.HashKey = Bank.HashKey);
            services.Configure<SalesSyncOptions>(o => o.MinClientVersion = Sales.MinClientVersion);
            configure?.Invoke(services);
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        public async Task<BankEvaluationOutcome> EvaluateAsync(BankTransaction tx,
            BankDecisionSurface surface = BankDecisionSurface.Sink, params IInterceptor[] interceptors)
        {
            await using var db = NewDb(interceptors);
            return await BankServiceGraph.Build(db, Bank, Sales).Decisions.EvaluateAsync(tx, surface, CancellationToken.None);
        }

        /// <summary>Telafi taraması kendi bağlamında; 1. aşamanın sayısını döner.</summary>
        public async Task<int> SweepAsync()
        {
            await using var db = NewDb();
            return await BankServiceGraph.Build(db, Bank, Sales).Sweep.RunAsync(CancellationToken.None);
        }

        public Task<List<PaymentMatch>> RowsAsync() => Db.PaymentMatches.AsNoTracking().ToListAsync();

        public Task<PaymentMatch> RowAsync(Guid transactionId) =>
            Db.PaymentMatches.AsNoTracking().SingleAsync(m => m.BankTransactionId == transactionId);

        public Task<List<BankDecisionEvent>> EventsAsync() => Db.BankDecisionEvents.AsNoTracking().ToListAsync();

        public Task<BankDecisionEvent> EventAsync(Guid transactionId) =>
            Db.BankDecisionEvents.AsNoTracking().SingleAsync(e => e.TxId == transactionId);

        public Task<BankIbanState> StateAsync(string hash) =>
            Db.BankIbanStates.AsNoTracking().SingleAsync(s => s.LicenseId == LicenseId && s.IbanHash == hash);

        public Guid AddCustomer(string username, string? fullName = null)
        {
            var id = Guid.NewGuid();
            Db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = LicenseId, Platform = "youtube", Username = username, FullName = fullName,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Gelen hareket (kaydeder). Çekim anı verilmezse işlem anı (ileri tarihte şimdi).</summary>
        public BankTransaction AddTx(string description, DateTimeOffset? occurredAt = null, decimal amount = 100m,
            string? hash = null, bool hashValid = true, DateTimeOffset? fetchedAt = null, string code = "FT",
            string currency = "TL")
        {
            var now = DateTimeOffset.UtcNow;
            var at = occurredAt ?? now.AddHours(-1);
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000),
                ObifinAccountId = 1, BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount,
                Currency = currency, OccurredAt = at, Description = description, TransactionCode = code,
                FetchedAt = fetchedAt ?? (at < now ? at : now),
                CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null && hashValid,
            };
            Db.BankTransactions.Add(tx);
            Db.SaveChanges();
            return tx;
        }

        /// <summary>Hareketin açıklaması gitti (saklama ya da KVKK silmesi): metin boş, silinme anı dolu (kaydeder).</summary>
        public void PurgeDescription(BankTransaction tx)
        {
            var tracked = Db.BankTransactions.Single(t => t.Id == tx.Id);
            tracked.Description = null;
            tracked.DescriptionPurgedAt = DateTimeOffset.UtcNow;
            Db.SaveChanges();
        }

        /// <summary>Lisansın soru bayrağını açar; <c>Since</c> değişmez (bayrağı kapatıp açmak onu sıfırlamaz, tasarım §3).</summary>
        public void EnableQuestions()
        {
            Db.Licenses.Single(l => l.Id == LicenseId).BankQuestionsEnabled = true;
            Db.SaveChanges();
        }

        /// <summary>Lisansın soru bayrağını kapatır (kill switch); <c>Since</c> değişmez.</summary>
        public void DisableQuestions()
        {
            Db.Licenses.Single(l => l.Id == LicenseId).BankQuestionsEnabled = false;
            Db.SaveChanges();
        }

        /// <summary>Müşterinin shopper'ı (bağlantısıyla) ve onaylı dekontu (kaydeder): gönderen adı açıklamalarda geçmez, saklı
        /// müşteri dekontunki (gönderimdeki gibi). Kimlikler ve telefon üretilir.</summary>
        public Payment AddReceipt(Guid customer, decimal amount, DateTimeOffset paidAt)
        {
            var now = DateTimeOffset.UtcNow;
            var shopper = new Shopper
            {
                Id = Guid.NewGuid(), FullName = "Deneme Alici", Phone = TestPhone.NewE164(), Address = "-", CreatedAt = now,
                UpdatedAt = now,
            };
            Db.Shoppers.Add(shopper);
            Db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = LicenseId, Platform = "youtube",
                Username = $"u_{shopper.Id:N}", WpfCustomerId = customer, JoinedAt = now,
            });
            var receipt = new Payment
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, ShopperId = shopper.Id, WpfCustomerId = customer,
                PayerName = "DEKONT GONDEREN", Amount = amount, PaidAt = paidAt, ReferansNo = $"r-{Guid.NewGuid():N}",
                Status = PaymentStatus.Approved, ApprovedAt = now, CreatedAt = now, UpdatedAt = now,
            };
            Db.Payments.Add(receipt);
            Db.SaveChanges();
            return receipt;
        }

        /// <summary>Dekont onayı işinin yalnız GÖLGE yolu, kendi bağlamında (<see cref="PaymentMatchReconciler.ReconcileApprovalAsync"/>:
        /// plan, tek adaya karar katmanının dışında bağ, değilse gap); işin kendisi (<see cref="PaymentMatchReconcileJob"/>) değil.
        /// Gerçek iş S3b'den beri (planı Görev 11, Karar 12) önce karar servisine sorar: <c>enabled</c> lisansta <c>Since</c>'ten yeni
        /// tek adayın doğrulanmış bağını kararla aynı kayıtta kapatır, doğrulanmamışa bağ kurmaz. Bu yüzden <c>enabled</c> kit'te bu
        /// yolun kurduğu dekonta bağlı <c>None</c> satır prod'da yalnız bayrak kapalıyken kurulmuş bağın (ya da işin iki plan okuması
        /// arasındaki yarışın kalıntısının) karşılığıdır: değerlendirmenin (4) dalının girdisi olarak kurulur, işin bugünkü sonucu
        /// sayılmaz. İşin kendisi <c>PaymentMatchReconcileJobTests</c>'te.</summary>
        public async Task ApproveAsync(Payment receipt)
        {
            await using var db = NewDb();
            await BankServiceGraph.Build(db, Bank, Sales).Reconciler.ReconcileApprovalAsync(receipt, CancellationToken.None);
        }

        /// <summary>Banka Eşleştirme sayfasının elle eşlemesi, kendi bağlamında; denetim satırını sayfa yazar
        /// (<see cref="AddAudit"/>).</summary>
        public async Task ManualMatchAsync(Guid transactionId, Guid customer)
        {
            await using var db = NewDb();
            await BankServiceGraph.Build(db, Bank, Sales).Reconciler
                .ManualMatchAsync(LicenseId, transactionId, customer, CancellationToken.None);
        }

        /// <summary>Banka Eşleştirme sayfasının kaldırması, kendi bağlamında.</summary>
        public async Task UnmatchAsync(Guid transactionId)
        {
            await using var db = NewDb();
            await BankServiceGraph.Build(db, Bank, Sales).Reconciler.UnmatchAsync(LicenseId, transactionId, CancellationToken.None);
        }

        /// <summary>Banka Eşleştirme sayfasının elle eşleme ya da kaldırma denetim satırı (hedef hareket, anı
        /// <paramref name="at"/>; kaydeder).</summary>
        public void AddAudit(Guid transactionId, string eventType, DateTimeOffset at)
        {
            Db.AuditLogs.Add(new AuditLogEntry
            {
                Id = Guid.NewGuid(), EventType = eventType, TargetType = AuditTargets.BankTransaction,
                TargetId = transactionId.ToString(), OccurredAt = at, AdminId = Guid.NewGuid(), AdminUsername = "admin",
            });
            Db.SaveChanges();
        }

        public Task<PaymentMatchGap> GapAsync(Guid paymentId) =>
            Db.PaymentMatchGaps.AsNoTracking().SingleAsync(g => g.PaymentId == paymentId);

        /// <summary>Gölgede yazılmış kararsız satır (öneri yok, kişi düzeyi sürüm, karar katmanı dışında).</summary>
        public void AddShadowRow(BankTransaction tx)
        {
            Db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Evidence = "no-signal", MatcherVersion = PaymentMatcher.PersonLevelVersion,
                CreatedAt = tx.FetchedAt, UpdatedAt = tx.FetchedAt,
            });
            Db.SaveChanges();
        }

        public void AddIbanState(string hash, DateTimeOffset lastTransferAt)
        {
            Db.BankIbanStates.Add(new BankIbanState
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, IbanHash = hash, LastTransferAt = lastTransferAt,
                UpdatedAt = lastTransferAt,
            });
            Db.SaveChanges();
        }

        public void AddBond(Guid customer, string hash, IbanMemorySource source = IbanMemorySource.ManualMatch)
        {
            var at = DateTimeOffset.UtcNow.AddDays(-1);
            Db.CustomerIbanMemories.Add(new CustomerIbanMemory
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, WpfCustomerId = customer, IbanHash = hash, IbanMasked = "TR..",
                LearnedFrom = source, CreatedAt = at, LastConfirmedAt = at,
            });
            Db.SaveChanges();
        }

        public Guid AddStream(DateTimeOffset startedAt)
        {
            var id = Guid.NewGuid();
            Db.StreamSessions.Add(new StreamSession { Id = id, LicenseId = LicenseId, StartedAt = startedAt, UpdatedAt = startedAt });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Müşterinin yayındaki basılmış, iptal edilmemiş siparişi (kaydeder).</summary>
        public Guid AddOrder(Guid customer, Guid stream, decimal price = 100m)
        {
            var id = Guid.NewGuid();
            var at = DateTimeOffset.UtcNow.AddHours(-3);
            Db.Orders.Add(new Order
            {
                Id = id, LicenseId = LicenseId, SessionId = stream, CustomerId = customer.ToString("N"), Platform = "youtube",
                Username = $"u_{id:N}", Price = price, AddedAt = at, PrintedAt = at, UpdatedAt = at,
            });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Teslim edilmiş kira (kaydeder): kişi tek kayıt, istekte kargo kapalı, istenen Σ fiyat, istekteki fiyatlar
        /// siparişlerin bugünkü fiyatı (değişmemiş küme).</summary>
        public Guid AddLease(Guid customer, Guid stream, IReadOnlyList<Guid> orders, DateTimeOffset at)
        {
            var id = Guid.NewGuid();
            var scope = $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";
            var hex = customer.ToString("N");
            var personKey = PaymentPersonKey.ForCanonical(customer, null);
            var prices = orders.Select(o => Db.Orders.Single(x => x.Id == o).Price).ToList();
            var total = prices.Sum();
            Db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = id, LicenseId = LicenseId, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = hex, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
                State = PaymentRequestState.Delivered, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1,
                ProductTotal = total, TotalBeforeBalance = total, NetAmount = total, AppliedAmount = 0m, FullyFromBalance = false,
                ShippingThresholdAtRequest = null, ShippingFeeAtRequest = null, RecipientPaysAtRequest = false,
                LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration, FinishedAt = at.AddMinutes(1),
                Members = [new PaymentRequestMember { LicenseId = LicenseId, WpfCustomerId = hex, ScopeKey = scope }],
                RecordOrders = orders
                    .Select((o, i) => new PaymentRequestRecordOrder { LicenseId = LicenseId, OrderId = o, PriceAtRequest = prices[i] })
                    .ToList(),
            });
            Db.SaveChanges();
            return id;
        }

        /// <summary>Müşteriye onaylanmış, tahsissiz ödeme (kaydeder).</summary>
        public void AddApprovedPayment(Guid customer, decimal amount, DateTimeOffset approvedAt)
        {
            Db.Payments.Add(new Payment
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, WpfCustomerId = customer, Amount = amount, PaidAt = approvedAt,
                ReferansNo = $"r-{Guid.NewGuid():N}", Status = PaymentStatus.Approved, ApprovedAt = approvedAt,
                CreatedAt = approvedAt, UpdatedAt = approvedAt,
            });
            Db.SaveChanges();
        }
    }
}
