using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Privacy;

namespace OrderDeck.LicenseServer.Pages.Admin.BankaEslestirme;

/// <summary>Gölge mod görünürlüğü (spec §8/§9): son 30 gün gelen hareketler, öneri, insan kararı, elle eşle / kaldır, ölçüm
/// kutusu (güncel eşleştirici; satır düzeyi eski satırların kararları ayrı kutuda, <see cref="LegacySummary"/>) ve karar katmanı
/// kutusu (<see cref="Decisions"/>: karar katmanı satır sayısı ve §11.4 sayaçları <c>RuleVersion</c>'a göre, yalnız sayı; eşik ya da
/// pencere hükmü yok, S3c). Otomatik onay yok; bu sayfa Payment'a dokunmaz. [Authorize] yok — Program.cs `AuthorizeFolder("/Admin")`.
/// <para>Karar yalnız <see cref="PaymentMatchReconciler"/>'dan yazılır: hareketin formdaki lisansa ait olduğunu, verilmiş bir
/// kararın ezilmediğini ve eşzamanlılığı o denetler. Admin'e yalnız onun doğrulama mesajları
/// (<see cref="ObifinValidationException"/>: hareket/müşteri yok, zaten karara bağlı, karar katmanında, çakışma) gösterilir;
/// başka her istisna programlama hatasıdır, yukarı gider (Obifin sayfasıyla aynı kural). Bildirime çevrilen hata günlüğe yalnız
/// işleyici adı ve istisna türüyle düşer (<see cref="LogHandled"/>).</para>
/// <para>Görünüme ham JSON ve IBAN/VKN hash'i çıkmaz (satır modeli onları taşımaz, sorgu okumaz); karşı IBAN yalnız
/// maskeli. Açıklama ve kanıt admin'e gösterilir. Öneri ve Gerçek sütunları müşterinin gösterilen tanıtıcısını basar
/// (<see cref="CustomerHandle.For"/>; ortak sözleşme 2026-12-19): kullanıcı adı, YouTube kanal kimliğiyle (<c>UC…</c>) kayıtlı
/// müşteride ise görünen ad (<c>@handle</c>); arama listesinin etiketi de aynı tanıtıcıdır (<see cref="BankCustomerHit"/>). Kanıt
/// metni (<c>username=…</c>) ve JS'siz kutunun tam kullanıcı adı yolu kimliktir, değişmez. KVKK'yla silinmiş müşterinin kullanıcı
/// adı gösterilmez. Audit ayrıntısı
/// yalnız müşteri kayıt numarasıdır (KVKK Ö-14; kullanıcı adı, açıklama, tutar, IBAN girmez); lisans seçili sayfanın her
/// görüntülenmesi de denetime yazılır (<see cref="AuditEvents.BankPageView"/>, KVKK Ö-4). Kararı yazan çağrı (elle eşle,
/// kaldır) ve ardından audit <see cref="CancellationToken.None"/> ile koşar: sınırlı admin işlemleridir; istek karar
/// kaydedildikten sonra iptal edilse karar yazılmış, izi ya da bildirimi kaybolmuş olurdu.</para>
/// <para><b>Kaldır</b> onay ister: dekonta bağlı satırda dekontu bağından koparıp açık gap'e döndürür, bu hareketten öğrenilen
/// IBAN'ı siler; başka havalenin öğrettiği IBAN bağının süresi yalnız bu havaleye dayanıyorsa o bağı da imha kaydıyla siler
/// (yapan yöneticinin kimliği). Hiçbiri arayüzden geri alınamaz.</para>
/// <para><b>Banka modülü kapalıyken de sayfa açılır</b> (<see cref="BankHasher.IsValidKey"/>): uyarı basılır, veri
/// gösterilir, karar yazan her POST <see cref="BankHasher.DisabledMessage"/> ile döner ve hiçbir şey yazmaz (müşteri araması
/// salt okur, açık kalır). Bağdaştırıcı, eşleştirici ve ölçüm <see cref="BankHasher"/> istemez; kurucuya enjekte edilmeleri
/// sayfayı düşürmez.</para>
/// <para><b>Elle eşlemenin bildirimi</b> IBAN'ın öğrenilip öğrenilmediğini (öğrenilmediyse nedenini: IBAN yok ya da maskeli,
/// 22.10 kesmesinden önce çekilmiş, dışlanan kod ya da para birimi, başka müşteriye kayıtlı) ve öğrenildiyse ya da
/// tazelendiyse aynı IBAN'dan kaç kararsız havalenin bu müşteriye ya da aynı kişinin öbür kaydına ÖNERİLDİĞİNİ söyler
/// (<see cref="ManualMatchedMessage"/>; öneri karar değildir, her biri yine elle eşlenir). Yalnız "Eşlendi." görünmezlikti
/// (27.10). Öneri sayısı eşiği aşarsa ortak hesap uyarısı da çıkar (<see cref="ManualMatchedWarning"/>).</para>
/// <para><b>Elle eşle kutusu müşteri aramasıdır</b> (<see cref="OnPostCustomerSearchAsync"/>, istemci
/// <c>wwwroot/js/banka-eslestirme.js</c>): seçilen müşterinin kimliği formda <see cref="CustomerId"/> olarak gider. Arama
/// POST'tur: sorgu (ad parçası) URL'ye, dolayısıyla Caddy erişim günlüğüne girmez.</para></summary>
public class IndexModel : PageModel
{
    public const int PageSize = 50;
    public const int WindowDays = 30;
    public const string UnknownUsernameMessage = "Kullanıcı adı bu lisansta bulunamadı.";
    public const string AmbiguousUsernameMessage = "Bu kullanıcı adı bu lisansta birden çok müşteride var; eşlenmedi.";
    /// <summary>KVKK'yla silinmiş müşterinin kullanıcı adı yerine.</summary>
    public const string PurgedCustomerLabel = "(silinmiş müşteri)";

