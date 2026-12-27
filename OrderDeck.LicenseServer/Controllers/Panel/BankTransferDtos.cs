namespace OrderDeck.LicenseServer.Controllers.Panel;

// Havale listesinin, sayacının, havale aramasının, "Başka müşteri" seçicisinin, requests'in ve karar uçlarının (decline, dismiss,
// restore, confirm, revert) teli (banka havalesi spec'i 2026-10-10 §3, §6; S3a planı Görev 15-17, S3b planı Görev 7, 12, 15; arama:
// sahibin isteği 25.12). Alan adları camelCase
// yazılır; enum değerleri küçük harf dizedir (ToString().ToLowerInvariant()), "Müşteri ödemesi değil" ve geri alma gerekçeleri
// kebab'dır (S3a Karar 19, S3b Karar 4); müşteri
// Id'leri projeksiyon Id'sinin hex'idir ("N"; confirm'ün gövdesi tireliyi de okur). Hash, RawJson, gönderen adı ve vergi özeti
// hiçbir zaman tele girmez (§6). Okuyucu ve havale araması BankTransferReader'dır, müşteri araması BankCustomerSearch, kararlar
// BankPaymentDecisionService (Services/Bank).

/// <summary>Sayaç (<c>GET /api/panel/bank-transfers/count</c>; <c>sales/state</c>'in <c>bank</c> alanı, §6, §8).</summary>
/// <param name="Enabled">Soru hâli <c>enabled</c> (§2.7).</param>
/// <param name="Stopped">Bayrak açık, <c>enabled</c> tutmuyor (bağlantı durdurulmuş, silinmiş ya da banka anahtarı yok).</param>
/// <param name="Revertable">Onaylananlar kümesi boş değil (listeyle aynı sorgu, rol penceresiyle), hâlden bağımsız.</param>
/// <param name="Awaiting">Onay bekleyen havale sayısı (rozet); <c>enabled</c> değilken 0.</param>
/// <param name="Unmatched">Eşleşmeyen havale sayısı; <c>enabled</c> değilken 0.</param>
/// <param name="LastBankDataAt">Bağlantının son çekimi ile etkin hesapların banka senkronunun en eskisi; girdilerden biri boşsa boş
/// (veri yok = bayat).</param>
/// <param name="StuckCount">Değerlendirilmeyi bekleyen hareketler (§3; çekimi 15 dakikadan eski).</param>
/// <param name="ShippingPending">Bekleyen kargo adımları (§4.6.3).</param>
/// <param name="FeedStale">"Banka verisi gelmiyor" şeridi: <c>enabled</c> ∧ (<paramref name="LastBankDataAt"/> boş ya da
/// <c>Bank:StaleFeedAfterMinutes</c>'ten eski ∨ <paramref name="StuckCount"/> &gt; 0) (Karar 17).</param>
/// <param name="WpfScopeVerified"><c>sales/state</c> sayacının lisansı, kiracının panel için seçilen banka lisansıyla aynı.</param>
public sealed record BankCountDto(
    bool Enabled,
    bool Stopped,
    bool Revertable,
    int Awaiting,
    int Unmatched,
    DateTimeOffset? LastBankDataAt,
    int StuckCount,
    int ShippingPending,
    bool FeedStale,
    bool WpfScopeVerified = false);

/// <summary>Havale listesinin bir sayfası; <paramref name="NextCursor"/> boşsa son sayfa.</summary>
public sealed record BankTransferPage(IReadOnlyList<BankTransferItem> Items, string? NextCursor);

/// <summary>Havale aramasının isteği (<c>POST /api/panel/bank-transfers/search</c>; sahibin isteği 25.12): sorgu gövdededir, URL'de
/// değil (ad parçası erişim günlüğüne girmez).</summary>
/// <param name="Q">Aranan metin: havalenin listede görünen (maskeli, silinmemiş) açıklamasının ya da havaleye bağlı müşterinin
/// (öneri, elle eşlenen, ödemenin müşterisi) kullanıcı adının, ad soyadının, görünen adının parçası. Normalleşmiş sorgu 2
/// karakterden kısaysa sonuç boş; ilk 100 karakteri ve ilk 10 parçası okunur, fazlası kırpılır (400 yok;
/// <c>BankTransferReader.SearchQueryMaxLength</c>, <c>SearchQueryMaxTokens</c>).</param>
/// <param name="Cursor">Önceki sonuç sayfasının imleci (<see cref="BankTransferSearchResult.NextCursor"/>); boş ya da çözülemiyorsa
/// baştan.</param>
/// <param name="Take">Sayfa boyu; yoksa 50, 1-50'ye kırpılır (listenin kuralı).</param>
public sealed record BankTransferSearchRequest(string? Q, string? Cursor, int? Take);

