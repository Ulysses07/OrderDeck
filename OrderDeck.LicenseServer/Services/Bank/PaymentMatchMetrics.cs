using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Katman isabeti: bu katmanın önerisi insan kararıyla doğrulandı / çelişti.</summary>
public sealed record LayerStat(PaymentMatchLayer Layer, int Confirmed, int Contradicted);

/// <summary>Gerçek müşterinin platformuna göre insan kararları. Katman 1 (açıklamada kullanıcı adı) pratikte yalnız
/// Instagram/TikTok ve kayıt formu kullanıcı adlarında işler: YouTube satırlarında <c>Username</c> kanal kimliği, Facebook'ta
/// sayısal kimliktir; havale açıklamasında geçmez. Bilinmeyen, başka lisansın ya da KVKK'yla silinmiş müşteri
/// <see cref="PaymentMatchMetrics.UnknownPlatform"/> altında sayılır.</summary>
public sealed record PlatformStat(string Platform, int Confirmed, int Contradicted, int ManualOnly)
{
    public int Linked => Confirmed + Contradicted + ManualOnly;
    public decimal? ContradictionRate => PaymentMatchMetrics.Rate(Contradicted, Confirmed + Contradicted);
}

/// <summary>Spec §9 sayımları (kayan pencere).
/// <para><see cref="Contradicted"/> öneriden farklı müşteriye verilmiş elle eşlemeyi de sayar: satırın durumu ManualOnly'dir
/// (plan), ama öneri yanlıştı; sayılmasaydı çelişki oranı olduğundan iyi görünürdü. <see cref="ManualOnly"/> yalnız önerisi
/// olmayan hareketin insan bağıdır.</para>
/// <para><b>Karar kaynağı.</b> Öneri kararları (<see cref="Confirmed"/> + <see cref="Contradicted"/>) kaynağına göre ayrılır:
/// dekont onaylı (satır bir dekonta bağlı: <see cref="PaymentMatch.PaymentId"/> dolu ve ödeme banka onayından doğmamış,
/// "Süzgeç"; <see cref="ReceiptConfirmed"/>, <see cref="ReceiptContradicted"/>) ve yalnız sayfa (<see cref="PageConfirmed"/>,
/// <see cref="PageContradicted"/>). Panelde dekont onayı öneri görülmeden verilir; dekontun müşterisi satırın gerçek
/// müşterisidir: bağımsız kanıttır. Aynı kişiye (kişinin öbür satırına da; S3b planı Görev 4) elle verilmiş karara sonradan
/// iliştirilen dekont da öyle sayılır: satırın gerçek müşterisi ve durumu kararınki kalır, dekontun müşterisi onunla aynı kişidir;
/// kişi düzeyinde hesaplanmış durum (güncel sürüm) dekontun kendi bağıyla aynı sonucu verir. Boş sürümlü (satır düzeyi; "Süzgeç")
/// blokta durum kararın müşterisinin satır düzeyi karşılaştırmasıdır, dekontunki değil: öneri dekontun satırını gösterse de karar
/// kişinin öbür satırına verildiyse iliştirilen dekont <see cref="ReceiptContradicted"/>'e girer (S3b'den önce dekont bu havaleye
/// bağlanmaz, karar sayfa kararı kalırdı; hacmi ihmal edilebilir: dekontun ödeme anı S2b öncesi bir havalenin ±2 gününde olmalı).
/// Sayfadaki elle eşleme ise öneriye bakarak verilir, öneriye eşit elle eşleme doğrulandı sayılır (çapalı). Faz 2 eşiği
/// (<see cref="MeetsPhase2Threshold"/>) gölge isabeti bilgisidir, otomatik onayın kapısı değildir (kapı §16-6'nın pilot
/// sayaçlarıdır; tasarım §4.5); bağımsız kanıtı ölçer: yalnız dekont onaylı kararlardan hesaplanır, sayfa kararları ayrı
/// gösterilir, ne örnekleme ne orana girer.</para>
/// <para><b>Sonradan üretilen öneri.</b> IBAN hafızası değişince yeniden hesaplanan önerinin (kanıtı
/// <see cref="PaymentMatcher.ReevaluationEvidenceSuffix"/> ekli) dekont kararı <see cref="ReceiptConfirmed"/> /
/// <see cref="ReceiptContradicted"/>'e girmez, <see cref="ReevaluatedReceiptConfirmed"/> /
/// <see cref="ReevaluatedReceiptContradicted"/>'te ayrı gösterilir (sayfa kararı da sayılmaz). O öneri çekim anında yoktu: Faz 2'nin
/// otomatik onayı çekim anında çalışacaksa o satırlar "öneri yok" olurdu; eşik otomatikleştirilecek nüfusu ölçmeli, IBAN katmanının
/// yüksek isabeti de çelişki oranını aşağı çekip 200'e erken ulaştırırdı. Dekont bağı kanıta dokunmaz, bağlı satırın kanıtı
/// açıklamasıyla (180 güne kadar) kalır: pencere içinde ek güvenilir. Bilinen sınır: KVKK silmesi hareketin açıklamasını siler;
/// kanıt kişiye bağlı satırda, IBAN talebinde hareketin her satırında ve silinen bağdan IBAN'dan türeyen iz taşıyan satırda
/// (kararlı satır da, <see cref="BankSubjectScrub.IbanDerivedProposal"/>) hemen, öbür satırlarda saklamanın 4. adımıyla
/// (<see cref="BankDataRetentionJob"/>) bir sonraki koşuda boşalır. Eki kaybolan satırın dekont kararı Faz 2 örneklemine geçer.
/// Genel sayımlar, katman ve platform isabeti değişmez. <see cref="ReevaluatedPending"/>
/// bekleyen önerilerin sonradan üretilenidir (telafi taramasının geriye dönük doldurması "Bekleyen öneri"yi sıçratır).</para>
/// <para><b>Süzgeç (tasarım §4.5; S2b).</b> Yalnız karar katmanına girmemiş ya da dekontla kapanmış satırlar sayılır
/// (<c>Decision ∈ {None, ClosedByReceipt}</c>). Bağlı ödemesinin kaynağı dekont olmayan (<see cref="Payment.Source"/> ≠
/// <see cref="PaymentSource.Receipt"/>: "Evet"in yazdığı banka satırı) karar dekont onaylı sayılmaz; ödeme satırı bulunamayan bağ (FK'sız)
/// bugünkü gibi dekont sayılır (S2b planı Karar 12). Süzülmeseydi karar katmanının ve banka onayının kararları gölge önerinin
/// isabeti sayılır, eşik kendi kendini doğrulardı. Satırlar tek eşleştirici sürümündendir (<see cref="PaymentMatch.MatcherVersion"/>):
/// güncel kişi düzeyi sayılır, boş sürümlü (satır düzeyi, S2b öncesi) satırların kararları ayrı gösterilir; karışsaydı nüfus
/// değişimi isabet sanılırdı. Hareket düzeyi alanlar (<see cref="Incoming"/>, <see cref="Excluded"/>, gecikme,
/// <see cref="OpenGaps"/>) sürümsüzdür, iki sürümün çağrısında aynıdır. <see cref="OpenGaps"/> sürümle de ayrılamaz: kanıtsız
/// geçici kopyada kalmış bağlantının shopper'ının S2a'da açılmış gap'i S2b'den sonra çözülmez (S2b planı Karar 9), açık kalır ve
/// pencereden çıkana dek sayılır; payı merge öncesi sorgu (3b)'dedir.</para></summary>
public sealed record PaymentMatchSummary(
    int Incoming, int Excluded, int Proposed, int Confirmed, int Contradicted, int ManualOnly,
    int ReceiptConfirmed, int ReceiptContradicted, int PendingProposals, int NoProposal, int OpenGaps, decimal? ContradictionRate,
    TimeSpan? LagMedian, TimeSpan? LagMax, IReadOnlyList<LayerStat> Layers, IReadOnlyList<PlatformStat> Platforms,
    int ReevaluatedReceiptConfirmed = 0, int ReevaluatedReceiptContradicted = 0, int ReevaluatedPending = 0)
{
    /// <summary>Faz 2 eşiğinin örneklemi: en az bu kadar dekont onaylı öneri kararı.</summary>
    public const int Phase2MinReceiptDecisions = 200;

    /// <summary>Faz 2 eşiğinde dekont onaylı öneri kararlarının en çok yüzde kaçı çelişki olabilir.</summary>
    public const int Phase2MaxContradictionPercent = 2;

    public int Linked => Confirmed + Contradicted + ManualOnly;

    /// <summary>Dekont onaylı öneri kararları (çekim anındaki önerilerin): Faz 2 eşiğinin örneklemi.</summary>
    public int ReceiptDecisions => ReceiptConfirmed + ReceiptContradicted;

    /// <summary>Sonradan (IBAN hafızası değişince) üretilmiş önerilere verilen dekont kararları; gösterilir, eşiğe girmez (sınıf
    /// özeti).</summary>
    public int ReevaluatedReceiptDecisions => ReevaluatedReceiptConfirmed + ReevaluatedReceiptContradicted;

    /// <summary>Yalnız sayfada verilmiş (dekontsuz) öneri kararları; gösterilir, eşiğe girmez.</summary>
    public int PageConfirmed => Confirmed - ReceiptConfirmed - ReevaluatedReceiptConfirmed;
    public int PageContradicted => Contradicted - ReceiptContradicted - ReevaluatedReceiptContradicted;

    /// <summary>Dekont onaylı kararların çelişki oranı; yalnız gösterim (<see cref="PaymentMatchMetrics.Rate"/>).</summary>
    public decimal? ReceiptContradictionRate => PaymentMatchMetrics.Rate(ReceiptContradicted, ReceiptDecisions);

    /// <summary>Faz 2 eşiği: gölge isabeti bilgisi; otomatik onayın kapısı değil, kapı §16-6'nın pilot sayaçlarıdır (tasarım
    /// §4.5). Eşik: ≥ <see cref="Phase2MinReceiptDecisions"/> dekont onaylı öneri kararı VE onların çelişkisi
    /// ≤ %<see cref="Phase2MaxContradictionPercent"/>, tam sayılardan (çelişki × 100 ≤ karar × 2). Yuvarlı oran yalnız
    /// gösterim içindir; onunla hesaplansaydı %2,00–%2,05 arası gerçek oran 0,020'ye yuvarlanıp eşiği geçerdi. Sayfa kararları
    /// hesaba girmez (sınıf özeti).</summary>
    public bool MeetsPhase2Threshold => ReceiptDecisions >= Phase2MinReceiptDecisions
        && ReceiptContradicted * 100 <= ReceiptDecisions * Phase2MaxContradictionPercent;
}