    /// <summary>Sayfa numarasının üst sınırı: (PageNo - 1) * PageSize int'te taşıp negatif Skip üretmesin.</summary>
    public const int MaxPageNo = 100_000;

    /// <summary>Elle eşle kutusunun müşteri aramasında en çok sonuç (<see cref="BankCustomerSearch"/>; panelin seçicisi 20).</summary>
    public const int CustomerSearchMaxResults = 10;

    // Elle eşlemenin bildirimi (ManualMatchedMessage): karar her durumda yazılır; bildirim IBAN'ın öğrenilip öğrenilmediğini ve
    // nedenini söyler. Gölge mod (Faz 1): aynı IBAN'ın öbür havaleleri karar değil ÖNERİ alır (Öneri sütunu); her biri yine elle
    // eşlenir ve bildirim bunu açıkça söyler (ProposalIsNotDecisionNote).
    public const string MatchedNoIbanMessage = "Eşlendi. IBAN öğrenilmedi: banka bu havalenin karşı IBAN'ını göndermemiş ya da maskeli göndermiş.";
    public const string MatchedLegacyIbanMessage = "Eşlendi. IBAN öğrenilmedi: havale 22.10.2026'dan önce çekildi, o zamanki IBAN özeti öğretmek için güvenilir değil. Kişinin daha yeni bir havalesini eşleyin; aynı IBAN'dan gelen eski havaleler de o zaman önerilir.";
    public const string MatchedExcludedMessage = "Eşlendi. IBAN öğrenilmedi: dışlanan hareket (POS tahsilatı vb. işlem kodu ya da TL/TRY dışı para birimi), müşteri havalesi sayılmaz.";
    public const string MatchedIbanConflictMessage = "Eşlendi. IBAN öğrenilmedi: bu IBAN başka bir müşteriye kayıtlı; öneriler değişmedi.";
    public const string MatchedIbanRefreshedMessage = "Eşlendi. Bu IBAN zaten bu müşteriye kayıtlıydı (süresi tazelendi); aynı IBAN'dan bekleyen havaleler bu kayıtla zaten değerlendirilmişti.";
    public const string MatchedReevaluationFailedMessage = "Eşlendi. IBAN bu müşteriye kayıtlı, ama aynı IBAN'dan gelen havaleler şimdi yeniden değerlendirilemedi; saatlik tarama bir saat içinde tamamlar.";
    public const string ProposalIsNotDecisionNote = "Öneri karar değildir: her birini yine Elle eşle ile onaylayın.";