/// <summary>Aramanın bir sonucu: havalenin bulunduğu liste ve listedekiyle aynı öğe.</summary>
/// <param name="State">Havalenin listesi: <c>awaiting</c>, <c>unmatched</c>, <c>dismissed</c> ya da <c>approved</c> (onaylanan ve
/// dekontla kapanan).</param>
/// <param name="Transfer">O listenin öğesinin aynısı (aynı alanlar, aynı kurallar; <c>enabled</c> değilken yalnız ödeme
/// alanları).</param>
public sealed record BankTransferSearchHit(string State, BankTransferItem Transfer);

/// <summary>Havale aramasının bir sonuç sayfası, en yeniden (<c>OccurredAt</c> azalan, eşitlikte hareket Id'si azalan).</summary>
/// <param name="Items">Sonuçlar.</param>
/// <param name="NextCursor">Taranan pencerede daha eski eşleşme varsa sonraki sayfanın imleci; boşsa son sayfa.</param>
/// <param name="OlderNotSearched">Tarama penceresi doldu: lisansın listelerdeki en yeni havalelerinin
/// (<c>BankTransferReader.SearchWindow</c>) dışında kalan daha eskiler aranmadı.</param>
public sealed record BankTransferSearchResult(IReadOnlyList<BankTransferSearchHit> Items, string? NextCursor,
    bool OlderNotSearched)
{
    /// <summary>Boş sonuç: banka lisansı yok ya da sorgu kısa.</summary>
    public static readonly BankTransferSearchResult Empty = new([], null, false);
}