/// <summary>Gölge eşleştirmenin ölçümü (spec §9). Salt okur.
/// <para><b>Nüfus</b>: penceredeki GELEN hareketler, hareketin anına (<see cref="BankTransaction.OccurredAt"/>) göre; her sayım
/// bu hareketlerin eşleşme satırlarından (bir sürümün, karar katmanına girmemiş ya da dekontla kapanmış satırları:
/// <see cref="PaymentMatchSummary"/> özeti, "Süzgeç"). Satırın yaratılma anı pencere değildir: ilk çekim geçmişi geri doldurur
/// (bağlantı anından <see cref="ObifinPollJob.InitialGraceDays"/> gün; KVKK Ö-5'ten önce kurulan bağlantılarda 90 gün), eski
/// hareketin önerisi bugün yazılır. Dışlanan hareket (<see cref="PaymentMatcher.IsExcluded"/>: POS tahsilatı, sıfır tutar, TL/TRY
/// dışı para birimi)
/// yalnız <see cref="PaymentMatchSummary.Excluded"/>'da sayılır, eşleştirme sayımlarına girmez: müşteri havalesi değildir.
/// Dışlama hareketin kendi alanlarından okunur; "excluded:*" kanıtı hareketin açıklamasıyla boşaltılır
/// (<see cref="BankDataRetentionJob"/>). Gecikme ise tüm gelenlerden.
/// Tek istisna açık gap'tir: dekontun hareketi yoktur, gap'in yaratılma anına (<see cref="PaymentMatchGap.CreatedAt"/>) göre
/// pencerelenir.</para></summary>
public sealed class PaymentMatchMetrics
{
    /// <summary>Gecikme ölçümünde 7 günü aşan farklar (ilk geri doldurma) sayım dışı.</summary>
    public const int LagCapDays = 7;

