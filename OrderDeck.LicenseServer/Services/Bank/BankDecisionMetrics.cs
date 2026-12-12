using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain.Bank;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Karar ölçümünün sonucu (<see cref="BankDecisionMetrics"/>): karar katmanı satır sayısı (sürümsüz) ve olay sayaçları,
/// <c>RuleVersion</c>'a göre büyük sürümden küçüğe.</summary>
public sealed record BankDecisionSummary(IReadOnlyList<BankDecisionLayerCount> DecisionLayer,
    IReadOnlyList<BankRuleVersionCounters> Versions);

/// <summary>Karar katmanında bir karar değerindeki satır sayısı; enum sırasıyla, yalnız sayısı sıfırdan büyük olanlar.</summary>
public sealed record BankDecisionLayerCount(PaymentMatchDecision Decision, int Count);

/// <summary>Üç değerli alanın sayımı: doğru, yanlış ve boş ayrı.</summary>
public sealed record BankTriCount(int True, int False, int Empty);

/// <summary>Bir kural sürümünün sayaçları (tanımlar <see cref="BankDecisionMetrics"/> özetinde; S3c planı Karar 9 d, e). Olay sayaçları
/// olayın kendi <c>RuleVersion</c>'ıyla, uyum/çelişki ve yanıtsız ilk değerlendirmenin <c>RuleVersion</c>'ıyla gruplanır.</summary>
public sealed record BankRuleVersionCounters(int RuleVersion, int Asked, int AskedUnknown, int Reasked, int Yes,
    int OtherWithProposal, int OtherCandidate, int OtherManual, int ReceiptApprove, int ReceiptLink, int ReceiptClosed,
    int Declined, int Dismissed, int Reverted, int Unlinked, int WouldAuto, int WouldNotAuto,
    int Agreement, int Contradiction, int AgreementUnknown, int AutoAgreement, int AutoContradiction, int Unanswered,
    int ReevalYes, int ReevalOther, int ReevalReceipt, int ReevalDeclined, int ReevalDismissed,
    BankTriCount EvaluatedOrderSet, BankTriCount ConfirmedOrderSet)
{
    /// <summary>"Başka müşteri": öneri varken başka müşteri, önerisiz soruda aday ve elle seçim.</summary>
    public int OtherCustomer => OtherWithProposal + OtherCandidate + OtherManual;
}