/// <summary>Listenin bir havalesi (§6, §7; S3b planı Karar 18). <c>enabled</c> değilken (yalnız Onaylananlar) yalnız ödeme alanları
/// doludur: Id, revizyon, karar, tutar, an, onay anı ve Onaylananlar'ın ödeme alanları (kaynak, onaylayan, ödeme, müşteri, hareketin
/// silindiği, kargo adımı); açıklama, maske, öneri, elle eşlemenin müşterisi, nedenler, adaylar ve istekler boştur. Onaylananlar iki
/// kaynaklıdır: bankadan onaylanan ödemeler (<c>Payment</c>: <c>Approved</c> ∧ <c>BankHuman</c>/<c>BankAuto</c>; hareketi silinmiş
/// olan da, yalnız ödeme alanlarıyla) ve dekonta bağlı kapanan havaleler (<c>ClosedByReceipt</c>). Onaylananlar'ın ödeme alanları
/// sondadır, elle eşlemenin müşterisi (<c>manualCustomer</c>) önerinin (<c>proposal</c>) ardındadır (P1 ve B-W1 alanları sırayla
/// okumaz); en sondaki kargo nedeni ve farkı (<c>shipmentReason</c>, <c>shipmentDifference</c>) S3d'nindir (S3d planı Görev 12).</summary>
/// <param name="Id">Banka hareketi (<c>BankTransactionId</c>); karar uçlarının <c>{id}</c>'si. Hareketi silinmiş banka ödemesinde de
/// hareketin Id'si (FK'sız; geri alma onunla çağrılır, §11.2).</param>
/// <param name="DecisionRevision">Karar jetonu (§3): mutasyon istekleri bunu taşır. Yalnız hareketi silinmiş banka ödemesinde boş
/// (karar satırı hareketle silindi; geri almanın jetonu <c>Payment.Status</c>, §6).</param>
/// <param name="Decision">Karar, küçük harf (<c>awaiting</c>, <c>unmatched</c>, <c>approved</c>, <c>autoapproved</c>,
/// <c>closedbyreceipt</c>, <c>dismissed</c>). Hareketi silinmiş banka ödemesinde ödemenin kaynağından: <c>BankAuto</c>'da
/// <c>autoapproved</c>, değilse <c>approved</c>.</param>
/// <param name="Amount">Havalenin tutarı; hareketi silinmiş banka ödemesinde ödemeninki.</param>
/// <param name="OccurredAt">Havalenin işlem anı; hareketi silinmiş banka ödemesinde ödemenin ödeme anı.</param>
/// <param name="IbanMasked">Gönderen IBAN'ının maskesi; özet hiç dönmez.</param>
/// <param name="Description">Maskeli açıklama; silinmişse boş (<paramref name="DescriptionPurged"/>).</param>
/// <param name="DescriptionPurged">Açıklama saklama süresi doldu ("açıklama saklama süresi doldu").</param>
/// <param name="Proposal">Önerilen müşteri (asıl kayıt).</param>
/// <param name="ManualCustomer">Eşleşmeyenler'de elle eşlenmiş satırın (karar anı dolu, dekontu yok; S3b planı Karar 2, 18)
/// yöneticinin seçtiği müşterisi (<c>ActualWpfCustomerId</c>), önerinin (<paramref name="Proposal"/>) yanında: silinmişse tanıtıcı
/// yok, KVKK boşalttıysa boş. Öbür satırlarda ve listelerde boş.</param>
/// <param name="Layer">Önerinin katmanı, küçük harf; öneri yoksa boş.</param>
/// <param name="Candidates">"Bu havale kimin?" adayları: yalnız önerisiz <c>awaiting</c> satırda (§2.4).</param>
/// <param name="AskReasons">Sorma nedenleri: kod (küçük harf) ve sunucunun metni (§5.2).</param>
/// <param name="Requests">Önerinin istekleri ve aday dekontlar: <c>awaiting</c> ve <c>unmatched</c>'te (§4.2, §4.4).</param>
/// <param name="DismissReason">"Müşteri ödemesi değil" gerekçesi, kebab (<c>own-transfer</c>, <c>marketplace-payout</c>,
/// <c>refund</c>, <c>other</c>).</param>
/// <param name="DecidedAt">Soru listelerinde dekont ya da elle bağın anı (Karar 5). Onaylananlar'da onay anı: banka ödemesinde
/// <c>ApprovedAt</c>, <c>ClosedByReceipt</c>'te <c>DecidedAt</c>; liste bu ana göre sıralanır.</param>
/// <param name="ApprovalSource">Onaylananlar'da ödemenin onay kaynağı, küçük harf (<c>bankhuman</c>, <c>bankauto</c>;
/// <c>ClosedByReceipt</c>'te dekontunki: <c>receipthuman</c> ya da S3b öncesi dekontta boş); öbür listelerde boş.</param>
/// <param name="ApprovedBy">Onaylananlar'da onaylayan: hareketin son karar olayının aktörü, küçük harf (<c>owner</c>, <c>staff</c>,
/// <c>system</c>; S3b planı Karar 19: karar dışı olay sayılmaz); olayı yoksa ve öbür listelerde boş.</param>
/// <param name="PaymentId">Onaylananlar'da onaylanan ödeme (banka satırı, "Evet"le onaylanan dekont ya da <c>ClosedByReceipt</c>'in
/// dekontu); öbür listelerde boş.</param>
/// <param name="Customer">Onaylananlar'da ödemenin müşterisi (<c>Payment.WpfCustomerId</c>; ödeme alanıdır: <c>enabled</c> değilken
/// de döner). Silinmişse tanıtıcı yok; müşteri bağı boşalmışsa (shopper silmesinin 2. adımı, S3b planı Karar 22) ya da
/// dekontun müşterisi bilinmiyorsa boş; öbür listelerde boş.</param>
/// <param name="TransactionDeleted">Banka hareketi silindi ("banka hareketi silindi"; saklama işi, hesap reddi, "Kaldır ve sil"):
/// öğe yalnız ödeme alanlarıyla döner, geri alma revizyonsuz çağrılır (§6, §11.2).</param>
/// <param name="ShipmentState">Onaylananlar'da ödemenin kargo adımlarının en acilinin hâli, küçük harf (S3d planı Karar 28,
/// <c>PaymentShipmentStepRules.MostUrgent</c>: karar bekleyen <c>needsdecision</c>/<c>boundneedsdecision</c> &gt; <c>modeoff</c> ya da
/// <c>retryexhausted</c> nedeniyle duran &gt; canlı yayının devrini bekleyen (<c>sessionlive</c>) &gt; <c>waiting</c> &gt;
/// <c>reverting</c> &gt; <c>bound</c> &gt; <c>closed</c>); adım yoksa ve öbür listelerde boş.</param>
/// <param name="ShipmentReason">Aynı adımın nedeni, küçük harf (<c>sessionlive</c>: "yayın devredilince bağlanacak", <c>modeoff</c>,
/// <c>retryexhausted</c>, <c>shortage</c>, <c>recipientpays</c>, <c>ordersetunknown</c>, <c>orderschanged</c>, <c>nothingtobind</c>,
/// <c>threshold</c>); adım nedensizse, adım yoksa ve öbür listelerde boş (S3d planı Görev 12).</param>
/// <param name="ShipmentDifference">Onaylananlar'da kart kararının farkı, ödeme düzeyinde (S3d planı Karar 21 a; S5'e kadar "X ₺ fark,
/// bakiyeye yazılmadı"): ödemenin canlı adımlarının <c>shownDifference</c> taşıyan en yeni <c>ShipmentDecided</c> olayından (ödeme − bu
/// ödemenin geri alınmamış tahsisleri − kartlarda seçilip bu tahsislerin kayıtlarında olmayan siparişlerin borcu). Kart kararı yoksa,
/// fark 0 ise ya da ödemenin seçimli nedenle karar bekleyen adımı varken (IG ve TT kartı ayrı kararlanır) boş; sonraki eşik ya da
/// seçimsiz karar onu değiştirmez. Tahsisin emdiği para burada görünmez: tek sinyal istek satırının eksi kalanıdır ("X ₺ fazla ödenmiş
/// görünüyor", tasarım §18.10); öbür listelerde boş.</param>
public sealed record BankTransferItem(
    Guid Id,
    int? DecisionRevision,
    string Decision,
    decimal Amount,
    DateTimeOffset OccurredAt,
    string? IbanMasked,
    string? Description,
    bool DescriptionPurged,
    BankCustomerRef? Proposal,
    BankCustomerRef? ManualCustomer,
    string? Layer,
    IReadOnlyList<BankCustomerRef> Candidates,
    IReadOnlyList<BankAskReasonDto> AskReasons,
    BankRequestsDto? Requests,
    string? DismissReason,
    DateTimeOffset? DecidedAt,
    string? ApprovalSource,
    string? ApprovedBy,
    Guid? PaymentId,
    BankCustomerRef? Customer,
    bool TransactionDeleted,
    string? ShipmentState,
    string? ShipmentReason,
    decimal? ShipmentDifference);

