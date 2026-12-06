using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Pagination;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Havale listesi ve sayacı (banka havalesi spec'i 2026-10-10 §6, §2.7, §4.4, §5.2, §12; S3a planı Görev 15, Karar 16-19): panel ucu
/// (<c>PanelBankTransfersController</c>) ve <c>sales/state</c>'in <c>bank</c> alanı okur. Tek yazımı okuma denetimidir
/// (<see cref="BankDecisionActions.ListViewed"/>); öbür okumalar izlemesizdir, çağıranın bağlamına izlenen satır bırakmaz.
/// <see cref="BankHasher"/> istemez: anahtarsız modülde kapı lisansı <c>stopped</c> sayar (<see cref="BankQuestionGate"/>), sayaç
/// ve Onaylananlar yine döner.
///
/// <para><b>Panel lisansı (Karar 16).</b> Kiracının bağlantılı (<c>ObifinConnection</c>) ya da <c>BankQuestionsSince</c>'i dolu
/// (bayrak bir kez açılmış) lisanslarından <c>IssuedAt</c> en eskisi; süre ve iptal süzgeci yok (Onaylananlar her hâlde açık,
/// süresi dolmuş lisansta da geri alma gerekir). Bağlantısı silinmiş, bayrağı açık lisans kapıda <c>stopped</c>'tır. Böyle lisans
/// yoksa sayaç <c>false</c>/0/boş. <c>sales/state</c> kiracı kuralını değil isteğin kendi lisansını okur
/// (<see cref="LicenseCountAsync"/>): aynı süzgeçle, bağlantısız ve <c>Since</c>'siz lisansta boş.</para>
///
/// <para><b>Sayaç (§6, Karar 17).</b> Hâl kapıdan (<see cref="BankQuestionGate.ReadAsync"/>). <c>awaiting</c>, <c>unmatched</c> ve
/// <c>stuckCount</c> yalnız <c>enabled</c>'da sayılır (soru listeleri öbür hâllerde boştur). <c>stuckCount</c> =
/// <see cref="BankEvaluationQueue.Pending"/> (taramanın 1b'siyle aynı sorgu; çekimi <see cref="BankMatchSweepJob.FetchGrace"/>'ten
/// eski). <c>lastBankDataAt</c> bağlantının son çekimi ile etkin hesapların banka senkronunun en eskisi; girdilerden biri boşsa
/// boş (veri yok = bayat). <c>feedStale</c> = <c>enabled</c> ∧ (boş ∨ <see cref="BankOptions.StaleFeedAfter"/>'dan eski ∨
/// takılı hareket var): eşik sunucu ayarıdır, istemci sabit yazmaz. <c>revertable</c> Onaylananlar'ın aynı sorgusudur, rol
/// penceresiyle, hâlden bağımsız. <c>shippingPending</c> §4.6.3'ün bekleyen adımlarıdır, üç hâlde de sayılır (kart kill switch'te
/// de görünür; S3b'ye dek adım yok, 0).</para>
///
/// <para><b>Liste (§6, Karar 18-19).</b> Soru listeleri (<c>awaiting</c>, <c>unmatched</c>, <c>dismissed</c>) yalnız
/// <c>enabled</c>'da dolar; öbür hâllerde boş sayfa. Onaylananlar (<c>approved</c>) S3a'da yalnız <c>ClosedByReceipt</c>'tir: karar
/// anı (<c>DecidedAt</c>; dekont ya da elle bağın anı, Karar 5) son 30 günde, personelde son 48 saatte (§7); bankadan onaylanan
/// ödemeleri <c>Payment</c>'tan okumak S3b'nin işidir. Sıralar: <c>awaiting</c>/<c>unmatched</c> <c>OccurredAt</c> artan,
/// <c>dismissed</c> <c>OccurredAt</c> azalan, <c>approved</c> <c>DecidedAt</c> azalan; eşitlikte hareket Id'si, imleç
/// <see cref="TickCursor"/> (<c>UpdatedAt</c> saklama işiyle ilerler, sıra anahtarı olamaz). <c>enabled</c> değilken Onaylananlar
/// yalnız ödeme alanlarıyla döner: hareket metni, maskeli IBAN, öneri, nedenler, adaylar ve istekler yoktur (§2.7).</para>
///
/// <para><b>Alanlar (§6, §12).</b> Açıklama maskelenir (<see cref="BankDescriptionMasker.Mask"/>; kayıtta zaten maskelidir, maske
/// idempotenttir), silinmişse boş ve "silindi" işaretli; IBAN yalnız saklı maskesiyle. Gönderen adı, IBAN ve vergi özeti ve RawJson
/// sorguya bile girmez (aday hesabının hareketi dışında: eşleştirici hareketin tamamını okur, tele hiçbiri yazılmaz). Müşteri
/// projeksiyon Id'sinin hex'i, kullanıcı adı ve platformuyla döner; silinmiş müşterinin kullanıcı adı dönmez.</para>
///
/// <para><b>Nedenler ve dekont (Karar 19, §4.4).</b> Kodlar satırın <c>AskReasons</c>'ından (madde 11 ve "Hayır" onu değiştirir),
/// metin değişkenleri (<c>requested</c>, dekontun müşterisinin kullanıcı adı) ve dekont adayı hareketin son
/// <see cref="BankDecisionActions.Evaluated"/>/<see cref="BankDecisionActions.Reevaluated"/> olayının <c>DetailsJson</c>'ından.
/// <c>awaiting</c>'de istekler önerinin kişisinindir (<see cref="PaymentExpectationReader"/>; canlı kira
/// <c>RequestInProgress</c>, kapanmış isteklerin salt okunur tahsisleri <c>Allocations</c>); önerisiz satırda istek ve tahsis satırı yok,
/// kişi adayları <see cref="PaymentMatcher.CandidatePersonsAsync"/>'ten.
/// Dekont adayları olayın dekontu (kişisine bakılmadan; ilk değerlendirmenin dekontu, hâlâ aday ise: bekleyen ya da hiçbir harekete
/// bağlanmamış onaylı) ∪ <see cref="BankPaymentTraces.ForTransferAsync"/>'in adayları (önerinin kişisinin ya da müşterisi
/// bilinmeyen; önerisizde yalnız bilinmeyen). Kural tek yerdedir (<see cref="ReceiptCandidatesAsync"/>): <c>requests</c> ve "Evet"in
/// dekont kolları da onu okur (S3b planı Görev 9). <c>unmatched</c>'te kişi adayı ve istek satırı hesaplanmaz (reddedilen müşteri yeniden
/// önerilmez); dekontlar olayın dekontu ∪ müşterisi bilinmeyenler (§3 <c>Unmatched → ClosedByReceipt</c>). Onaylananlar ve
/// kapatılanlarda istek ve aday yoktur.</para>
///
/// <para><b>Seçilen kişinin istekleri (§6 <c>requests</c>, §4.2, §4.4; Görev 16).</b> "Başka müşteri", aday seçimi ve elle
/// eşlemede seçilen kişinin istek satırları ve bu havaleye göre varsayılan seçim (<see cref="PaymentExpectationReader"/>; canlı
/// kira <c>RequestInProgress</c>), listedeki alanlarla; dekontlar listenin kuralıyla: olayın dekontu (kişisine bakılmadan, hâlâ
/// aday ise) ∪ seçilen kişinin ya da müşterisi bilinmeyen adaylar. Kapanmış isteklerin geri alınabilir tahsisleri salt okunur satır
/// olarak döner (<c>Allocations</c>: okuyucunun <see cref="PersonExpectations.Closed"/>'ı, banka kaynaklı ödemeninki yok; "Tahsisi geri
/// al" <c>payment-expectations/allocations/{id}/reverse</c>'tür; S3b planı Görev 14, Karar 17). Kişi asıl kayıttır, kopyayı ve
/// kiracı yalıtımını uç çözer (<c>CustomerIdResolver.LocateForTenantAsync</c> kiracının Id'sini ister); hâl kapısını da uç sınar.
/// Okuyucu yalnız hareketin lisansta olduğuna bakar. Hareket metni ve IBAN dönmez, okuma denetimi yazmaz (Karar 18).</para>
///
/// <para><b>Okuma denetimi (Karar 18).</b> Liste en az bir satır döndürünce sayfa başına bir <c>ListViewed</c> olayı: banka lisansı,
/// hareket Id'siz, aktör (<see cref="BankActor"/>), <c>ReasonCode</c> = durum, <c>DetailsJson</c> yalnız listelenen hareket
/// Id'leri, <c>RuleVersion</c> kuralınki. Boş sayfa ve sayaç yazmaz (gösterilen kişisel veri yok; sayaç 30 sn'de bir gelir).</para>
/// </summary>
public sealed class BankTransferReader(
    LicenseDbContext db,
    PaymentMatcher matcher,
    BankPaymentTraces traces,
    PaymentExpectationReader expectations,
    IOptions<BankOptions> bank)
{
    public const string AwaitingState = "awaiting";
    public const string UnmatchedState = "unmatched";
    public const string ApprovedState = "approved";
    public const string DismissedState = "dismissed";

    /// <summary>Listenin durumları, küçük harf.</summary>
    public static IReadOnlySet<string> States { get; } =
        new HashSet<string>(StringComparer.Ordinal) { AwaitingState, UnmatchedState, ApprovedState, DismissedState };

    /// <summary>Onaylananlar'ın sahipteki penceresi (§6, §7).</summary>
    public static readonly TimeSpan OwnerApprovedWindow = TimeSpan.FromDays(30);

    /// <summary>Onaylananlar'ın personeldeki penceresi (§7, §16-1: panelde personel ciroyu görmez).</summary>
    public static readonly TimeSpan StaffApprovedWindow = TimeSpan.FromHours(48);

    private static readonly BankCountDto NoBankLicense = new(Enabled: false, Stopped: false, Revertable: false, Awaiting: 0,
        Unmatched: 0, LastBankDataAt: null, StuckCount: 0, ShippingPending: 0, FeedStale: false);

    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Kiracının panel lisansı (sınıf özeti, Karar 16); yoksa null.</summary>
    public Task<Guid?> BankLicenseAsync(Guid tenant, CancellationToken ct) =>
        BankLicenses()
            .Where(l => l.CustomerId == tenant)
            .OrderBy(l => l.IssuedAt).ThenBy(l => l.Id)
            .Select(l => (Guid?)l.Id)
            .FirstOrDefaultAsync(ct);

    /// <summary><c>sales/state</c>'in sayacı: lisansın kendi sayacı, sahip penceresiyle; bağlantısız ve <c>Since</c>'siz lisansta
    /// null (sınıf özeti, "Panel lisansı").</summary>
    public async Task<BankCountDto?> LicenseCountAsync(Guid licenseId, DateTimeOffset now, CancellationToken ct) =>
        await BankLicenses().AnyAsync(l => l.Id == licenseId, ct)
            ? await CountAsync(licenseId, staff: false, now, ct)
            : null;

    /// <summary>Sayaç (sınıf özeti, "Sayaç"). <paramref name="licenseId"/> null ise (banka lisansı yok) <c>false</c>/0/boş.</summary>
    /// <param name="staff">Personel: Onaylananlar penceresi 48 saat.</param>
    public async Task<BankCountDto> CountAsync(Guid? licenseId, bool staff, DateTimeOffset now, CancellationToken ct)
    {
        if (licenseId is not { } license) return NoBankLicense;
        var options = bank.Value;
        var state = (await BankQuestionGate.ReadAsync(db, license, options, ct)).State;
        var enabled = state == BankQuestionState.Enabled;
        var awaiting = enabled ? await Rows(license, AwaitingState, staff, now).CountAsync(ct) : 0;
        var unmatched = enabled ? await Rows(license, UnmatchedState, staff, now).CountAsync(ct) : 0;
        var stuck = enabled
            ? await BankEvaluationQueue.Pending(db, options, now).CountAsync(t => t.LicenseId == license, ct)
            : 0;
        var revertable = await Approved(license, staff, now).AnyAsync(ct);
        var lastBankDataAt = await LastBankDataAtAsync(license, ct);
        var shippingPending = await db.PaymentShipmentSteps.AsNoTracking()
            .CountAsync(s => s.LicenseId == license
                             && (s.State == PaymentShipmentStepState.NeedsDecision
                                 || s.State == PaymentShipmentStepState.BoundNeedsDecision
                                 || ((s.State == PaymentShipmentStepState.Waiting || s.State == PaymentShipmentStepState.Reverting)
                                     && (s.Reason == PaymentShipmentStepReason.ModeOff
                                         || s.Reason == PaymentShipmentStepReason.RetryExhausted))), ct);
        var feedStale = enabled
                        && (lastBankDataAt is not { } last || last < now - options.StaleFeedAfter || stuck > 0);
        return new BankCountDto(enabled, state == BankQuestionState.Stopped, revertable, awaiting, unmatched, lastBankDataAt, stuck,
            shippingPending, feedStale);
    }

    /// <summary>Listenin bir sayfası (sınıf özeti, "Liste"); satır dönerse okuma denetimini yazar.</summary>
    /// <param name="licenseId">Banka lisansı (<see cref="BankLicenseAsync"/>).</param>
    /// <param name="state"><see cref="States"/>'ten biri.</param>
    /// <param name="cursor">Önceki sayfanın imleci; boş ya da çözülemiyorsa (biçimi bozuk ya da anı aralık dışı) baştan.</param>
    /// <param name="take">Sayfa boyu, en az 1 (uç kırpar).</param>
    /// <param name="actor">Çağıran: okuma denetiminin aktörü; personelde Onaylananlar penceresi 48 saat.</param>
    /// <param name="ct">İptal.</param>
    public async Task<BankTransferPage> ListAsync(Guid licenseId, string state, string? cursor, int take, BankActor actor,
        CancellationToken ct)
    {
        if (!States.Contains(state)) throw new ArgumentOutOfRangeException(nameof(state), state, "Bilinmeyen havale listesi.");
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        var now = DateTimeOffset.UtcNow;
        var enabled = (await BankQuestionGate.ReadAsync(db, licenseId, bank.Value, ct)).State == BankQuestionState.Enabled;
        if (!enabled && state != ApprovedState) return new BankTransferPage([], null);

        var rows = await PageAsync(licenseId, state, cursor, take + 1, actor.Kind == BankDecisionActorKind.Staff, now, ct);
        var hasMore = rows.Count > take;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var items = enabled ? await DetailedAsync(licenseId, state, rows, now, ct) : rows.Select(PaymentFieldsOnly).ToList();
        if (items.Count > 0) await AuditAsync(licenseId, state, items, actor, now, ct);
        return new BankTransferPage(items,
            hasMore ? TickCursor.Encode(state == ApprovedState ? rows[^1].DecidedAt!.Value : rows[^1].OccurredAt, rows[^1].TxId)
                : null);
    }

    /// <summary>Seçilen kişinin istekleri ve havalenin aday dekontları (sınıf özeti, "Seçilen kişinin istekleri"); hareket lisansta
    /// değilse null.</summary>
    /// <param name="licenseId">Banka lisansı (<see cref="BankLicenseAsync"/>).</param>
    /// <param name="txId">Banka hareketi (<c>BankTransactionId</c>).</param>
    /// <param name="customerId">Seçilen kişinin bir asıl kaydı (çağıran kopyayı çözer).</param>
    /// <param name="now">Okuma anı: etkin hâl, süre ve canlı kira buna göre.</param>
    /// <param name="ct">İptal.</param>
    public async Task<BankRequestsDto?> RequestsAsync(Guid licenseId, Guid txId, Guid customerId, DateTimeOffset now,
        CancellationToken ct)
    {
        var tx = await db.BankTransactions.AsNoTracking()
            .Where(t => t.LicenseId == licenseId && t.Id == txId)
            .Select(t => new { t.Amount, t.OccurredAt })
            .SingleOrDefaultAsync(ct);
        if (tx is null) return null;
        var person = await expectations.ReadAsync(licenseId, customerId, tx.Amount, now, ct);
        var receipts = await ReceiptCandidatesAsync(licenseId, person.Person, tx.Amount, tx.OccurredAt, txId, ct);
        var requests = new RequestsPart(person.LiveLease, person.Rows, receipts, person.Closed);
        var customers = await CustomerRefsAsync(licenseId, receipts.Select(r => r.CustomerId).OfType<Guid>(), ct);
        return RequestsDto(requests, id => id is { } known ? customers[known] : null);
    }

    /// <summary>Havalenin aday dekontları (sınıf özeti, "Nedenler ve dekont"; tasarım §4.4 "Evet" sayfası, S3b planı Görev 9): olayın
    /// dekontu (hareketin son <see cref="BankDecisionActions.Evaluated"/>/<see cref="BankDecisionActions.Reevaluated"/> olayının
    /// <c>receiptPaymentId</c>'si; ilk değerlendirmede bu havaleyi tek aday bulan gap'in dekontu, kişisine bakılmadan, hâlâ aday ise:
    /// bekleyen ya da hiçbir harekete bağlanmamış onaylı) ∪ <see cref="BankPaymentTraces.ForTransferAsync"/>'in adayları (aynı tutar,
    /// ±2 gün, <paramref name="person"/>'ın ya da müşterisi bilinmeyen; kişi yoksa yalnız bilinmeyen), ödeme anı (eşitlikte Id)
    /// sırasıyla; müşteri izlerin kuralıyla çözülür (<see cref="BankPaymentTraces.CustomersOfAsync"/>). Tek kuraldır: <c>requests</c>,
    /// liste (sayfanın olaylarını toplu okuyarak, <see cref="ReceiptCandidatesFromAsync"/>) ve "Evet"in dekont kolları
    /// (<see cref="BankPaymentDecisionService.ConfirmAsync"/>) aynısını okur. İzlemez, yazmaz; hareketin lisansta olduğuna çağıran
    /// bakar.</summary>
    /// <param name="licenseId">Hareketin lisansı.</param>
    /// <param name="person">Seçilen kişi; yoksa (önerisiz satır) yalnız müşterisi bilinmeyen dekontlar ve olayın dekontu.</param>
    /// <param name="amount">Havalenin tutarı.</param>
    /// <param name="occurredAt">Havalenin işlem anı.</param>
    /// <param name="txId">Hareket: olayın dekontu onun son değerlendirme olayından.</param>
    /// <param name="ct">İptal.</param>
    public async Task<IReadOnlyList<ReceiptCandidate>> ReceiptCandidatesAsync(Guid licenseId, PersonRef? person, decimal amount,
        DateTimeOffset occurredAt, Guid txId, CancellationToken ct)
    {
        var evaluation = (await LastEvaluationsAsync(licenseId, [txId], ct)).GetValueOrDefault(txId);
        List<Guid> eventReceiptIds = evaluation?.ReceiptPaymentId is { } receiptId ? [receiptId] : [];
        var eventReceipts = await EventReceiptsAsync(licenseId, eventReceiptIds, ct);
        return await ReceiptCandidatesFromAsync(licenseId, person, amount, occurredAt, evaluation, eventReceipts, ct);
    }

    /// <summary>Banka lisansları (sınıf özeti, "Panel lisansı"): bağlantılı ya da <c>Since</c>'i dolu; süre ve iptal süzgeci yok.</summary>
    private IQueryable<License> BankLicenses() =>
        db.Licenses.AsNoTracking()
            .Where(l => l.BankQuestionsSince != null || db.ObifinConnections.Any(c => c.LicenseId == l.Id));

    /// <summary>Durumun satırları; Onaylananlar rol penceresiyle (<see cref="Approved"/>).</summary>
    private IQueryable<PaymentMatch> Rows(Guid license, string state, bool staff, DateTimeOffset now) => state switch
    {
        AwaitingState => Decided(license, PaymentMatchDecision.Awaiting),
        UnmatchedState => Decided(license, PaymentMatchDecision.Unmatched),
        DismissedState => Decided(license, PaymentMatchDecision.Dismissed),
        ApprovedState => Approved(license, staff, now),
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    private IQueryable<PaymentMatch> Decided(Guid license, PaymentMatchDecision decision) =>
        db.PaymentMatches.AsNoTracking().Where(m => m.LicenseId == license && m.Decision == decision);

    /// <summary>Onaylananlar (S3a'da yalnız <c>ClosedByReceipt</c>, Karar 19): karar anı rol penceresinde. <c>revertable</c> da
    /// bunu sorar.</summary>
    private IQueryable<PaymentMatch> Approved(Guid license, bool staff, DateTimeOffset now)
    {
        var since = now - (staff ? StaffApprovedWindow : OwnerApprovedWindow);
        return db.PaymentMatches.AsNoTracking()
            .Where(m => m.LicenseId == license && m.Decision == PaymentMatchDecision.ClosedByReceipt && m.DecidedAt >= since);
    }

    /// <summary>Bağlantının son çekimi ile etkin hesapların banka senkronunun en eskisi; bağlantı yoksa ya da girdilerden biri boşsa
    /// null (sınıf özeti, "Sayaç").</summary>
    private async Task<DateTimeOffset?> LastBankDataAtAsync(Guid license, CancellationToken ct)
    {
        var polled = await db.ObifinConnections.AsNoTracking()
            .Where(c => c.LicenseId == license)
            .Select(c => c.LastPolledAt)
            .ToListAsync(ct);
        if (polled is not [{ } lastPolled]) return null;
        var synced = await db.BankAccounts.AsNoTracking()
            .Where(a => a.LicenseId == license && a.Active)
            .Select(a => a.LastBankSyncAt)
            .ToListAsync(ct);
        if (synced.Any(s => s is null)) return null;
        return synced.Select(s => s!.Value).Append(lastPolled).Min();
    }

    /// <summary>Sayfanın satırları, sıra ve imleçle (sınıf özeti, "Liste"); hareketin yalnız gösterilen sütunları okunur.</summary>
    private async Task<List<PageRow>> PageAsync(Guid license, string state, string? cursor, int take, bool staff,
        DateTimeOffset now, CancellationToken ct)
    {
        var joined = from m in Rows(license, state, staff, now)
                     join t in db.BankTransactions.AsNoTracking() on m.BankTransactionId equals t.Id
                     where t.LicenseId == license
                     select new { Match = m, Tx = t };
        // Anı DateTimeOffset aralığı dışındaki imleç (ör. "-1|…") de çözülemeyen sayılır: TryDecode yalnız biçime bakar, an
        // kurulamazdı (500); liste baştan başlar.
        var hasCursor = TickCursor.TryDecode(cursor, out var ticks, out var after)
                        && ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks;
        var at = hasCursor ? new DateTimeOffset(ticks, TimeSpan.Zero) : default;
        var ordered = state switch
        {
            AwaitingState or UnmatchedState => (hasCursor
                    ? joined.Where(x => x.Tx.OccurredAt > at
                                        || (x.Tx.OccurredAt == at && x.Match.BankTransactionId.CompareTo(after) > 0))
                    : joined)
                .OrderBy(x => x.Tx.OccurredAt).ThenBy(x => x.Match.BankTransactionId),
            DismissedState => (hasCursor
                    ? joined.Where(x => x.Tx.OccurredAt < at
                                        || (x.Tx.OccurredAt == at && x.Match.BankTransactionId.CompareTo(after) < 0))
                    : joined)
                .OrderByDescending(x => x.Tx.OccurredAt).ThenByDescending(x => x.Match.BankTransactionId),
            _ => (hasCursor
                    ? joined.Where(x => x.Match.DecidedAt < at
                                        || (x.Match.DecidedAt == at && x.Match.BankTransactionId.CompareTo(after) < 0))
                    : joined)
                .OrderByDescending(x => x.Match.DecidedAt).ThenByDescending(x => x.Match.BankTransactionId),
        };
        return await ordered
            .Take(take)
            .Select(x => new PageRow(x.Match.BankTransactionId, x.Match.DecisionRevision, x.Match.Decision,
                x.Match.ProposedWpfCustomerId, x.Match.Layer, x.Match.AskReasons, x.Match.DismissReason, x.Match.DecidedAt,
                x.Tx.Amount, x.Tx.OccurredAt, x.Tx.CounterpartyIbanMasked, x.Tx.Description, x.Tx.DescriptionPurgedAt))
            .ToListAsync(ct);
    }

    /// <summary><c>enabled</c> değilken Onaylananlar'ın öğesi: yalnız ödeme alanları (§2.7).</summary>
    private static BankTransferItem PaymentFieldsOnly(PageRow row) =>
        new(row.TxId, row.DecisionRevision, Lower(row.Decision), row.Amount, row.OccurredAt, IbanMasked: null, Description: null,
            DescriptionPurged: false, Proposal: null, Layer: null, Candidates: [], AskReasons: [], Requests: null,
            DismissReason: null, DecidedAt: row.DecidedAt);

    /// <summary><c>enabled</c>'da sayfanın öğeleri (sınıf özeti, "Alanlar", "Nedenler ve dekont").</summary>
    private async Task<List<BankTransferItem>> DetailedAsync(Guid license, string state, IReadOnlyList<PageRow> rows,
        DateTimeOffset now, CancellationToken ct)
    {
        var evaluations = await LastEvaluationsAsync(license, rows.Select(r => r.TxId).ToList(), ct);
        var eventReceipts = await EventReceiptsAsync(license,
            evaluations.Values.Select(e => e.ReceiptPaymentId).OfType<Guid>().Distinct().ToList(), ct);
        var unproposed = state == AwaitingState
            ? rows.Where(r => r.ProposedWpfCustomerId is null).Select(r => r.TxId).ToList()
            : [];
        var transactions = unproposed.Count == 0
            ? new Dictionary<Guid, BankTransaction>()
            : await db.BankTransactions.AsNoTracking()
                .Where(t => t.LicenseId == license && unproposed.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, ct);

        var parts = new List<(PageRow Row, EvaluationDetails? Evaluation, IReadOnlyList<Guid> Candidates, RequestsPart? Requests)>();
        foreach (var row in rows)
        {
            var evaluation = evaluations.GetValueOrDefault(row.TxId);
            IReadOnlyList<Guid> candidates = transactions.TryGetValue(row.TxId, out var tx)
                ? await matcher.CandidatePersonsAsync(tx, ct)
                : [];
            RequestsPart? requests = null;
            if (state is AwaitingState or UnmatchedState)
            {
                PersonExpectations? person = state == AwaitingState && row.ProposedWpfCustomerId is { } proposed
                    ? await expectations.ReadAsync(license, proposed, row.Amount, now, ct)
                    : null;
                requests = await RequestsPartAsync(license, person, row.Amount, row.OccurredAt, evaluation, eventReceipts, ct);
            }
            parts.Add((row, evaluation, candidates, requests));
        }

        var customers = await CustomerRefsAsync(license,
            parts.SelectMany(p => p.Candidates
                    .Concat(p.Row.ProposedWpfCustomerId is { } proposal ? new[] { proposal } : Array.Empty<Guid>())
                    .Concat(p.Requests?.Receipts.Select(r => r.CustomerId).OfType<Guid>() ?? Enumerable.Empty<Guid>()))
                .Concat(eventReceipts.Values.Select(r => r.Receipt.CustomerId).OfType<Guid>()),
            ct);
        BankCustomerRef? RefOf(Guid? id) => id is { } known ? customers[known] : null;

        return parts.Select(p =>
        {
            var receiptUsername = p.Evaluation?.ReceiptPaymentId is { } receiptId && eventReceipts.TryGetValue(receiptId, out var r)
                ? RefOf(r.Receipt.CustomerId)?.Username
                : null;
            return new BankTransferItem(
                p.Row.TxId,
                p.Row.DecisionRevision,
                Lower(p.Row.Decision),
                p.Row.Amount,
                p.Row.OccurredAt,
                p.Row.IbanMasked,
                p.Row.DescriptionPurgedAt is null ? BankDescriptionMasker.Mask(p.Row.Description) : null,
                p.Row.DescriptionPurgedAt is not null,
                RefOf(p.Row.ProposedWpfCustomerId),
                p.Row.ProposedWpfCustomerId is null || p.Row.Layer == PaymentMatchLayer.None ? null : Lower(p.Row.Layer),
                p.Candidates.Select(c => customers[c]).ToList(),
                BankAskReasons.Parse(p.Row.AskReasons)
                    .Select(reason => new BankAskReasonDto(Lower(reason),
                        BankAskReasonTexts.Text(reason, p.Evaluation?.Requested, p.Row.Amount, receiptUsername)))
                    .ToList(),
                p.Requests is { } requests ? RequestsDto(requests, RefOf) : null,
                p.Row.DismissReason is { } dismissReason ? DismissReasonCode(dismissReason) : null,
                p.Row.DecidedAt);
        }).ToList();
    }

    /// <summary>Hareketlerin son <c>Evaluated</c>/<c>Reevaluated</c> olayı (an, eşitlikte Id); olayı olmayan hareket sözlükte
    /// yok.</summary>
    private async Task<Dictionary<Guid, EvaluationDetails>> LastEvaluationsAsync(Guid license, List<Guid> txIds,
        CancellationToken ct)
    {
        var events = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == license && e.TxId != null && txIds.Contains(e.TxId.Value)
                        && (e.Action == BankDecisionActions.Evaluated || e.Action == BankDecisionActions.Reevaluated))
            .Select(e => new { TxId = e.TxId!.Value, e.CreatedAt, e.Id, e.DetailsJson })
            .ToListAsync(ct);
        return events
            .GroupBy(e => e.TxId)
            .ToDictionary(g => g.Key, g =>
            {
                var latest = g.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).First();
                return latest.DetailsJson is null
                    ? EvaluationDetails.Empty
                    : JsonSerializer.Deserialize<EvaluationDetails>(latest.DetailsJson, DetailsJsonOptions) ?? EvaluationDetails.Empty;
            });
    }

    /// <summary>Olayların dekontları, çözülen müşterisiyle (<see cref="BankPaymentTraces.CustomersOfAsync"/>, izlerin kuralı) ve hâlâ
    /// aday mı: bekleyen ya da hiçbir harekete bağlanmamış onaylı (<see cref="BankPaymentTraces.ForTransferAsync"/>'in ölçütü).</summary>
    private async Task<Dictionary<Guid, (ReceiptCandidate Receipt, bool Candidate)>> EventReceiptsAsync(Guid license,
        List<Guid> paymentIds, CancellationToken ct)
    {
        if (paymentIds.Count == 0) return new Dictionary<Guid, (ReceiptCandidate, bool)>();
        var found = await db.Payments.AsNoTracking()
            .Where(p => p.LicenseId == license && paymentIds.Contains(p.Id))
            .Select(p => new
            {
                Payment = p,
                Linked = p.BankTransactionId != null || db.PaymentMatches.Any(m => m.PaymentId == p.Id),
            })
            .ToListAsync(ct);
        var customers = await traces.CustomersOfAsync(license, found.Select(f => f.Payment).ToList(), ct);
        return found.ToDictionary(f => f.Payment.Id, f => (
            new ReceiptCandidate(f.Payment.Id, f.Payment.Status, f.Payment.Amount, f.Payment.PaidAt, customers[f.Payment.Id]),
            f.Payment.Status == PaymentStatus.Pending || (f.Payment.Status == PaymentStatus.Approved && !f.Linked)));
    }

    /// <summary>Listenin satırının istekleri ve aday dekontları (sınıf özeti, "Nedenler ve dekont"): kişinin istek satırları, canlı
    /// kirası ve kapanmış isteklerinin geri alınabilir tahsisleri (kişi yoksa boş); dekontlar <see cref="ReceiptCandidatesAsync"/>'in
    /// kuralıyla, sayfanın toplu okunmuş olaylarından.</summary>
    private async Task<RequestsPart> RequestsPartAsync(Guid license, PersonExpectations? person, decimal amount,
        DateTimeOffset occurredAt, EvaluationDetails? evaluation,
        Dictionary<Guid, (ReceiptCandidate Receipt, bool Candidate)> eventReceipts, CancellationToken ct) =>
        new(person?.LiveLease == true, person?.Rows ?? Array.Empty<ExpectationRow>(),
            await ReceiptCandidatesFromAsync(license, person?.Person, amount, occurredAt, evaluation, eventReceipts, ct),
            person?.Closed ?? Array.Empty<ReversibleAllocation>());

    /// <summary><see cref="ReceiptCandidatesAsync"/>'in kuralı, hareketin son değerlendirme olayı (<paramref name="evaluation"/>) ve
    /// olayların dekontları (<paramref name="eventReceipts"/>, <see cref="EventReceiptsAsync"/>) okunmuşken: olayın dekontu (kişisine
    /// bakılmadan, hâlâ aday ise) ∪ <see cref="BankPaymentTraces.ForTransferAsync"/>'in adayları, Id'ye göre tekil, ödeme anı
    /// (eşitlikte Id) sırasıyla. Kuralın tek yeri: liste sayfanın olaylarını toplu okuyup bunu satır başına çağırır.</summary>
    private async Task<IReadOnlyList<ReceiptCandidate>> ReceiptCandidatesFromAsync(Guid license, PersonRef? person,
        decimal amount, DateTimeOffset occurredAt, EvaluationDetails? evaluation,
        Dictionary<Guid, (ReceiptCandidate Receipt, bool Candidate)> eventReceipts, CancellationToken ct)
    {
        var traced = await traces.ForTransferAsync(license, person, amount, occurredAt, ct);
        var fromEvent = evaluation?.ReceiptPaymentId is { } receiptId
                        && eventReceipts.TryGetValue(receiptId, out var known) && known.Candidate
            ? new[] { known.Receipt }
            : Array.Empty<ReceiptCandidate>();
        return traced.Receipts.Concat(fromEvent)
            .DistinctBy(r => r.PaymentId)
            .OrderBy(r => r.PaidAt).ThenBy(r => r.PaymentId)
            .ToList();
    }

    /// <summary>İsteklerin teli: istek hâli, dekont durumu ve tahsisin türü küçük harf, dekontun müşterisi <paramref name="refOf"/>'tan;
    /// salt okunur tahsis satırları okuyucunun sırasıyla (S3b planı Görev 14, Karar 17).</summary>
    private static BankRequestsDto RequestsDto(RequestsPart requests, Func<Guid?, BankCustomerRef?> refOf) =>
        new(requests.RequestInProgress,
            requests.Rows.Select(e => new BankRequestRowDto(e.RecordId, e.Version, e.ScopeKey, Lower(e.State),
                e.Requested, e.Effective, e.Remaining, e.RequestedAt, e.FinishedAt, e.Unreliable, e.Expired,
                e.PaidLooking, e.OverpaidLooking, e.Selected)).ToList(),
            requests.Receipts.Select(c => new BankReceiptDto(c.PaymentId, Lower(c.Status), c.Amount, c.PaidAt,
                refOf(c.CustomerId))).ToList(),
            requests.Allocations.Select(a => new BankAllocationRowDto(a.AllocationId, a.RecordId, Lower(a.Kind), a.Amount))
                .ToList());

    /// <summary>Müşteri başvuruları (sınıf özeti, "Alanlar"): asıl kayıt bulunamazsa (birleştirilmiş kopya, başka lisans) kullanıcı adı ve
    /// platform boş, silinmişse kullanıcı adı boş.</summary>
    private async Task<Dictionary<Guid, BankCustomerRef>> CustomerRefsAsync(Guid license, IEnumerable<Guid> ids,
        CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        if (wanted.Count == 0) return new Dictionary<Guid, BankCustomerRef>();
        var found = await db.WpfCustomerProjections.AsNoTracking()
            .Where(c => c.LicenseId == license && wanted.Contains(c.Id))
            .Select(c => new { c.Id, c.Username, c.Platform, c.PurgedAt })
            .ToDictionaryAsync(c => c.Id, ct);
        return wanted.ToDictionary(id => id, id => found.TryGetValue(id, out var c)
            ? new BankCustomerRef(id.ToString("N"), c.PurgedAt is null ? c.Username : null, c.Platform)
            : new BankCustomerRef(id.ToString("N"), null, null));
    }

    /// <summary>Okuma denetimi (sınıf özeti, Karar 18): sayfa başına bir olay, yalnız listelenen hareket Id'leriyle.</summary>
    private async Task AuditAsync(Guid license, string state, IReadOnlyList<BankTransferItem> items, BankActor actor,
        DateTimeOffset now, CancellationToken ct)
    {
        db.BankDecisionEvents.Add(new BankDecisionEvent
        {
            Id = Guid.NewGuid(),
            LicenseId = license,
            CreatedAt = now,
            ActorKind = actor.Kind,
            OperatorId = actor.OperatorId,
            Surface = actor.Surface,
            Action = BankDecisionActions.ListViewed,
            ReasonCode = state,
            RuleVersion = BankAutoApproveRule.Version,
            DetailsJson = JsonSerializer.Serialize(new ListViewedDetails(items.Select(i => i.Id).ToList()), DetailsJsonOptions),
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Telde enum değeri: küçük harf adı.</summary>
    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    /// <summary>"Müşteri ödemesi değil" gerekçesinin teli, kebab (Karar 19; <c>decide</c>'ın emsali).</summary>
    private static string DismissReasonCode(BankDismissReason reason) => reason switch
    {
        BankDismissReason.OwnTransfer => "own-transfer",
        BankDismissReason.MarketplacePayout => "marketplace-payout",
        BankDismissReason.Refund => "refund",
        BankDismissReason.Other => "other",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };

    /// <summary>Sayfanın satırı: kararın ve hareketin yalnız gösterilen alanları.</summary>
    private sealed record PageRow(Guid TxId, int DecisionRevision, PaymentMatchDecision Decision, Guid? ProposedWpfCustomerId,
        PaymentMatchLayer Layer, string? AskReasons, BankDismissReason? DismissReason, DateTimeOffset? DecidedAt, decimal Amount,
        DateTimeOffset OccurredAt, string? IbanMasked, string? Description, DateTimeOffset? DescriptionPurgedAt);

    /// <summary>Havalenin istekleri, aday dekontları ve kapanmış isteklerin geri alınabilir tahsisleri (henüz telde değil;
    /// <see cref="RequestsPartAsync"/>).</summary>
    private sealed record RequestsPart(bool RequestInProgress, IReadOnlyList<ExpectationRow> Rows,
        IReadOnlyList<ReceiptCandidate> Receipts, IReadOnlyList<ReversibleAllocation> Allocations);

    /// <summary>Değerlendirme olayının <c>DetailsJson</c>'ından okunan iki alan (servisin biçimi: <c>{expectations, requested,
    /// receiptPaymentId, gapId}</c>, camelCase).</summary>
    private sealed record EvaluationDetails(decimal? Requested, Guid? ReceiptPaymentId)
    {
        public static readonly EvaluationDetails Empty = new(null, null);
    }

    /// <summary><c>ListViewed</c> olayının <c>DetailsJson</c>'ı: yalnız listelenen hareket Id'leri.</summary>
    private sealed record ListViewedDetails(IReadOnlyList<Guid> TxIds);
}