/// <summary>Karar katmanının ölçümü (banka havalesi spec'i 2026-10-10 §4.5, §11.4, §16-6; S3c planı Karar 9). Salt okur; kişisel veri
/// okumaz ve döndürmez, yalnız sayı. <see cref="PaymentMatchMetrics"/>'ten ayrıdır (o gölge isabetidir, karar katmanını saymaz).
/// <para><b>Karar katmanı satır sayısı</b> (a): gölge kutusunun nüfusu (gelen hareket, hareketin <c>OccurredAt</c>'i pencerede),
/// <c>Decision ≠ None</c> satırlar karar değerine göre, sürümsüz (karar satırının <c>MatcherVersion</c>'ı dala göre boş kalabilir).
/// <c>ClosedByReceipt</c> gölge kutusuna da girer (§4.5), burada ayrıca görünür.</para>
/// <para><b>Olaylar</b> (b): olayın <c>CreatedAt</c>'i pencerede, <c>TxId</c> dolu, eylemi <see cref="BankDecisionActions.DecisionActions"/>
/// (kargo adımının ve karar dışı olaylar girmez); tek sorgu, <c>DetailsJson</c> bellekte bu sınıfın kendi kayıtlarıyla çözülür, bozuk ya
/// da eksik anahtar "bilinmiyor"dur. Sıra bellekte <c>(CreatedAt, Id)</c>. Sayaçlar <c>PaymentMatch</c>'in güncel durumundan değil
/// olaylardan hesaplanır (§11.4: geri al → yeniden onay güncel satırda iz bırakmaz).</para>
/// <para><b>Sayaçlar</b> (d), olayın kendi <c>RuleVersion</c>'ıyla. <b>Reeval-sonrası</b> tek kural: karar olayı (<c>Confirmed</c>,
/// <c>ReceiptClosed</c>, <c>Declined</c>, <c>Dismissed</c>) aynı <c>TxId</c>'de pencere içinde kendinden önce bir <c>Reevaluated</c>
/// varsa ya da <c>Confirmed.reeval</c> doğruysa reeval kovasına girer (<c>Reeval*</c>), ana sayaçlara girmez; pencereden önce yeniden
/// sorulmuş hareketin önerisiz kararı ana sayaçlara girer (belgeli sınır). Geri al, bağ kaldırma ve geri açma kararın geri alınmasıdır,
/// ayrım almaz. Sorulan = <c>Evaluated ∧ decision = awaiting</c>; <c>decision</c>'sız (S3c'den önceki imaj), bozuk ya da tanınmayan
/// değerli <c>Evaluated</c> <c>AskedUnknown</c>'dır (otomatik tutar/tutmaz'a ve <c>EvaluatedOrderSet</c>'e girmez). Yeniden sorulan =
/// <c>Reevaluated</c>. Evet = <c>Confirmed ∧ proposal</c>; "Başka müşteri" = <c>other-customer</c>, <c>candidate</c>, <c>manual</c>
/// (kırılımı ayrı); dekont kolları <c>receipt-approve</c>, <c>receipt-link</c> ve <c>ReceiptClosed</c> ayrı; Hayır = <c>Declined</c>;
/// Müşteri ödemesi değil = aynı <c>TxId</c>'de sonrasında <c>Restored</c> olmayan <c>Dismissed</c> (reeval kovasında da); Geri al =
/// <c>Reverted ∧ revert</c>, bağ kaldırma = <c>Reverted ∧ unlink</c>. Otomatik tutar / tutmaz = sorulan ∧ <c>WouldAutoApprove</c> doğru /
/// yanlış (<c>Unmatched</c> ve <c>ClosedByReceipt</c>'in yanlışı nöbetçi değerdir, <c>Excluded</c>'da boş, <c>Reevaluated</c>'ınki açık
/// yanlış: girmez). <c>EvaluatedOrderSet</c> yalnız sorulan nüfusta; <c>ConfirmedOrderSet</c> insanın seçtiği küme (<c>receipt-link</c>
/// ve reeval-sonrası paydada değil); ikisinde doğru / yanlış / boş ayrı. Türü okunamayan <c>Confirmed</c> (bozuk JSON, tanınmayan
/// <c>kind</c>) hiçbir karar sayacına ve <c>ConfirmedOrderSet</c> paydasına girmez (<c>receipt-link</c> olup olmadığı bilinmez; payda
/// karar sayaçlarıyla aynı nüfus; S3b'den beri <c>kind</c> hep yazılır, belgeli sınır).</para>
/// <para><b>Uyum / çelişki ve yanıtsız</b> (e), hareket başına, grup ilk <c>Evaluated</c>'ın <c>RuleVersion</c>'ı. Pencere içi
/// <c>Evaluated</c> <c>decision = awaiting</c> ise ilk sorudur; kesimi o olaydan hareketin ilk <c>Reevaluated</c>'ına (yoksa sona)
/// kadardır. Kesim sırayla katlanır: <c>Confirmed</c>, <c>ReceiptClosed</c>, <c>Declined</c>, <c>Dismissed</c> son kararı yazar;
/// <c>Restored</c> ve <c>Reverted(unlink)</c> siler; <c>Reverted(revert)</c> (tanınmayan türlü <c>Reverted</c> da, temkinli) kesimi
/// "geri alındı" diye işaretler ve siler. Son karar ve geri alma yoksa yanıtsız. Önerisi boş soru uyum/çelişki dışıdır. Önerinin
/// varlığı <c>Evaluated</c>'ın <c>proposed</c> anahtarından okunur (S4 planı Karar 7: KVKK silmesi olayın <c>WpfCustomerId</c>'sini
/// boşaltır, olay kalır); anahtarsız olayda (S4'ten önceki imaj) <c>Evaluated.WpfCustomerId</c> doluysa önerilidir. Önerili soruda:
/// geri alındıysa çelişki (yeniden onaylansa da); <c>Declined</c>, <c>Dismissed</c> çelişki; <c>Confirmed</c> (<c>receipt-link</c>
/// dışı) uyum ⇔ <c>confirmsProposal</c> ∧ seçilen beklenti Id kümesi kuralınkine eşit (ham <c>WpfCustomerId</c> eşitliği
/// kullanılmaz: biri öneri satırı, öbürü asıl kayıt; önerisi soru sırasında boşalan sorunun seçimi <c>confirmsProposal</c> yanlış
/// yazar, çelişki); <c>receipt-link</c> uyum ⇔ <c>confirmsProposal</c> (dekontun kişisiyle ölçülür, beklentiye bakılmaz);
/// <c>ReceiptClosed</c> uyum. <c>confirmsProposal</c>, tür ya da beklenti kümesi okunamazsa <c>AgreementUnknown</c>.
/// <c>decision</c>'sız önerili <c>Evaluated</c>'ın kesimi de katlanır: kararı ya da geri alması varsa <c>AgreementUnknown</c>,
/// kararsızsa hiçbir kovada değil (<c>AskedUnknown</c>'da görünür). "Otomatik olurdu" alt kümesi (<c>WouldAutoApprove</c> doğru)
/// <c>AutoAgreement</c> / <c>AutoContradiction</c>'da ayrıca. Pencereden önce değerlendirilmiş hareketin pencere içi kararı olay
/// sayaçlarına girer, uyum/çelişkiye girmez (belgeli).</para>
/// <para><b>Hüküm yok</b> (f): eşik, "pencere başladı" ya da yeşil işaret yok; tek not <see cref="WindowNote"/>.</para></summary>
public sealed class BankDecisionMetrics(LicenseDbContext db)
{
    public const string WindowNote = "RuleVersion 1 (pilot) sayıları §16-6 penceresine girmez ve pencerenin öbür koşulları burada doğrulanamaz.";

    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    private const string Awaiting = "awaiting";
    private static readonly HashSet<string> KnownDecisions = new(StringComparer.Ordinal)
        { Awaiting, "unmatched", "closedbyreceipt", "excluded" };