/// <summary>Sorma nedeni: kod (<c>BankAskReason</c>, küçük harf) ve metin (§5.2; panel ve WPF aynı metni gösterir).</summary>
public sealed record BankAskReasonDto(string Code, string Text);

/// <summary>Havalenin "Evet" bilgisi (§4.2, §4.4): listede önerinin kişisinin, <c>GET {id}/requests</c>'te seçilen kişinin.</summary>
/// <param name="RequestInProgress">Kişiye şu anda ödeme isteği gönderiliyor (canlı kira, §5.2).</param>
/// <param name="Rows">Kişinin istekleri ve havaleye göre varsayılan seçim; listede önerisiz ve eşleşmeyen satırda boş.</param>
/// <param name="Receipts">Aday dekontlar (kişinin ya da müşterisi bilinmeyenler ve ilk değerlendirmenin dekontu), ödeme anı
/// (eşitlikte Id) sırasıyla.</param>
/// <param name="Allocations">Kişinin kapanmış isteklerinin geri alınabilir tahsisleri, salt okunur (§6 <c>requests</c>, §4.2; S3b planı
/// Görev 14, Karar 17): kalanı 0 ya da altında ve süresi geçmemiş kayıtların (listede olsun olmasın) geri alınmamış, ödemesi bankadan
/// onaylanmamış tahsisleri, yazılış anı (eşitlikte tahsis Id'si) sırasıyla; "Tahsisi geri al" satırın <c>id</c>'siyle
/// <c>payment-expectations/allocations/{id}/reverse</c>'u çağırır. Listede önerisiz ve eşleşmeyen satırda boş.</param>
public sealed record BankRequestsDto(
    bool RequestInProgress,
    IReadOnlyList<BankRequestRowDto> Rows,
    IReadOnlyList<BankReceiptDto> Receipts,
    IReadOnlyList<BankAllocationRowDto> Allocations);