    /// <summary>Elle eşlemenin başarı bildirimi (<see cref="PaymentMatchReconciler.ManualMatchAsync"/>'in sonucu). Yeni ya da
    /// tazelenen bağda aynı IBAN'dan kaç havalenin bu müşteriye ya da aynı kişinin öbür kaydına ÖNERİLDİĞİNİ söyler (sayım kişi
    /// düzeyidir, <see cref="ManualMatchResult.ProposedToCustomer"/>); öneri karar değildir (gölge mod).</summary>
    public static string ManualMatchedMessage(ManualMatchResult r) => r.Iban switch
    {
        ManualMatchIbanOutcome.NoValidIban => MatchedNoIbanMessage,
        ManualMatchIbanOutcome.LegacyHash => MatchedLegacyIbanMessage,
        ManualMatchIbanOutcome.Excluded => MatchedExcludedMessage,
        ManualMatchIbanOutcome.ConflictOtherCustomer => MatchedIbanConflictMessage,
        _ when r.ReevaluationFailed => MatchedReevaluationFailedMessage,
        ManualMatchIbanOutcome.Refreshed when r.Reevaluated == 0 => MatchedIbanRefreshedMessage,
        _ when r.Reevaluated == 0 => "Eşlendi. IBAN öğrenildi; son "
            + (BankMatchSweepJob.LookbackDays - PaymentMatchReconciler.ReevaluationRetentionMarginDays)
            + " günde aynı IBAN'dan bekleyen başka havale yok.",
        _ => (r.Iban == ManualMatchIbanOutcome.Refreshed
                ? "Eşlendi. Bu IBAN zaten bu müşteriye kayıtlıydı (süresi tazelendi)"
                : "Eşlendi. IBAN öğrenildi")
            + $": aynı IBAN'dan gelen {r.ProposedToCustomer} havale bu müşteriye ya da aynı kişinin öbür kaydına önerildi (Öneri sütunu)."
            + (r.ProposedToCustomer > 0 ? " " + ProposalIsNotDecisionNote : "")
            + (r.Reevaluated > r.ProposedToCustomer
                ? $" {r.Reevaluated - r.ProposedToCustomer} havalenin açıklamasındaki kullanıcı adı başka bir müşteriyi gösterdiği ya da belirsiz olduğu için öneri yok."
                : "")
            + (r.More ? " Kalanlar saatlik taramayla önerilir." : ""),
    };

    /// <summary>Bir elle eşlemenin bu müşteriye önerdiği havale sayısı bunu aşarsa bildirimin yanında uyarı şeridi çıkar
    /// (<see cref="ManualMatchedWarning"/>).</summary>
    public const int PropagationWarningThreshold = 10;

    /// <summary>Ortak ya da havuz IBAN uyarısı (TempData["Warning"]): tek müşteriye eşlenen IBAN çok havaleye yayıldıysa "N havale
    /// önerildi" toplu yanlış elle eşlemeye davet etmesin. Eşikte ya da altında null. Daha sıkı kural (IBAN son 30 günde iki ayrı
    /// müşteriye insan kararıyla verildiyse hiç yaymamak) ayrı ürün kararıdır.</summary>
    public static string? ManualMatchedWarning(ManualMatchResult r) => r.ProposedToCustomer > PropagationWarningThreshold
        ? $"Dikkat: bu IBAN'dan gelen {r.ProposedToCustomer} havale tek müşteriye önerildi. IBAN ortak bir hesapsa (e-para kuruluşu, "
            + "aracı ya da aile hesabı) öneriler yanlış olabilir: her birini ayrı kontrol edin; eşleme yanlışsa kaldırın (kaldırma "
            + "öğrenilen IBAN'ı ve ondan gelen önerileri geri alır)."
        : null;

    public const string UnmatchedMessage = "Eşleme kaldırıldı: bu hareketten öğrenilen IBAN silindi, bağlı dekont varsa gap'e döndü, öneri yeniden hesaplandı.";