    private const string Proposal = "proposal";
    private const string OtherCustomer = "other-customer";
    private const string Candidate = "candidate";
    private const string Manual = "manual";
    private const string ReceiptApprove = "receipt-approve";
    private const string ReceiptLink = "receipt-link";
    private static readonly HashSet<string> KnownConfirmKinds = new(StringComparer.Ordinal)
        { Proposal, OtherCustomer, Candidate, Manual, ReceiptApprove, ReceiptLink };

    private const string Revert = "revert";
    private const string Unlink = "unlink";

    /// <summary>Penceredeki sayımlar (sınıf özeti). <paramref name="days"/> gün geriye, <paramref name="now"/>'dan.</summary>
    public async Task<BankDecisionSummary> ComputeAsync(Guid licenseId, int days, DateTimeOffset now, CancellationToken ct)
    {
        var since = now.AddDays(-days);
        var layer = await (from m in db.PaymentMatches.AsNoTracking()
                           join t in db.BankTransactions on m.BankTransactionId equals t.Id
                           where m.LicenseId == licenseId && t.Direction == BankTransactionDirection.Incoming
                                 && t.OccurredAt >= since && m.Decision != PaymentMatchDecision.None
                           group m by m.Decision into g
                           select new { Decision = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var decisionLayer = layer.Where(l => l.Count > 0).OrderBy(l => l.Decision)
            .Select(l => new BankDecisionLayerCount(l.Decision, l.Count)).ToList();

        var actions = BankDecisionActions.DecisionActions.ToArray();
        var rows = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == licenseId && e.CreatedAt >= since && e.TxId != null && actions.Contains(e.Action))
            .Select(e => new
            {
                e.Id, TxId = e.TxId!.Value, e.CreatedAt, e.Action, e.RuleVersion, e.WouldAutoApprove, e.OrderSetReliable,
                e.WpfCustomerId, e.DetailsJson,
            })
            .ToListAsync(ct);
        var events = rows
            .Select(r => Parse(r.Id, r.TxId, r.CreatedAt, r.Action, r.RuleVersion, r.WouldAutoApprove, r.OrderSetReliable,
                r.WpfCustomerId, r.DetailsJson))
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToList();

        var tallies = new Dictionary<int, Tally>();
        Tally Of(int ruleVersion) =>
            tallies.TryGetValue(ruleVersion, out var tally) ? tally : tallies[ruleVersion] = new Tally();
        foreach (var group in events.GroupBy(e => e.TxId))
        {
            var chain = group.ToList();
            CountEvents(chain, Of);
            FoldFirstQuestion(chain, Of);
        }

        var versions = tallies.OrderByDescending(p => p.Key).Select(p => p.Value.ToCounters(p.Key)).ToList();
        return new BankDecisionSummary(decisionLayer, versions);
    }

    /// <summary>Olay sayaçları (sınıf özeti, (d)): hareketin olayları sırayla; reeval-sonrası kendinden önceki <c>Reevaluated</c>'dan
    /// ya da <c>Confirmed.reeval</c>'dan.</summary>
    private static void CountEvents(List<DecisionEvent> chain, Func<int, Tally> of)
    {
        var reasked = false;
        for (var i = 0; i < chain.Count; i++)
        {
            var e = chain[i];
            var t = of(e.RuleVersion);
            switch (e.Action)
            {
                case BankDecisionActions.Evaluated:
                    if (e.Decision is null) t.AskedUnknown++;
                    else if (e.Decision == Awaiting)
                    {
                        t.Asked++;
                        if (e.WouldAutoApprove == true) t.WouldAuto++;
                        else if (e.WouldAutoApprove == false) t.WouldNotAuto++;
                        t.EvaluatedOrderSet.Add(e.OrderSetReliable);
                    }
                    break;
                case BankDecisionActions.Reevaluated:
                    t.Reasked++;
                    reasked = true;
                    break;
                case BankDecisionActions.Confirmed:
                {
                    var post = reasked || e.Reeval == true;
                    switch (e.Kind)
                    {
                        case Proposal: if (post) t.ReevalYes++; else t.Yes++; break;
                        case OtherCustomer: if (post) t.ReevalOther++; else t.OtherWithProposal++; break;
                        case Candidate: if (post) t.ReevalOther++; else t.OtherCandidate++; break;
                        case Manual: if (post) t.ReevalOther++; else t.OtherManual++; break;
                        case ReceiptApprove: if (post) t.ReevalReceipt++; else t.ReceiptApprove++; break;
                        case ReceiptLink: if (post) t.ReevalReceipt++; else t.ReceiptLink++; break;
                    }
                    if (!post && e.Kind is not null && e.Kind != ReceiptLink) t.ConfirmedOrderSet.Add(e.OrderSetReliable);
                    break;
                }
                case BankDecisionActions.ReceiptClosed:
                    if (reasked) t.ReevalReceipt++; else t.ReceiptClosed++;
                    break;
                case BankDecisionActions.Declined:
                    if (reasked) t.ReevalDeclined++; else t.Declined++;
                    break;
                case BankDecisionActions.Dismissed:
                {
                    var restored = chain.Skip(i + 1).Any(x => x.Action == BankDecisionActions.Restored);
                    if (!restored)
                    {
                        if (reasked) t.ReevalDismissed++; else t.Dismissed++;
                    }
                    break;
                }
                case BankDecisionActions.Reverted:
                    if (e.Kind == Revert) t.Reverted++;
                    else if (e.Kind == Unlink) t.Unlinked++;
                    break;
            }
        }
    }

    /// <summary>İlk sorunun kesimi (sınıf özeti, (e)): uyum, çelişki, bilinmiyor ya da yanıtsız; grup ilk <c>Evaluated</c>'ın
    /// sürümü.</summary>
    private static void FoldFirstQuestion(List<DecisionEvent> chain, Func<int, Tally> of)
    {
        var start = chain.FindIndex(e => e.Action == BankDecisionActions.Evaluated);
        if (start < 0) return;
        var first = chain[start];
        var unknown = first.Decision is null;
        if (!unknown && first.Decision != Awaiting) return;
        var hasProposal = first.Proposed ?? first.WpfCustomerId is not null;
        if (unknown && !hasProposal) return;

        DecisionEvent? last = null;
        var reverted = false;
        for (var i = start + 1; i < chain.Count; i++)
        {
            var e = chain[i];
            if (e.Action == BankDecisionActions.Reevaluated) break;
            switch (e.Action)
            {
                case BankDecisionActions.Confirmed:
                case BankDecisionActions.ReceiptClosed:
                case BankDecisionActions.Declined:
                case BankDecisionActions.Dismissed:
                    last = e;
                    break;
                case BankDecisionActions.Restored:
                    last = null;
                    break;
                case BankDecisionActions.Reverted:
                    if (e.Kind != Unlink) reverted = true;
                    last = null;
                    break;
            }
        }

        var t = of(first.RuleVersion);
        var decided = last is not null || reverted;
        if (unknown)
        {
            if (decided) t.AgreementUnknown++;
            return;
        }
        if (!decided)
        {
            t.Unanswered++;
            return;
        }
        if (!hasProposal) return;
        switch (reverted ? Verdict.Contradiction : Judge(first, last!))
        {
            case Verdict.Agreement:
                t.Agreement++;
                if (first.WouldAutoApprove == true) t.AutoAgreement++;
                break;
            case Verdict.Contradiction:
                t.Contradiction++;
                if (first.WouldAutoApprove == true) t.AutoContradiction++;
                break;
            default:
                t.AgreementUnknown++;
                break;
        }
    }

    /// <summary>Önerili sorunun son kararı (geri alınmamış; sınıf özeti, (e)).</summary>
    private static Verdict Judge(DecisionEvent question, DecisionEvent last) => last.Action switch
    {
        BankDecisionActions.Declined or BankDecisionActions.Dismissed => Verdict.Contradiction,
        BankDecisionActions.ReceiptClosed => Verdict.Agreement,
        _ => last.Kind switch
        {
            null => Verdict.Unknown,
            ReceiptLink => last.ConfirmsProposal switch
            {
                null => Verdict.Unknown,
                true => Verdict.Agreement,
                false => Verdict.Contradiction,
            },
            _ => last.ConfirmsProposal switch
            {
                null => Verdict.Unknown,
                false => Verdict.Contradiction,
                true => question.Expectations is null || last.Expectations is null ? Verdict.Unknown
                    : question.Expectations.SetEquals(last.Expectations) ? Verdict.Agreement
                    : Verdict.Contradiction,
            },
        },
    };

    /// <summary>Olay satırı ve <c>DetailsJson</c>'ın okunan anahtarları; tanınmayan değer ya da okunamayan JSON boş ("bilinmiyor").</summary>
    private static DecisionEvent Parse(Guid id, Guid txId, DateTimeOffset createdAt, string action, int ruleVersion,
        bool? wouldAutoApprove, bool? orderSetReliable, Guid? wpfCustomerId, string? json)
    {
        string? decision = null, kind = null;
        bool? proposed = null, reeval = null, confirmsProposal = null;
        IReadOnlySet<Guid>? expectations = null;
        switch (action)
        {
            case BankDecisionActions.Evaluated:
            case BankDecisionActions.Reevaluated:
                var evaluation = Read<EvaluationJson>(json);
                decision = evaluation?.Decision is { } d && KnownDecisions.Contains(d) ? d : null;
                proposed = evaluation?.Proposed;
                expectations = IdSet(evaluation?.Expectations);
                break;
            case BankDecisionActions.Confirmed:
                var confirm = Read<ConfirmJson>(json);
                kind = confirm?.Kind is { } k && KnownConfirmKinds.Contains(k) ? k : null;
                reeval = confirm?.Reeval;
                confirmsProposal = confirm?.ConfirmsProposal;
                expectations = IdSet(confirm?.Expectations);
                break;
            case BankDecisionActions.Reverted:
                kind = Read<RevertJson>(json)?.Kind is { } r && (r == Revert || r == Unlink) ? r : null;
                break;
        }
        return new DecisionEvent(id, txId, createdAt, action, ruleVersion, wouldAutoApprove, orderSetReliable, wpfCustomerId,
            decision, proposed, kind, reeval, confirmsProposal, expectations);
    }

    private static T? Read<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, DetailsJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Beklenti Id kümesi; liste yoksa ya da bir öğesi Id'siz ise boş ("bilinmiyor").</summary>
    private static IReadOnlySet<Guid>? IdSet(IReadOnlyList<PickJson?>? picks)
    {
        if (picks is null) return null;
        var set = new HashSet<Guid>();
        foreach (var pick in picks)
        {
            if (pick?.Id is not { } pickId) return null;
            set.Add(pickId);
        }
        return set;
    }

    private enum Verdict { Agreement, Contradiction, Unknown }

    private sealed record DecisionEvent(Guid Id, Guid TxId, DateTimeOffset CreatedAt, string Action, int RuleVersion,
        bool? WouldAutoApprove, bool? OrderSetReliable, Guid? WpfCustomerId, string? Decision, bool? Proposed, string? Kind,
        bool? Reeval, bool? ConfirmsProposal, IReadOnlySet<Guid>? Expectations);

    /// <summary><c>Evaluated</c>/<c>Reevaluated</c>'ın okunan anahtarları (servisin biçimi, camelCase). <c>proposed</c> S4'ten önceki
    /// olayda yoktur (boş).</summary>
    private sealed record EvaluationJson(string? Decision, bool? Proposed, IReadOnlyList<PickJson?>? Expectations);

    /// <summary><c>Confirmed</c>'ın okunan anahtarları.</summary>
    private sealed record ConfirmJson(string? Kind, bool? Reeval, bool? ConfirmsProposal, IReadOnlyList<PickJson?>? Expectations);

    /// <summary><c>Reverted</c>'ın türü.</summary>
    private sealed record RevertJson(string? Kind);

    /// <summary>Seçilen ya da kuralın seçtiği beklentinin Id'si.</summary>
    private sealed record PickJson(Guid? Id);

    private sealed class TriTally
    {
        private int _true, _false, _empty;

        public void Add(bool? value)
        {
            if (value == true) _true++;
            else if (value == false) _false++;
            else _empty++;
        }

        public BankTriCount ToCount() => new(_true, _false, _empty);
    }

    private sealed class Tally
    {
        public int Asked, AskedUnknown, Reasked, Yes, OtherWithProposal, OtherCandidate, OtherManual, ReceiptApprove, ReceiptLink,
            ReceiptClosed, Declined, Dismissed, Reverted, Unlinked, WouldAuto, WouldNotAuto, Agreement, Contradiction,
            AgreementUnknown, AutoAgreement, AutoContradiction, Unanswered, ReevalYes, ReevalOther, ReevalReceipt, ReevalDeclined,
            ReevalDismissed;

        public TriTally EvaluatedOrderSet { get; } = new();

        public TriTally ConfirmedOrderSet { get; } = new();

        public BankRuleVersionCounters ToCounters(int ruleVersion) => new(ruleVersion, Asked, AskedUnknown, Reasked, Yes,
            OtherWithProposal, OtherCandidate, OtherManual, ReceiptApprove, ReceiptLink, ReceiptClosed, Declined, Dismissed, Reverted,
            Unlinked, WouldAuto, WouldNotAuto, Agreement, Contradiction, AgreementUnknown, AutoAgreement, AutoContradiction, Unanswered,
            ReevalYes, ReevalOther, ReevalReceipt, ReevalDeclined, ReevalDismissed, EvaluatedOrderSet.ToCount(),
            ConfirmedOrderSet.ToCount());
    }
}