/// <summary>Kapanmış isteğin geri alınabilir tahsisi, salt okunur (§6 <c>requests</c>; beklenti okuyucusunun
/// <c>ReversibleAllocation</c>'ı).</summary>
/// <param name="Id">Tahsis: tek tahsisin geri alınmasının <c>{id}</c>'si.</param>
/// <param name="RecordId">Tahsisin yazıldığı kayıt (kapanmış kaydın biriminde; kapsamın listelenmeyen ya da vazgeçilmiş bir kaydı
/// olabilir).</param>
/// <param name="Kind">Tür, küçük harf: S3b'de <c>payment</c> (ödemesiz türler S5'te).</param>
/// <param name="Amount">Tutar.</param>
/// <param name="ScopeKey">Tahsisin yazıldığı isteğin kapsamı.</param>
/// <param name="RequestedAt">İstek anı.</param>
public sealed record BankAllocationRowDto(Guid Id, Guid RecordId, string Kind, decimal Amount,
    string ScopeKey, DateTimeOffset RequestedAt);

/// <summary>Bir istek satırı: beklenti okuyucusunun satırı (<c>ExpectationRow</c>), hâli küçük harf.</summary>
public sealed record BankRequestRowDto(
    Guid RecordId,
    int Version,
    string ScopeKey,
    string State,
    decimal? Requested,
    decimal? Effective,
    decimal? Remaining,
    DateTimeOffset RequestedAt,
    DateTimeOffset? FinishedAt,
    bool Unreliable,
    bool Expired,
    bool PaidLooking,
    bool OverpaidLooking,
    bool Selected);

/// <summary>Aday dekont: bekleyen ya da hiçbir harekete bağlanmamış onaylı ödeme (§4.4); müşterisi bilinmiyorsa
/// <paramref name="Customer"/> boş.</summary>
/// <param name="Status">Ödemenin durumu, küçük harf (<c>pending</c>, <c>approved</c>); <c>confirm</c>'ün dekont kolu onu dekontun
/// jetonu olarak geri gönderir (<see cref="BankConfirmRequest.ReceiptStatus"/>).</param>
public sealed record BankReceiptDto(Guid PaymentId, string Status, decimal Amount, DateTimeOffset PaidAt, BankCustomerRef? Customer);

/// <summary>Müşteri: projeksiyon Id'sinin hex'i ("N"), tanıtıcı ve platform. Kayıt bulunamazsa (birleştirilmiş kopya, başka
/// lisans) tanıtıcı ve platform boş; silinmişse (KVKK) yalnız tanıtıcı boş.</summary>
/// <param name="Id">Kimlik: karar uçlarına bu gider.</param>
/// <param name="Username">GÖSTERİLEN tanıtıcı (<see cref="OrderDeck.LicenseServer.Domain.CustomerHandle.For"/>; ortak sözleşme
/// 2026-12-19), saklanan kullanıcı adı değil: YouTube kanal kimliğiyle (<c>UC…</c>) kayıtlı müşteride görünen ad (<c>@handle</c>), o
/// boşsa ad soyad, o da yoksa <c>YouTube …XXXX</c>; öbür her müşteride kullanıcı adının kendisi. Alanın adı <c>username</c> kalır:
/// panel de masaüstü de onu yalnız ekrana basar, kurulu sürümler sürüm beklemeden handle gösterir. Kimlik olarak kullanılmaz.</param>
/// <param name="Platform">Asıl kaydın platformu.</param>
public sealed record BankCustomerRef(string Id, string? Username, string? Platform);

/// <summary>"Başka müşteri" seçicisinin isteği (<c>POST /api/panel/bank-transfers/customers</c>, §6): sorgu gövdededir, URL'de
/// değil (ad parçası erişim günlüğüne girmez).</summary>
/// <param name="Q">Kullanıcı adının (YouTube kanal kimlikli müşteride handle'ın), ad soyadın ya da görünen adın parçası.</param>
public sealed record BankCustomerSearchRequest(string? Q);

