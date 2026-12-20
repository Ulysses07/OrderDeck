using System.Linq.Expressions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.Observability;
using OrderDeck.LicenseServer.Services.Privacy;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Bir saklama koşusunun sayıları.</summary>
public sealed record BankRetentionResult(int RawPurged, int UnmatchedDescriptionsPurged, int EvidencePurged,
    int TransactionsDeleted, int MatchesDeleted, int GapsDeleted, int IbanMemoriesDeleted, int IbanStates, int DecisionEvents,
    int DecisionEventCustomers)
{
    public int Total => RawPurged + UnmatchedDescriptionsPurged + EvidencePurged + TransactionsDeleted + MatchesDeleted
        + GapsDeleted + IbanMemoriesDeleted + IbanStates + DecisionEvents + DecisionEventCustomers;
}

/// <summary>
/// Banka verisinin saklama tablosu (KVKK K-6, Ö-14, K-4 öneri 2; not karar 1, 3, 5; süreler <see cref="BankOptions"/>). Süreler
/// hareketin İŞLEM tarihinden (<c>OccurredAt</c>) işler, çekim anından değil: ilk çekimdeki eski havale de işlem tarihinden
/// sayılır. Geç muhasebeleşen hareket çekildikten en az <see cref="BankOptions.MinDaysAfterFetch"/> gün kalır (eşleştirme ve
/// dekont bağdaştırması yetişsin), yani her süre fiilen <c>max(işlem tarihi + süre, çekim + 7 gün)</c>.
/// <list type="bullet">
/// <item>Hareketin tamamı ve eşleştirme satırı: <see cref="BankOptions.TransactionRetentionDays"/>. Eşleştirme satırı sayılara
/// indirgenmeden silinir (karar 3; ölçüm ekranı son 30 güne bakar). Gap satırı oluşturmasından aynı süre.</item>
/// <item>Ham kayıt: <see cref="BankOptions.RawJsonRetentionDays"/>.</item>
/// <item>Eşleşmeyen havalenin açıklaması ve gönderen adı: <see cref="BankOptions.UnmatchedDescriptionRetentionDays"/>.
/// "Eşleşen" = eşleştirme satırında gerçek müşteri, dekont bağı YA DA onaylı karar (<c>Approved</c>, <c>AutoApproved</c>,
/// <c>ClosedByReceipt</c>; spec 2026-10-10 §12) var; öneri ve soru eşleşme değildir. Eşleşenin açıklaması hareketle birlikte
/// gider.</item>
/// <item>Eşleştirmenin gerekçe metni: bağlı hareketin açıklamasıyla aynı anda (satırın oluşturulma anı süre değildir: tarama ya
/// da elle eşleme satırı geç oluşturduysa metin daha geç gitmez).</item>
/// <item>IBAN–müşteri bağı: <see cref="CustomerIbanMemory.LastConfirmedAt"/>'ten (yoksa oluşturmadan)
/// <see cref="BankOptions.IbanMemoryRetentionMonths"/> ay.</item>
/// <item>IBAN durumu (<see cref="BankIbanState"/>): son havaleden (<see cref="BankIbanState.LastTransferAt"/>)
/// <see cref="BankOptions.IbanStateRetentionMonths"/> ay; harekete bağlı değil, çekim alt sınırı yok. Lisansta o özetin bağı
/// yaşıyorsa kalır, bağla birlikte gider (S4 planı Karar 13); bu yüzden bağdan sonra koşar.</item>
/// <item>Karar olayı (<see cref="BankDecisionEvent"/>): yazılışından (<c>CreatedAt</c>)
/// <see cref="BankOptions.DecisionEventRetentionMonths"/> ay, kargo olayları dahil. İstisna (S4 planı Karar 14; tasarım §11.2):
/// bankadan onaylanmış ödemenin durumunu taşıyan iki tür (<see cref="HoldsLiveBankPayment"/>) ödeme onaylı kaldıkça kalır, kişi
/// alanı (<c>WpfCustomerId</c>) boşaltılarak: geri alma "Aynı ödeme" dekontlarını <c>SameAsBankPayment</c> olayından açar, hareketi
/// silinmiş onayın IBAN özetini <c>Confirmed</c> olayının <c>memoryId</c>'sinden bulur; sahibin geri almasında süre sınırı yok. Ödeme
/// geri alınınca sonraki koşu onları da siler. İstisna tek yüklemdedir: sahip "düz 24 ay" derse yalnız
/// <see cref="HoldsLiveBankPayment"/> ve kişi alanı partisi kalkar.</item>
/// </list>
/// Hareketin silinmesi ödemeyi, tahsisi, bakiye satırını, karar olayını ve kargo adımını silmez (spec §12: hareketsiz yaşarlar);
/// bekleyen soru (eşleştirme satırı) hareketle gider.
/// Önce süresi dolan hareketler silinir: sonraki boşaltmalar onlar için boşuna koşmaz. Her imha partisi kişisel veri içermeyen
/// kalıcı kaydını (<see cref="DataDestruction"/>) satırın lisansı başına, AYNI SaveChanges'te yazar (yayıncı kendi verisinin imha
/// kanıtını isteyebilir); başarılı koşu sonda bir koşu kaydı (<see cref="DataDestruction.RecordRun"/>) bırakır. İş düşerse
/// yöneticiye e-posta gider (<see cref="AdminJobAlerts"/>) ve istisna Hangfire'a çıkar. Partiler <see cref="BatchSize"/>'lık;
/// InMemory ExecuteUpdate/Delete desteklemediği için izlenen parti kalıbı (iki sağlayıcıda da aynı çalışır; gerçek SQL Server
/// çevirisi <c>BankDataRetentionRelationalTests</c>'te). <c>PaymentMatch.UpdatedAt</c> ve <c>BankIbanState.UpdatedAt</c>
/// eşzamanlılık jetonudur: okunduktan sonra yazılmış eşleşmenin ya da IBAN durumunun silinmesi ya da boşaltılması düşer, iş
/// uyarır ve ertesi gün yeniden dener. Karar olayının jetonu yok: shopper silmesi aynı olayın kişi alanını boşaltırken iş onu
/// silerse silmenin güncellemesi 0 satır etkiler ve silme yeniden denemesinde onu ayırır (S4 planı Görev 7); iki boşaltma aynı
/// sonucu yazar. İş banka karar kilidini almaz (S4 planı Karar 5): açıklama boşaltmasıyla yarışan değerlendirme "önce
/// değerlendirme, sonra iş" sırasına denk düşer, kanıtı ertesi koşu siler.
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 600)]
[AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
public sealed class BankDataRetentionJob
{
    /// <summary>Tek SaveChanges'te en fazla bu kadar satır; partiler arasında izleyici boşaltılır. İlk koşu (ya da uzun bir
    /// kesintiden sonraki) on binlerce satırı — ham JSON dahil — tek listede belleğe almasın, tek dev işlem açmasın.</summary>
    public const int BatchSize = 500;

    public const string JobId = "bank-data-retention";
    public const string FailureSubject = "[OrderDeck] Banka veri saklama işi düştü";

    private readonly LicenseDbContext _db;
    private readonly BankOptions _opt;
    private readonly AdminJobAlerts _alerts;
    private readonly ILogger<BankDataRetentionJob> _log;

    public BankDataRetentionJob(LicenseDbContext db, IOptions<BankOptions> opt, AdminJobAlerts alerts,
        ILogger<BankDataRetentionJob> log)
    { _db = db; _opt = opt.Value; _alerts = alerts; _log = log; }

    /// <summary>Düşerse yöneticiye e-posta (KVKK Ö-13) ve istisna Hangfire'a çıkar (koşu Failed).</summary>
    public async Task<BankRetentionResult> RunAsync(CancellationToken ct = default)
    {
        try
        {
            return await RunCoreAsync(ct);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            _log.LogError(ex, "Banka veri saklama işi düştü");
            await _alerts.SendAsync(FailureSubject,
                $"bank-data-retention düştü: {ex.GetType().Name}. Hangfire panosuna bakın; iş ertesi gün yeniden koşar, " +
                "o güne kadar saklama süreleri aşılmış olur.", CancellationToken.None);
            throw;
        }
    }

    private async Task<BankRetentionResult> RunCoreAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var fetchFloor = now.AddDays(-_opt.MinDaysAfterFetch);
        var transactionCutoff = now.AddDays(-_opt.TransactionRetentionDays);
        var rawCutoff = now.AddDays(-_opt.RawJsonRetentionDays);
        var unmatchedCutoff = now.AddDays(-_opt.UnmatchedDescriptionRetentionDays);
        var memoryCutoff = now.AddMonths(-_opt.IbanMemoryRetentionMonths);
        var stateCutoff = now.AddMonths(-_opt.IbanStateRetentionMonths);
        var floor = $"FetchedAt+{_opt.MinDaysAfterFetch}g";

        // 1. Süresi dolan hareketlerin tamamı, eşleştirme satırlarıyla; gap satırları.
        var (transactions, matches) = await DeleteExpiredTransactionsAsync(transactionCutoff, fetchFloor,
            $"OccurredAt+{_opt.TransactionRetentionDays}g, {floor}", ct);
        var gaps = await DeleteInBatchesAsync(
            _db.PaymentMatchGaps.Where(g => g.CreatedAt < transactionCutoff).OrderBy(g => g.Id), g => g.LicenseId,
            "PaymentMatchGaps", $"CreatedAt+{_opt.TransactionRetentionDays}g", ct);

        // 2. Ham kayıt.
        var raw = await PurgeInBatchesAsync(
            _db.BankTransactions.Where(t => t.RawJson != null && t.OccurredAt < rawCutoff && t.FetchedAt < fetchFloor)
                .OrderBy(t => t.Id), t => t.LicenseId,
            t => t.RawJson = null, "BankTransactions.RawJson", $"OccurredAt+{_opt.RawJsonRetentionDays}g, {floor}", ct);

        // 3. Eşleşmeyen havalenin açıklaması ve gönderen adı. Eşleşen = gerçek müşteri, dekont bağı ya da onaylı karar (spec
        //    §12; karar ölçütü PaymentId'yi boşaltıp kararı tutan bir yolda da açıklamayı korur).
        var linked = _db.PaymentMatches.Where(m => m.ActualWpfCustomerId != null || m.PaymentId != null
                || m.Decision == PaymentMatchDecision.Approved || m.Decision == PaymentMatchDecision.AutoApproved
                || m.Decision == PaymentMatchDecision.ClosedByReceipt)
            .Select(m => m.BankTransactionId);
        var unmatched = await PurgeInBatchesAsync(
            _db.BankTransactions.Where(t => t.DescriptionPurgedAt == null && t.OccurredAt < unmatchedCutoff
                    && t.FetchedAt < fetchFloor && !linked.Contains(t.Id))
                .OrderBy(t => t.Id), t => t.LicenseId,
            t => { t.Description = null; t.CounterpartyName = null; t.DescriptionPurgedAt = now; },
            "BankTransactions.Description+CounterpartyName",
            $"OccurredAt+{_opt.UnmatchedDescriptionRetentionDays}g, {floor}, eşleşmeyen", ct);

        // 4. Gerekçe metni bağlı hareketin açıklamasıyla gider (bu koşuda ya da önce boşaltılmış). UpdatedAt eşzamanlılık
        //    jetonudur, her yazan ilerletir: arada okuyup yazan bir bağdaştırma çakışmayı görsün.
        var evidence = await PurgeInBatchesAsync(
            _db.PaymentMatches.Where(m => m.Evidence != null
                    && _db.BankTransactions.Any(t => t.Id == m.BankTransactionId && t.DescriptionPurgedAt != null))
                .OrderBy(m => m.Id), m => m.LicenseId,
            m => { m.Evidence = null; m.UpdatedAt = now; }, "PaymentMatches.Evidence", "hareketin açıklamasıyla", ct);

        // 5. IBAN–müşteri bağı: son doğrulanmış havaleden (P1 öncesi satırda öğrenmeden).
        var memories = await DeleteInBatchesAsync(
            _db.CustomerIbanMemories.Where(m => (m.LastConfirmedAt ?? m.CreatedAt) < memoryCutoff).OrderBy(m => m.Id),
            m => m.LicenseId, "CustomerIbanMemories", $"LastConfirmedAt+{_opt.IbanMemoryRetentionMonths}ay", ct);

        // 6. IBAN durumu: son havaleden (harekete bağlı değil, çekim alt sınırı yok). Lisansta o özetin bağı yaşıyorsa satır
        //    kalır, bağla birlikte gider (S4 planı Karar 13): bağ yaşarken Disputed ve Shared düşmesin. 5. adımdan SONRA: aynı
        //    koşuda süresi dolan bağ önce gider.
        var states = await DeleteInBatchesAsync(
            _db.BankIbanStates.Where(s => s.LastTransferAt < stateCutoff
                    && !_db.CustomerIbanMemories.Any(m => m.LicenseId == s.LicenseId && m.IbanHash == s.IbanHash))
                .OrderBy(s => s.Id),
            s => s.LicenseId, BankSubjectScrub.IbanStateTarget, $"LastTransferAt+{_opt.IbanStateRetentionMonths}ay, bağ yok", ct);

        // 7. Karar olayı: yazılışından (kargo olayları dahil). İstisna (Karar 14): bankadan onaylanmış ödemenin iki durum olayı
        //    kalır, kişi alanı boşalır (boşaltılan alan süzgeçte: ikinci koşu aynı olayları seçmez, sahte imha kaydı yazılmaz).
        var eventCutoff = now.AddMonths(-_opt.DecisionEventRetentionMonths);
        var holdsLive = HoldsLiveBankPayment(_db);
        var decisionEvents = await DeleteInBatchesAsync(
            _db.BankDecisionEvents.Where(e => e.CreatedAt < eventCutoff).Where(Not(holdsLive)).OrderBy(e => e.Id),
            e => e.LicenseId, "BankDecisionEvents", $"CreatedAt+{_opt.DecisionEventRetentionMonths}ay", ct,
            PreserveCardEvidenceAsync);
        var decisionEventCustomers = await PurgeInBatchesAsync(
            _db.BankDecisionEvents.Where(e => e.CreatedAt < eventCutoff && e.WpfCustomerId != null).Where(holdsLive)
                .OrderBy(e => e.Id),
            e => e.LicenseId, BankSubjectScrub.DecisionEvent, BankSubjectScrub.DecisionEventCustomerTarget,
            $"olay +{_opt.DecisionEventRetentionMonths}ay, canlı banka ödemesi", ct);

        var result = new BankRetentionResult(raw, unmatched, evidence, transactions, matches, gaps, memories, states, decisionEvents,
            decisionEventCustomers);
        if (result.Total > 0) _log.LogInformation("Banka veri saklama: {Result}", result);
        // Başarılı koşunun kaydı, silecek satır olmasa da (iç imha prosedürü §4.2-3: son başarılı çalışma buradan okunur).
        // Ölçüt Criterion sütununa (100) sığmalı ve harfle başlamalı: imha özetinin CSV'sine olduğu gibi girer, + ile başlayan
        // hücreyi tablolama programı formül sayar.
        DataDestruction.RecordRun(_db, JobId, $"işl.+{_opt.TransactionRetentionDays}g / ham {_opt.RawJsonRetentionDays}g / " +
            $"eşl.dışı {_opt.UnmatchedDescriptionRetentionDays}g / bağ {_opt.IbanMemoryRetentionMonths}ay / " +
            $"IBAN durumu {_opt.IbanStateRetentionMonths}ay / olay {_opt.DecisionEventRetentionMonths}ay / " +
            $"çekim+{_opt.MinDaysAfterFetch}g");
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
        return result;
    }

    /// <summary>
    /// Olay saklamasının istisna yüklemi (S4 planı Karar 14; tasarım §11.2), tek yerde: olay bankadan onaylanmış bir ödemenin
    /// durumunu taşıyor. Ödeme lisansta <c>Status = Approved</c> ve <c>ApprovalSource</c> <c>BankHuman</c> ya da <c>BankAuto</c>;
    /// <c>Source</c> süzülmez ("Bu dekontu onayla" kolu <c>Source = Receipt</c> kalan dekontu <c>BankHuman</c> ile onaylar), ölçüt
    /// hareketi silinmiş onayın geri almasınınkiyle aynıdır. İki tür: <see cref="BankDecisionActions.SameAsBankPayment"/>
    /// (<c>RelatedPaymentId</c> o ödeme) ve <see cref="BankDecisionActions.Confirmed"/> (<c>PaymentId</c> o ödeme). Kargo olayları
    /// girmez. SQL'e çevrilir (ödemede EXISTS).
    /// </summary>
    public static Expression<Func<BankDecisionEvent, bool>> HoldsLiveBankPayment(LicenseDbContext db) =>
        e => db.Payments.Any(p => p.LicenseId == e.LicenseId && p.Status == PaymentStatus.Approved
            && (p.ApprovalSource == PaymentApprovalSource.BankHuman || p.ApprovalSource == PaymentApprovalSource.BankAuto)
            && ((e.Action == BankDecisionActions.SameAsBankPayment && p.Id == e.RelatedPaymentId)
                || (e.Action == BankDecisionActions.Confirmed && p.Id == e.PaymentId)));

    // Genişletmeden önce verilen kararın kişisel veri içermeyen kısmını, olayı silen aynı kayıtta koru.
    private async Task PreserveCardEvidenceAsync(List<BankDecisionEvent> batch, CancellationToken ct)
    {
        var ids = batch.Where(e => e.Action == BankDecisionActions.ShipmentDecided && e.StepId != null)
            .Select(e => e.StepId!.Value).Distinct().ToList();
        if (ids.Count == 0) return;

        var steps = await _db.PaymentShipmentSteps
            .Where(s => ids.Contains(s.Id) && s.ReturnCardJson == null
                        && s.State != PaymentShipmentStepState.Closed && s.State != PaymentShipmentStepState.Reverting)
            .ToListAsync(ct);
        if (steps.Count == 0) return;

        // Silme sırası olay zamanı değildir. Aynı adımın halen saklanan en yeni seçimini kullan.
        var events = await _db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.StepId != null && ids.Contains(e.StepId.Value) && e.Action == BankDecisionActions.ShipmentDecided)
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
            .Select(e => new { e.LicenseId, e.PaymentId, e.StepId, e.DetailsJson }).ToListAsync(ct);
        var byStep = events.ToLookup(e => (e.LicenseId, e.PaymentId, e.StepId), e => e.DetailsJson);
        foreach (var step in steps)
            step.ReturnCardJson = ShipmentCardEvidence.Read(null, byStep[(step.LicenseId, step.PaymentId, step.Id)])?.ToJson();
    }

    private static Expression<Func<T, bool>> Not<T>(Expression<Func<T, bool>> predicate) =>
        Expression.Lambda<Func<T, bool>>(Expression.Not(predicate.Body), predicate.Parameters);

    /// <summary>Süresi dolan hareketleri eşleştirme satırlarıyla birlikte siler (eşleşme FK kaskadına bırakılmaz: jetonu
    /// sınansın, sayısı kayda geçsin); her parti imha kaydını satırın lisansı başına yazar.</summary>
    private async Task<(int Transactions, int Matches)> DeleteExpiredTransactionsAsync(DateTimeOffset cutoff,
        DateTimeOffset fetchFloor, string criterion, CancellationToken ct)
    {
        int transactions = 0, matches = 0;
        while (true)
        {
            var batch = await _db.BankTransactions.Where(t => t.OccurredAt < cutoff && t.FetchedAt < fetchFloor)
                .OrderBy(t => t.Id).Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0) break;
            var ids = batch.Select(t => t.Id).ToList();
            var rows = await _db.PaymentMatches.Where(m => ids.Contains(m.BankTransactionId)).ToListAsync(ct);
            _db.PaymentMatches.RemoveRange(rows);
            _db.BankTransactions.RemoveRange(batch);
            RecordPerLicense(batch.Select(t => t.LicenseId), "BankTransactions", DataDestruction.Actions.Deleted, criterion);
            RecordPerLicense(rows.Select(m => m.LicenseId), "PaymentMatches", DataDestruction.Actions.Deleted, criterion);
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();
            transactions += batch.Count;
            matches += rows.Count;
            if (batch.Count < BatchSize) break;
        }
        return (transactions, matches);
    }

    /// <summary>Partinin imha kaydı satırın lisansı başına (yayıncı kendi verisinin imha kanıtını isteyebilir: VİS denetim ve
    /// bilgi verme). Satır sayısı silinen/boşaltılan kümeden. İzleyiciye ekler; partinin SaveChanges'i yazar.</summary>
    private void RecordPerLicense(IEnumerable<Guid> rowLicenses, string target, string action, string criterion)
    {
        foreach (var license in rowLicenses.GroupBy(l => l))
            DataDestruction.Record(_db, license.Key, target, action, license.Count(), criterion,
                DataDestruction.Triggers.Retention, DataDestruction.SystemActor);
    }

    /// <summary>Sıralı sorgunun seçtiği satırları <see cref="BatchSize"/>'lık partilerle siler; silinen satır sorgudan düşer,
    /// her parti baştan sorgulanır.</summary>
    private async Task<int> DeleteInBatchesAsync<T>(IQueryable<T> expired, Func<T, Guid> licenseOf, string target,
        string criterion, CancellationToken ct, Func<List<T>, CancellationToken, Task>? beforeDelete = null) where T : class
    {
        var total = 0;
        while (true)
        {
            var batch = await expired.Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0) return total;
            if (beforeDelete is not null) await beforeDelete(batch, ct);
            _db.RemoveRange(batch);
            RecordPerLicense(batch.Select(licenseOf), target, DataDestruction.Actions.Deleted, criterion);
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();
            total += batch.Count;
            if (batch.Count < BatchSize) return total;
        }
    }

    /// <summary><paramref name="expired"/>'i <see cref="BatchSize"/>'lık partilerle boşaltır. Sorgu, boşaltılan satırı artık
    /// seçmeyecek biçimde yazılmalı (boşaltılan alan filtrenin içinde): her parti baştan sorgulanır, Skip gerekmez.</summary>
    private async Task<int> PurgeInBatchesAsync<T>(IQueryable<T> expired, Func<T, Guid> licenseOf, Action<T> purge,
        string target, string criterion, CancellationToken ct) where T : class
    {
        var total = 0;
        while (true)
        {
            var batch = await expired.Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0) return total;
            foreach (var row in batch) purge(row);
            RecordPerLicense(batch.Select(licenseOf), target, DataDestruction.Actions.Nulled, criterion);
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();
            total += batch.Count;
            if (batch.Count < BatchSize) return total;
        }
    }
}
