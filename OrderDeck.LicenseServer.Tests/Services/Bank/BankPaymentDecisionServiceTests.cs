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
/// (öneri ya da aday: <c>Awaiting</c>) ve (8) (<c>Unmatched</c>) dalları. Tohum S2b'nin "okuyucu önce" deseni: lisans
/// <c>BankQuestionsEnabled</c>, <c>Since</c> hareketten önce, bağlantı <c>Verified</c>, geçerli (üretilmiş) banka anahtarı.
/// InMemory: işlem, uygulama kilidi ve tekil indeks yok; onlar <see cref="BankEvaluationRelationalTests"/>'te.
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
        details.Names.Should().Equal("expectations", "requested", "receiptPaymentId", "gapId");
        details.Expectations.Should().BeEmpty("istek yok, kural seçmedi");
        (details.Requested, details.ReceiptPaymentId, details.GapId).Should().Be(((decimal?)null, (Guid?)null, (Guid?)null));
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
    /// (<see cref="BankEvaluationOutcome.GaveUp"/>); uyarı logunun özellikleri yalnız hareket Id'si ve hata türü (tasarım §12).
    /// Ardından taramanın 1b'si satırsız hareketi değerlendirir: hareket 1. aşamanın 30 günlük penceresinin dışında.</summary>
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
            });

        (await kit.SweepAsync()).Should().Be(0, "1. aşama 30 günden eski hareketi seçmez");
        var row = (await kit.RowsAsync()).Should().ContainSingle().Subject;
        (row.Decision, row.DecidedVia).Should().Be((PaymentMatchDecision.Awaiting, (BankDecisionSurface?)BankDecisionSurface.Sweep));
        (await kit.EventsAsync()).Should().ContainSingle().Which.Surface.Should().Be(BankDecisionSurface.Sweep);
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

    private static string NewHash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Olayın <c>DetailsJson</c>'ı: özellik adları (telin biçimi), beklentiler, istenen, dekont ve gap.</summary>
    private static Details ReadDetails(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var root = document.RootElement;
        static Guid? GuidOrNull(JsonElement x) => x.ValueKind == JsonValueKind.Null ? null : x.GetGuid();
        return new Details(
            root.EnumerateObject().Select(p => p.Name).ToList(),
            root.GetProperty("expectations").EnumerateArray()
                .Select(x => (x.GetProperty("id").GetGuid(), x.GetProperty("version").GetInt32(), x.GetProperty("remaining").GetDecimal()))
                .ToList(),
            root.GetProperty("requested") is { ValueKind: JsonValueKind.Number } requested ? requested.GetDecimal() : null,
            GuidOrNull(root.GetProperty("receiptPaymentId")),
            GuidOrNull(root.GetProperty("gapId")));
    }

    private sealed record Details(
        IReadOnlyList<string> Names,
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

    /// <summary>Olay yazan ilk <paramref name="times"/> kaydı jeton çakışmasıyla düşürür (satır okunduktan sonra değişti).</summary>
    private sealed class ConcurrencyConflicts(int times) : SaveChangesInterceptor
    {
        public int Thrown { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Thrown < times
                && eventData.Context!.ChangeTracker.Entries<BankDecisionEvent>().Any(e => e.State == EntityState.Added))
            {
                Thrown++;
                throw new DbUpdateConcurrencyException("test: satır okunduktan sonra değişti");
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
            string? hash = null, bool hashValid = true, DateTimeOffset? fetchedAt = null)
        {
            var now = DateTimeOffset.UtcNow;
            var at = occurredAt ?? now.AddHours(-1);
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000),
                ObifinAccountId = 1, BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount,
                Currency = "TL", OccurredAt = at, Description = description, TransactionCode = "FT",
                FetchedAt = fetchedAt ?? (at < now ? at : now),
                CounterpartyIbanHash = hash, CounterpartyIbanHashValid = hash is not null && hashValid,
            };
            Db.BankTransactions.Add(tx);
            Db.SaveChanges();
            return tx;
        }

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