/// <summary>Seçicinin bir sonucu (§6): yalnız asıl, silinmemiş kayıt. <paramref name="Id"/> projeksiyon Id'sinin hex'idir ("N";
/// <see cref="BankCustomerRef"/> ile aynı biçim, <c>requests</c>'in <c>wpfCustomerId</c>'si).</summary>
/// <param name="Username">Gösterilen tanıtıcı, <see cref="BankCustomerRef.Username"/> ile aynı kural; zorunlu dize.</param>
/// <param name="Name">Ad soyad; boşsa görünen ad. YouTube kanal kimliğiyle kayıtlı müşteride tanıtıcının aynısıysa (baştaki
/// <c>@</c> ve harf büyüklüğü yok sayılarak) boş: iki istemci de tanıtıcıyı ve adı yan yana basar, aynı metin yinelenmez.</param>
public sealed record BankCustomerHitDto(string Id, string Username, string? Name, string Platform);

/// <summary>"Hayır" ve "Geri aç"ın isteği (<c>POST {id}/decline</c>, <c>POST {id}/restore</c>; §3, §6). İkisi de zorunludur; biri
/// yoksa 400 <c>invalid-request</c> (boş değer kendiliğinden 0 ve boş Guid olurdu: boş istek kimliği her yinelemeyi aynı istek
/// sayardı).</summary>
/// <param name="DecisionRevision">Ekranda görülen karar jetonu (listenin <c>decisionRevision</c>'ı).</param>
/// <param name="RequestId">İstemcinin ürettiği istek kimliği: yinelenen istek ilk yanıtı alır (§3).</param>
public sealed record BankDecisionRequest(int? DecisionRevision, Guid? RequestId);

/// <summary>"Müşteri ödemesi değil"in isteği (<c>POST {id}/dismiss</c>; §6, §12).</summary>
/// <param name="Reason">Gerekçe, kebab: <c>own-transfer</c>, <c>marketplace-payout</c>, <c>refund</c>, <c>other</c>.</param>
/// <param name="Note">Serbest not: yalnız <c>other</c>'da, en çok 300 karakter; olaya yazılmaz, hareketle birlikte silinir.</param>
/// <param name="DecisionRevision">Ekranda görülen karar jetonu.</param>
/// <param name="RequestId">İstemcinin ürettiği istek kimliği.</param>
public sealed record BankDismissRequest(string? Reason, string? Note, int? DecisionRevision, Guid? RequestId);

/// <summary>Karar uçlarının 200 yanıtı (§3, Karar 19): yazılan karar (küçük harf) ve yeni revizyon. Aynı istek kimliği yinelenirse
/// ilk yanıt döner (kararın olayından), araya başka karar girse de.</summary>
public sealed record BankDecisionResultDto(string Decision, int DecisionRevision);

/// <summary>"Evet"in isteği (<c>POST {id}/confirm</c>; §6, S3b planı Karar 5): "Evet", "Başka müşteri", aday seçimi, elle eşleme ve
/// dekont kolları. <paramref name="WpfCustomerId"/>, <paramref name="DecisionRevision"/> ve <paramref name="RequestId"/> zorunludur;
/// biri yoksa, müşteri Id'si çözülemezse, seçilen bir istekte Id ya da sürüm yoksa, Id yinelenirse ya da dekontun jetonu
/// (<paramref name="ReceiptStatus"/>) dekont koluyla birlikte gelmezse ya da <c>pending</c> ve <c>approved</c> dışında bir değer
/// taşırsa 400 <c>invalid-request</c>.</summary>
/// <param name="WpfCustomerId">Seçilen müşteri, dize: seçicinin hex'i ("N") ya da tireli (<c>Guid.TryParse</c>). Alan
/// <see cref="Guid"/> olsaydı System.Text.Json yalnız tireli biçimi okurdu; kopya Id'si asıl kayda çözülür.</param>
/// <param name="DecisionRevision">Ekranda görülen karar jetonu.</param>
/// <param name="RequestId">İstemcinin ürettiği istek kimliği (boş Guid geçersiz): yinelenen istek ilk yanıtı alır (§3).</param>
/// <param name="ReceiptPaymentId">Dekont kolu: "Bu dekontu onayla" ya da "Bu dekontun havalesi" (§4.4); düz "Evet"te boş.</param>
/// <param name="ReceiptStatus">Dekontun ekranda görülen hâli: <c>requests</c>'in gösterdiği durum (<see cref="BankReceiptDto.Status"/>),
/// küçük harf <c>pending</c> ya da <c>approved</c>, tam olarak (büyük-küçük harf duyarlı). Dekontun jetonudur (karar satırının
/// <paramref name="DecisionRevision"/>'ı, kayıtların sürümü gibi; S3b Görev 9 eki K-9a): <paramref name="ReceiptPaymentId"/> doluysa
/// zorunlu, boşsa alan gönderilmez (null; boş dize de 400); değilse 400 <c>invalid-request</c>. Okunan hâl farklıysa 409
/// <c>stale</c>, hiçbir şey yazılmaz.</param>
/// <param name="PaymentRequests">Seçilen istekler (<c>requests</c>'in satırları, sürümleriyle); boş ya da yok: seçim yok. Satır sayısına
/// tavan yoktur: Birleştir/Ayır kapsamı kalanı olan her kaydı ayrı listeler; listede olmayan Id 409 <c>stale</c>'dir.</param>
/// <param name="ShownOverpayment">Ekranda gösterilen fazla; S5'e dek kabul edilir, okunmaz.</param>
/// <param name="ShownRemaining">Ekranda gösterilen kalan; S5'e dek kabul edilir, okunmaz.</param>
public sealed record BankConfirmRequest(
    string? WpfCustomerId,
    int? DecisionRevision,
    Guid? RequestId,
    Guid? ReceiptPaymentId,
    string? ReceiptStatus,
    IReadOnlyList<BankConfirmRequestRow>? PaymentRequests,
    decimal? ShownOverpayment,
    decimal? ShownRemaining);