    /// <summary>Kaldırma kaydedildi, öneri yeniden hesaplanmadı: hesap düştü ya da bağlantı durdurulmuş (KVKK K-6; bkz.
    /// <see cref="PaymentMatchReconciler.UnmatchAsync"/>).</summary>
    public const string UnmatchedNotRecomputedMessage = "Eşleme kaldırıldı: bu hareketten öğrenilen IBAN silindi, bağlı dekont varsa gap'e döndü. Öneri yeniden hesaplanmadı (hesap düştü ya da banka bağlantısı durdurulmuş); satır öneri yok durumunda kaldı.";

    /// <summary>Kaldır düğmesinin onay metinleri. Tek tırnaklı JS dizesine gömülür: kesme işareti içeremez. Kaldırma başka
    /// havalenin öğrettiği IBAN bağını da silebilir (<see cref="PaymentMatchReconciler.UnmatchAsync"/>: süresini yalnız bu havale
    /// taşıyorsa, KVKK K-6); metin bunu söyler.</summary>
    public const string UnmatchConfirmMessage = "Eşleşme kaldırılacak ve bu hareketten öğrenilen IBAN silinecek; IBAN ile müşteri bağının süresi yalnız bu havaleye dayanıyorsa bağ da silinir. Arayüzden geri alınamaz. Emin misiniz?";
    public const string UnmatchReceiptConfirmMessage = "Dekonta bağlı eşleşme kaldırılacak: dekontun bu hareketle bağı kopar, dekont yeniden açık gap olur ve bu hareketten öğrenilen IBAN silinir; IBAN ile müşteri bağının süresi yalnız bu havaleye dayanıyorsa bağ da silinir. Arayüzden geri alınamaz. Emin misiniz?";

    private readonly LicenseDbContext _db;
    private readonly PaymentMatchReconciler _reconciler;
    private readonly PaymentMatchMetrics _metrics;
    private readonly BankDecisionMetrics _decisionMetrics;
    private readonly IAuditService _audit;
    private readonly BankOptions _bank;
    private readonly ILogger<IndexModel> _log;

    public IndexModel(LicenseDbContext db, PaymentMatchReconciler reconciler, PaymentMatchMetrics metrics,
        BankDecisionMetrics decisionMetrics, IAuditService audit, IOptions<BankOptions> bank, ILogger<IndexModel> log)
    {
        _db = db; _reconciler = reconciler; _metrics = metrics; _decisionMetrics = decisionMetrics; _audit = audit;
        _bank = bank.Value; _log = log;
    }

    public sealed record LicenseOption(Guid Id, string Label);

    /// <param name="ProposedUsername">Önerilen müşterinin gösterilen tanıtıcısı (<see cref="CustomerHandle.For"/>); silinmişse
    /// <see cref="PurgedCustomerLabel"/>.</param>
    /// <param name="ActualUsername">Gerçek müşterinin gösterilen tanıtıcısı, aynı kuralla.</param>
    public sealed record Row(Guid TransactionId, DateTimeOffset OccurredAt, decimal Amount, string Currency, string BankaKodu,
        string? Description, string? CounterpartyIbanMasked, string? ProposedUsername, PaymentMatchLayer Layer, decimal Confidence,
        string? Evidence, PaymentMatchStatus? Status, string? ActualUsername, Guid? PaymentId)
    {
        /// <summary>İnsan kararına bağlı (elle ya da dekont onayıyla): kaldırılabilir, elle eşlenemez.</summary>
        public bool IsLinked => PaymentId is not null
            || Status is PaymentMatchStatus.ConfirmedByHuman or PaymentMatchStatus.Contradicted or PaymentMatchStatus.ManualOnly;
    }

    [BindProperty(SupportsGet = true)] public Guid LicenseId { get; set; }
    [BindProperty(SupportsGet = true)] public int PageNo { get; set; } = 1;
    [BindProperty] public Guid TransactionId { get; set; }
    [BindProperty] public string? Username { get; set; }
    /// <summary>Aramadan seçilen müşteri. Doluysa <see cref="Username"/> okunmaz.</summary>
    [BindProperty] public Guid? CustomerId { get; set; }

    public List<LicenseOption> Licenses { get; private set; } = new();