    /// <summary>Platform kırılımında gerçek müşterisi bilinmeyen (silinmiş, başka lisansın, projeksiyonu olmayan) kararlar.</summary>
    public const string UnknownPlatform = "?";

    private readonly LicenseDbContext _db;
    private readonly PaymentMatcher _matcher;

    public PaymentMatchMetrics(LicenseDbContext db, PaymentMatcher matcher)
    { _db = db; _matcher = matcher; }

    /// <summary>Penceredeki sayımlar (sınıf özeti, "Nüfus"). <paramref name="matcherVersion"/> sayılan eşleşme satırlarının
    /// eşleştiricisidir (<see cref="PaymentMatch.MatcherVersion"/>): güncel <see cref="PaymentMatcher.PersonLevelVersion"/>, null satır
    /// düzeyi (S2b öncesi). Hareket düzeyi alanlar sürümsüzdür, iki sürümün çağrısında aynıdır (<see cref="PaymentMatchSummary"/>
    /// özeti, "Süzgeç").</summary>
    public async Task<PaymentMatchSummary> ComputeAsync(Guid licenseId, int days, int? matcherVersion, CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow.AddDays(-days);
        // Yalnız dışlama ve gecikme için gereken alanlar: ham JSON ve açıklama okunmaz. Para birimi de dışlamanın alanıdır;
        // projeksiyon taşımasaydı varsayılan "TL" okunur, TL dışı hareket sayımlara girerdi.
        var incoming = await _db.BankTransactions.AsNoTracking()
            .Where(t => t.LicenseId == licenseId && t.Direction == BankTransactionDirection.Incoming && t.OccurredAt >= since)
            .Select(t => new BankTransaction
            {
                Id = t.Id, Direction = t.Direction, Amount = t.Amount, Currency = t.Currency, TransactionCode = t.TransactionCode,
                OccurredAt = t.OccurredAt, FetchedAt = t.FetchedAt,
            })
            .ToListAsync(ct);
        var excluded = incoming.Where(_matcher.IsExcluded).Select(t => t.Id).ToHashSet();
        // Tek sürümün satırları (null = satır düzeyi: SQL'de IS NULL), karar katmanındaki satır sayılmaz, dekontla kapanan sayılır;
        // dekont onaylı karar bağlı ödemenin banka onayı olmamasını ister (PaymentMatchSummary özeti, "Süzgeç").
        var rows = await (from m in _db.PaymentMatches.AsNoTracking()
                          join t in _db.BankTransactions on m.BankTransactionId equals t.Id
                          where m.LicenseId == licenseId && t.Direction == BankTransactionDirection.Incoming && t.OccurredAt >= since
                                && m.MatcherVersion == matcherVersion
                                && (m.Decision == PaymentMatchDecision.None || m.Decision == PaymentMatchDecision.ClosedByReceipt)
                          select new
                          {
                              m.BankTransactionId, m.Status, m.Layer, HasProposal = m.ProposedWpfCustomerId != null,
                              HasReceipt = m.PaymentId != null
                                  && !_db.Payments.Any(p => p.Id == m.PaymentId && p.Source != PaymentSource.Receipt),
                              Reevaluated = m.Evidence != null && m.Evidence.EndsWith(PaymentMatcher.ReevaluationEvidenceSuffix),
                              ActualPlatform = _db.WpfCustomerProjections
                                  .Where(c => c.Id == m.ActualWpfCustomerId && c.LicenseId == licenseId && c.PurgedAt == null)
                                  .Select(c => c.Platform).FirstOrDefault(),
                          })
            .ToListAsync(ct);
        var decisions = rows.Where(r => !excluded.Contains(r.BankTransactionId))
            .Select(r => new Decision(Classify(r.Status, r.HasProposal), r.Layer,
                string.IsNullOrWhiteSpace(r.ActualPlatform) ? UnknownPlatform : r.ActualPlatform, r.HasReceipt, r.Reevaluated))
            .ToList();
        var openGaps = await _db.PaymentMatchGaps.CountAsync(g => g.LicenseId == licenseId && g.CreatedAt >= since && g.ResolvedAt == null, ct);

        int Of(Outcome o) => decisions.Count(d => d.Outcome == o);
        // Faz 2 örneklemi yalnız çekim anındaki önerilerin dekont kararları (PaymentMatchSummary özeti, "Sonradan üretilen öneri").
        int ReceiptOf(Outcome o) => decisions.Count(d => d.Outcome == o && d.Receipt && !d.Reevaluated);
        int ReevaluatedReceiptOf(Outcome o) => decisions.Count(d => d.Outcome == o && d.Receipt && d.Reevaluated);
        var confirmed = Of(Outcome.Confirmed); var contradicted = Of(Outcome.Contradicted); var pending = Of(Outcome.Pending);

        var lagTicks = incoming.Select(x => (x.FetchedAt - x.OccurredAt).Ticks)
            .Where(l => l >= 0 && l <= TimeSpan.FromDays(LagCapDays).Ticks).OrderBy(l => l).ToList();
        TimeSpan? lagMedian = lagTicks.Count == 0 ? null
            : TimeSpan.FromTicks(lagTicks.Count % 2 == 1 ? lagTicks[lagTicks.Count / 2] : (lagTicks[lagTicks.Count / 2 - 1] + lagTicks[lagTicks.Count / 2]) / 2);
        TimeSpan? lagMax = lagTicks.Count == 0 ? null : TimeSpan.FromTicks(lagTicks[^1]);

        var layers = decisions
            .Where(d => d.Outcome is Outcome.Confirmed or Outcome.Contradicted)
            .GroupBy(d => d.Layer)
            .Select(g => new LayerStat(g.Key, g.Count(d => d.Outcome == Outcome.Confirmed), g.Count(d => d.Outcome == Outcome.Contradicted)))
            .OrderBy(l => l.Layer).ToList();
        var platforms = decisions
            .Where(d => d.Outcome is Outcome.Confirmed or Outcome.Contradicted or Outcome.ManualOnly)
            .GroupBy(d => d.Platform)
            .Select(g => new PlatformStat(g.Key, g.Count(d => d.Outcome == Outcome.Confirmed),
                g.Count(d => d.Outcome == Outcome.Contradicted), g.Count(d => d.Outcome == Outcome.ManualOnly)))
            .OrderByDescending(p => p.Linked).ThenBy(p => p.Platform, StringComparer.Ordinal).ToList();

        return new PaymentMatchSummary(
            Incoming: incoming.Count, Excluded: excluded.Count,
            Proposed: confirmed + contradicted + pending, Confirmed: confirmed, Contradicted: contradicted,
            ManualOnly: Of(Outcome.ManualOnly),
            ReceiptConfirmed: ReceiptOf(Outcome.Confirmed), ReceiptContradicted: ReceiptOf(Outcome.Contradicted), PendingProposals: pending,
            NoProposal: Of(Outcome.NoProposal), OpenGaps: openGaps,
            ContradictionRate: Rate(contradicted, confirmed + contradicted),
            LagMedian: lagMedian, LagMax: lagMax, Layers: layers, Platforms: platforms,
            ReevaluatedReceiptConfirmed: ReevaluatedReceiptOf(Outcome.Confirmed),
            ReevaluatedReceiptContradicted: ReevaluatedReceiptOf(Outcome.Contradicted),
            ReevaluatedPending: decisions.Count(d => d.Outcome == Outcome.Pending && d.Reevaluated));
    }

