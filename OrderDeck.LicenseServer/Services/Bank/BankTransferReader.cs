using System.Data.SqlTypes;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.Pagination;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Havale listesi ve sayacı (banka havalesi spec'i 2026-10-10 §6, §2.7, §4.4, §5.2, §12; S3a planı Görev 15, Karar 16-19; S3b planı
/// Görev 15, Karar 2, 18, 19; S3d planı Görev 10, 12): panel ucu (<c>PanelBankTransfersController</c>) ve <c>sales/state</c>'in
/// <c>bank</c> alanı okur. Tek yazımı okuma denetimidir (<see cref="BankDecisionActions.ListViewed"/>); öbür okumalar izlemesizdir,
/// çağıranın bağlamına izlenen satır bırakmaz. <see cref="BankHasher"/> istemez: anahtarsız modülde kapı lisansı <c>stopped</c> sayar
/// (<see cref="BankQuestionGate"/>), sayaç ve Onaylananlar yine döner.
///
/// <para><b>Panel lisansı (S3a Karar 16; S3b Karar 18).</b> Kiracının bağlantılı (<c>ObifinConnection</c>), <c>BankQuestionsSince</c>'i
/// dolu (bayrak bir kez açılmış) ya da banka ödemesi olan (<c>Payment.BankTransactionId</c> dolu: banka satırı, geri alınmışı dahil,
/// ya da "Evet"le onaylanmış dekont; geri alınan dekont hareketten ayrılır, sayılmaz) lisanslarından <c>IssuedAt</c> en eskisi;
/// süre ve iptal süzgeci yok (Onaylananlar her hâlde açık, süresi dolmuş lisansta da geri alma gerekir). Banka ödemesi kolu bir
/// EXISTS'tir (lisansı ödeme sayısınca çoğaltmaz; filtreli indeks <c>(LicenseId, BankTransactionId)</c> karşılar). Tanım tek yerdedir
/// (<see cref="BankLicenses"/>; kontrolcü kararı K-15a): dekont onayının "banka lisansı mı" okuması da onu kullanır, ikisi ayrışamaz.
/// Bağlantısı silinmiş, bayrağı açık lisans kapıda <c>stopped</c>'tır. Böyle lisans yoksa sayaç <c>false</c>/0/boş. <c>sales/state</c>
/// kiracı kuralını değil isteğin kendi lisansını okur (<see cref="LicenseCountAsync"/>): aynı tanımla; bağlantısız, <c>Since</c>'siz
/// ve banka ödemesiz lisansta boş.</para>
///
/// <para><b>Sayaç (§6, Karar 17).</b> Hâl kapıdan (<see cref="BankQuestionGate.ReadAsync"/>). <c>awaiting</c>, <c>unmatched</c> ve
/// <c>stuckCount</c> yalnız <c>enabled</c>'da sayılır (soru listeleri öbür hâllerde boştur). <c>stuckCount</c> =
/// <see cref="BankEvaluationQueue.Pending"/> (taramanın 1b'siyle aynı sorgu; çekimi <see cref="BankMatchSweepJob.FetchGrace"/>'ten
/// eski). <c>lastBankDataAt</c> bağlantının son çekimi ile etkin hesapların banka senkronunun en eskisi; girdilerden biri boşsa
/// boş (veri yok = bayat). <c>feedStale</c> = <c>enabled</c> ∧ (boş ∨ <see cref="BankOptions.StaleFeedAfter"/>'dan eski ∨
/// takılı hareket var): eşik sunucu ayarıdır, istemci sabit yazmaz. <c>revertable</c> Onaylananlar'ın iki kaynağının aynı
/// sorgularıdır (EXISTS), rol penceresiyle, hâlden bağımsız. <c>shippingPending</c> §4.6.3'ün bekleyen adımlarıdır, kargo adımı
/// listesiyle ve kartla tek ifade (<see cref="PaymentShipmentStepRules.Pending"/>; S3d planı Görev 10), üç hâlde de sayılır (kart kill
/// switch'te de görünür).</para>
///
/// <para><b>Liste (§6, Karar 18-19).</b> Soru listeleri (<c>awaiting</c>, <c>unmatched</c>, <c>dismissed</c>) yalnız
/// <c>enabled</c>'da dolar; öbür hâllerde boş sayfa. Onaylananlar (<c>approved</c>) iki kaynaklı, tek imleçlidir (S3b Karar 18):
/// bankadan onaylanan ödemeler (<c>Payment</c>: <c>Approved</c> ∧ <c>BankHuman</c>/<c>BankAuto</c>, harekete bağlı; hareket ve karar
/// satırı sol birleşimle: hareketi silinmişse yalnız ödeme alanları ve "banka hareketi silindi") ve <c>ClosedByReceipt</c> satırları.
/// Onay anı banka ödemesinde <c>ApprovedAt</c>, <c>ClosedByReceipt</c>'te <c>DecidedAt</c> (dekont ya da elle bağın anı, Karar 5); son
/// 30 günde, personelde son 48 saatte (§7; pencere <see cref="ApprovedWindowStart"/>, geri alma ucunun personel penceresiyle tek
/// kural). Sıralar en yenidendir: üç soru listesi (<c>awaiting</c>, <c>unmatched</c>, <c>dismissed</c>) <c>OccurredAt</c> azalan
/// (sahibin kararı 25.12: <c>awaiting</c> ve <c>unmatched</c> önceden artandı, en yeniyi görmek için listenin sonuna inmek
/// gerekiyordu), <c>approved</c> onay anı azalan; eşitlikte hareket Id'si azalan, imleç <see cref="TickCursor"/> (an, hareket Id'si;
/// S3a'nın biçimi; yön imlece yazılmaz: sıra değişikliğinden önce alınmış artan imleç bir kez yanlış sayfa getirir, istemciler
/// satırı Id'yle tekilleştirir ve ilk sayfadan yeniden okur; <c>UpdatedAt</c> saklama işiyle ilerler, sıra anahtarı olamaz).
/// Onaylananlar'ın iki kaynağı ayrı sorgularda sayfa boyu + 1 okunur ve bellekte sağlayıcının Guid sırasıyla birleşir (<see cref="GuidOrder"/>:
/// ilişkiselde SQL Server'ın <c>uniqueidentifier</c> sırası, InMemory'de <see cref="Guid.CompareTo(Guid)"/>): kaynakların kendi sırası
/// ve imleç süzgeci sağlayıcınınkidir, başka sırayla birleşen sayfa sınırında öğe kaybeder ya da yineler. <c>enabled</c> değilken
/// Onaylananlar yalnız ödeme alanlarıyla döner: hareket metni, maskeli IBAN, öneri, nedenler, adaylar ve istekler yoktur (§2.7);
/// Onaylananlar'ın ödeme alanları (aşağıda) döner.</para>
///
/// <para><b>Alanlar (§6, §12).</b> Açıklama maskelenir (<see cref="BankDescriptionMasker.Mask"/>; kayıtta zaten maskelidir, maske
/// idempotenttir), silinmişse boş ve "silindi" işaretli; IBAN yalnız saklı maskesiyle. Gönderen adı, IBAN ve vergi özeti ve RawJson
/// sorguya bile girmez (aday hesabının hareketi dışında: eşleştirici hareketin tamamını okur, tele hiçbiri yazılmaz). Müşteri
/// projeksiyon Id'sinin hex'i, tanıtıcısı ve platformuyla döner; telin <c>username</c> alanı saklanan kullanıcı adını değil
/// gösterilen tanıtıcıyı taşır (<see cref="CustomerHandle.For"/>: YouTube kanal kimliğinde görünen ad, o boşsa ad soyad; öbür her
/// müşteride kullanıcı adının kendisi). Alan iki istemcide de salt gösterimdir, kimlik <c>id</c>'dir. Silinmiş müşterinin tanıtıcısı
/// dönmez. Eşleşmeyenler'de elle
/// eşlenmiş satır (karar anı dolu, dekontu yok; S3b Karar 2) yöneticinin seçtiği müşteriyi (<c>ActualWpfCustomerId</c>) önerinin
/// yanında taşır (<c>manualCustomer</c>; KVKK boşalttıysa boş); öbür satırlarda ve listelerde boş. Onaylananlar'ın ödeme alanları
/// (S3b Karar 18; <c>enabled</c> değilken de): ödemenin onay kaynağı (<c>ClosedByReceipt</c>'te dekontunki), onaylayan (hareketin son
/// karar olayının aktörü, <see cref="BankDecisionActions.DecisionActions"/>: karar dışı olay sayılmaz; Karar 19), ödeme, ödemenin
/// müşterisi (<c>Payment.WpfCustomerId</c>; karar satırının <c>ActualWpfCustomerId</c>'si değil: ondan okumak KVKK'nın boşalttığı bağı
/// geri getirebilirdi), hareketin silindiği, ödemenin en acil kargo adımının hâli ve nedeni
/// (<see cref="PaymentShipmentStepRules.MostUrgent"/>; S3d planı Karar 28: canlı yayının devrini bekleyen adım
/// <c>waiting</c>/<c>sessionlive</c>) ve kart kararının farkı (Karar 21 a: ödeme düzeyinde, yalnız kart kararından, tahsisin emdiği
/// parayı göstermez; <see cref="ShownDifferencesAsync"/>); onaylayan, kargo ve fark sayfa başına üç toplu okumadan
/// (<see cref="ApprovalsAsync"/>). Revizyon yalnız hareketi silinmiş banka ödemesinde boştur.</para>
///
/// <para><b>Nedenler ve dekont (Karar 19, §4.4).</b> Kodlar satırın <c>AskReasons</c>'ından (madde 11 ve "Hayır" onu değiştirir),
/// metin değişkenleri (<c>requested</c>, dekontun müşterisinin tanıtıcısı) ve dekont adayı hareketin son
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
/// <para><b>Arama (sahibin isteği 25.12; <see cref="SearchAsync"/>).</b> Gönderen adı saklanmaz (KVKK; gizlilik metni böyle der):
/// arama listede görünen açıklamada (maskeli, <see cref="BankDescriptionMasker.Mask"/>; silinmiş açıklamada aranmaz) ve havaleye
/// bağlı müşterinin kullanıcı adında, ad soyadında ve görünen adında yapılır (<see cref="BankCustomerSearch.KeysOf"/>, seçicinin
/// kuralı: kanal kimliği parça olarak eşleşmez, adsız kanal kimliğinin yalnız son dört karakteri). Bağlı müşteri soru listelerinde
/// öneri, Eşleşmeyenler'de ek olarak elle eşlenen, Onaylananlar'da yalnız ödemenin müşterisidir (satırda görünen; yanlış çıkmış
/// öneri ve KVKK'nın boşalttığı gerçek müşteri eşleşmez). Önerisiz sorunun canlı adayları aranmaz (her satıra eşleştirici
/// koşardı). Normalleştirme eşleştiricininkidir (<see cref="BankTextNormalizer"/>: Türkçe karakter, büyük/küçük harf ve ayraç
/// farkı yok); sorgunun her parçası havalenin metinlerinden birinde geçmeli; normalleşmiş sorgu
/// <see cref="BankCustomerSearch.MinQueryLength"/> karakterden kısaysa sonuç boş. Sorgunun ilk <see cref="SearchQueryMaxLength"/>
/// karakteri ve ilk <see cref="SearchQueryMaxTokens"/> parçası okunur, fazlası sessizce düşer (400 yok; seçicinin deseni: kısa
/// sorgu da hata değil, boş sonuçtur). Kapsam listeninkidir: soru listeleri yalnız
/// <c>enabled</c>'da (değilken açıklamada da aranmaz, öğeler yalnız ödeme alanlarıyla döner), Onaylananlar rol penceresiyle; hâl
/// kapısı yok. Pencere sayıyla ölçülür (<see cref="SearchWindow"/>): listelerin en yeni havaleleri; iki kaynak (karar satırları,
/// banka ödemeleri) ayrı sorgularda pencere + 1 okunur ve bellekte sağlayıcının Guid sırasıyla birleşir; pencerenin dışında havale
/// kalırsa <c>olderNotSearched</c>. Zaman penceresi maliyeti kiracının hacmine bırakır, 30 günden eski havale hemen hep olduğu için
/// "daha eskilerde aranmadı" da hep görünürdü. Sonuçlar en yeniden (<c>OccurredAt</c> azalan, eşitlikte hareket Id'si azalan),
/// imleç <see cref="TickCursor"/>; öğe havalenin listesindeki öğenin aynısıdır (o listenin kuralıyla okunur), hâli yanında. Sonuç
/// dönerse sayfa başına bir <c>ListViewed</c> (<see cref="SearchReason"/>); sorgu hiçbir olaya ve günlüğe yazılmaz.</para>
///
/// <para><b>Okuma denetimi (Karar 18).</b> Liste en az bir satır döndürünce sayfa başına bir <c>ListViewed</c> olayı: banka lisansı,
/// hareket Id'siz, aktör (<see cref="BankActor"/>), <c>ReasonCode</c> = durum (aramada <see cref="SearchReason"/>), <c>DetailsJson</c>
/// yalnız listelenen hareket Id'leri, <c>RuleVersion</c> kuralınki. Boş sayfa ve sayaç yazmaz (gösterilen kişisel veri yok; sayaç
/// 30 sn'de bir gelir).</para>
/// </summary>
public sealed class BankTransferReader(
    LicenseDbContext db,
    PaymentMatcher matcher,
    BankPaymentTraces traces,
    PaymentExpectationReader expectations,
    IOptions<BankOptions> bank,
    ILogger<BankTransferReader> log)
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

    /// <summary>Kart kararının olayındaki gösterilen farkın anahtarı, tırnaklarıyla (<c>ShipmentDecided</c>'ın Web biçimi): yalnız kart
    /// kararı yazar (seçimsiz kararda anahtar hiç yok), sorgu olayları SQL'de bununla daraltır (<c>LIKE</c>; InMemory'de de çalışır),
    /// değer bellekte ayrıştırılır (<see cref="ShownDifferencesAsync"/>).</summary>
    private const string ShownDifferenceKey = "\"shownDifference\"";

    /// <summary>SQL Server'ın <c>uniqueidentifier</c> sırası (<see cref="SqlGuid"/>; .NET'in <see cref="Guid.CompareTo(Guid)"/>'sundan
    /// farklı: önce son altı bayt).</summary>
    private static readonly IComparer<Guid> SqlGuidOrder =
        Comparer<Guid>.Create((x, y) => new SqlGuid(x).CompareTo(new SqlGuid(y)));

    /// <summary>Onaylananlar'ın rol penceresinin başı (tasarım §6, §7; S3b planı Karar 16, 18): personelde
    /// <see cref="StaffApprovedWindow"/> (48 saat), sahipte <see cref="OwnerApprovedWindow"/> (30 gün) önce. Onay anı (banka ödemesinde
    /// <c>ApprovedAt</c>, <c>ClosedByReceipt</c>'te <c>DecidedAt</c>) bundan eski değilse onay pencerededir (<see cref="InApprovedWindow"/>):
    /// liste ve sayacın <c>revertable</c>'ı bu sınırla sorgular (<c>an &gt;= başı</c>), geri alma ucunun personel penceresi
    /// (<c>BankPaymentDecisionService</c>, 403 <c>revert-window</c>) aynı kuralı okur. Ayrı hesaplansalar personelde düğme görünür ama uç
    /// 403 verirdi.</summary>
    public static DateTimeOffset ApprovedWindowStart(bool staff, DateTimeOffset now) =>
        now - (staff ? StaffApprovedWindow : OwnerApprovedWindow);

    /// <summary>Onay anı rol penceresinde mi (<see cref="ApprovedWindowStart"/>, sınır dahil; listenin ve sayacın sorgusundaki
    /// yüklemle aynı). Anı bilinmeyen onay pencerede değildir (temkinli: liste onu göstermez, personel onu geri alamaz).</summary>
    public static bool InApprovedWindow(DateTimeOffset? approvedAt, bool staff, DateTimeOffset now) =>
        approvedAt is { } at && at >= ApprovedWindowStart(staff, now);

    /// <summary>Kiracının panel lisansı (sınıf özeti, "Panel lisansı"); yoksa null.</summary>
    public Task<Guid?> BankLicenseAsync(Guid tenant, CancellationToken ct) =>
        BankLicenses(db).AsNoTracking()
            .Where(l => l.CustomerId == tenant)
            .OrderBy(l => l.IssuedAt).ThenBy(l => l.Id)
            .Select(l => (Guid?)l.Id)
            .FirstOrDefaultAsync(ct);

    /// <summary><c>sales/state</c>'in sayacı: lisansın kendi sayacı, sahip penceresiyle; banka lisansı değilse (bağlantısız,
    /// <c>Since</c>'siz ve banka ödemesiz) null (sınıf özeti, "Panel lisansı").</summary>
    public async Task<BankCountDto?> LicenseCountAsync(Guid licenseId, DateTimeOffset now, CancellationToken ct) =>
        await BankLicenses(db).AsNoTracking().AnyAsync(l => l.Id == licenseId, ct)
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
        var awaiting = enabled ? await Decided(license, PaymentMatchDecision.Awaiting).CountAsync(ct) : 0;
        var unmatched = enabled ? await Decided(license, PaymentMatchDecision.Unmatched).CountAsync(ct) : 0;
        var stuck = enabled
            ? await BankEvaluationQueue.Pending(db, options, now).CountAsync(t => t.LicenseId == license, ct)
            : 0;
        // Onaylananlar'ın iki kaynağı, listenin sorgularıyla ve rol penceresiyle (Karar 18): önce bugünkü kapanış sorgusu.
        var since = ApprovedWindowStart(staff, now);
        var revertable = await ApprovedClosures(license, since).AnyAsync(ct) || await ApprovedPayments(license, since).AnyAsync(ct);
        var lastBankDataAt = await LastBankDataAtAsync(license, ct);
        // Bekleyen adım listeyle ve kartla tek ifadedir (S3d planı Görev 10, Karar 22).
        var shippingPending = await db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.LicenseId == license)
            .CountAsync(PaymentShipmentStepRules.Pending, ct);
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
        var approvals = state == ApprovedState ? await ApprovalsAsync(licenseId, rows, ct) : null;
        var items = enabled
            ? await DetailedAsync(licenseId, state, rows, approvals, now, ct)
            : await PaymentFieldsOnlyAsync(licenseId, rows, approvals ?? Approvals.None, ct);
        if (items.Count > 0) await AuditAsync(licenseId, state, items, actor, now, ct);
        return new BankTransferPage(items,
            hasMore ? TickCursor.Encode(state == ApprovedState ? rows[^1].DecidedAt!.Value : rows[^1].OccurredAt, rows[^1].TxId)
                : null);
    }

    /// <summary>Aramanın taradığı pencere (sınıf özeti, "Arama"): lisansın listelerdeki en yeni havaleleri, en çok bu kadar. Tipik
    /// hacimde (ayda birkaç yüz havale) 180 günlük saklamanın tamamını, tepe hacimde ~20 günü kapsar. Ölçüm (25.12, yerel SQL Server,
    /// pencereden bir fazla satır ve 600 müşteri; <c>PanelBankTransfersRelationalTests</c>): yalnız pencere medyan 88 ms (1000'lik
    /// pencerede 73 ms), 20 sonuçlu arama 184 ms; aynı veride Onay bekleyen'in ilk sayfası 256 ms.</summary>
    public const int SearchWindow = 2000;

    /// <summary>Aramanın okuma denetimindeki nedeni (<c>ListViewed</c>'in <c>ReasonCode</c>'u; listede durumdur).</summary>
    public const string SearchReason = "search";

    /// <summary>Aramanın okuduğu en uzun sorgu, kenar boşlukları atıldıktan sonra karakterle (sınıf özeti, "Arama"): fazlası
    /// kırpılır, 400 dönmez (<see cref="SearchQuery"/>).</summary>
    public const int SearchQueryMaxLength = 100;

    /// <summary>Aramanın en çok parçası (sınıf özeti, "Arama"): fazlası aranmaz (<see cref="SearchQuery"/>).</summary>
    public const int SearchQueryMaxTokens = 10;

    /// <summary>Havale araması (sınıf özeti, "Arama"): bir sonuç sayfası, en yeniden; sonuç dönerse okuma denetimini yazar. Sorgu ne
    /// olaya ne günlüğe yazılır.</summary>
    /// <param name="licenseId">Banka lisansı (<see cref="BankLicenseAsync"/>).</param>
    /// <param name="q">Aranan metin; ilk <see cref="SearchQueryMaxLength"/> karakteri ve ilk <see cref="SearchQueryMaxTokens"/>
    /// parçası okunur (<see cref="SearchQuery"/>); normalleşince <see cref="BankCustomerSearch.MinQueryLength"/> karakterden kısaysa
    /// sonuç boş, olay yazılmaz.</param>
    /// <param name="cursor">Önceki sonuç sayfasının imleci; boş ya da çözülemiyorsa baştan.</param>
    /// <param name="take">Sayfa boyu, en az 1 (uç kırpar).</param>
    /// <param name="actor">Çağıran: okuma denetiminin aktörü; personelde Onaylananlar penceresi 48 saat.</param>
    /// <param name="ct">İptal.</param>
    /// <param name="window">Taranan en yeni havale sayısı, en az 1 (<see cref="SearchWindow"/>; testler küçültür).</param>
    public async Task<BankTransferSearchResult> SearchAsync(Guid licenseId, string? q, string? cursor, int take, BankActor actor,
        CancellationToken ct, int window = SearchWindow)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(window, 1);
        var query = SearchQuery(q);
        if (query.Joined.Length < BankCustomerSearch.MinQueryLength) return BankTransferSearchResult.Empty;

        var now = DateTimeOffset.UtcNow;
        var enabled = (await BankQuestionGate.ReadAsync(db, licenseId, bank.Value, ct)).State == BankQuestionState.Enabled;
        var since = ApprovedWindowStart(actor.Kind == BankDecisionActorKind.Staff, now);
        var (rows, full) = await SearchWindowAsync(licenseId, enabled, since, window, ct);
        var keys = await SearchKeysAsync(licenseId, rows.SelectMany(LinkedCustomers), ct);
        var order = GuidOrder();
        var hasCursor = TryReadCursor(cursor, out var at, out var after);
        var page = rows
            .Where(r => !hasCursor || r.Row.OccurredAt < at || (r.Row.OccurredAt == at && order.Compare(r.Row.TxId, after) < 0))
            .Where(r => SearchMatches(r, query, enabled, keys))
            .Take(take + 1)
            .ToList();
        var hasMore = page.Count > take;
        if (hasMore) page.RemoveAt(page.Count - 1);

        var hits = await SearchHitsAsync(licenseId, page, enabled, now, ct);
        if (hits.Count > 0) await AuditAsync(licenseId, SearchReason, hits.Select(h => h.Transfer).ToList(), actor, now, ct);
        return new BankTransferSearchResult(hits,
            hasMore ? TickCursor.Encode(page[^1].Row.OccurredAt, page[^1].Row.TxId) : null, full);
    }

    /// <summary>Aramanın sorgusu (sınıf özeti, "Arama"): kenar boşlukları atılmış metnin ilk <see cref="SearchQueryMaxLength"/>
    /// karakteri normalleşir (<see cref="BankTextNormalizer"/>), ilk <see cref="SearchQueryMaxTokens"/> parçası aranır. Fazlası
    /// sessizce düşer, 400 dönmez: seçicinin ve listenin deseni (kısa sorguda boş sonuç, <c>take</c> kırpılır, çözülemeyen imleç
    /// baştan başlar). Düşen parça koşul azaltır: sonuç daralmaz, genişler. Sınır istek başına işi sabit tutar: her parça penceredeki
    /// her havalenin metinlerinde aranır. Kırpılan kısım da hiçbir yere yazılmaz.</summary>
    private static TokenizedText SearchQuery(string? q)
    {
        var text = q?.Trim();
        if (text is { Length: > SearchQueryMaxLength }) text = text[..SearchQueryMaxLength];
        var tokens = BankTextNormalizer.Tokenize(text).Tokens.Take(SearchQueryMaxTokens).ToArray();
        return new TokenizedText(tokens, string.Concat(tokens));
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

    /// <summary>
    /// Banka lisansları (sınıf özeti, "Panel lisansı"; S3a Karar 16, S3b Karar 18; kontrolcü kararı K-15a: tek tanım): bağlantılı,
    /// <c>Since</c>'i dolu ya da banka ödemesi olan (<c>Payment.BankTransactionId</c> dolu; EXISTS, filtreli indeks
    /// <c>(LicenseId, BankTransactionId)</c> karşılar); süre ve iptal süzgeci yok. Panelin ve <c>sales/state</c>'in lisansı ile dekont
    /// onayının "banka lisansı mı" okuması (<c>BankPaymentDecisionService.ApproveReceiptAsync</c>) bunu kullanır: ayrı tanımlarda
    /// banka ödemesi olan ama <c>Since</c>'i ve bağlantısı olmayan lisansta dekont onayı Aynı/Ayrı aramasını atlar, para iki kez
    /// onaylanabilirdi. Birleştirilebilir sorgudur ve izleme işleci taşımaz: dekont onayı onu izlenen sorgusunun içinde alt sorgu olarak
    /// okur (alt sorgudaki <c>AsNoTracking</c> bütün sorguyu izlemesiz yapar, dekontun <c>Status</c> jetonu kaybolurdu); çağıran
    /// gerekirse dış sorguda izlemeyi kapatır.
    /// </summary>
    public static IQueryable<License> BankLicenses(LicenseDbContext db) =>
        db.Licenses.Where(l => l.BankQuestionsSince != null
                               || db.ObifinConnections.Any(c => c.LicenseId == l.Id)
                               || db.Payments.Any(p => p.LicenseId == l.Id && p.BankTransactionId != null));

    /// <summary>Soru listesinin (ve sayacın) satırları: lisansta verilen kararda.</summary>
    private IQueryable<PaymentMatch> Decided(Guid license, PaymentMatchDecision decision) =>
        db.PaymentMatches.AsNoTracking().Where(m => m.LicenseId == license && m.Decision == decision);

    /// <summary>Onaylananlar'ın dekonta bağlı kaynağı (sınıf özeti, "Liste"; S3a Karar 19): <c>ClosedByReceipt</c>, karar anı
    /// <paramref name="since"/>'ten (<see cref="ApprovedWindowStart"/>) eski değil. <c>revertable</c> da bunu sorar.</summary>
    private IQueryable<PaymentMatch> ApprovedClosures(Guid license, DateTimeOffset since) =>
        db.PaymentMatches.AsNoTracking()
            .Where(m => m.LicenseId == license && m.Decision == PaymentMatchDecision.ClosedByReceipt && m.DecidedAt >= since);

    /// <summary>Onaylananlar'ın banka ödemesi kaynağı (sınıf özeti, "Liste"; S3b Karar 18): onaylı, banka kaynaklı (<c>BankHuman</c>,
    /// <c>BankAuto</c>: banka satırı ya da "Evet"le onaylanan dekont), harekete bağlı (hareket silinmiş olabilir: FK yok, §13), onay
    /// anı <paramref name="since"/>'ten (<see cref="ApprovedWindowStart"/>) eski değil. <c>BankTransactionId</c> yüklemi filtreli indeksi
    /// <c>(LicenseId, BankTransactionId)</c> kullandırır. <c>revertable</c> da bunu sorar.</summary>
    private IQueryable<Payment> ApprovedPayments(Guid license, DateTimeOffset since) =>
        db.Payments.AsNoTracking()
            .Where(p => p.LicenseId == license && p.BankTransactionId != null && p.Status == PaymentStatus.Approved
                        && (p.ApprovalSource == PaymentApprovalSource.BankHuman
                            || p.ApprovalSource == PaymentApprovalSource.BankAuto)
                        && p.ApprovedAt >= since);

    /// <summary>Sağlayıcının Guid sırası (sınıf özeti, "Liste"; S3b Karar 18): ilişkiselde SQL Server'ın <c>uniqueidentifier</c> sırası
    /// (<see cref="SqlGuidOrder"/>), InMemory'de <see cref="Guid.CompareTo(Guid)"/>. Onaylananlar'ın iki kaynağının bellekteki
    /// birleşimi bunu kullanır: kaynakların sırası ve imleç süzgeci veritabanınındır.</summary>
    private IComparer<Guid> GuidOrder() => db.Database.IsRelational() ? SqlGuidOrder : Comparer<Guid>.Default;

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

    /// <summary>İmleç (<see cref="TickCursor"/>: an, hareket Id'si); çözülemezse false, liste ve arama baştan başlar. Anı
    /// <see cref="DateTimeOffset"/> aralığı dışındaki imleç (ör. "-1|…") de çözülemeyen sayılır: <see cref="TickCursor.TryDecode"/>
    /// yalnız biçime bakar, an kurulamazdı (500).</summary>
    private static bool TryReadCursor(string? cursor, out DateTimeOffset at, out Guid after)
    {
        var readable = TickCursor.TryDecode(cursor, out var ticks, out after)
                       && ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks;
        at = readable ? new DateTimeOffset(ticks, TimeSpan.Zero) : default;
        return readable;
    }

    /// <summary>Sayfanın satırları, sıra ve imleçle (sınıf özeti, "Liste"); hareketin yalnız gösterilen sütunları okunur.
    /// Onaylananlar iki kaynaklıdır (<see cref="ApprovedPageAsync"/>).</summary>
    private async Task<List<PageRow>> PageAsync(Guid license, string state, string? cursor, int take, bool staff,
        DateTimeOffset now, CancellationToken ct)
    {
        var hasCursor = TryReadCursor(cursor, out var at, out var after);
        if (state == ApprovedState)
            return await ApprovedPageAsync(license, hasCursor, at, after, take, ApprovedWindowStart(staff, now), ct);

        var decision = state switch
        {
            AwaitingState => PaymentMatchDecision.Awaiting,
            UnmatchedState => PaymentMatchDecision.Unmatched,
            DismissedState => PaymentMatchDecision.Dismissed,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
        };
        var joined = from m in Decided(license, decision)
                     join t in db.BankTransactions.AsNoTracking() on m.BankTransactionId equals t.Id
                     where t.LicenseId == license
                     select new { Match = m, Tx = t };
        // Üç soru listesi de en yeniden (sınıf özeti, "Liste"; sahibin kararı 25.12): sıralayan ve süzen aynı sorgudur.
        var ordered = (hasCursor
                ? joined.Where(x => x.Tx.OccurredAt < at
                                    || (x.Tx.OccurredAt == at && x.Match.BankTransactionId.CompareTo(after) < 0))
                : joined)
            .OrderByDescending(x => x.Tx.OccurredAt).ThenByDescending(x => x.Match.BankTransactionId);
        return await ordered
            .Take(take)
            .Select(x => new PageRow(x.Match.BankTransactionId, x.Match.DecisionRevision, x.Match.Decision,
                x.Match.ProposedWpfCustomerId, x.Match.ActualWpfCustomerId, x.Match.Layer, x.Match.AskReasons,
                x.Match.DismissReason, x.Match.DecidedAt, x.Tx.Amount, x.Tx.OccurredAt, x.Tx.CounterpartyIbanMasked,
                x.Tx.Description, x.Tx.DescriptionPurgedAt, x.Match.PaymentId, null, null, false))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Onaylananlar'ın sayfası (sınıf özeti, "Liste"; S3b Karar 18): iki kaynak ayrı sorgularda, onay anı azalan ve hareket Id'si
    /// azalan sırada, imleç süzgeciyle, en çok <paramref name="take"/> (çağıranın sayfa boyu + 1) satır; bellekte sağlayıcının Guid
    /// sırasıyla (<see cref="GuidOrder"/>) birleşir ve kırpılır. Banka ödemesinde hareket ve karar satırı sol birleşimle okunur (ikisi de
    /// hareket başına tek: satır çoğalmaz; aynı hareketin geri alınmış eski banka satırı onaylı olmadığı için kaynağa girmez): hareket
    /// yoksa tutar ve an ödemeden, maske ve açıklama boş, "silindi" işaretli; karar satırı yoksa revizyon ve öneri boş. Dekonta bağlı
    /// kapanışta dekont sol birleşimle (kaynak ve müşteri onun; S3a'nın ödemesiz satırında boş). Satırın onay anı
    /// <see cref="PageRow.DecidedAt"/>'tedir.
    /// </summary>
    private async Task<List<PageRow>> ApprovedPageAsync(Guid license, bool hasCursor, DateTimeOffset at, Guid after, int take,
        DateTimeOffset since, CancellationToken ct)
    {
        var payments = ApprovedPayments(license, since);
        if (hasCursor)
            payments = payments.Where(p => p.ApprovedAt < at
                                           || (p.ApprovedAt == at && p.BankTransactionId!.Value.CompareTo(after) < 0));
        var fromPayments = await ApprovedPaymentRows(payments, byOccurredAt: false)
            .Take(take)
            .ToListAsync(ct);

        var closures = ApprovedClosures(license, since);
        if (hasCursor)
            closures = closures.Where(m => m.DecidedAt < at || (m.DecidedAt == at && m.BankTransactionId.CompareTo(after) < 0));
        var fromClosures = await (
                from m in closures
                join t in db.BankTransactions.AsNoTracking() on m.BankTransactionId equals t.Id
                where t.LicenseId == license
                join p in db.Payments.AsNoTracking() on m.PaymentId equals (Guid?)p.Id into receipts
                from p in receipts.DefaultIfEmpty()
                orderby m.DecidedAt descending, m.BankTransactionId descending
                select new PageRow(m.BankTransactionId, m.DecisionRevision, m.Decision, m.ProposedWpfCustomerId,
                    m.ActualWpfCustomerId, m.Layer, m.AskReasons, m.DismissReason, m.DecidedAt, t.Amount, t.OccurredAt,
                    t.CounterpartyIbanMasked, t.Description, t.DescriptionPurgedAt, m.PaymentId,
                    p == null ? null : p.ApprovalSource,
                    p == null ? null : p.WpfCustomerId,
                    false))
            .Take(take)
            .ToListAsync(ct);

        return fromPayments.Concat(fromClosures)
            .OrderByDescending(r => r.DecidedAt!.Value)
            .ThenByDescending(r => r.TxId, GuidOrder())
            .Take(take)
            .ToList();
    }

    /// <summary>Onaylananlar'ın banka ödemesi kaynağının satırları (<see cref="ApprovedPageAsync"/>; arama da okur): hareket ve karar
    /// satırı sol birleşimle (ikisi de hareket başına tek: satır çoğalmaz); hareket yoksa tutar ve an ödemeden, maske ve açıklama boş,
    /// "silindi" işaretli; karar satırı yoksa revizyon ve öneri boş. Satırın onay anı <see cref="PageRow.DecidedAt"/>'te
    /// (<c>ApprovedAt</c>). Sıra: listede onay anı, aramada işlem anı (hareket yoksa ödeme anı) azalan; eşitlikte hareket Id'si
    /// azalan.</summary>
    private IQueryable<PageRow> ApprovedPaymentRows(IQueryable<Payment> payments, bool byOccurredAt)
    {
        var joined = from p in payments
                     join t in db.BankTransactions.AsNoTracking() on p.BankTransactionId equals (Guid?)t.Id into txs
                     from t in txs.DefaultIfEmpty()
                     join m in db.PaymentMatches.AsNoTracking() on p.BankTransactionId equals (Guid?)m.BankTransactionId into rows
                     from m in rows.DefaultIfEmpty()
                     select new { Payment = p, Tx = t, Match = m };
        var ordered = byOccurredAt
            ? joined.OrderByDescending(x => x.Tx == null ? x.Payment.PaidAt : x.Tx.OccurredAt)
                .ThenByDescending(x => x.Payment.BankTransactionId)
            : joined.OrderByDescending(x => x.Payment.ApprovedAt).ThenByDescending(x => x.Payment.BankTransactionId);
        return ordered.Select(x => new PageRow(
            x.Payment.BankTransactionId!.Value,
            x.Match == null ? (int?)null : x.Match.DecisionRevision,
            x.Match == null ? (PaymentMatchDecision?)null : x.Match.Decision,
            x.Match == null ? null : x.Match.ProposedWpfCustomerId,
            x.Match == null ? null : x.Match.ActualWpfCustomerId,
            x.Match == null ? PaymentMatchLayer.None : x.Match.Layer,
            x.Match == null ? null : x.Match.AskReasons,
            x.Match == null ? null : x.Match.DismissReason,
            x.Payment.ApprovedAt,
            x.Tx == null ? x.Payment.Amount : x.Tx.Amount,
            x.Tx == null ? x.Payment.PaidAt : x.Tx.OccurredAt,
            x.Tx == null ? null : x.Tx.CounterpartyIbanMasked,
            x.Tx == null ? null : x.Tx.Description,
            x.Tx == null ? null : x.Tx.DescriptionPurgedAt,
            x.Payment.Id,
            x.Payment.ApprovalSource,
            x.Payment.WpfCustomerId,
            x.Tx == null));
    }

    /// <summary>
    /// Aramanın penceresi (sınıf özeti, "Arama"): lisansın listelerdeki havaleleri, en yeniden (<c>OccurredAt</c> azalan, eşitlikte
    /// hareket Id'si sağlayıcının Guid sırasıyla azalan), en çok <paramref name="window"/> satır, listenin satırlarıyla ve hâlleriyle.
    /// İki kaynak ayrı sorgularda pencere + 1 okunur: karar satırları (<c>enabled</c>'da üç soru listesi, her hâlde rol penceresindeki
    /// <c>ClosedByReceipt</c>; dekont sol birleşimle, yalnız kapanışta: onay kaynağı ve ödemenin müşterisi) ve rol penceresindeki banka
    /// ödemeleri (<see cref="ApprovedPaymentRows"/>); bellekte birleşir, kesilir. <c>Full</c>: pencerenin dışında havale kaldı. Hareketin
    /// yalnız gösterilen sütunları okunur (gönderen adı, özetler ve RawJson sorguya girmez).
    /// </summary>
    private async Task<(List<SearchRow> Rows, bool Full)> SearchWindowAsync(Guid license, bool enabled, DateTimeOffset since,
        int window, CancellationToken ct)
    {
        var decided = enabled
            ? db.PaymentMatches.AsNoTracking().Where(m => m.LicenseId == license
                && (m.Decision == PaymentMatchDecision.Awaiting || m.Decision == PaymentMatchDecision.Unmatched
                    || m.Decision == PaymentMatchDecision.Dismissed
                    || (m.Decision == PaymentMatchDecision.ClosedByReceipt && m.DecidedAt >= since)))
            : ApprovedClosures(license, since);
        var fromMatches = await (
                from m in decided
                join t in db.BankTransactions.AsNoTracking() on m.BankTransactionId equals t.Id
                where t.LicenseId == license
                join p in db.Payments.AsNoTracking() on m.PaymentId equals (Guid?)p.Id into receipts
                from p in receipts.DefaultIfEmpty()
                orderby t.OccurredAt descending, m.BankTransactionId descending
                select new PageRow(m.BankTransactionId, m.DecisionRevision, m.Decision, m.ProposedWpfCustomerId,
                    m.ActualWpfCustomerId, m.Layer, m.AskReasons, m.DismissReason, m.DecidedAt, t.Amount, t.OccurredAt,
                    t.CounterpartyIbanMasked, t.Description, t.DescriptionPurgedAt, m.PaymentId,
                    p == null ? null : p.ApprovalSource,
                    p == null ? null : p.WpfCustomerId,
                    false))
            .Take(window + 1)
            .ToListAsync(ct);
        var fromPayments = await ApprovedPaymentRows(ApprovedPayments(license, since), byOccurredAt: true)
            .Take(window + 1)
            .ToListAsync(ct);

        var merged = fromMatches
            .Select(row => row.Decision == PaymentMatchDecision.ClosedByReceipt
                ? new SearchRow(ApprovedState, row)
                // Soru listesinin satırı listedekinin aynısı (PageAsync): dekontun onay kaynağı ve müşterisi yok.
                : new SearchRow(QuestionState(row.Decision), row with { ApprovalSource = null, CustomerId = null }))
            .Concat(fromPayments.Select(row => new SearchRow(ApprovedState, row)))
            .DistinctBy(r => r.Row.TxId)
            .OrderByDescending(r => r.Row.OccurredAt)
            .ThenByDescending(r => r.Row.TxId, GuidOrder())
            .ToList();
        return (merged.Take(window).ToList(), merged.Count > window);
    }

    /// <summary>Soru listesinin durumu, satırın kararından.</summary>
    private static string QuestionState(PaymentMatchDecision? decision) => decision switch
    {
        PaymentMatchDecision.Awaiting => AwaitingState,
        PaymentMatchDecision.Unmatched => UnmatchedState,
        PaymentMatchDecision.Dismissed => DismissedState,
        _ => throw new ArgumentOutOfRangeException(nameof(decision), decision, null),
    };

    /// <summary>Aramada havaleye bağlı müşteriler (sınıf özeti, "Arama"): soru listelerinde öneri, Eşleşmeyenler'de ek olarak elle
    /// eşlenen (<see cref="ManualCustomerOf"/>); Onaylananlar'da yalnız ödemenin müşterisi (karar satırının gerçek müşterisi değil:
    /// KVKK'nın boşalttığı bağı geri getirebilirdi; öneri değil: yanlış çıkmış olabilir, satırda görünen ödeyendir).</summary>
    private static IEnumerable<Guid> LinkedCustomers(SearchRow row)
    {
        if (row.State == ApprovedState)
        {
            if (row.Row.CustomerId is { } payer) yield return payer;
            yield break;
        }

        if (row.Row.ProposedWpfCustomerId is { } proposal) yield return proposal;
        if (ManualCustomerOf(row.State, row.Row) is { } manual) yield return manual;
    }

    /// <summary>Bağlı müşterilerin arama anahtarları (<see cref="BankCustomerSearch.KeysOf"/>), tek sorguyla: lisansın silinmemiş asıl
    /// kayıtları (birleşmiş kopya sorgu süzgeciyle dışarıda); bulunmayan müşteri eşleşmez. Id listesi tek JSON parametresidir
    /// (<c>EF.Parameter</c>; SQL Server'da <c>OPENJSON</c>): EF Core 10'un varsayılanı her Id'yi ayrı parametre yapar, dolu pencerenin
    /// müşterileri SQL Server'ın 2100 parametre sınırını aşabilirdi.</summary>
    private async Task<Dictionary<Guid, CustomerSearchKeys>> SearchKeysAsync(Guid license, IEnumerable<Guid> ids,
        CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        if (wanted.Count == 0) return new Dictionary<Guid, CustomerSearchKeys>();
        var found = await db.WpfCustomerProjections.AsNoTracking()
            .Where(c => c.LicenseId == license && c.PurgedAt == null && EF.Parameter(wanted).Contains(c.Id))
            .Select(c => new { c.Id, c.Platform, c.Username, c.DisplayName, c.FullName })
            .ToListAsync(ct);
        return found.ToDictionary(c => c.Id, c => BankCustomerSearch.KeysOf(c.Platform, c.Username, c.DisplayName, c.FullName));
    }

    /// <summary>Satır aramayla eşleşiyor mu (sınıf özeti, "Arama"): sorgunun her parçası havalenin metinlerinden birinde (Ordinal)
    /// geçmeli: listede görünen açıklama (yalnız <c>enabled</c>'da, silinmemişse; maskeli) ya da bağlı müşterilerin anahtarları.</summary>
    private static bool SearchMatches(SearchRow row, TokenizedText query, bool enabled,
        IReadOnlyDictionary<Guid, CustomerSearchKeys> keys)
    {
        var description = enabled && row.Row.DescriptionPurgedAt is null && row.Row.Description is { } text
            ? BankTextNormalizer.Tokenize(BankDescriptionMasker.Mask(text)).Joined
            : "";
        var customers = LinkedCustomers(row).Select(id => keys.GetValueOrDefault(id)).OfType<CustomerSearchKeys>().ToList();
        return query.Tokens.All(token =>
            description.Contains(token, StringComparison.Ordinal) || customers.Any(c => c.Contains(token)));
    }

    /// <summary>Arama sayfasının öğeleri (sınıf özeti, "Arama"): her hâlin satırları o listenin kuralıyla (<see cref="DetailedAsync"/>,
    /// Onaylananlar'da <see cref="ApprovalsAsync"/> ile; <c>enabled</c> değilken yalnız ödeme alanları,
    /// <see cref="PaymentFieldsOnlyAsync"/>), sayfanın sırasıyla.</summary>
    private async Task<List<BankTransferSearchHit>> SearchHitsAsync(Guid license, IReadOnlyList<SearchRow> page, bool enabled,
        DateTimeOffset now, CancellationToken ct)
    {
        var items = new Dictionary<Guid, BankTransferItem>();
        foreach (var group in page.GroupBy(r => r.State))
        {
            var rows = group.Select(r => r.Row).ToList();
            var approvals = group.Key == ApprovedState ? await ApprovalsAsync(license, rows, ct) : null;
            var built = enabled
                ? await DetailedAsync(license, group.Key, rows, approvals, now, ct)
                : await PaymentFieldsOnlyAsync(license, rows, approvals ?? Approvals.None, ct);
            foreach (var item in built) items[item.Id] = item;
        }
        return page.Select(r => new BankTransferSearchHit(r.State, items[r.Row.TxId])).ToList();
    }

    /// <summary>
    /// Onaylananlar'ın sayfa başına okunan ekleri (sınıf özeti, "Alanlar"; S3b Karar 18, 19; S3d planı Görev 12, Karar 21 a, 28), üç
    /// toplu okumayla (satır başına sorgu yok): onaylayan = hareketin son karar olayının
    /// (<see cref="BankDecisionActions.DecisionActions"/>; an, eşitlikte Id) aktörü, <c>TxId</c>'li karar dışı olay sayılmaz (hareket
    /// silinse de olaylar kalır: FK yok); kargo = ödemenin
    /// adımlarının en acili (<see cref="PaymentShipmentStepRules.MostUrgent"/>: karar bekleyen &gt; <c>ModeOff</c>/<c>RetryExhausted</c>
    /// &gt; <c>SessionLive</c> &gt; <c>Waiting</c> &gt; <c>Reverting</c> &gt; <c>Bound</c> &gt; <c>Closed</c>), hâli ve nedeni aynı
    /// adımdan; fark = kart kararının farkı (<see cref="ShownDifferencesAsync"/>), ödemenin seçimli nedenle karar bekleyen adımı
    /// (<see cref="PaymentShipmentStepRules.IsSelective"/>) varken boş. İzlemez.
    /// </summary>
    private async Task<Approvals> ApprovalsAsync(Guid license, IReadOnlyList<PageRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return Approvals.None;
        var txIds = rows.Select(r => r.TxId).ToList();
        var actions = BankDecisionActions.DecisionActions.ToArray();
        var events = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == license && e.TxId != null && txIds.Contains(e.TxId.Value) && actions.Contains(e.Action))
            .Select(e => new { TxId = e.TxId!.Value, e.CreatedAt, e.Id, e.ActorKind })
            .ToListAsync(ct);
        var approvedBy = events
            .GroupBy(e => e.TxId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).First().ActorKind);

        var shipment = new Dictionary<Guid, ShipmentSummary>();
        var paymentIds = rows.Select(r => r.PaymentId).OfType<Guid>().Distinct().ToList();
        if (paymentIds.Count > 0)
        {
            var steps = (await db.PaymentShipmentSteps.AsNoTracking()
                    .Where(s => s.LicenseId == license && paymentIds.Contains(s.PaymentId))
                    .Select(s => new { s.Id, s.PaymentId, s.State, s.Reason, s.CreatedAt })
                    .ToListAsync(ct))
                .Select(s => new PaymentShipmentStep
                {
                    Id = s.Id, PaymentId = s.PaymentId, LicenseId = license, State = s.State, Reason = s.Reason, CreatedAt = s.CreatedAt,
                })
                .ToList();
            var differences = await ShownDifferencesAsync(license, steps, ct);
            foreach (var payment in steps.GroupBy(s => s.PaymentId))
            {
                var urgent = PaymentShipmentStepRules.MostUrgent(payment)!;
                // Seçimli nedenle karar bekleyen kart (IG ve TT kartı ayrı kararlanır) varken fark gösterilmez (Karar 21 a).
                var asking = payment.Any(s => PaymentShipmentStepRules.IsSelective(s.State, s.Reason));
                shipment[payment.Key] = new ShipmentSummary(urgent.State, urgent.Reason,
                    !asking && differences.TryGetValue(payment.Key, out var shown) ? shown : null);
            }
        }
        return new Approvals(approvedBy, shipment);
    }

    /// <summary>
    /// Ödemelerin kart kararı farkı (tasarım §6 "kart kararının farkı", §18.10; S3d planı Görev 12, Karar 21 a), tek toplu okumayla:
    /// ödemenin canlı (<c>Reverting</c>/<c>Closed</c> olmayan) adımlarının <c>shownDifference</c> taşıyan (kart kararı) en yeni (an,
    /// eşitlikte Id) <c>ShipmentDecided</c> olayının <c>shownDifference</c>'ı. Değer <c>decide</c>'ın kararın anında yazdığı ödeme
    /// düzeyindeki farktır (ödeme − bu ödemenin geri alınmamış tahsisleri − canlı adımların kart seçimlerinin tahsis kayıtlarında olmayan
    /// borcu; <c>ShippingStepDecisionService</c>): burada yeniden hesaplanmaz. Seçimsiz kararın (eşik, <c>Shortage</c>, alıcı öder) olayı
    /// <c>shownDifference</c> yazmaz, sorguya girmez (<c>DetailsJson</c> üzerinde <c>LIKE</c>; JSON bellekte ayrıştırılır, SQL'de
    /// <c>JSON_VALUE</c> yok): kart kararından sonraki seçimsiz karar farkı değiştirmez. Ham fark (<c>difference</c>; <c>Confirmed</c>
    /// olayınınki de) okunmaz: tahsisin emdiği parayı istek satırının eksi kalanından sonra ikinci kez gösterirdi (tek sinyal). Geri alınıp
    /// yeniden onaylanan dekontun eski (geri alınmış ya da kapanmış) adımlarının kararı sayılmaz: farkı geri alınmış tahsislere göredir.
    /// 0 olan fark sözlüğe girmez (gösterilmez). Ayrıntısı okunamayan olay yok sayılır, <c>Error</c> günlüğüne yalnız ödeme ve olay Id'si
    /// yazılır, sayfa düşmez (<see cref="PaymentShipmentSteps.ShippingRecordsAsync"/>'in kuralı). İzlemez.
    /// </summary>
    /// <param name="license">Banka lisansı.</param>
    /// <param name="steps">Sayfanın ödemelerinin bütün adımları (Id, ödeme ve hâl).</param>
    /// <param name="ct">İptal.</param>
    /// <returns>Ödeme → gösterilecek fark (0 değil); kart kararı olmayan ödeme sözlükte yok.</returns>
    private async Task<IReadOnlyDictionary<Guid, decimal>> ShownDifferencesAsync(Guid license,
        IReadOnlyList<PaymentShipmentStep> steps, CancellationToken ct)
    {
        var shown = new Dictionary<Guid, decimal>();
        var live = steps
            .Where(s => s.State is not (PaymentShipmentStepState.Reverting or PaymentShipmentStepState.Closed))
            .Select(s => s.Id)
            .ToHashSet();
        if (live.Count == 0) return shown;
        var paymentIds = steps.Select(s => s.PaymentId).Distinct().ToList();
        var decided = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == license && e.PaymentId != null && paymentIds.Contains(e.PaymentId.Value)
                        && e.Action == BankDecisionActions.ShipmentDecided
                        && e.DetailsJson != null && e.DetailsJson.Contains(ShownDifferenceKey))
            .Select(e => new { e.Id, PaymentId = e.PaymentId!.Value, e.StepId, e.CreatedAt, e.DetailsJson })
            .ToListAsync(ct);
        foreach (var payment in decided.Where(e => e.StepId is { } step && live.Contains(step)).GroupBy(e => e.PaymentId))
            foreach (var card in payment.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id))
            {
                decimal? value;
                try
                {
                    value = JsonSerializer.Deserialize<CardDifference>(card.DetailsJson!, DetailsJsonOptions)?.ShownDifference;
                }
                catch (JsonException)
                {
                    log.LogError(
                        "Onaylananlar: ödeme {PaymentId} olay {EventId} kart kararının farkı okunamadı (bozuk ayrıntı); yok sayıldı",
                        payment.Key, card.Id);
                    continue;
                }

                if (value is not { } difference) continue;
                if (difference != 0m) shown[payment.Key] = difference;
                break;
            }

        return shown;
    }

    /// <summary><c>enabled</c> değilken Onaylananlar'ın öğeleri (§2.7; S3b Karar 18): yalnız ödeme alanları ve Onaylananlar'ın ödeme
    /// alanları (<see cref="WithApproval"/>; müşteri ödemenin müşterisi).</summary>
    private async Task<List<BankTransferItem>> PaymentFieldsOnlyAsync(Guid license, IReadOnlyList<PageRow> rows,
        Approvals approvals, CancellationToken ct)
    {
        var customers = await CustomerRefsAsync(license, rows.Select(r => r.CustomerId).OfType<Guid>(), ct);
        BankCustomerRef? RefOf(Guid? id) => id is { } known ? customers[known] : null;
        return rows.Select(row => WithApproval(PaymentFieldsOnly(row), row, approvals, RefOf)).ToList();
    }

    /// <summary><c>enabled</c> değilken öğenin ödeme alanları (§2.7): Id, revizyon, karar, tutar, an ve onay anı; öbürleri boş.</summary>
    private static BankTransferItem PaymentFieldsOnly(PageRow row) =>
        new(row.TxId, row.DecisionRevision, WireDecision(row), row.Amount, row.OccurredAt, IbanMasked: null, Description: null,
            DescriptionPurged: false, Proposal: null, ManualCustomer: null, Layer: null, Candidates: [], AskReasons: [], Requests: null,
            DismissReason: null, DecidedAt: row.DecidedAt, ApprovalSource: null, ApprovedBy: null, PaymentId: null, Customer: null,
            TransactionDeleted: false, ShipmentState: null, ShipmentReason: null, ShipmentDifference: null);

    /// <summary>Onaylananlar öğesinin ödeme alanları (sınıf özeti, "Alanlar"; S3b Karar 18; S3d planı Görev 12), iki hâlde de: ödemenin
    /// onay kaynağı, onaylayan, ödeme, ödemenin müşterisi (<paramref name="refOf"/>'tan), hareketin silindiği, en acil kargo adımının
    /// hâli ve nedeni (küçük harf) ve kart kararının farkı.</summary>
    private static BankTransferItem WithApproval(BankTransferItem item, PageRow row, Approvals approvals,
        Func<Guid?, BankCustomerRef?> refOf)
    {
        var shipment = row.PaymentId is { } paymentId ? approvals.Shipment.GetValueOrDefault(paymentId) : null;
        return item with
        {
            ApprovalSource = row.ApprovalSource is { } source ? Lower(source) : null,
            ApprovedBy = approvals.ApprovedBy.TryGetValue(row.TxId, out var actor) ? Lower(actor) : null,
            PaymentId = row.PaymentId,
            Customer = refOf(row.CustomerId),
            TransactionDeleted = row.TransactionDeleted,
            ShipmentState = shipment is null ? null : Lower(shipment.State),
            ShipmentReason = shipment?.Reason is { } reason ? Lower(reason) : null,
            ShipmentDifference = shipment?.Difference,
        };
    }

    /// <summary>Öğenin kararı, küçük harf: satırınki; hareketi silinmiş banka ödemesinde (karar satırı yok) ödemenin kaynağından
    /// (<c>BankAuto</c> ⇒ <c>autoapproved</c>, değilse <c>approved</c>).</summary>
    private static string WireDecision(PageRow row) =>
        Lower(row.Decision ?? (row.ApprovalSource == PaymentApprovalSource.BankAuto
            ? PaymentMatchDecision.AutoApproved
            : PaymentMatchDecision.Approved));

    /// <summary>Eşleşmeyenler'de elle eşlenmiş satırın yöneticinin seçtiği müşterisi (S3b Karar 2, 18): yalnız <c>unmatched</c>
    /// listesinde, karar anı dolu ve dekontsuz satırda <c>ActualWpfCustomerId</c> (KVKK boşalttıysa boş); öbürlerinde boş.</summary>
    private static Guid? ManualCustomerOf(string state, PageRow row) =>
        state == UnmatchedState && row.DecidedAt is not null && row.PaymentId is null ? row.ActualWpfCustomerId : null;

    /// <summary><c>enabled</c>'da sayfanın öğeleri (sınıf özeti, "Alanlar", "Nedenler ve dekont"); Onaylananlar'da ödeme alanlarıyla
    /// (<paramref name="approvals"/> doluysa, <see cref="WithApproval"/>).</summary>
    private async Task<List<BankTransferItem>> DetailedAsync(Guid license, string state, IReadOnlyList<PageRow> rows,
        Approvals? approvals, DateTimeOffset now, CancellationToken ct)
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
                    .Concat(ManualCustomerOf(state, p.Row) is { } manual ? new[] { manual } : Array.Empty<Guid>())
                    .Concat(approvals is not null && p.Row.CustomerId is { } payer ? new[] { payer } : Array.Empty<Guid>())
                    .Concat(p.Requests?.Receipts.Select(r => r.CustomerId).OfType<Guid>() ?? Enumerable.Empty<Guid>()))
                .Concat(eventReceipts.Values.Select(r => r.Receipt.CustomerId).OfType<Guid>()),
            ct);
        BankCustomerRef? RefOf(Guid? id) => id is { } known ? customers[known] : null;

        return parts.Select(p =>
        {
            // Başvurunun Username'i gösterilen tanıtıcıdır (CustomerRefsAsync): metne kanal kimliği değil handle girer.
            var receiptUsername = p.Evaluation?.ReceiptPaymentId is { } receiptId && eventReceipts.TryGetValue(receiptId, out var r)
                ? RefOf(r.Receipt.CustomerId)?.Username
                : null;
            var item = new BankTransferItem(
                p.Row.TxId,
                p.Row.DecisionRevision,
                WireDecision(p.Row),
                p.Row.Amount,
                p.Row.OccurredAt,
                p.Row.IbanMasked,
                p.Row.DescriptionPurgedAt is null ? BankDescriptionMasker.Mask(p.Row.Description) : null,
                p.Row.DescriptionPurgedAt is not null,
                RefOf(p.Row.ProposedWpfCustomerId),
                RefOf(ManualCustomerOf(state, p.Row)),
                p.Row.ProposedWpfCustomerId is null || p.Row.Layer == PaymentMatchLayer.None ? null : Lower(p.Row.Layer),
                p.Candidates.Select(c => customers[c]).ToList(),
                BankAskReasons.Parse(p.Row.AskReasons)
                    .Select(reason => new BankAskReasonDto(Lower(reason),
                        BankAskReasonTexts.Text(reason, p.Evaluation?.Requested, p.Row.Amount, receiptUsername)))
                    .ToList(),
                p.Requests is { } requests ? RequestsDto(requests, RefOf) : null,
                p.Row.DismissReason is { } dismissReason ? DismissReasonCode(dismissReason) : null,
                p.Row.DecidedAt,
                ApprovalSource: null,
                ApprovedBy: null,
                PaymentId: null,
                Customer: null,
                TransactionDeleted: false,
                ShipmentState: null,
                ShipmentReason: null,
                ShipmentDifference: null);
            return approvals is null ? item : WithApproval(item, p.Row, approvals, RefOf);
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
            requests.Allocations.Select(a => new BankAllocationRowDto(
                a.AllocationId, a.RecordId, Lower(a.Kind), a.Amount, a.ScopeKey, a.RequestedAt)).ToList());

    /// <summary>Müşteri başvuruları (sınıf özeti, "Alanlar"): asıl kayıt bulunamazsa (birleştirilmiş kopya, başka lisans) tanıtıcı ve
    /// platform boş, silinmişse tanıtıcı boş.</summary>
    private Task<Dictionary<Guid, BankCustomerRef>> CustomerRefsAsync(Guid license, IEnumerable<Guid> ids, CancellationToken ct) =>
        CustomerRefsAsync(db, license, ids, ct);

    /// <summary>Müşteri başvurularının tek kuralı (sınıf özeti, "Alanlar"; kargo adımı listesinin müşterisi de bunu okur, S3d planı
    /// Görev 10): Id projeksiyon Id'sinin hex'i ("N"); <c>Username</c> gösterilen tanıtıcıdır (<see cref="CustomerHandle.For"/>,
    /// satırlar okunduktan sonra bellekte: YouTube kanal kimliği yerine görünen ad, o boşsa ad soyad). Asıl kayıt bulunamazsa
    /// (birleştirilmiş kopya, başka lisans) tanıtıcı ve platform boş, silinmişse tanıtıcı boş (kural çağrılmaz). İzlemesiz okur.</summary>
    internal static async Task<Dictionary<Guid, BankCustomerRef>> CustomerRefsAsync(LicenseDbContext db, Guid license,
        IEnumerable<Guid> ids, CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        if (wanted.Count == 0) return new Dictionary<Guid, BankCustomerRef>();
        var found = await db.WpfCustomerProjections.AsNoTracking()
            .Where(c => c.LicenseId == license && wanted.Contains(c.Id))
            .Select(c => new { c.Id, c.Username, c.Platform, c.PurgedAt, c.DisplayName, c.FullName })
            .ToDictionaryAsync(c => c.Id, ct);
        return wanted.ToDictionary(id => id, id => found.TryGetValue(id, out var c)
            ? new BankCustomerRef(id.ToString("N"),
                c.PurgedAt is null ? CustomerHandle.For(c.Platform, c.Username, c.DisplayName, c.FullName) : null, c.Platform)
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

    /// <summary>Sayfanın satırı: kararın, hareketin ve (Onaylananlar'da) ödemenin yalnız gösterilen alanları.</summary>
    /// <param name="DecisionRevision">Karar satırının revizyonu; hareketi silinmiş banka ödemesinde (satır yok) boş.</param>
    /// <param name="Decision">Karar satırının kararı; hareketi silinmiş banka ödemesinde boş (<see cref="WireDecision"/>).</param>
    /// <param name="DecidedAt">Soru listelerinde satırın karar anı; Onaylananlar'da onay anı (banka ödemesinde <c>ApprovedAt</c>):
    /// sıra ve imleç anahtarı.</param>
    /// <param name="Amount">Hareketin tutarı; hareketi silinmiş banka ödemesinde ödemeninki.</param>
    /// <param name="OccurredAt">Hareketin işlem anı; hareketi silinmiş banka ödemesinde ödemenin ödeme anı.</param>
    /// <param name="PaymentId">Satırın ya da Onaylananlar'da onaylanan ödemenin Id'si.</param>
    /// <param name="ApprovalSource">Onaylananlar'da ödemenin onay kaynağı.</param>
    /// <param name="CustomerId">Onaylananlar'da ödemenin müşterisi (<c>Payment.WpfCustomerId</c>).</param>
    /// <param name="TransactionDeleted">Banka ödemesinin hareketi yok (silindi).</param>
    private sealed record PageRow(Guid TxId, int? DecisionRevision, PaymentMatchDecision? Decision, Guid? ProposedWpfCustomerId,
        Guid? ActualWpfCustomerId, PaymentMatchLayer Layer, string? AskReasons, BankDismissReason? DismissReason,
        DateTimeOffset? DecidedAt, decimal Amount, DateTimeOffset OccurredAt, string? IbanMasked, string? Description,
        DateTimeOffset? DescriptionPurgedAt, Guid? PaymentId, PaymentApprovalSource? ApprovalSource, Guid? CustomerId,
        bool TransactionDeleted);

    /// <summary>Aramanın penceresindeki satır (<see cref="SearchWindowAsync"/>): havalenin listesi ve o listenin satırı.</summary>
    private sealed record SearchRow(string State, PageRow Row);

    /// <summary>Onaylananlar'ın sayfa başına okunan ekleri (<see cref="ApprovalsAsync"/>): onaylayan (hareket → son karar olayının
    /// aktörü) ve kargo (ödeme → en acil adımın hâli ve nedeni, kart kararının farkı).</summary>
    private sealed record Approvals(IReadOnlyDictionary<Guid, BankDecisionActorKind> ApprovedBy,
        IReadOnlyDictionary<Guid, ShipmentSummary> Shipment)
    {
        /// <summary>Boş ekler: satırsız sayfa.</summary>
        public static readonly Approvals None = new(new Dictionary<Guid, BankDecisionActorKind>(),
            new Dictionary<Guid, ShipmentSummary>());
    }

    /// <summary>Ödemenin kargo özeti (<see cref="ApprovalsAsync"/>): en acil adımın hâli ve nedeni (aynı adımdan) ve gösterilecek fark
    /// (boş: kart kararı yok, fark 0 ya da seçimli nedenle karar bekleyen adım var).</summary>
    private sealed record ShipmentSummary(PaymentShipmentStepState State, PaymentShipmentStepReason? Reason, decimal? Difference);

    /// <summary>Kart kararı olayının (<c>ShipmentDecided</c>) <c>DetailsJson</c>'ından yalnız gösterilen fark (<c>shownDifference</c>);
    /// ham fark (<c>difference</c>) ve öbür anahtarlar okunmaz.</summary>
    private sealed record CardDifference(decimal? ShownDifference);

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