/// <summary>"Evet"te seçilen bir istek: kayıt Id'si ve ekranda görülen sürümü (<c>PaymentRequestRecord.Version</c>); ikisi de
/// zorunlu.</summary>
public sealed record BankConfirmRequestRow(Guid? Id, int? Version);

/// <summary>Geri almanın ve bağ kaldırmanın isteği (<c>POST {id}/revert</c>; §6, §11.2, §11.3; S3b planı Görev 12, Karar 4, 13,
/// 14).</summary>
/// <param name="Reason">Gerekçe, kebab: <c>wrong-customer</c>, <c>not-customer-payment</c>, <c>bank-returned</c>,
/// <c>data-subject-objection</c> ("İlgili kişi itirazı"), <c>other</c>; büyük-küçük harf ve kenar boşluğu önemsenmez. Yoksa ya da
/// kümede değilse 400 <c>invalid-reason</c>.</param>
/// <param name="DecisionRevision">Ekranda görülen karar jetonu: hareket duruyorsa zorunlu (servis sınar, yoksa 400
/// <c>invalid-request</c>); hareketi silinmiş onayda yoktur (jeton <c>Payment.Status</c>, §6).</param>
/// <param name="RequestId">İstemcinin ürettiği istek kimliği (boş Guid geçersiz, yoksa 400 <c>invalid-request</c>): yinelenen istek
/// ilk yanıtı alır (§3).</param>
public sealed record BankRevertRequest(string? Reason, int? DecisionRevision, Guid? RequestId);

/// <summary>Geri almanın 200 yanıtı (§6, §11.2; S3b planı Görev 12; S3d planı Görev 8, Karar 13, 17): satırın yeni kararı (küçük harf,
/// <c>unmatched</c>) ve revizyonu, ödemenin yeni hâli (küçük harf: banka satırında <c>rejected</c>, "Evet" dekontunda <c>pending</c>,
/// bağ kaldırmada dekontun değişmeyen <c>approved</c>'ı) ve kargonun üç alanı (geri alma anındaki tahmin;
/// <c>Services.Bank.BankRevertReply</c>): adımın uyguladığı kargo kararı bir dosyada duruyor (<c>shipmentDecisionKept</c>; yanlış "geri
/// alınıyor" demek değildir, yalnız doğru metne çevrilir), adımın bağının dosyası kargolanmış (<c>shipped</c>), bu onayın kart
/// kararı alıcı ödemeli işaretini açmış (<c>recipientPaysFlagSet</c>; işareti masaüstü kaldırır). Aynı istek kimliği yinelenirse ilk
/// yanıt döner (<c>Reverted</c> olayından). Karar ve revizyon hareketi silinmiş onayda boştur (Görev 13).</summary>
public sealed record BankRevertResultDto(string? Decision, int? DecisionRevision, string PaymentStatus,
    bool ShipmentDecisionKept, bool Shipped, bool RecipientPaysFlagSet);