    /// <summary>Güncel (kişi düzeyi) eşleştiricinin ölçümü; hareket düzeyi sayılar (sürümsüz) da buradan gösterilir.</summary>
    public PaymentMatchSummary? Summary { get; private set; }

    /// <summary>Satır düzeyi (eski, sürümü boş) eşleştiricinin satırları: kararları ayrı kutuda (tasarım §4.5; Faz 2 satırı
    /// yok).</summary>
    public PaymentMatchSummary? LegacySummary { get; private set; }

    /// <summary>Karar katmanının ölçümü (<see cref="BankDecisionMetrics"/>; spec §4.5, §11.4): karar katmanı satır sayısı ve
    /// <c>RuleVersion</c>'a göre olay sayaçları. Yalnız sayı; eşik ya da pencere hükmü verilmez, tek not
    /// <see cref="BankDecisionMetrics.WindowNote"/>. Lisans seçili değilse boş.</summary>
    public BankDecisionSummary? Decisions { get; private set; }
    public List<Row> Rows { get; private set; } = new();
    public bool HasNext { get; private set; }

    /// <summary>Açılıştaki kararın aynısı (Program.cs): anahtar yoksa banka modülü kapalı.</summary>
    public bool BankDisabled => !BankHasher.IsValidKey(_bank.HashKey);

