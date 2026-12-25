using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Privacy;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Banka havalesi soruları: liste, havale araması, sayaç, "Başka müşteri" seçicisi, seçilen kişinin istekleri, karar uçları
/// ("Hayır", "Müşteri ödemesi değil", "Geri aç", "Evet") ve geri alma (banka havalesi spec'i 2026-10-10 §3, §6, §2.7, §4.2, §4.4,
/// §11.2, §11.3, §12; S3a planı Görev 15-17, Karar 5, 6, 16-19; S3b planı Görev 7, 12, 13, 15, Karar 4-7, 13-16, 18, 19, 23). Panel ve
/// WPF aynı uçları Bearer-Customer jetonuyla çağırır (havale aramasını yalnız panel çağırır). Okumayı ve havale aramasını
/// <see cref="BankTransferReader"/>, müşteri aramasını <see cref="BankCustomerSearch"/>, kararları ve geri almayı
/// <see cref="BankPaymentDecisionService"/> yapar.
/// <list type="bullet">
///   <item><c>GET ?state=awaiting|unmatched|approved|dismissed&amp;cursor=&amp;take=50</c> — dört liste de en yeniden:
///   <c>awaiting</c>, <c>unmatched</c> ve <c>dismissed</c> <c>OccurredAt</c>'e göre (sahibin kararı 25.12), <c>approved</c> onay
///   anına göre (banka ödemesinde <c>ApprovedAt</c>, <c>ClosedByReceipt</c>'te <c>DecidedAt</c>; S3b Karar 18); eşitlikte hareket
///   Id'si azalan, <c>TickCursor</c> imleci (Karar 19; S3a'nın biçimi). <c>take</c> 1-50'ye kırpılır: §6 yalnız varsayılan 50'yi
///   verir, sayfanın her satırı önerinin istekleri, izleri ve adayları için ayrı okumalar ister; daha büyük sayfa yalnız yanıtı
///   uzatırdı. Geçersiz ya da eksik <c>state</c> 400 <c>invalid-state</c>.</item>
///   <item><c>GET count</c> — sayaç (§6): her hâlde döner, okuma denetimi yazmaz.</item>
///   <item><c>POST customers {q}</c> — "Başka müşteri" seçicisi (§6): banka lisansının asıl, silinmemiş kayıtlarında kullanıcı
///   adı, ad soyad ve görünen ad araması, yöneticinin elle eşle kutusuyla aynı gövde; en çok <see cref="CustomerSearchMaxResults"/>
///   sonuç, normalleşmiş sorgu 2 karakterden kısaysa boş. POST'tur: ad parçası URL'ye ve erişim günlüğüne girmez; sorgu da sonuç da
///   günlüğe yazılmaz. Id projeksiyon Id'sinin hex'idir (<see cref="BankCustomerRef"/> ile aynı biçim).</item>
///   <item><c>POST search {q, cursor?, take?}</c> — havale araması (sahibin isteği 25.12): bütün listelerde, listede görünen
///   (maskeli, silinmemiş) açıklamada ve havaleye bağlı müşterinin kullanıcı adında, ad soyadında ve görünen adında; gönderen adı
///   saklanmadığı için onda aranmaz. Sonuçlar en yeniden, her biri hâliyle ve o listenin öğesinin aynısıyla; imleçli, <c>take</c>
///   listedeki gibi (varsayılan 50, 1-50'ye kırpılır); en yeni <see cref="BankTransferReader.SearchWindow"/> havalenin dışı
///   aranmaz (<c>olderNotSearched</c>). Sorgunun ilk <see cref="BankTransferReader.SearchQueryMaxLength"/> karakteri ve ilk
///   <see cref="BankTransferReader.SearchQueryMaxTokens"/> parçası okunur, fazlası kırpılır (400 yok: seçici de kısa sorguda boş
///   döner). Kapsam listeninkidir (Ödemeler yetkisi, banka lisansı, rol penceresi; hâl kapısı yok:
///   sorular kapalıyken yalnız Onaylananlar, ödeme alanlarıyla). POST'tur: sorgu URL'ye ve erişim günlüğüne girmez; sorgu da
///   sonuç da günlüğe yazılmaz. Kurallar <see cref="BankTransferReader"/>'dadır.</item>
///   <item><c>GET {id}/requests?wpfCustomerId=</c> — seçilen kişinin istekleri ve bu havaleye göre varsayılan seçim, listedekiyle
///   aynı alanlar; dekont adayları seçilen kişinin ya da müşterisi bilinmeyenler ve ilk değerlendirmenin dekontu (§4.4). <c>{id}</c>
///   = <c>BankTransactionId</c>, hareket banka lisansında olmalı; <c>wpfCustomerId</c> kiracının banka lisansındaki kaydı
///   olmalı, kopya Id'si asıl kayda çözülür (<see cref="CustomerIdResolver.LocateForTenantAsync"/>; sahiplik kopyanın kendi
///   lisansından). Biri tutmazsa 404. Asıl kayıt KVKK silmesiyle silinmişse (<c>PurgedAt</c>) 409 <c>wpf-customer-purged</c>
///   ("Müşteri silinmiş; başka müşteri seçin."; S3b planı Karar 4, 6).</item>
///   <item><c>POST {id}/decline {decisionRevision, requestId}</c> — "Hayır": havale <c>Unmatched</c>'e düşer, öneri ve nedenler
///   boşalır; öneriyi IBAN hafızası destekliyorsa IBAN <c>Disputed</c> olur.</item>
///   <item><c>POST {id}/dismiss {reason, note?, decisionRevision, requestId}</c> — "Müşteri ödemesi değil": gerekçe kebab
///   (<c>own-transfer</c>, <c>marketplace-payout</c>, <c>refund</c>, <c>other</c>; büyük-küçük harf ve kenar boşluğu
///   önemsenmez); not yalnız <c>other</c>'da, en çok <see cref="BankPaymentDecisionService.DismissNoteMaxLength"/> karakter (kenar
///   boşlukları kırpılır, boş not yok sayılır), olaya yazılmaz.</item>
///   <item><c>POST {id}/restore {decisionRevision, requestId}</c> — "Geri aç": kapatılan havale <c>Unmatched</c>'e döner, gerekçe ve
///   not boşalır.</item>
///   <item><c>POST {id}/confirm {wpfCustomerId, decisionRevision, requestId, receiptPaymentId?, receiptStatus?,
///   paymentRequests[{id, version}], shownOverpayment?, shownRemaining?}</c> — "Evet", "Başka müşteri", aday seçimi ve elle eşleme:
///   seçilen müşteriye banka ödemesi, havale <c>Approved</c>; dekont kolları (<c>receiptPaymentId</c> ve dekontun ekranda görülen
///   hâli <c>receiptStatus</c>): "Bu dekontu onayla" bekleyen dekontu onaylar (yeni ödeme yok, havale <c>Approved</c>), "Bu dekontun
///   havalesi" havaleyi onaylı dekonta bağlar (<c>ClosedByReceipt</c>) (aşağıda, "Evet").</item>
///   <item><c>POST {id}/revert {reason, decisionRevision?, requestId}</c> — "Geri al" (<c>Approved</c>/<c>AutoApproved</c>) ve "Bağı
///   kaldır" (<c>ClosedByReceipt</c>): havale <c>Unmatched</c>'e döner (aşağıda, "Geri alma").</item>
/// </list>
/// <para><b>Üç hâl (§2.7).</b> Soru listeleri (<c>awaiting</c>, <c>unmatched</c>, <c>dismissed</c>) yalnız <c>enabled</c>'da dolar;
/// <c>stopped</c> ve <c>off</c>'ta boş sayfa döner (409 yalnız karar uçlarında). Onaylananlar her hâlde açıktır (geri alma oradan),
/// <c>enabled</c> değilken yalnız ödeme alanlarıyla: hareket metni, maskeli IBAN, öneri, nedenler, adaylar ve istekler dönmez;
/// Onaylananlar'ın ödeme alanları (müşteri, kaynak, onaylayan, ödeme, "banka hareketi silindi", kargo adımı) döner (S3b Karar 18).
/// Seçici, <c>requests</c>, decline, dismiss, restore ve confirm karar ucudur (<see cref="BankQuestionGate.ReadAsync"/>):
/// <c>stopped</c>'ta 409 <c>matching-stopped</c> (KVKK K-6: durdurulan bağlantının verisi işlenmez), <c>off</c>'ta 409
/// <c>questions-off</c>. Lisansın bayrağını yalnız CLI açar; hiçbir lisansta sorular açık değil: prod'da "Evet" 409
/// <c>questions-off</c>'tur.</para>
/// <para><b>Karar uçları (§3 "Jeton, requestId ve 409", Karar 6, 16, 19).</b> <c>{id}</c> = <c>BankTransactionId</c>. Sıra: gövde
/// (400), banka lisansı (yoksa 404, Karar 16), hâl (409), servis (hareket banka lisansında değilse 404; servis hâli kendi
/// denemesinde yeniden okur). Gövde hataları 400: <c>decisionRevision</c> ya da <c>requestId</c> yoksa (boş Guid de)
/// <c>invalid-request</c>; dismiss'te bilinmeyen ya da boş gerekçe <c>invalid-reason</c>, <c>other</c> dışında not
/// <c>note-not-allowed</c>, uzun not <c>note-too-long</c>. Başarı 200 <see cref="BankDecisionResultDto"/> (yeni karar ve revizyon);
/// aynı <c>requestId</c> yinelenirse ilk yanıt döner, hiçbir şey yazılmaz. Revizyon güncel değilse satır <c>Awaiting</c> ise 409
/// <c>stale</c>, değilse 409 <c>already-decided</c> (uzantılar <c>decision</c>, <c>decisionRevision</c>, <c>decidedVia</c>,
/// <c>decidedAt</c>: kararın anı hareketin son karar olayından, Karar 5; S3b Karar 19: karar dışı olay sayılmaz); geçersiz geçiş ve
/// iki denemede de eşzamanlı yazı da 409 <c>stale</c>. "Geri aç" öneriyi ve sorma nedenlerini de boşaltır (S3b Karar 23). Olay
/// aktörü <see cref="BankActor.From"/>'dan (personel, sahip, WPF).</para>
/// <para><b>"Evet" (§6 <c>confirm</c>; S3b planı Karar 4-7, 10; Görev 9 eki K-9a).</b> Sıra: gövde (400 <c>invalid-request</c>:
/// <c>wpfCustomerId</c> çözülemez — dize, <c>Guid.TryParse</c> ile hex "N" ya da tireli —, revizyon ya da <c>requestId</c> yok,
/// seçilen bir istekte Id ya da sürüm yok, Id yinelenmiş, <c>receiptPaymentId</c> varken <c>receiptStatus</c> tam olarak
/// <c>pending</c> ya da <c>approved</c> değil — ordinal, büyük-küçük harf duyarlı: <c>requests</c> küçük harf yazar — ya da
/// <c>receiptPaymentId</c> yokken <c>receiptStatus</c> gönderilmiş (boş dize dahil); satır sayısına tavan yok: Birleştir/Ayır
/// kapsamı kalanı olan her kaydı ayrı listeler, listede olmayan Id servisin <c>stale</c>'idir), banka lisansı (404), hâl (409), müşteri
/// (<see cref="CustomerIdResolver.LocateForTenantAsync"/>: kiracının banka lisansında olmalı, değilse 404; kopya asıl kayda çözülür),
/// servis (<see cref="BankPaymentDecisionService.ConfirmAsync"/>). Revizyon, <c>requestId</c> ve geçiş öbür karar uçlarının
/// kuralıdır; ek olarak dekonta bağlı satır, kişide canlı kira, listede olmayan ya da sürümü değişmiş istek ve dekont kolunda
/// havalenin aday dekontu olmayan ya da okunan hâli ekranda görülenden (<c>receiptStatus</c>: dekontun jetonu) farklı dekont 409
/// <c>stale</c>: jeton her denemede sınanır, dekont kararı isteğin ilk okumasından önce de denemeler arasında da commit etse yanıt
/// aynıdır, bayat ekran hep 409 alır (panelin onayı bu soruyu kapattıysa revizyon sınaması önce gelir). Asıl kaydı silinmiş
/// müşteri (servis deneme içinde yeniden çözer; "Bu dekontun havalesi"nde kararın müşterisi, dekontunki, de) 409
/// <c>wpf-customer-purged</c>; servisin 400'ü (<see cref="BankDecisionReplyKind.InvalidRequest"/>: jetonu tutan, seçilen istekli "Bu
/// dekontun havalesi"; yalnız gerçek istemci hatası) <c>invalid-request</c>'tir. <c>shown*</c> S5'e dek okunmaz. Başarı 200
/// <see cref="BankDecisionResultDto"/>: <c>approved</c>, "Bu dekontun havalesi"nde <c>closedbyreceipt</c>. İmha kaydının yapanı
/// <see cref="DataDestruction.ActorOf"/>'tan.</para>
/// <para><b>Geri alma (§6 <c>revert</c>, §11.2, §11.3, §2.7; S3b planı Görev 12, Karar 4, 13, 14, 16).</b> Verilmiş kararı düzelten
/// uçtur: üç hâlde de açık (hâl kapısı yok; sorular kapalıyken ya da bağlantı durdurulmuşken de yanlış onay geri alınabilir). Sıra:
/// gövde (400: gerekçe yoksa ya da kebab kümede değilse <c>invalid-reason</c> — <c>wrong-customer</c>, <c>not-customer-payment</c>,
/// <c>bank-returned</c>, <c>data-subject-objection</c>, <c>other</c>; büyük-küçük harf ve kenar boşluğu önemsenmez —, <c>requestId</c>
/// yoksa ya da boşsa <c>invalid-request</c>), banka lisansı (yoksa 404; bankasız kiracıda başka sorgu yok), servis
/// (<see cref="BankPaymentDecisionService.RevertAsync"/>: hareket banka lisansında değilse 404, hareket duruyorken
/// <c>decisionRevision</c> yoksa 400 <c>invalid-request</c>; revizyon, <c>requestId</c> ve 409'lar öbür karar uçlarının kuralı, karar
/// katmanına girmemiş satır <c>stale</c>; personel 48 saatten eski onayı geri alamaz, 403 <c>revert-window</c>: kural Onaylananlar'ın
/// personel penceresiyle tek, <see cref="BankTransferReader.InApprovedWindow"/>). Başarı 200 <see cref="BankRevertResultDto"/>
/// (<c>unmatched</c>, yeni revizyon, ödemenin yeni hâli, kargonun üç alanı: <c>shipmentDecisionKept</c>, <c>shipped</c>,
/// <c>recipientPaysFlagSet</c>; S3d planı Görev 8). Hareket silinmişse (saklama işi, hesap reddi, "Kaldır ve
/// sil") ödeme yolu koşar (S3b Görev 13, Karar 15): 200, karar ve revizyon boş (<c>DecidedVia</c> geri alanın yüzeyi; istek
/// revizyonsuzdur, jeton <c>Payment.Status</c>); aynı onayı geri alan kaybeden ikinci istek 409 <c>already-decided</c> alır (karar ve
/// revizyon boş, yüzey ve an hareketin son <c>Reverted</c> olayından); ödeme de olay da yoksa 404. İmha kaydının yapanı
/// <see cref="DataDestruction.ActorOf"/>'tan. Prod'da karar katmanında satır ve banka kaynaklı ödeme olmadığı için uç verisizdir:
/// <c>stale</c> ya da 404.</para>
/// <para><b>Onaylananlar (S3b Karar 18; S3a Karar 19'un genişlemesi).</b> İki kaynak, tek imleç: bankadan onaylanan ödemeler
/// (<c>Payment</c>: <c>Approved</c> ∧ <c>ApprovalSource</c> <c>BankHuman</c>/<c>BankAuto</c>; hareketi silinmiş olan da, yalnız ödeme
/// alanları ve "banka hareketi silindi" notuyla, revizyonsuz) ve <c>ClosedByReceipt</c> satırları; son 30 gün, personelde son 48
/// saat (§7), onay anına göre. Öğe ödemenin kaynağını, onaylayanı (hareketin son karar olayının aktörü), ödemeyi, ödemenin
/// müşterisini, hareketin silindiğini ve en acil kargo adımını taşır. <c>revertable</c> aynı sorgulardır. Eşleşmeyenler'de elle
/// eşlenmiş satır yöneticinin seçtiği müşteriyi önerinin yanında taşır (<c>manualCustomer</c>, S3b Karar 2).</para>
/// <para><b>Panel lisansı (S3a Karar 16; S3b Karar 18).</b> Kiracının bağlantılı, <c>BankQuestionsSince</c>'i dolu ya da banka
/// ödemesi olan lisanslarından <c>IssuedAt</c> en eskisi; süre ve iptal süzgeci yok (<see cref="PanelLicenseScope"/> süresi dolmuş
/// lisansı dışlardı, Onaylananlar her hâlde açık). Tanım dekont onayının banka lisansıyla tektir
/// (<see cref="BankTransferReader.BankLicenses"/>). Böyle lisans yoksa sayaç <c>false</c>/0/boş, listeler ve seçici boş,
/// <c>requests</c> 404.</para>
/// <para><b>Okuma denetimi (Karar 18; §6, §12).</b> Liste ve arama en az bir satır döndürünce sayfa başına bir <c>ListViewed</c> olayı
/// yazılır (aktör, personel Id'si, yüzey, durum ya da aramada <c>search</c>, listelenen hareket Id'leri; sorgu yazılmaz;
/// <see cref="BankActor.From"/>); boş sayfa, sayaç,
/// seçici ve <c>requests</c> yazmaz (hareket metni ve IBAN döndürmezler). Kod ve metinler, maskeleme ve alan kuralları
/// <see cref="BankTransferReader"/>'dadır.</para>
/// <para>Uçlar <c>payments</c> ister (§6, Y08): bölümü olmayan eleman 403 <c>section-forbidden</c> alır (<see cref="PanelAccessFilter"/>). Hash, RawJson,
/// gönderen adı ve vergi özeti hiçbir zaman dönmez.</para>
/// </summary>
[ApiController]
[Route("api/panel/bank-transfers")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
[TypeFilter(typeof(PanelBankLicenseScopeFilter))]
public sealed class PanelBankTransfersController(
    BankTransferReader reader,
    LicenseDbContext db,
    CustomerIdResolver customerIds,
    IOptions<BankOptions> bank,
    BankPaymentDecisionService decisions) : ControllerBase
{
    /// <summary>Sayfanın en çok satırı ve varsayılanı (§6 <c>take=50</c>).</summary>
    public const int MaxTake = 50;

    /// <summary>Seçicinin en çok sonucu (§6); yöneticinin elle eşle kutusunda 10.</summary>
    public const int CustomerSearchMaxResults = 20;

    /// <summary>"Müşteri ödemesi değil" gerekçesinin teli, kebab (Karar 19); listenin döndürdüğü kodlarla aynı.</summary>
    private static readonly IReadOnlyDictionary<string, BankDismissReason> DismissReasons =
        new Dictionary<string, BankDismissReason>(StringComparer.Ordinal)
        {
            ["own-transfer"] = BankDismissReason.OwnTransfer,
            ["marketplace-payout"] = BankDismissReason.MarketplacePayout,
            ["refund"] = BankDismissReason.Refund,
            ["other"] = BankDismissReason.Other,
        };

    /// <summary>Geri alma gerekçesinin teli, kebab (S3b planı Karar 4; S3a Karar 19 emsali): olayın <c>ReasonCode</c>'u enum adıdır.</summary>
    private static readonly IReadOnlyDictionary<string, BankRevertReason> RevertReasons =
        new Dictionary<string, BankRevertReason>(StringComparer.Ordinal)
        {
            ["wrong-customer"] = BankRevertReason.WrongCustomer,
            ["not-customer-payment"] = BankRevertReason.NotCustomerPayment,
            ["bank-returned"] = BankRevertReason.BankReturned,
            ["data-subject-objection"] = BankRevertReason.DataSubjectObjection,
            ["other"] = BankRevertReason.Other,
        };

    /// <summary>Dekontun jetonunun teli (S3b Görev 9 eki K-9a): <c>requests</c>'in yazdığı dekont durumu
    /// (<see cref="BankReceiptDto.Status"/>), küçük harf; büyük-küçük harf duyarlı (ordinal).</summary>
    private static readonly IReadOnlyDictionary<string, PaymentStatus> ReceiptStatuses =
        new Dictionary<string, PaymentStatus>(StringComparer.Ordinal)
        {
            ["pending"] = PaymentStatus.Pending,
            ["approved"] = PaymentStatus.Approved,
        };

    /// <summary>Havale listesinin bir sayfası (sınıf özeti).</summary>
    [HttpGet]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> List([FromQuery] string? state, [FromQuery] string? cursor,
        [FromQuery] int take = MaxTake, CancellationToken ct = default)
    {
        var normalized = state?.Trim().ToLowerInvariant();
        if (normalized is null || !BankTransferReader.States.Contains(normalized))
            return Problem(title: "invalid-state",
                detail: "Liste awaiting, unmatched, approved ya da dismissed olmalı.", statusCode: StatusCodes.Status400BadRequest);

        var license = await PanelBankLicenseScopeFilter.ResolveAsync(HttpContext, reader, ct);
        if (license is not { } licenseId) return Ok(new BankTransferPage([], null));
        return Ok(await reader.ListAsync(licenseId, normalized, cursor, Math.Clamp(take, 1, MaxTake),
            BankActor.From(User, Request.Headers.UserAgent.ToString()), ct));
    }

    /// <summary>Sayaç (sınıf özeti): personelde Onaylananlar penceresi 48 saat.</summary>
    [HttpGet("count")]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> Count(CancellationToken ct)
    {
        var license = await PanelBankLicenseScopeFilter.ResolveAsync(HttpContext, reader, ct);
        return Ok(await reader.CountAsync(license, staff: User.IsOperator(), DateTimeOffset.UtcNow, ct));
    }

    /// <summary>Havale araması (sınıf özeti): banka lisansı yoksa 200 ve boş; hâl kapısı yok, kapsam listeninki.</summary>
    [HttpPost("search")]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> Search([FromBody] BankTransferSearchRequest request, CancellationToken ct)
    {
        var license = await PanelBankLicenseScopeFilter.ResolveAsync(HttpContext, reader, ct);
        if (license is not { } licenseId) return Ok(BankTransferSearchResult.Empty);
        return Ok(await reader.SearchAsync(licenseId, request.Q, request.Cursor, Math.Clamp(request.Take ?? MaxTake, 1, MaxTake),
            BankActor.From(User, Request.Headers.UserAgent.ToString()), ct));
    }

    /// <summary>"Başka müşteri" seçicisi (sınıf özeti): banka lisansı yoksa boş, <c>enabled</c> değilse 409.</summary>
    [HttpPost("customers")]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> Customers([FromBody] BankCustomerSearchRequest request, CancellationToken ct)
    {
        var license = await PanelBankLicenseScopeFilter.ResolveAsync(HttpContext, reader, ct);
        if (license is not { } licenseId) return Ok(Array.Empty<BankCustomerHitDto>());
        if (await ClosedAsync(licenseId, ct) is { } closed) return closed;
        var hits = await BankCustomerSearch.SearchAsync(db, licenseId, request.Q, CustomerSearchMaxResults, ct);
        return Ok(hits.Select(h => new BankCustomerHitDto(h.Id.ToString("N"), h.Username, h.Name, h.Platform)).ToList());
    }

    /// <summary>Seçilen kişinin istekleri (sınıf özeti): banka lisansı yoksa, hareket ya da müşteri banka lisansında değilse 404;
    /// <c>enabled</c> değilse ya da asıl kayıt silinmişse 409.</summary>
    /// <param name="id">Banka hareketi (<c>BankTransactionId</c>).</param>
    /// <param name="wpfCustomerId">Seçilen müşteri: projeksiyon Id'si (seçicinin hex'i ya da tireli), kopya da olabilir.</param>
    /// <param name="ct">İptal.</param>
    [HttpGet("{id:guid}/requests")]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> Requests(Guid id, [FromQuery] Guid wpfCustomerId, CancellationToken ct)
    {
        var tenant = User.GetTenantCustomerId();
        var license = await PanelBankLicenseScopeFilter.ResolveAsync(HttpContext, reader, ct);
        if (license is not { } licenseId) return NotFound();
        if (await ClosedAsync(licenseId, ct) is { } closed) return closed;
        if (await customerIds.LocateForTenantAsync(tenant, wpfCustomerId, ct) is not { } customer
            || customer.LicenseId != licenseId)
            return NotFound();
        if (await PurgedAsync(licenseId, customer.CanonicalId, ct)) return CustomerPurged();
        var requests = await reader.RequestsAsync(licenseId, id, customer.CanonicalId, DateTimeOffset.UtcNow, ct);
        return requests is null ? NotFound() : Ok(requests);
    }

    /// <summary>"Hayır" (sınıf özeti, "Karar uçları").</summary>
    /// <param name="id">Banka hareketi (<c>BankTransactionId</c>).</param>
    /// <param name="request">Karar jetonu ve istek kimliği.</param>
    /// <param name="ct">İptal.</param>
    [HttpPost("{id:guid}/decline")]
    [PanelAccess(PanelSection.Payments)]
    public Task<IActionResult> Decline(Guid id, [FromBody] BankDecisionRequest request, CancellationToken ct) =>
        DecideAsync(request.DecisionRevision, request.RequestId,
            (licenseId, revision, requestId, actor) => decisions.DeclineAsync(licenseId, id, revision, requestId, actor, ct), ct);

    /// <summary>"Müşteri ödemesi değil" (sınıf özeti, "Karar uçları"): gerekçe ve not burada doğrulanır.</summary>
    /// <param name="id">Banka hareketi (<c>BankTransactionId</c>).</param>
    /// <param name="request">Gerekçe, not, karar jetonu ve istek kimliği.</param>
    /// <param name="ct">İptal.</param>
    [HttpPost("{id:guid}/dismiss")]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> Dismiss(Guid id, [FromBody] BankDismissRequest request, CancellationToken ct)
    {
        if (request.Reason?.Trim().ToLowerInvariant() is not { } code || !DismissReasons.TryGetValue(code, out var reason))
            return Problem(title: "invalid-reason", detail: "Gerekçe own-transfer, marketplace-payout, refund ya da other olmalı.",
                statusCode: StatusCodes.Status400BadRequest);
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is not null && reason != BankDismissReason.Other)
            return Problem(title: "note-not-allowed", detail: "Not yalnız other gerekçesinde yazılır.",
                statusCode: StatusCodes.Status400BadRequest);
        if (note?.Length > BankPaymentDecisionService.DismissNoteMaxLength)
            return Problem(title: "note-too-long",
                detail: $"Not en çok {BankPaymentDecisionService.DismissNoteMaxLength} karakter olabilir.",
                statusCode: StatusCodes.Status400BadRequest);
        return await DecideAsync(request.DecisionRevision, request.RequestId,
            (licenseId, revision, requestId, actor) =>
                decisions.DismissAsync(licenseId, id, revision, requestId, reason, note, actor, ct), ct);
    }

    /// <summary>"Geri aç" (sınıf özeti, "Karar uçları").</summary>
    /// <param name="id">Banka hareketi (<c>BankTransactionId</c>).</param>
    /// <param name="request">Karar jetonu ve istek kimliği.</param>
    /// <param name="ct">İptal.</param>
    [HttpPost("{id:guid}/restore")]
    [PanelAccess(PanelSection.Payments)]
    public Task<IActionResult> Restore(Guid id, [FromBody] BankDecisionRequest request, CancellationToken ct) =>
        DecideAsync(request.DecisionRevision, request.RequestId,
            (licenseId, revision, requestId, actor) => decisions.RestoreAsync(licenseId, id, revision, requestId, actor, ct), ct);

    /// <summary>"Evet" (sınıf özeti, "Evet"): gövde, banka lisansı, hâl, müşteri, servis.</summary>
    /// <param name="id">Banka hareketi (<c>BankTransactionId</c>).</param>
    /// <param name="request">Seçilen müşteri, karar jetonu, istek kimliği, dekont kolu ve jetonu (dekontun ekranda görülen hâli),
    /// seçilen istekler.</param>
    /// <param name="ct">İptal.</param>
    [HttpPost("{id:guid}/confirm")]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> Confirm(Guid id, [FromBody] BankConfirmRequest request, CancellationToken ct)
    {
        var rows = request.PaymentRequests ?? [];
        if (!Guid.TryParse(request.WpfCustomerId, out var wpfCustomerId)
            || request.DecisionRevision is not { } revision || request.RequestId is not { } key || key == Guid.Empty
            || rows.Any(r => r?.Id is null || r.Version is null)
            || rows.Select(r => r.Id).Distinct().Count() != rows.Count
            || !TryReceiptStatus(request, out var receiptStatus))
            return Problem(title: "invalid-request",
                detail: "wpfCustomerId, decisionRevision ve requestId gerekli; seçilen her istek Id ve sürüm taşır, Id yinelenmez; "
                    + "receiptPaymentId varsa receiptStatus pending ya da approved, yoksa receiptStatus gönderilmez.",
                statusCode: StatusCodes.Status400BadRequest);
        var tenant = User.GetTenantCustomerId();
        var license = await PanelBankLicenseScopeFilter.ResolveAsync(HttpContext, reader, ct);
        if (license is not { } licenseId) return NotFound();
        if (await ClosedAsync(licenseId, ct) is { } closed) return closed;
        if (await customerIds.LocateForTenantAsync(tenant, wpfCustomerId, ct) is not { } customer
            || customer.LicenseId != licenseId)
            return NotFound();

        var input = new BankConfirmInput(customer.CanonicalId, revision, key, request.ReceiptPaymentId, receiptStatus,
            rows.Select(r => new RecordToken(r.Id.GetValueOrDefault(), r.Version.GetValueOrDefault())).ToList());
        return Reply(await decisions.ConfirmAsync(licenseId, id, input,
            BankActor.From(User, Request.Headers.UserAgent.ToString()), tenant, DataDestruction.ActorOf(User), ct));
    }

    /// <summary>Geri alma ve bağ kaldırma (sınıf özeti, "Geri alma"): gövde, banka lisansı, servis; hâl kapısı yok (üç hâlde de
    /// açık).</summary>
    /// <param name="id">Banka hareketi (<c>BankTransactionId</c>).</param>
    /// <param name="request">Gerekçe (kebab), karar jetonu (hareket duruyorsa zorunlu, servis sınar) ve istek kimliği.</param>
    /// <param name="ct">İptal.</param>
    [HttpPost("{id:guid}/revert")]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> Revert(Guid id, [FromBody] BankRevertRequest request, CancellationToken ct)
    {
        if (request.Reason?.Trim().ToLowerInvariant() is not { } code || !RevertReasons.TryGetValue(code, out var reason))
            return Problem(title: "invalid-reason",
                detail: "Gerekçe wrong-customer, not-customer-payment, bank-returned, data-subject-objection ya da other olmalı.",
                statusCode: StatusCodes.Status400BadRequest);
        if (request.RequestId is not { } key || key == Guid.Empty)
            return Problem(title: "invalid-request", detail: "requestId gerekli; hareket duruyorsa decisionRevision de.",
                statusCode: StatusCodes.Status400BadRequest);
        var license = await PanelBankLicenseScopeFilter.ResolveAsync(HttpContext, reader, ct);
        if (license is not { } licenseId) return NotFound();
        return RevertReply(await decisions.RevertAsync(licenseId, id, reason, request.DecisionRevision, key,
            BankActor.From(User, Request.Headers.UserAgent.ToString()), DataDestruction.ActorOf(User), ct));
    }

    /// <summary>Geri almanın yanıtının HTTP'si (sınıf özeti, "Geri alma"): 200 <see cref="BankRevertResultDto"/> (enum'lar küçük
    /// harf), 409 <c>already-decided</c> ya da <c>stale</c>, 400 <c>invalid-request</c>, 403 <c>revert-window</c>, 404.</summary>
    private IActionResult RevertReply(BankRevertReply reply) => reply.Kind switch
    {
        BankDecisionReplyKind.Ok => Ok(new BankRevertResultDto(reply.Decision?.ToString().ToLowerInvariant(),
            reply.DecisionRevision, reply.PaymentStatus!.Value.ToString().ToLowerInvariant(), reply.ShipmentDecisionKept,
            reply.Shipped, reply.RecipientPaysFlagSet)),
        BankDecisionReplyKind.AlreadyDecided => AlreadyDecided(reply.Decision, reply.DecisionRevision, reply.DecidedVia,
            reply.DecidedAt),
        BankDecisionReplyKind.Stale => Problem(title: "stale", detail: "Havale bu arada değişti; listeyi yenileyin.",
            statusCode: StatusCodes.Status409Conflict),
        BankDecisionReplyKind.InvalidRequest => Problem(title: "invalid-request",
            detail: "Hareket duruyor: decisionRevision gerekli.", statusCode: StatusCodes.Status400BadRequest),
        BankDecisionReplyKind.RevertWindow => Problem(title: "revert-window",
            detail: "Personel 48 saatten eski onayı geri alamaz; geri almayı hesap sahibi yapabilir.",
            statusCode: StatusCodes.Status403Forbidden),
        _ => NotFound(),
    };

    /// <summary>Dekontun jetonu (sınıf özeti, "Evet"; S3b Görev 9 eki K-9a): <c>receiptPaymentId</c> doluysa <c>receiptStatus</c>
    /// tam olarak <c>pending</c> ya da <c>approved</c> olmalı (<see cref="ReceiptStatuses"/>), boşsa <c>receiptStatus</c> gönderilmez
    /// (null; boş dize de tutmaz). Tutmazsa false: uç 400 <c>invalid-request</c> döner, hiçbir şey yazılmaz.</summary>
    /// <param name="request">"Evet"in gövdesi.</param>
    /// <param name="status">Eşlenen hâl; dekontsuz istekte ya da false'ta boş.</param>
    private static bool TryReceiptStatus(BankConfirmRequest request, out PaymentStatus? status)
    {
        status = null;
        if (request.ReceiptPaymentId is null) return request.ReceiptStatus is null;
        if (request.ReceiptStatus is null || !ReceiptStatuses.TryGetValue(request.ReceiptStatus, out var shown)) return false;
        status = shown;
        return true;
    }

    /// <summary>Karar uçlarının ortak yolu (sınıf özeti, "Karar uçları"): gövde, banka lisansı, hâl, servis ve yanıtın HTTP'si.</summary>
    /// <param name="decisionRevision">Gövdenin karar jetonu.</param>
    /// <param name="requestId">Gövdenin istek kimliği.</param>
    /// <param name="decide">Servis çağrısı: banka lisansı, jeton, istek kimliği ve aktörle.</param>
    /// <param name="ct">İptal.</param>
    private async Task<IActionResult> DecideAsync(int? decisionRevision, Guid? requestId,
        Func<Guid, int, Guid, BankActor, Task<BankDecisionReply>> decide, CancellationToken ct)
    {
        if (decisionRevision is not { } revision || requestId is not { } key || key == Guid.Empty)
            return Problem(title: "invalid-request", detail: "decisionRevision ve requestId gerekli.",
                statusCode: StatusCodes.Status400BadRequest);
        var license = await PanelBankLicenseScopeFilter.ResolveAsync(HttpContext, reader, ct);
        if (license is not { } licenseId) return NotFound();
        if (await ClosedAsync(licenseId, ct) is { } closed) return closed;

        return Reply(await decide(licenseId, revision, key, BankActor.From(User, Request.Headers.UserAgent.ToString())));
    }

    /// <summary>Karar servisinin yanıtının HTTP'si (sınıf özeti, "Karar uçları" ve "Evet").</summary>
    private IActionResult Reply(BankDecisionReply reply) => reply.Kind switch
    {
        BankDecisionReplyKind.Ok =>
            Ok(new BankDecisionResultDto(reply.Decision!.Value.ToString().ToLowerInvariant(), reply.DecisionRevision!.Value)),
        BankDecisionReplyKind.AlreadyDecided => AlreadyDecided(reply.Decision, reply.DecisionRevision, reply.DecidedVia,
            reply.DecidedAt),
        BankDecisionReplyKind.Stale => Problem(title: "stale", detail: "Havale bu arada değişti; listeyi yenileyin.",
            statusCode: StatusCodes.Status409Conflict),
        BankDecisionReplyKind.MatchingStopped => MatchingStopped(),
        BankDecisionReplyKind.QuestionsOff => QuestionsOff(),
        BankDecisionReplyKind.CustomerPurged => CustomerPurged(),
        BankDecisionReplyKind.InvalidRequest => Problem(title: "invalid-request",
            detail: "İstek bu havalenin durumuyla geçersiz.", statusCode: StatusCodes.Status400BadRequest),
        _ => NotFound(),
    };

    /// <summary>409 <c>already-decided</c> (sınıf özeti, "Karar uçları" ve "Geri alma"): kararın ne olduğu, revizyonu, nerede ve ne
    /// zaman verildiği (enum'lar küçük harf).</summary>
    private ObjectResult AlreadyDecided(PaymentMatchDecision? decision, int? revision, BankDecisionSurface? decidedVia,
        DateTimeOffset? decidedAt)
    {
        var conflict = Problem(title: "already-decided", detail: "Bu havale başka yerde yanıtlandı.",
            statusCode: StatusCodes.Status409Conflict);
        var extensions = ((ProblemDetails)conflict.Value!).Extensions;
        extensions["decision"] = decision?.ToString().ToLowerInvariant();
        extensions["decisionRevision"] = revision;
        extensions["decidedVia"] = decidedVia?.ToString().ToLowerInvariant();
        extensions["decidedAt"] = decidedAt;
        return conflict;
    }

    /// <summary>Karar uçlarının hâl kapısı (sınıf özeti, "Üç hâl"): <c>enabled</c>'da null, öbür hâllerde 409.</summary>
    private async Task<IActionResult?> ClosedAsync(Guid licenseId, CancellationToken ct) =>
        (await BankQuestionGate.ReadAsync(db, licenseId, bank.Value, ct)).State switch
        {
            BankQuestionState.Enabled => null,
            BankQuestionState.Stopped => MatchingStopped(),
            _ => QuestionsOff(),
        };

    /// <summary>409 <c>matching-stopped</c> (sınıf özeti, "Üç hâl"; KVKK K-6).</summary>
    private ObjectResult MatchingStopped() =>
        Problem(title: "matching-stopped", detail: "Banka bağlantısı durduruldu.", statusCode: StatusCodes.Status409Conflict);

    /// <summary>409 <c>questions-off</c> (sınıf özeti, "Üç hâl").</summary>
    private ObjectResult QuestionsOff() =>
        Problem(title: "questions-off", detail: "Havale soruları kapalı.", statusCode: StatusCodes.Status409Conflict);

    /// <summary>409 <c>wpf-customer-purged</c> (sınıf özeti, <c>requests</c> ve "Evet"; S3b planı Karar 4, 6): panelin yayıncı
    /// silmesindeki 410 <c>customer-purged</c>'dan ayrı ad.</summary>
    private ObjectResult CustomerPurged() =>
        Problem(title: "wpf-customer-purged", detail: "Müşteri silinmiş; başka müşteri seçin.",
            statusCode: StatusCodes.Status409Conflict);

    /// <summary>Asıl kayıt KVKK silmesiyle silinmiş mi (<c>PurgedAt</c> dolu; <c>requests</c>'in reddi, S3b planı Karar 4, 6).</summary>
    private Task<bool> PurgedAsync(Guid licenseId, Guid canonicalId, CancellationToken ct) =>
        db.WpfCustomerProjections.AsNoTracking()
            .AnyAsync(p => p.LicenseId == licenseId && p.Id == canonicalId && p.PurgedAt != null, ct);
}
