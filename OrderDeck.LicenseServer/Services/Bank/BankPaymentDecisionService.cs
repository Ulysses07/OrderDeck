using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Bir değerlendirmenin sonucu (<see cref="BankPaymentDecisionService.EvaluateAsync"/>).</summary>
public enum BankEvaluationOutcome
{
    /// <summary>Gölge yol (S3a planı Karar 1): lisans <c>enabled</c> değil ya da hareket <c>BankQuestionsSince</c>'ten eski;
    /// bugünkü eşleştirme ve gap çözümü koştu, karar ve olay yazılmadı.</summary>
    Shadow,

    /// <summary>Satır zaten karar katmanında (<see cref="PaymentMatch.Decision"/> ≠ None): dokunulmadı.</summary>
    AlreadyDecided,

    /// <summary>Dışlanan kod ya da TL/TRY olmayan hareket.</summary>
    Excluded,

    /// <summary>Öneri ya da aday var: insana sorulur.</summary>
    Awaiting,

    /// <summary>Öneri ve aday yok.</summary>
    Unmatched,

    /// <summary>Onaylı bir dekonta bağlandı.</summary>
    ClosedByReceipt,

    /// <summary>Hareket artık yok (saklama işi ya da gölge sıfırlaması sildi): hiçbir şey yazılmadı.</summary>
    Missing,

    /// <summary>İki denemede de eşzamanlı bir yazıyla çakıştı ya da karar kilidi alınamadı: hiçbir şey yazılmadı, satır
    /// <c>None</c> kaldı, telafi taraması yeniden dener.</summary>
    GaveUp,
}