    public async Task OnGetAsync(CancellationToken ct)
    {
        // Yalnız Obifin bağlantısı olan lisanslar: banka hareketi ancak onlarda var. Düz GET'te hiçbiri seçili gelmez; listede
        // olmayan lisans (?licenseId=) seçilmiş sayılmaz — seçim kutusu ile gösterilen veri hep aynı lisans.
        Licenses = await _db.Licenses.AsNoTracking()
            .Where(l => _db.ObifinConnections.Any(c => c.LicenseId == l.Id))
            .OrderBy(l => l.Customer.Email)
            .Select(l => new LicenseOption(l.Id, l.Customer.Email + " · " + l.LicenseKey)).ToListAsync(ct);
        if (!Licenses.Any(l => l.Id == LicenseId))
        {
            LicenseId = Guid.Empty;
            return;
        }
        PageNo = Math.Clamp(PageNo, 1, MaxPageNo);

        Summary = await _metrics.ComputeAsync(LicenseId, WindowDays, PaymentMatcher.PersonLevelVersion, ct);
        LegacySummary = await _metrics.ComputeAsync(LicenseId, WindowDays, null, ct);
        Decisions = await _decisionMetrics.ComputeAsync(LicenseId, WindowDays, DateTimeOffset.UtcNow, ct);
        var since = DateTimeOffset.UtcNow.AddDays(-WindowDays);
        // Ham JSON ve hash'ler okunmaz. Aynı anlı hareketler sayfalar arasında kaymasın: ikinci sıra Obifin kimliği (lisansta tekil).
        var txs = await _db.BankTransactions.AsNoTracking()
            .Where(t => t.LicenseId == LicenseId && t.Direction == BankTransactionDirection.Incoming && t.OccurredAt >= since)
            .OrderByDescending(t => t.OccurredAt).ThenByDescending(t => t.ObifinId)
            .Skip((PageNo - 1) * PageSize).Take(PageSize + 1)
            .Select(t => new { t.Id, t.OccurredAt, t.Amount, t.Currency, t.BankaKodu, t.Description, t.CounterpartyIbanMasked })
            .ToListAsync(ct);
        HasNext = txs.Count > PageSize;
        if (HasNext) txs.RemoveAt(txs.Count - 1);
        var txIds = txs.Select(t => t.Id).ToList();
        var matches = await _db.PaymentMatches.AsNoTracking()
            .Where(m => m.LicenseId == LicenseId && txIds.Contains(m.BankTransactionId))
            .ToDictionaryAsync(m => m.BankTransactionId, ct);
        // Yalnız bu sayfanın önerdiği ya da bağlandığı müşteriler okunur. Gösterilen ad tanıtıcıdır (CustomerHandle.For, satırlar
        // okunduktan sonra bellekte): YouTube kanal kimliği yerine handle; silinmiş müşteride kural çağrılmaz.
        var customerIds = matches.Values.SelectMany(m => new[] { m.ProposedWpfCustomerId, m.ActualWpfCustomerId })
            .OfType<Guid>().Distinct().ToList();
        var names = await _db.WpfCustomerProjections.AsNoTracking()
            .Where(c => c.LicenseId == LicenseId && customerIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Username, c.Platform, c.DisplayName, c.FullName, c.PurgedAt })
            .ToDictionaryAsync(c => c.Id,
                c => c.PurgedAt == null ? CustomerHandle.For(c.Platform, c.Username, c.DisplayName, c.FullName) : PurgedCustomerLabel,
                ct);
        string? NameOf(Guid? id) => id is { } g && names.TryGetValue(g, out var u) ? u : null;
        Rows = txs.Select(t =>
        {
            matches.TryGetValue(t.Id, out var m);
            return new Row(t.Id, t.OccurredAt, t.Amount, t.Currency, t.BankaKodu, t.Description, t.CounterpartyIbanMasked,
                NameOf(m?.ProposedWpfCustomerId), m?.Layer ?? PaymentMatchLayer.None, m?.Confidence ?? 0m, m?.Evidence, m?.Status,
                NameOf(m?.ActualWpfCustomerId), m?.PaymentId);
        }).ToList();
        // KVKK Ö-4: açıklama, kanıt ve maske gösteren sayfanın her görüntülenmesi denetime yazılır (lisans seçili değilse veri
        // gösterilmez, yazılmaz). Hedef banka modülünün öbür satırları gibi lisans kimliği (AuditEvents.BankPageView).
        await _audit.LogAsync(AuditEvents.BankPageView, AuditTargets.ObifinConnection, LicenseId.ToString(),
            new { page = "banka-eslestirme", pageNo = PageNo }, ct);
    }

    /// <summary>Asıl yol müşteri kimliği (<see cref="CustomerId"/>, aramadan seçim): doğrulamasını eşleştirici yapar — hareket
    /// formdaki lisansın, müşteri aynı lisansın silinmemiş asıl kaydı olmalı, yoksa "Müşteri bulunamadı." (başka lisansın
    /// müşterisi seçilemez). Kimlik varken kullanıcı adına geri düşülmez.
    /// <para>Kimlik yoksa eski yol — yalnız JS'siz tarayıcıda gelir: betik seçimsiz gönderimi durdurup aramayı açar, yazılan
    /// parça kullanıcı adı diye gönderilmez. Kullanıcı adı kimlik anahtarıyla (<see cref="WpfCustomerProjection.IdentityKeyOf"/>:
    /// kırpılmış, küçük harf, İ/i farkı yok — Shopper aday aramalarıyla aynı kural; CI_AS "İrem" ile "irem"i farklı sayar),
    /// yalnız formdaki lisansın silinmemiş asıl kayıtlarında aranır. Aynı kimlik birden çok müşterideyse (ör. iki platform)
    /// hangisi olduğu tahmin edilmez.</para></summary>
    public async Task<IActionResult> OnPostManualMatchAsync(CancellationToken ct)
    {
        if (BankDisabled) return BankDisabledResult();
        Guid customerId;
        if (CustomerId is { } chosen && chosen != Guid.Empty)
        {
            customerId = chosen;
        }
        else
        {
            var username = (Username ?? "").Trim();
            var key = WpfCustomerProjection.IdentityKeyOf(username);
            // IdentityKey != "": anahtar burada zaten boş değil; sabit koşul sorguyu
            // filtreli kimlik indeksinin koşuluna bağlar (CustomerIdentityIndex).
            var customerIds = key.Length == 0
                ? []
                : await _db.WpfCustomerProjections.AsNoTracking()
                    .Where(c => c.LicenseId == LicenseId && c.IdentityKey == key && c.IdentityKey != "" && c.PurgedAt == null)
                    .Select(c => c.Id).ToListAsync(ct);
            if (customerIds.Count != 1)
            {
                TempData["Error"] = customerIds.Count == 0 ? UnknownUsernameMessage : AmbiguousUsernameMessage;
                return Back();
            }
            customerId = customerIds[0];
        }
        ManualMatchResult result;
        try
        {
            result = await _reconciler.ManualMatchAsync(LicenseId, TransactionId, customerId, CancellationToken.None);
        }
        catch (ObifinValidationException ex)
        {
            LogHandled("ManualMatch", ex);
            TempData["Error"] = ex.Message;
            return Back();
        }
        // Karar kaydedildi: audit istek iptaliyle düşmesin. Ayrıntı kullanıcı adı değil kayıt numarası (KVKK Ö-14: satır 24 ay
        // durur). Biçim BankSubjectScrub.ManualMatchAuditDetails'inkiyle aynı: KVKK silmesi kişinin satırını onunla bulup boşaltır.
        await _audit.LogAsync(AuditEvents.BankMatchManual, AuditTargets.BankTransaction, TransactionId.ToString(),
            new { wpfCustomerId = customerId }, CancellationToken.None);
        TempData["Success"] = ManualMatchedMessage(result);
        if (ManualMatchedWarning(result) is { } warning) TempData["Warning"] = warning;
        return Back();
    }

    /// <summary>Elle eşle kutusunun müşteri araması (JSON). Lisans HAREKETTEN türetilir, formdaki lisans okunmaz: yalnız o
    /// lisansın silinmemiş asıl kayıtları aranır; bilinmeyen hareket boş döner. Arama gövdesi (eşleme, sıra, en kısa sorgu)
    /// panelin "Başka müşteri" seçicisiyle ortaktır (<see cref="BankCustomerSearch"/>); burada en çok
    /// <see cref="CustomerSearchMaxResults"/> sonuç, yanıtın biçimi <see cref="BankCustomerHit"/> (Id tireli).
    /// <para>Sorgu da sonuç da günlüğe yazılmaz; POST olduğu için URL'de de taşınmaz (sınıf özeti).</para></summary>
    public async Task<IActionResult> OnPostCustomerSearchAsync(string? q, CancellationToken ct)
    {
        var licenseId = await _db.BankTransactions.AsNoTracking()
            .Where(t => t.Id == TransactionId && t.Direction == BankTransactionDirection.Incoming)
            .Select(t => (Guid?)t.LicenseId).FirstOrDefaultAsync(ct);
        if (licenseId is not { } license) return new JsonResult(Array.Empty<BankCustomerHit>());
        return new JsonResult(await BankCustomerSearch.SearchAsync(_db, license, q, CustomerSearchMaxResults, ct));
    }

    public async Task<IActionResult> OnPostUnmatchAsync()
    {
        if (BankDisabled) return BankDisabledResult();
        bool recomputed;
        try
        {
            // Kaldırma IBAN bağını silerse imha kaydının yapanı yöneticinin kimliği (KVKK Ö-14; kaydı budanmaz, adı denetim
            // satırında).
            recomputed = await _reconciler.UnmatchAsync(LicenseId, TransactionId, CancellationToken.None,
                DataDestruction.ActorOf(User));
        }
        catch (ObifinValidationException ex)
        {
            LogHandled("Unmatch", ex);
            TempData["Error"] = ex.Message;
            return Back();
        }
        // Kaldırma kaydedildi: audit istek iptaliyle düşmesin.
        await _audit.LogAsync(AuditEvents.BankMatchUnmatch, AuditTargets.BankTransaction, TransactionId.ToString(), null,
            CancellationToken.None);
        TempData["Success"] = recomputed ? UnmatchedMessage : UnmatchedNotRecomputedMessage;
        return Back();
    }

    /// <summary>İşlemin yapıldığı lisans ve sayfaya döner.</summary>
    private RedirectToPageResult Back() => RedirectToPage(new { licenseId = LicenseId, pageNo = PageNo });

    private RedirectToPageResult BankDisabledResult()
    {
        TempData["Error"] = BankHasher.DisabledMessage;
        return Back();
    }

    /// <summary>Bildirime çevrilen hatanın sunucu izi: işleyici adı + istisna türü. Form değerleri (kullanıcı adı) yazılmaz.</summary>
    private void LogHandled(string handler, Exception ex)
        => _log.LogWarning("Banka eşleştirme admin {Handler} hatayı bildirime çevirdi: {ExceptionType}", handler, ex.GetType().Name);
}