    /// <summary>Gösterim oranı, üç basamağa yuvarlı; payda sıfırsa null (karar yok, oran yok). Eşik kararında kullanılmaz.</summary>
    public static decimal? Rate(int part, int whole) => whole == 0 ? null : Math.Round((decimal)part / whole, 3);

    /// <summary>Satırın ölçümdeki anlamı. Durumdan farkı: öneriden farklı müşteriye elle eşleme (ManualOnly + öneri) çelişkidir.</summary>
    private enum Outcome { Pending, NoProposal, Confirmed, Contradicted, ManualOnly }

    /// <summary><paramref name="Receipt"/>: satır bir dekonta bağlı (dekont onaylı karar). <paramref name="Reevaluated"/>: öneri
    /// sonradan, IBAN hafızası değişince üretildi (kanıtın eki).</summary>
    private readonly record struct Decision(Outcome Outcome, PaymentMatchLayer Layer, string Platform, bool Receipt, bool Reevaluated);

    private static Outcome Classify(PaymentMatchStatus status, bool hasProposal) => status switch
    {
        PaymentMatchStatus.Proposed => Outcome.Pending,
        PaymentMatchStatus.NoProposal => Outcome.NoProposal,
        PaymentMatchStatus.ConfirmedByHuman => Outcome.Confirmed,
        PaymentMatchStatus.Contradicted => Outcome.Contradicted,
        // Elle eşleme öneriden farklı müşteriye ManualOnly yazar (plan): öneri yanlıştı.
        PaymentMatchStatus.ManualOnly => hasProposal ? Outcome.Contradicted : Outcome.ManualOnly,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Ölçümde karşılığı olmayan eşleşme durumu."),
    };
}
