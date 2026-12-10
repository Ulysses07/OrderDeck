using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain.Bank;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Telafi taraması: <see cref="MatchingBankTransactionSink"/>'in kaçırdığı gelen hareketleri değerlendirir. Çekim işi bir
/// hareketi sink'e yalnız bir kez verir (<see cref="IBankTransactionSink"/> sözleşmesi); sink düşerse (DB kesintisi, hata)
/// hareket sonsuza dek önerisiz kalırdı. Eşleştirmeye açık Obifin bağlantısı (<see cref="ObifinConnectionService.MatchingActive"/>;
/// KVKK K-6) olan lisansların son <see cref="LookbackDays"/> gündeki, tutarı
/// sıfır olmayan, en az <see cref="FetchGrace"/> önce çekilmiş, hiç <see cref="PaymentMatch"/>'i olmayan GELEN hareketleri en
/// eskiden başlanarak koşu başına en çok <see cref="MaxPerRun"/> tane sink'in yolundan değerlendirilir
/// (<see cref="BankPaymentDecisionService.EvaluateAsync"/>, yüzey <see cref="BankDecisionSurface.Sweep"/>). Lisans <c>enabled</c>
/// değilse ya da hareket <c>BankQuestionsSince</c>'ten eskiyse bu bugünkü gölge yoldur: eşleştirici her işlenen harekete bir satır
/// yazar (Proposed ya da dışlanan dahil NoProposal), ardından hareketle açık gap'i de çözmeyi dener
/// (<see cref="PaymentMatchReconciler.MatchAndResolveGapAsync"/>); yoksa taramanın eşleştirdiği hareketi bekleyen gap hiç
/// çözülmezdi. Öneri yazılıp gap çözümü düşerse hareket bir daha taranmaz, gap açık kalır. <c>enabled</c>'da satır, karar ve
/// olay tek kayıtta yazılır (karar yolu); işlenen hareket bir daha 1. aşamada taranmaz.
/// <para><b>1b: değerlendirilmeyi bekleyenler.</b> 1. aşamadan sonra <see cref="BankEvaluationQueue.Pending"/>: <c>enabled</c>
/// lisansın <c>Since</c>'ten yeni, satırı olmayan ya da satırı <c>None</c> kalmış, çekimi <see cref="FetchGrace"/>'ten eski gelen
/// hareketleri; en eskiden başlanarak koşu başına en çok <see cref="MaxPerRun"/>, aynı yoldan. <see cref="LookbackDays"/> yalnız
/// 1. aşamanın, yani gölge yolun sınırıdır: bayrak arada kapalıyken gölgede yazılmış <c>None</c> satırlar (bayrağı kapatıp açmak
/// <c>Since</c>'i sıfırlamaz, tasarım §3) ve düşen ya da vazgeçilen (<see cref="BankEvaluationOutcome.GaveUp"/>) değerlendirmenin
/// hareketi 30 günden eski olsa da değerlendirilir. Karar katmanına giren satır kuyruktan çıkar. Bu koşunun 1. aşamasında düşen
/// hareket 1b'de (ve 3. aşamada) atlanır: karar yolunda düşen hareket satırsız kalıp kuyruğa da girer, aynı koşuda yeniden
/// denenseydi hata iki kez loglanıp sayılırdı; sonraki koşu yeniden dener. Vazgeçilen hareket atlanmaz, 1b onu aynı koşuda yeniden
/// dener.</para>
/// <para><b>2. aşama: IBAN hafızası değişince.</b> Eşleştirici hafızayı yalnız hesap anında okur. Kural: insan kararı olmayan bir
/// satırın önerisi hafızanın GÜNCEL haliyle hesaplanmış olmalı. Elle eşleme ve kaldırma bunu anında uygular
/// (<see cref="PaymentMatchReconciler"/>, "IBAN hafızası eski havalelere de uygulanır"); bu aşama telafisidir: o yeniden
/// değerlendirme düştüyse, bağ dekont onayıyla öğrenildiyse ya da karar bu kuraldan önce verildiyse (ilk koşu geriye dönük
/// doldurmayı kendisi yapar). Aynı lisans kümesi; pencere <see cref="PaymentMatchReconciler.ReevaluationSince"/> (eşleşmeyen
/// açıklamanın saklama sınırından bir gün içeride). Satırı olan, kararsız (öneri ya da öneri yok, karar anı ve dekont boş, karar
/// katmanında değil), açıklaması silinmemiş, IBAN özetli gelen hareketlerden şunlar: (a) özetinin AYNI lisansta bağı var, satır
/// bağdan ÖNCE hesaplanmış ve bağın özeti lisansta özeti geçerli (<see cref="BankTransaction.CounterpartyIbanHashValid"/>) bir harekette
/// görünüyor — yoksa eski maskeli özetten öğrenilmiş bir bağ aynı maskeyi taşıyan başka göndericilere yayılırdı; ya da (b)
/// kanıtında "iban-memory" geçiyor ve aynı lisansta bağ artık yok (kaldırmanın anlık geri alması koşamadı). En yeniden
/// başlanarak koşu başına en çok <see cref="MaxReevaluationsPerRun"/>. Hesaplandıktan sonra dışlama listesine giren kodlu
/// hareket bellekte atlanmaz: eşleştirici ona "excluded:KOD" yazar, sonraki koşunun seçimi o öneki eler (atlansaydı her saat
/// yeniden seçilip kotada yer kaplardı). Yeniden hesap <see cref="PaymentMatchReconciler.ReevaluateUndecidedAsync"/> (yalnız
/// eşleştirici, insan kararı kilidi ve jeton; hareket her denemeden önce taze okunur, iki çakışmada satır atlanır); günlükteki
/// sayı yalnız kararsız kalan yeniden hesapları sayar. İdempotent: yeniden hesaplanan satır bağdan yenidir, (b)'nin kanıtı artık
/// bağsız "iban-memory" taşımaz. Bilinen sınır: bağdan sonra hesaplanmış ama o an müşteri projeksiyonu henüz gelmemiş satırı
/// yakalamaz. Performans: (LicenseId, CounterpartyIbanHash) indeksi yok; (a)'nın iç içe EXISTS'i etkin lisansların hareketlerini
/// tarar. Bugünkü hacimde kabul edilebilir; büyürse filtreli indeks ayrı bir göçle eklenir.</para>
/// <para><b>Karar katmanı kilidi (tasarım §2.4).</b> <see cref="PaymentMatch.Decision"/> ≠ None satır bağdan önce hesaplanmış olsa
/// da 2. aşamada seçilmez: önerisi yayıncının önündeki sorudur. Eşleştirici ona yine dokunmazdı (aynı kilit); seçim onu baştan eler,
/// yoksa bağdan eski kalan satır her koşuda yeniden seçilip kotada yer kaplardı. Kilidin öbür yerleri
/// <see cref="PaymentMatchReconciler"/>'dadır (sınıf özeti, "Karar katmanı kilidi"). S2b'de prod'da böyle satır yoktur (okuyucu
/// önce). Kilit <c>Unmatched</c>'ı da kapsar: tasarım §3'ün <c>Unmatched → Awaiting</c> yeniden değerlendirmesi 3. aşamadır, ayrı
/// yoldan (kilit gevşemez). 1. aşama satırı olan hareketi zaten seçmez, 1b yalnız karar katmanına girmemiş satırı seçer. Seçimin
/// <c>Decision</c> denetimi düz okumadır: RCSI'da uçuştaki (commit olmamış) karar yazımını görmez, onu eşleştiricinin kaydındaki
/// jeton yakalar (<see cref="BankPaymentDecisionService"/> sınıf özeti, "RCSI'da hakem jetondur").</para>
/// <para><b>3. aşama: eşleşmeyen havale IBAN değişince (tasarım §3 "Geçişler"; S3a planı Karar 15).</b> 2. aşamadan sonra
/// <see cref="BankPaymentDecisionService.ReevaluateUnmatchedAsync"/> (yüzey <see cref="BankDecisionSurface.Sweep"/>): öneri ya da
/// aday çıkan satır soruya döner (<c>Awaiting</c>, revizyon +1, <c>Reevaluated</c>), çıkmayanın yalnız kanıtı ve jetonu yazılır;
/// jeton bağdan yeni olur, sonraki koşu satırı seçmez (idempotent). Servisin üçüncü ölçütü olan dekont adayı (gap planı) bu yolda
/// bugün hep boştur: karar katmanındaki hareketi dekontun aday seçimi alınmış sayar (servisin sınıf özeti). Seçim: <c>enabled</c>
/// lisans (<see cref="BankQuestionGate.EnabledLicenses"/>), <c>Decision = Unmatched</c>, karar anı ve dekont boş, dışlanmamış
/// (eşleştiricinin kuralı, <see cref="PaymentMatcher.IsExcluded"/>: gelen, tutarı sıfır olmayan, kodu dışlama listesinde olmayan,
/// para birimi TL/TRY), açıklaması silinmemiş, IBAN özetli, pencere <see cref="PaymentMatchReconciler.ReevaluationSince"/>,
/// hareketin olaylarında <c>Declined</c> ya da <c>Reverted</c> yok ("Hayır" denmiş ya da onayı geri alınmış satıra dokunulmaz) ve
/// 2. aşamanın (a) ölçütü (özetin aynı lisansta satırdan yeni bağı var, bağın özeti lisansta geçerli özetli bir harekette görünüyor).
/// En yeniden başlanarak koşu başına en çok <see cref="MaxReevaluationsPerRun"/>; bu koşuda düşen hareket atlanır. Servis seçimi taze
/// satırda yeniden sınar. Seçimin (a) ölçütü, lisans kümesi ve IBAN özeti dışındaki kısmı "Evet"in yeniden değerlendirme tetiğiyle
/// (S3b planı Karar 24) tek sorgudur (<see cref="BankPaymentDecisionService.UnmatchedReevaluationRows"/>): ikisi ayrışamaz. Dışlama
/// sorguda uygulanır: kod listesi ayardır, sorguya parametre olarak geçer (eşleştiricinin kümesi gibi kırpılmış ve harf duyarsız),
/// para birimi eşleştiricinin kuralıyla (kırpılmış değer TL ya da TRY). Servis dışlanan satıra dokunmaz (yazmaz); seçim onu elemeseydi
/// dışlama listesine değerlendirmeden sonra giren kodlu hareketin satırı bağdan eski kalır, her koşuda yeniden seçilip pencere
/// boyunca kotada yer kaplardı. 2. aşama aynı sonucu eşleştiricinin <c>excluded:KOD</c> kanıtıyla alır; karar katmanındaki satıra o
/// kanıt yazılmaz.</para>
/// <para>Lisans süzgeci sorguyu (LicenseId, Direction, OccurredAt) indeksinde lisans başına aramaya çevirir (bağlantısız,
/// durdurulmuş ya da yerel verisi silinmiş lisansın hareketi de gelmez). Tampon süre: uzun bir çekim hareketi kaydedip henüz sink'e vermemişken (çekim :05'te
/// başlar, tarama :07'de) tarama aynı hareketi kapmasın; sink bir hareketi çekimden saniyeler sonra işler.</para>
/// <para>Bir hareketin hatası sıradakileri bekletmez: loglanır (hareket Id'si + istisna; açıklama, ad, tutar değil),
/// sıradakine geçilir, sonda tek <see cref="AggregateException"/> fırlar (Hangfire koşuyu Failed gösterir). Aksi hâlde en
/// eskiden başlayan tarama kalıcı düşen tek bir harekette durup arkasındakileri aç bırakırdı. Yalnız ilk
/// <see cref="MaxReportedFailures"/> hata Error düzeyinde loglanır ve istisnaya konur (gerisi Debug; toplam mesajda):
/// eşleştiricideki bir hata her satırı düşürürse koşu yüzlerce yığın izi üretmesin. Art arda
/// <see cref="ConsecutiveFailureLimit"/> hata zehirli satır değil kesintidir: aşama kesilir; 1. aşama kesilirse koşu kesilir (1b, 2.
/// ve 3. aşama da koşmaz), 2. aşama kesilirse 3. aşama koşmaz. Toplam, raporlanan hatalar ve bu koşuda düşen hareketler dört aşamada,
/// ardışık sayaç 1., 2. ve 3. aşamada ortaktır. 1b'nin ardışık sayacı kendinedir ve kesilmesi 2. ve 3. aşamayı durdurmaz: kuyruğu
/// yaşlanmaz, başında kalıcı düşen hareketler birikip her koşuda sınırı doldurabilir (1b'nin arkası bekler, koşu Failed görünür);
/// ortak sayaçla tek lisansın verisi bütün lisansların 2. ve 3. aşamasını süresiz durdururdu. Kesintiyse 2. aşama da sınırında
/// kesilir. Yalnız işin kendi iptali döngüyü hemen keser, hata sayılmaz. Değerlendirmenin vazgeçmesi
/// (<see cref="BankEvaluationOutcome.GaveUp"/>: iki çakışma, hiçbir şey yazılmadı) ve yeniden değerlendirmenin iki çakışması hata
/// değildir; servis uyarı loglar.</para>
/// <para>Çekimle eşzamanlı koşabilir: aynı hareketi sink de değerlendiriyorsa gölgede eşleştirici tek satırda buluşturur, karar
/// yolunda hareket başına tek satır indeksi kaybedeni yeniden denemeye düşürür ve o satıra dokunmaz (tek satır, tek olay).</para>
/// <para><b>Yayıncıya bildirim (tasarım §6 "Yayıncıya push"; S3c planı Karar 4).</b> Koşuda yeni doğan sorular lisans başına sayılır
/// (<see cref="NewAwaitingTally"/>): 1. aşamanın ve 1b'nin <see cref="BankEvaluationOutcome.Awaiting"/>'i ile 3. aşamanın soruya
/// dönen satırı; ikisi de commit'ten sonra döner. <c>Unmatched</c>, gölge yol ve 2. aşama sayılmaz. Sayım koşunun sonunda,
/// <c>finally</c>'de tek çağrıyla <see cref="BankTransferNotifier"/>'a gider, iptal edilemez jetonla: koşunun
/// <see cref="AggregateException"/>'ı, işin iptali ya da beklenmeyen hata commit edilmiş soruların bildirimini düşürmez (tarama onları
/// bir daha değerlendirmez); bildirici fırlatmaz, asıl istisnayı maskelemez. "Evet"in yeniden değerlendirme tetiği
/// (<see cref="BankPaymentDecisionService.ConfirmAsync"/>'in commit sonrası adımı) bu yoldan geçmez, bildirim üretmez: operatör
/// listededir.</para></summary>
[DisableConcurrentExecution(LockResource, 300)]
[AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
public sealed class BankMatchSweepJob
{
    public const string LockResource = "bank-match-sweep";
    public const int LookbackDays = 30;
    public const int MaxPerRun = 500;
    /// <summary>2. ve 3. aşamada (IBAN hafızası değişince), her biri için ayrı, koşu başına en çok yeniden değerlendirilen
    /// satır.</summary>
    public const int MaxReevaluationsPerRun = 500;
    /// <summary>Bu kadar hareketten bir izleyici boşaltılır: öneri satırları koşu boyunca birikmesin.</summary>
    public const int TrackerClearInterval = 50;
    /// <summary>Koşu başına Error düzeyinde loglanan ve <see cref="AggregateException"/>'a konan en fazla hata.</summary>
    public const int MaxReportedFailures = 5;
    /// <summary>Arada tek başarı olmadan bu kadar hata: kesinti sayılır, aşama kesilir (1. aşamada koşu; sınıf özeti).</summary>
    public const int ConsecutiveFailureLimit = 20;
    /// <summary>Çekimden bu kadar süre geçmemiş hareket taranmaz: sink'in sırasındadır.</summary>
    public static readonly TimeSpan FetchGrace = TimeSpan.FromMinutes(15);

    /// <summary>Eşleştiricinin dışlanan harekete yazdığı kanıtın öneki (<c>excluded:KOD</c>).</summary>
    private const string ExcludedEvidencePrefix = "excluded:";
    /// <summary>Eşleştiricinin IBAN hafızasından gelen önerinin kanıtında geçen işaret.</summary>
    private const string IbanMemoryEvidence = "iban-memory";

    private readonly LicenseDbContext _db;
    private readonly PaymentMatchReconciler _reconciler;
    private readonly BankPaymentDecisionService _decisions;
    private readonly BankTransferNotifier _notifier;
    private readonly BankOptions _bank;
    private readonly ILogger<BankMatchSweepJob> _log;

    public BankMatchSweepJob(LicenseDbContext db, PaymentMatchReconciler reconciler, BankPaymentDecisionService decisions,
        BankTransferNotifier notifier, IOptions<BankOptions> bank, ILogger<BankMatchSweepJob> log)
    {
        _db = db; _reconciler = reconciler; _decisions = decisions; _notifier = notifier; _bank = bank.Value; _log = log;
    }

    /// <summary>1. aşamada değerlendirilen hareket sayısını döner (1b'nin, 2. ve 3. aşamanın sayısı günlükte). Değerlendirmenin
    /// vazgeçtiği ya da silinmiş bulduğu hareket sayılmaz. Koşunun yeni soruları her çıkışta (dönüş, hata, iptal) bildirilir
    /// (sınıf özeti, "Yayıncıya bildirim").</summary>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var tally = new NewAwaitingTally();
        try
        {
            return await RunStagesAsync(tally, ct);
        }
        finally
        {
            // Sorular commit edildi: iptal edilemez jeton (işin jetonu iptaldeyse kapı okuması düşer, bildirim kalıcı kaybolurdu).
            // Bildirici fırlatmaz: asıl istisna (AggregateException, iptal) maskelenmez.
            await _notifier.NotifyNewAwaitingAsync(tally.Drain(), CancellationToken.None);
        }
    }

    /// <summary><see cref="RunAsync"/>'in gövdesi: dört aşama; 1. aşama, 1b ve 3. aşamanın yeni soruları
    /// <paramref name="tally"/>'ye sayılır.</summary>
    private async Task<int> RunStagesAsync(NewAwaitingTally tally, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var since = now.AddDays(-LookbackDays);
        var settled = now - FetchGrace;
        // KVKK K-6: yalnız eşleştirmeye açık bağlantının lisansı (ObifinConnectionService.MatchingActive). Alt sorgu yerel
        // değişkende (DisableEndedLicensesAsync'teki activeLicenseIds kalıbı): ifade özelliği lambda'nın içinde çağrılsaydı EF onu
        // çeviremeyebilirdi.
        var matchingLicenses = _db.ObifinConnections.Where(ObifinConnectionService.MatchingActive).Select(c => c.LicenseId);
        var missed = await _db.BankTransactions.AsNoTracking()
            .Where(t => matchingLicenses.Contains(t.LicenseId)
                && t.Direction == BankTransactionDirection.Incoming && t.Amount != 0 && t.OccurredAt >= since
                && t.FetchedAt < settled
                && !_db.PaymentMatches.Any(m => m.BankTransactionId == t.Id))
            .OrderBy(t => t.OccurredAt).ThenBy(t => t.Id)
            .Take(MaxPerRun)
            .ToListAsync(ct);

        var failures = new Failures();
        var matched = await EvaluateAllAsync(missed, failures, tally, ct);
        if (missed.Count > 0)
            _log.LogInformation("Banka eşleştirme taraması: {Matched} kaçırılmış hareket değerlendirildi, {Failed} düştü",
                matched, failures.Failed);

        // 1b (sınıf özeti): karar bekleyenler, LookbackDays'siz; bu koşuda düşen hareket atlanır. Ardışık sayaç 1b'nin
        // kendinedir: 1. aşamanınki 2. ve 3. aşamaya olduğu gibi geçer, 1b'nin kesilmesi 2. ve 3. aşamayı durdurmaz.
        var queueAborted = false;
        if (!failures.Aborted)
        {
            var pending = (await BankEvaluationQueue.Pending(_db, _bank, now).AsNoTracking()
                    .OrderBy(t => t.OccurredAt).ThenBy(t => t.Id)
                    .Take(MaxPerRun)
                    .ToListAsync(ct))
                .Where(t => !failures.Transactions.Contains(t.Id))
                .ToList();
            var (failedBefore, consecutiveBefore) = (failures.Failed, failures.Consecutive);
            failures.Consecutive = 0;
            var evaluated = await EvaluateAllAsync(pending, failures, tally, ct);
            queueAborted = failures.Aborted;
            failures.Consecutive = consecutiveBefore;
            if (pending.Count > 0)
                _log.LogInformation("Banka eşleştirme taraması: değerlendirilmeyi bekleyen {Evaluated} hareket değerlendirildi, "
                    + "{Failed} düştü", evaluated, failures.Failed - failedBefore);
            if (queueAborted)
                _log.LogWarning("Banka eşleştirme taraması: değerlendirilmeyi bekleyenlerde art arda {Limit} hata — 1b kesildi, "
                    + "2. ve 3. aşama koşuyor", ConsecutiveFailureLimit);
        }

        var reevaluationSince = _reconciler.ReevaluationSince(now);
        var reevaluated = failures.Aborted ? 0
            : await ReevaluateAfterIbanMemoryChangesAsync(matchingLicenses, reevaluationSince, failures, ct);
        if (reevaluated > 0)
            _log.LogInformation("Banka eşleştirme taraması: IBAN hafızası değiştikten sonra {Reevaluated} kararsız satır yeniden "
                + "değerlendirildi", reevaluated);

        // 3. aşama (sınıf özeti): ardışık sayaç 1. ve 2. aşamayla ortak, biri kesildiyse koşmaz; bu koşuda düşen hareket atlanır.
        var reasked = failures.Aborted ? 0
            : await ReevaluateUnmatchedAfterIbanChangesAsync(reevaluationSince, failures, tally, ct);
        if (reasked > 0)
            _log.LogInformation("Banka eşleştirme taraması: IBAN hafızası değiştikten sonra {Reasked} eşleşmeyen havale yeniden "
                + "soruldu", reasked);

        if (failures.Aborted)
            _log.LogWarning("Banka eşleştirme taraması: art arda {Limit} hata — kesinti sayıldı, koşu kesildi", ConsecutiveFailureLimit);
        if (failures.Failed > 0)
            throw new AggregateException(
                $"Banka eşleştirme taraması {failures.Failed} harekette düştü"
                + (queueAborted ? $"; değerlendirilmeyi bekleyenlerde art arda {ConsecutiveFailureLimit} hata, 1b kesildi" : "")
                + (failures.Aborted ? $"; art arda {ConsecutiveFailureLimit} hata, koşu kesildi" : "")
                + $" (ilk {failures.Reported.Count} hata içeride).", failures.Reported);
        return matched;
    }

    /// <summary>1. aşamanın ve 1b'nin döngüsü (sınıf özeti): her hareket <see cref="BankPaymentDecisionService.EvaluateAsync"/>'ten
    /// geçer; hata sayılır ve sıradakine geçilir, izleyici <see cref="TrackerClearInterval"/> harekette bir boşaltılır. Commit
    /// edilmiş <see cref="BankEvaluationOutcome.Awaiting"/> <paramref name="tally"/>'ye sayılır. Değerlendirilen (vazgeçilmeyen,
    /// silinmemiş) hareket sayısını döner.</summary>
    private async Task<int> EvaluateAllAsync(IReadOnlyList<BankTransaction> transactions, Failures failures,
        NewAwaitingTally tally, CancellationToken ct)
    {
        var evaluated = 0;
        for (var i = 0; i < transactions.Count; i++)
        {
            var tx = transactions[i];
            try
            {
                var outcome = await _decisions.EvaluateAsync(tx, BankDecisionSurface.Sweep, ct);
                if (outcome is not (BankEvaluationOutcome.GaveUp or BankEvaluationOutcome.Missing)) evaluated++;
                if (outcome == BankEvaluationOutcome.Awaiting) tally.Add(tx.LicenseId);
                failures.Consecutive = 0;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                _db.ChangeTracker.Clear();
                if (Fail(failures, ex, tx.Id, reevaluation: false)) break;
            }
            if ((i + 1) % TrackerClearInterval == 0) _db.ChangeTracker.Clear();
        }
        _db.ChangeTracker.Clear();
        return evaluated;
    }

    /// <summary>2. aşama (sınıf özeti): hafızanın güncel haliyle hesaplanmamış kararsız satırlar. Yeniden hesaplanıp kararsız kalan
    /// satır sayısını döner (araya insan kararı giren ya da atlanan satır sayılmaz).</summary>
    private async Task<int> ReevaluateAfterIbanMemoryChangesAsync(IQueryable<Guid> matchingLicenses, DateTimeOffset since,
        Failures failures, CancellationToken ct)
    {
        var stale = await (from t in _db.BankTransactions.AsNoTracking()
                           join m in _db.PaymentMatches.AsNoTracking() on t.Id equals m.BankTransactionId
                           where matchingLicenses.Contains(t.LicenseId)
                                 && t.Direction == BankTransactionDirection.Incoming && t.Amount != 0 && t.OccurredAt >= since
                                 && t.DescriptionPurgedAt == null && t.CounterpartyIbanHash != null
                                 && (m.Status == PaymentMatchStatus.Proposed || m.Status == PaymentMatchStatus.NoProposal)
                                 && m.DecidedAt == null && m.PaymentId == null
                                 // Karar katmanındaki satır seçilmez (sınıf özeti).
                                 && m.Decision == PaymentMatchDecision.None
                                 && !(m.Evidence != null && m.Evidence.StartsWith(ExcludedEvidencePrefix))
                                 && (_db.CustomerIbanMemories.Any(b => b.LicenseId == t.LicenseId && b.IbanHash == t.CounterpartyIbanHash
                                         && m.UpdatedAt < b.CreatedAt
                                         && _db.BankTransactions.Any(v => v.LicenseId == b.LicenseId && v.CounterpartyIbanHash == b.IbanHash
                                             && v.CounterpartyIbanHashValid))
                                     || (m.Evidence != null && m.Evidence.Contains(IbanMemoryEvidence)
                                         && !_db.CustomerIbanMemories.Any(b => b.LicenseId == t.LicenseId
                                             && b.IbanHash == t.CounterpartyIbanHash)))
                           orderby t.OccurredAt descending, t.Id
                           select t)
            .Take(MaxReevaluationsPerRun)
            .ToListAsync(ct);

        var reevaluated = 0;
        for (var i = 0; i < stale.Count; i++)
        {
            var tx = stale[i];
            // Dışlama kodları ayardır, kanıt öneki hesaplandığı andaki listeyi yansıtır. Sonradan dışlanan hareket bellekte
            // atlanmaz: eşleştirici "excluded:KOD" yazar, sonraki koşunun seçimi öneki eler (sınıf özeti).
            try
            {
                if (await _reconciler.ReevaluateUndecidedAsync(tx, ct) is not null) reevaluated++;
                failures.Consecutive = 0;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                _db.ChangeTracker.Clear();
                if (Fail(failures, ex, tx.Id, reevaluation: true)) break;
            }
            if ((i + 1) % TrackerClearInterval == 0) _db.ChangeTracker.Clear();
        }
        _db.ChangeTracker.Clear();
        return reevaluated;
    }

    /// <summary>3. aşama (sınıf özeti): IBAN hafızası değişince eşleşmeyen havale. Soruya dönen satır sayısını döner (yalnız kanıtı
    /// yazılan, dokunulmayan ya da iki denemede çakışan satır sayılmaz); soruya dönen (commit edilmiş) satır
    /// <paramref name="tally"/>'ye de sayılır.</summary>
    private async Task<int> ReevaluateUnmatchedAfterIbanChangesAsync(DateTimeOffset since, Failures failures,
        NewAwaitingTally tally, CancellationToken ct)
    {
        // Alt sorgular yerel değişkende (MatchingActive kalıbı): ifade lambda'nın içinde çağrılsaydı EF onu çeviremeyebilirdi.
        var enabledLicenses = BankQuestionGate.EnabledLicenses(_db, _bank).Select(l => l.Id);
        // Karar 15'in ortak seçimi (dışlanmamış, açıklaması silinmemiş, Unmatched, karar anı ve dekont boş, pencere, "Hayır" denmiş
        // ya da geri alınmış satır yok) "Evet"in tetiğiyle tek sorgudan (sınıf özeti); burada lisans kümesi, IBAN özeti ve 2. aşamanın
        // (a) ölçütü.
        var unmatched = (await BankPaymentDecisionService.UnmatchedReevaluationRows(_db, _bank, since)
                .Where(r => enabledLicenses.Contains(r.Transaction.LicenseId) && r.Transaction.CounterpartyIbanHash != null
                            && _db.CustomerIbanMemories.Any(b => b.LicenseId == r.Transaction.LicenseId
                                && b.IbanHash == r.Transaction.CounterpartyIbanHash && r.Match.UpdatedAt < b.CreatedAt
                                && _db.BankTransactions.Any(v => v.LicenseId == b.LicenseId
                                    && v.CounterpartyIbanHash == b.IbanHash && v.CounterpartyIbanHashValid)))
                .OrderByDescending(r => r.Transaction.OccurredAt).ThenBy(r => r.Transaction.Id)
                .Select(r => r.Transaction)
                .Take(MaxReevaluationsPerRun)
                .ToListAsync(ct))
            .Where(t => !failures.Transactions.Contains(t.Id))
            .ToList();

        var reasked = 0;
        for (var i = 0; i < unmatched.Count; i++)
        {
            var tx = unmatched[i];
            try
            {
                if (await _decisions.ReevaluateUnmatchedAsync(tx.Id, BankDecisionSurface.Sweep, ct))
                {
                    reasked++;
                    tally.Add(tx.LicenseId);
                }
                failures.Consecutive = 0;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                _db.ChangeTracker.Clear();
                if (Fail(failures, ex, tx.Id, reevaluation: true)) break;
            }
            if ((i + 1) % TrackerClearInterval == 0) _db.ChangeTracker.Clear();
        }
        _db.ChangeTracker.Clear();
        return reasked;
    }

    /// <summary>Bir hareketin hatasını sayar, hareketi bu koşuda düşenlere ekler ve loglar (sınıf özeti); aşama kesilmeliyse
    /// true.</summary>
    private bool Fail(Failures failures, Exception ex, Guid transactionId, bool reevaluation)
    {
        failures.Failed++;
        failures.Consecutive++;
        failures.Transactions.Add(transactionId);
        var level = failures.Reported.Count < MaxReportedFailures ? LogLevel.Error : LogLevel.Debug;
        if (level == LogLevel.Error) failures.Reported.Add(ex);
        if (reevaluation)
            _log.Log(level, ex, "Banka eşleştirme taraması: hareket {TransactionId} IBAN hafızasıyla yeniden değerlendirilemedi; "
                + "sonraki koşu yeniden dener", transactionId);
        else
            _log.Log(level, ex, "Banka eşleştirme taraması: hareket {TransactionId} değerlendirilemedi; sonraki koşu yeniden dener",
                transactionId);
        return failures.Aborted;
    }

    /// <summary>Koşunun hata sayaçları (sınıf özeti): toplam, raporlananlar ve düşen hareketler dört aşamada ortak; ardışık sayaç
    /// 1., 2. ve 3. aşamada ortak, 1b kendi koşusu boyunca ayrı tutar.</summary>
    private sealed class Failures
    {
        public int Failed { get; set; }
        public int Consecutive { get; set; }
        public List<Exception> Reported { get; } = new();
        /// <summary>Bu koşuda düşen hareketler: 1b ve 3. aşama onları atlar.</summary>
        public HashSet<Guid> Transactions { get; } = new();
        public bool Aborted => Consecutive >= ConsecutiveFailureLimit;
    }
}