/// <summary>
/// Havalenin değerlendirmesi (banka havalesi spec'i 2026-10-10 §3 "İlk değerlendirme"; S3a planı Görev 10, Karar 1-5): sink
/// (<see cref="MatchingBankTransactionSink"/>) ve telafi taraması (<see cref="BankMatchSweepJob"/>) her gelen hareket için
/// <see cref="EvaluateAsync"/>'i çağırır; <c>Decision</c> yazan tek servistir.
/// <para><b>Hâl tek yerde, gölge yol birebir (Karar 1).</b> Önce lisansın hâli okunur (<see cref="BankQuestionGate.ReadAsync"/>;
/// düz okuma, kill switch'in kilitli okuması S6'da). Lisans <c>enabled</c> değilse ya da hareket <c>BankQuestionsSince</c>'ten
/// eskiyse (ya da <c>Since</c> boşsa) bugünkü <see cref="PaymentMatchReconciler.MatchAndResolveGapAsync"/> değiştirilmeden koşar;
/// karar ve olay yazılmaz. <see cref="BankIbanState.LastTransferAt"/> her değerlendirmede ilerler (§2.5): karar yolunda kaydın
/// içinde, gölge yolda ayrı kayıtla ve jeton çakışmasında bir kez yeniden; durdurulmuş bağlantıda (<c>stopped</c>) ilerlemez
/// (KVKK K-6). Yalnız satır varsa ilerler, satır yaratılmaz; değer <c>max(eski, min(OccurredAt, şimdi))</c>, özet geçersiz olsa
/// da. Yalnız karar yolunda ilerleseydi uzun kapalı bayrakta <c>Disputed</c>/<c>Shared</c> satırı bayat değerle silinirdi.</para>
/// <para><b>Tek kayıt, işlem ve paylaşımlı kilit (Karar 2).</b> Karar yolu satırı izleyerek yazar (jeton
/// <see cref="PaymentMatch.UpdatedAt"/>, bağlam damgalar); satır, karar, IBAN durumu ve <c>Evaluated</c> olayı tek SaveChanges'te.
/// İlişkisel sağlayıcıda açık işlemde ve lisansın karar kilidi paylaşımlı alınarak
/// (<see cref="BankDecisionAppLock.AcquireSharedAsync"/>): karar yazarları birbirini beklemez, gölge sıfırlaması aynı kaynağı özel
/// alır ve uçuştaki değerlendirmeyi bekler. InMemory'de işlem ve kilit yoktur.</para>
/// <para><b>Bir kez yeniden deneme, temiz izleyiciyle (Karar 3).</b> Tetikler: jeton çakışması, tekil indeks ihlali (2601/2627:
/// hareket başına tek satır, filtreli <c>PaymentId</c>, gap, IBAN durumu, IBAN bağı), 547 (sıfırlama hareketi sildi) ve kilit zaman
/// aşımı (<see cref="BankDecisionBusyException"/>). İzleyici boşaltılır (<c>ChangeTracker.Clear</c>), hareket, hâl ve satır taze
/// okunur, iş baştan kurulur; bağdaştırıcının iz atması olayı ve IBAN durumunu kapsamadığı için kullanılmaz. İkinci başarısızlıkta
/// hiçbir şey yazılmaz, uyarı logu yalnız hareket Id'si ve hata türünü taşır (§12), satır <c>None</c> kalır ve taramanın 1b'si
/// telafi eder (<see cref="BankEvaluationOutcome.GaveUp"/>). Başka her hata izleyici boşaltılıp çağırana çıkar. Çağıranın
/// bağlamında bekleyen değişiklik bulunmaz (sink alt kapsamı, tarama, istek kapsamı).</para>
/// <para><b>Dallar (Karar 4).</b> (1) Satır karar katmanındaysa dokunulmaz (idempotens). Yoksa eşleştiricinin hesabı
/// (<see cref="PaymentMatcher.ComputeAsync"/>; izleyiciye dokunmaz) satıra yazılır (<see cref="PaymentMatcher.Apply"/>) ve kural
/// değerlendirilir (<see cref="BankAutoApproveRule.Evaluate"/>): öneri kişisinde beklenti (<see cref="PaymentExpectationReader"/>,
/// havalenin tutarıyla), çift ödeme izleri (<see cref="BankPaymentTraces.ForTransferAsync"/>), asıl kayıt, satış senkronu hazırlığı
/// (<see cref="SalesModeGate.AutoApproveReadyAsync"/>) ve IBAN durumu; önerisizde adayın nedenleri kanıttan
/// (<c>iban-memory-shared:</c> → <c>IbanShared</c>, <c>conflict:</c> → <c>IbanOtherCustomer</c>). (7) Öneri ya da aday varsa
/// <c>Awaiting</c>, (8) yoksa <c>Unmatched</c>. <c>BankAutoApproveEnabled</c> açık ve kural tutsa da S3a onaylamaz (S6):
/// kuralın sonucu yalnız olayın ölçüm değeridir (<c>WouldAutoApprove</c>).</para>
/// <para><b>Yazım.</b> Satıra hesap, karar, <c>DecisionRevision = 1</c>, sorma nedenleri ve <c>DecidedVia</c>; <c>DecidedAt</c>
/// yazılmaz (Karar 5: yalnız dekont ya da elle bağın anıdır). Olay <c>Evaluated</c> (sistem, yüzey, hareket): öneri
/// (<c>WpfCustomerId</c>), tutar kuralının kendi seçimi (<see cref="PersonExpectations.RulePick"/>; tek seçimde
/// <c>ExpectationId</c>), nedenler, <c>WouldAutoApprove</c> (Karar 19), <c>OrderSetReliable</c> (varsayılan seçimin kümesi, Karar
/// 9; öneri yoksa boş), <c>RuleVersion</c> ve <c>DetailsJson</c> <c>{expectations:[{id, version, remaining}], requested,
/// receiptPaymentId, gapId}</c> (<c>requested</c> tek uygun beklentinin havaleye eşit olmayan kalanı: <c>AmountMismatch</c>
/// metninin X'i). Olay ve satır ham açıklama, ad ve IBAN taşımaz (§2.6, §12).</para>
/// </summary>
public sealed class BankPaymentDecisionService(
    LicenseDbContext db,
    PaymentMatchReconciler reconciler,
    PaymentExpectationReader expectations,
    BankPaymentTraces traces,
    IOptions<BankOptions> bank,
    IOptions<SalesSyncOptions> sales,
    ILogger<BankPaymentDecisionService> log)
{
    /// <summary>Eşleştiricinin kullanıcı adsız ortak IBAN kanıtının öneki (<c>iban-memory-shared:{n}</c>).</summary>
    private const string SharedIbanEvidencePrefix = "iban-memory-shared:";

    /// <summary>Eşleştiricinin kullanıcı adı ile IBAN çelişkisi kanıtının öneki (<c>conflict:username=…,iban-memory</c>).</summary>
    private const string ConflictEvidencePrefix = "conflict:";

    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Hareketi değerlendirir (sınıf özeti). Hareket her denemede taze okunur; yalnız Id'si kullanılır.</summary>
    /// <param name="tx">Gelen hareket.</param>
    /// <param name="surface">Çağıran (<see cref="BankDecisionSurface.Sink"/>, <see cref="BankDecisionSurface.Sweep"/>).</param>
    /// <param name="ct">İptal; iptal yeniden denenmez.</param>
    public async Task<BankEvaluationOutcome> EvaluateAsync(BankTransaction tx, BankDecisionSurface surface, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var fresh = await db.BankTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tx.Id, ct);
            if (fresh is null) return BankEvaluationOutcome.Missing;
            var status = await BankQuestionGate.ReadAsync(db, fresh.LicenseId, bank.Value, ct);
            if (status.State != BankQuestionState.Enabled || status.Since is not { } since || fresh.OccurredAt < since)
                return await ShadowAsync(fresh, status.State, ct);

            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                if (transaction is not null) await BankDecisionAppLock.AcquireSharedAsync(db, fresh.LicenseId, ct);
                var outcome = await DecideAsync(fresh, surface, ct);
                await db.SaveChangesAsync(ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
                return outcome;
            }
            catch (Exception ex) when (IsRetryable(ex) && !ct.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                if (attempt == 2)
                {
                    // Mesaj DEĞİL yalnız tür adı: istisna iletisi değer taşıyabilir (§12).
                    log.LogWarning("Havale değerlendirmesi: hareket {TransactionId} iki denemede de eşzamanlı bir yazıyla çakıştı "
                        + "({ErrorType}); hiçbir şey yazılmadı, telafi taraması (bank-match-sweep) yeniden dener",
                        fresh.Id, ex.GetType().Name);
                    return BankEvaluationOutcome.GaveUp;
                }
                log.LogInformation("Havale değerlendirmesi: hareket {TransactionId} kaydı eşzamanlı bir yazıyla çakıştı ({ErrorType}); "
                    + "taze okumayla bir kez yeniden deneniyor", fresh.Id, ex.GetType().Name);
            }
            catch
            {
                // Düşen deneme izleyicide iz bırakmaz: kapsamın sonraki kaydı onu yeniden denemesin.
                db.ChangeTracker.Clear();
                throw;
            }
        }
    }

    /// <summary>Gölge yol (Karar 1): bugünkü eşleştirme ve gap çözümü, ardından var olan IBAN durumunda son havale.</summary>
    private async Task<BankEvaluationOutcome> ShadowAsync(BankTransaction tx, BankQuestionState state, CancellationToken ct)
    {
        await reconciler.MatchAndResolveGapAsync(tx, ct);
        // Durdurulmuş bağlantının verisi işlenmez (KVKK K-6).
        if (state != BankQuestionState.Stopped) await AdvanceLastTransferAsync(tx, ct);
        return BankEvaluationOutcome.Shadow;
    }

    /// <summary>Gölge yolda var olan IBAN durumunun son havalesini ayrı kayıtla ilerletir; jeton çakışmasında taze satırla bir kez
    /// yeniden dener, ikinci çakışmada bırakır (gölgenin kaydı yapıldı; sonraki değerlendirme ilerletir).</summary>
    private async Task AdvanceLastTransferAsync(BankTransaction tx, CancellationToken ct)
    {
        if (tx.CounterpartyIbanHash is not { } hash) return;
        for (var attempt = 1; ; attempt++)
        {
            var state = await db.BankIbanStates.FirstOrDefaultAsync(s => s.LicenseId == tx.LicenseId && s.IbanHash == hash, ct);
            if (state is null || !Advance(state, tx, DateTimeOffset.UtcNow)) return;
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException) when (!ct.IsCancellationRequested)
            {
                db.Entry(state).State = EntityState.Detached;
                if (attempt == 1) continue;
                log.LogWarning("Havale değerlendirmesi: hareket {TransactionId} için IBAN durumunun son havalesi iki denemede de "
                    + "eşzamanlı bir yazıyla çakıştı; ilerletilmedi", tx.Id);
                return;
            }
            catch
            {
                db.Entry(state).State = EntityState.Detached;
                throw;
            }
        }
    }

    /// <summary>Son havaleyi ilerletir: <c>max(eski, min(OccurredAt, şimdi))</c> (§2.5). İlerlediyse doğru.</summary>
    private static bool Advance(BankIbanState state, BankTransaction tx, DateTimeOffset now)
    {
        var at = tx.OccurredAt < now ? tx.OccurredAt : now;
        if (at <= state.LastTransferAt) return false;
        state.LastTransferAt = at;
        return true;
    }

    /// <summary>Karar yolu (sınıf özeti, "Dallar"): yalnız izleyiciye yazar, kaydı çağıran yapar.</summary>
    private async Task<BankEvaluationOutcome> DecideAsync(BankTransaction tx, BankDecisionSurface surface, CancellationToken ct)
    {
        var row = await db.PaymentMatches.FirstOrDefaultAsync(m => m.BankTransactionId == tx.Id, ct);
        // (1) İdempotens: karar katmanındaki satıra dokunulmaz.
        if (row is not null && row.Decision != PaymentMatchDecision.None) return BankEvaluationOutcome.AlreadyDecided;

        var now = DateTimeOffset.UtcNow;
        var ibanState = tx.CounterpartyIbanHash is { } hash
            ? await db.BankIbanStates.FirstOrDefaultAsync(s => s.LicenseId == tx.LicenseId && s.IbanHash == hash, ct)
            : null;
        var computation = await reconciler.Matcher.ComputeAsync(tx, evidenceSuffix: null, ct);
        var (rule, person) = await EvaluateRuleAsync(tx, computation, ibanState, now, ct);
        // (7) Öneri ya da aday: sorulur; (8) yoksa eşleşmeyen.
        var decision = computation.ProposedWpfCustomerId is not null || computation.Candidates.Count > 0
            ? PaymentMatchDecision.Awaiting
            : PaymentMatchDecision.Unmatched;

        if (row is null)
        {
            row = new PaymentMatch { Id = Guid.NewGuid(), LicenseId = tx.LicenseId, BankTransactionId = tx.Id, CreatedAt = now };
            db.PaymentMatches.Add(row);
        }
        PaymentMatcher.Apply(row, computation);
        row.Decision = decision;
        row.DecisionRevision = 1;
        row.AskReasons = BankAskReasons.Format(rule.Reasons);
        row.DecidedVia = surface;
        if (ibanState is not null) Advance(ibanState, tx, now);
        db.BankDecisionEvents.Add(EvaluatedEvent(tx, surface, now, computation, rule, person, row.AskReasons));
        return decision == PaymentMatchDecision.Awaiting ? BankEvaluationOutcome.Awaiting : BankEvaluationOutcome.Unmatched;
    }

    /// <summary>Kuralın girdisini kurar ve değerlendirir (sınıf özeti, "Dallar"). Kişiye bağlı girdiler (2-6) yalnız öneri varken
    /// okunur; önerinin kişisinin beklentileri de döner (olayın ölçüm değerleri).</summary>
    private async Task<(BankRuleResult Rule, PersonExpectations? Person)> EvaluateRuleAsync(BankTransaction tx,
        MatchComputation computation, BankIbanState? ibanState, DateTimeOffset now, CancellationToken ct)
    {
        PersonExpectations? person = null;
        TransferTraces? transfer = null;
        bool canonical = false, salesSyncReady = false;
        if (computation.ProposedWpfCustomerId is { } proposed)
        {
            person = await expectations.ReadAsync(tx.LicenseId, proposed, tx.Amount, now, ct);
            transfer = await traces.ForTransferAsync(tx.LicenseId, person.Person, tx.Amount, tx.OccurredAt, ct);
            // Asıl kayıt: birleştirilmemiş (varsayılan süzgeç) ve silinmemiş (koşul 4).
            canonical = await db.WpfCustomerProjections.AsNoTracking()
                .AnyAsync(p => p.Id == proposed && p.LicenseId == tx.LicenseId && p.PurgedAt == null, ct);
            salesSyncReady = await SalesModeGate.AutoApproveReadyAsync(db, tx.LicenseId, sales.Value, now, ct);
        }
        var input = new BankRuleInput(
            HasProposal: person is not null,
            Layer: computation.Layer,
            SupportedByIban: computation.SupportedByIbanMemory,
            TxHashPresent: tx.CounterpartyIbanHash is not null,
            TxHashValid: tx.CounterpartyIbanHashValid,
            IbanPersonCount: computation.IbanPersonCount,
            ProposalHasBankConfirm: computation.ProposedPersonHasBankConfirm,
            IbanShared: ibanState?.Shared == true,
            IbanDisputed: ibanState?.Disputed == true,
            CustomerCanonical: canonical,
            Amount: person?.Amount ?? AmountRuleOutcome.NoExpectation,
            AnyOpenUnreliable: person?.AnyOpenUnreliable == true,
            RequestedAgainAfterPayment: person?.RequestedAgainAfterPayment == true,
            LiveLease: person?.LiveLease == true,
            SalesSyncReady: salesSyncReady,
            PendingReceipt: transfer?.PendingReceipt == true,
            UnlinkedApprovedPayment: transfer?.UnlinkedApprovedPayment == true,
            UnallocatedSinceStream: person?.UnallocatedSinceStream == true,
            Age: now - tx.OccurredAt,
            UnverifiedGapReceipt: false,
            CandidateReasons: person is null ? CandidateReasons(computation.Evidence) : []);
        return (BankAutoApproveRule.Evaluate(input), person);
    }

    /// <summary>Önerisiz satırın aday nedenleri, eşleştiricinin kanıtından (sınıf özeti, "Dallar").</summary>
    private static IReadOnlyList<BankAskReason> CandidateReasons(string evidence) =>
        evidence.StartsWith(SharedIbanEvidencePrefix, StringComparison.Ordinal) ? [BankAskReason.IbanShared]
        : evidence.StartsWith(ConflictEvidencePrefix, StringComparison.Ordinal) ? [BankAskReason.IbanOtherCustomer]
        : [];

    /// <summary>İlk değerlendirme olayı (sınıf özeti, "Yazım").</summary>
    private static BankDecisionEvent EvaluatedEvent(BankTransaction tx, BankDecisionSurface surface, DateTimeOffset now,
        MatchComputation computation, BankRuleResult rule, PersonExpectations? person, string? askReasons)
    {
        IReadOnlyList<PickedExpectation> picked = person is null ? [] : person.RulePick;
        var details = new EvaluationDetails(
            picked.Select(p => new EvaluationDetails.Pick(p.RecordId, p.Version, p.Remaining)).ToList(),
            person?.SingleRemaining, ReceiptPaymentId: null, GapId: null);
        return new BankDecisionEvent
        {
            Id = Guid.NewGuid(),
            LicenseId = tx.LicenseId,
            CreatedAt = now,
            TxId = tx.Id,
            ExpectationId = picked.Count == 1 ? picked[0].RecordId : null,
            ActorKind = BankDecisionActorKind.System,
            Surface = surface,
            Action = BankDecisionActions.Evaluated,
            RuleVersion = BankAutoApproveRule.Version,
            WouldAutoApprove = rule.WouldAutoApprove,
            OrderSetReliable = person?.OrderSetReliable,
            WpfCustomerId = computation.ProposedWpfCustomerId,
            AskReasons = askReasons,
            DetailsJson = JsonSerializer.Serialize(details, DetailsJsonOptions),
        };
    }

    /// <summary>Tek kayıtta yeniden denenebilir hata (Karar 3): jeton, tekil indeks, 547 ya da karar kilidi zaman aşımı.</summary>
    private static bool IsRetryable(Exception ex) =>
        ex is DbUpdateConcurrencyException or BankDecisionBusyException
            or DbUpdateException { InnerException: SqlException { Number: 2601 or 2627 or 547 } };

    /// <summary><c>Evaluated</c> olayının <c>DetailsJson</c>'ı: yalnız Id, sürüm ve tutar (§2.6). Adlar küçük harfle başlar.</summary>
    private sealed record EvaluationDetails(
        IReadOnlyList<EvaluationDetails.Pick> Expectations,
        decimal? Requested,
        Guid? ReceiptPaymentId,
        Guid? GapId)
    {
        public sealed record Pick(Guid Id, int Version, decimal Remaining);
    }
}
