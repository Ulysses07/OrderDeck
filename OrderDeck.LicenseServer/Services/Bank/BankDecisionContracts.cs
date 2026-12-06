using System.Security.Claims;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Havale uçlarını çağıran (banka havalesi spec'i 2026-10-10 §2.6, §11.1; S3a planı Görev 15, 17): olay satırının aktörü, personel
/// Id'si ve yüzeyi. Okuma denetimi (<c>ListViewed</c>, Karar 18) ve karar olayları (decline, dismiss, restore, "Evet", geri alma,
/// tahsis geri alması) aynı kuralla yazar (<see cref="From"/>); kararın yüzeyi satırın <c>DecidedVia</c>'sı da olur. Dekont onayının
/// olayları (<see cref="Payments.PaymentApprovalService.ApproveAsync"/>) aktörü ve personel Id'sini aynı kuralla, yüzeyi iki aktörde de
/// <see cref="BankDecisionSurface.ReceiptApproval"/> ile yazar; dekontla kapanan sorunun <c>DecidedVia</c>'sı da odur.
/// </summary>
/// <param name="Kind">Personel <see cref="BankDecisionActorKind.Staff"/>, sahip <see cref="BankDecisionActorKind.Owner"/> (WPF tenant
/// jetonuyla çağırır, kararı sahibindir).</param>
/// <param name="OperatorId">Personelin Id'si (<see cref="TenantClaims.GetOperatorId"/>); sahipte boş.</param>
/// <param name="Surface">Uçlarda (<see cref="From"/>) personel hep <see cref="BankDecisionSurface.Panel"/>; sahip User-Agent'ında WPF
/// sürümü varsa <see cref="BankDecisionSurface.Wpf"/>, yoksa <see cref="BankDecisionSurface.Panel"/>. Dekont onayında hep
/// <see cref="BankDecisionSurface.ReceiptApproval"/>.</param>
public sealed record BankActor(BankDecisionActorKind Kind, Guid? OperatorId, BankDecisionSurface Surface)
{
    /// <summary>İsteğin aktörü: operatör jetonu personeldir (stok personeli uçlara hiç giremez), değilse sahiptir; sahibin yüzeyi
    /// User-Agent'taki WPF sürümünden (<see cref="ClientVersion.RawFromUserAgent"/>, etkinleştirmenin ayrıştırıcısı).</summary>
    public static BankActor From(ClaimsPrincipal user, string? userAgent) =>
        user.IsOperator()
            ? new BankActor(BankDecisionActorKind.Staff, user.GetOperatorId(), BankDecisionSurface.Panel)
            : new BankActor(BankDecisionActorKind.Owner, null,
                ClientVersion.RawFromUserAgent(userAgent) is null ? BankDecisionSurface.Panel : BankDecisionSurface.Wpf);
}

/// <summary>Karar ucunun sonucunun türü (banka havalesi spec'i 2026-10-10 §3 "Jeton, requestId ve 409"; S3a planı Görev 17, Karar 3,
/// 6, 16; S3b planı Karar 4): uç onu HTTP yanıtına çevirir.</summary>
public enum BankDecisionReplyKind
{
    /// <summary>Karar yazıldı ya da aynı <c>requestId</c>'nin ilk yanıtı (200; yinelenen istek hiçbir şey yazmaz).</summary>
    Ok,

    /// <summary>Gönderilen revizyon güncel değil ve satır <c>Awaiting</c> değil: karar başka yerde verildi (409
    /// <c>already-decided</c>; uzantılar kararın ne olduğu, revizyonu, nerede ve ne zaman verildiği).</summary>
    AlreadyDecided,

    /// <summary>Revizyon güncel değil ve satır <c>Awaiting</c> (revizyonu sistem artırdı), geçersiz geçiş, karar katmanına girmemiş
    /// satır, "Evet"te dekonta bağlı satır, canlı kira, listede olmayan veya sürümü değişmiş istek ya da dekont kolunda havalenin
    /// aday dekontu olmayan veya okunan hâli ekranda görülenden (dekontun jetonu, <see cref="BankConfirmInput.ReceiptStatus"/>) farklı
    /// dekont (S3b planı Karar 10, Görev 9 eki K-9a; her denemede sınanır), ya da iki denemede de eşzamanlı yazı (409 <c>stale</c>):
    /// liste yenilenir, "başka yerde yanıtlandı" denmez.</summary>
    Stale,

    /// <summary>Lisans <c>stopped</c> (409 <c>matching-stopped</c>; KVKK K-6).</summary>
    MatchingStopped,

    /// <summary>Lisans <c>off</c> (409 <c>questions-off</c>).</summary>
    QuestionsOff,

    /// <summary>Hareket yok ya da banka lisansında değil (404, Karar 16); "Evet"te müşteri lisansta yok.</summary>
    NotFound,

    /// <summary>Seçilen müşterinin ya da "Bu dekontun havalesi"nde kararın müşterisinin (dekontunki, S3b planı Karar 10) asıl kaydı
    /// KVKK silmesiyle silinmiş (<c>PurgedAt</c> dolu; S3b planı Karar 4, 6): 409 <c>wpf-customer-purged</c>, hiçbir şey yazılmaz.
    /// Panelin yayıncı silmesindeki 410 <c>customer-purged</c>'dan ayrı ad.</summary>
    CustomerPurged,

    /// <summary>İstek bu havalenin ancak serviste belli olan durumuyla geçersiz (400 <c>invalid-request</c>; S3b planı Karar 4):
    /// seçilen istekli "Bu dekontun havalesi", hareket varken revizyonsuz geri alma. Gövdenin biçim hatası ucun kendi 400'üdür.</summary>
    InvalidRequest,

    /// <summary>Personel 48 saatten eski onayı geri alamaz (403 <c>revert-window</c>; S3b planı Karar 16, tasarım §7): onayın anı
    /// banka kaynaklı ödemede <c>ApprovedAt</c>, <c>ClosedByReceipt</c>'te <c>DecidedAt</c>. Hiçbir şey yazılmaz.</summary>
    RevertWindow,
}

/// <summary>Karar ucunun sonucu (<c>BankPaymentDecisionService.DeclineAsync</c>, <c>DismissAsync</c>, <c>RestoreAsync</c>,
/// <c>ConfirmAsync</c>).</summary>
/// <param name="Kind">Sonucun türü.</param>
/// <param name="Decision"><see cref="BankDecisionReplyKind.Ok"/>'ta yazılan karar (yinelenen istekte ilk yanıtınki),
/// <see cref="BankDecisionReplyKind.AlreadyDecided"/>'da satırın kararı; öbürlerinde boş.</param>
/// <param name="DecisionRevision">Kararla aynı kuralla: yeni ya da satırın revizyonu.</param>
/// <param name="DecidedVia">Kararın verildiği yer (satırın <c>DecidedVia</c>'sı ya da ilk yanıtın olayının yüzeyi).</param>
/// <param name="DecidedAt">Kararın anı: hareketin son karar olayından (Karar 5; S3b planı Karar 19:
/// <c>BankDecisionActions.DecisionActions</c>, karar dışı olay sayılmaz; satırın <c>DecidedAt</c>'i dekont ya da elle bağın anıdır,
/// insan kararları onu yazmaz).</param>
/// <param name="Replayed">Yanıt aynı <c>requestId</c>'nin ilk yanıtıdır (hareketin olayından), bu istek hiçbir şey yazmadı
/// (S3b planı Karar 5): commit sonrası etkiler (etiket, push, yeniden değerlendirme) yalnız yeni yazımda koşar (tasarım §3).
/// Öbür sonuçlarda yanlış.</param>
public sealed record BankDecisionReply(BankDecisionReplyKind Kind, PaymentMatchDecision? Decision, int? DecisionRevision,
    BankDecisionSurface? DecidedVia, DateTimeOffset? DecidedAt, bool Replayed = false);

/// <summary>Geri almanın ve bağ kaldırmanın sonucu (<c>BankPaymentDecisionService.RevertAsync</c>; tasarım §6 <c>revert</c>, §11.2,
/// §11.3; S3b planı Görev 12, 13, Karar 13, 14, 15, 16). Uç onu HTTP yanıtına çevirir: <see cref="BankDecisionReplyKind.Ok"/> 200
/// <c>{decision, decisionRevision, paymentStatus, shipmentDecisionKept, shipped}</c>. Hareket silinmişse ödeme yolu koşar (Karar 15):
/// 200'de karar ve revizyon boş (karar satırı hareketle silindi), <see cref="DecidedVia"/> geri alanın yüzeyi; aynı onayı geri alan
/// kaybeden ikinci istek <see cref="BankDecisionReplyKind.AlreadyDecided"/> alır (409 <c>already-decided</c>; karar ve revizyon boş,
/// yüzey ve an hareketin son <c>Reverted</c> olayından); ödeme de olay da yoksa <see cref="BankDecisionReplyKind.NotFound"/> (404).
/// Onaylananlar'da hareketi silinmiş onay "banka hareketi silindi" (<c>transactionDeleted</c>) ve revizyonsuz döner; geri almadan sonra
/// listeden kalkar (S3b planı Görev 15).</summary>
/// <param name="Kind">Sonucun türü: <see cref="BankDecisionReplyKind.Ok"/>, <see cref="BankDecisionReplyKind.AlreadyDecided"/>,
/// <see cref="BankDecisionReplyKind.Stale"/>, <see cref="BankDecisionReplyKind.NotFound"/>,
/// <see cref="BankDecisionReplyKind.InvalidRequest"/> ya da <see cref="BankDecisionReplyKind.RevertWindow"/> (geri alma üç hâlde de
/// açıktır: hâl 409'u dönmez).</param>
/// <param name="Decision"><see cref="BankDecisionReplyKind.Ok"/>'ta satırın yeni kararı (<c>Unmatched</c>; yinelenen istekte ilk
/// yanıtınki), <see cref="BankDecisionReplyKind.AlreadyDecided"/>'da satırın kararı; öbürlerinde boş.</param>
/// <param name="DecisionRevision">Kararla aynı kuralla: yeni ya da satırın revizyonu.</param>
/// <param name="PaymentStatus">Geri alınan ödemenin yeni hâli: banka satırı <c>Rejected</c>, "Evet" dekontu <c>Pending</c>, bağ
/// kaldırmada dekontun değişmeyen <c>Approved</c>'ı; yalnız <see cref="BankDecisionReplyKind.Ok"/>'ta.</param>
/// <param name="ShipmentDecisionKept">Geri alınan adımlardan birinde verilmiş kargo kararı var (S3b'de yer tutucu: adımın kararı
/// doluysa doğru; S3d yeniden tanımlar, kargo bağı ve kararın etkisi koşucuda).</param>
/// <param name="Shipped">Adımın kurduğu bağın dosyası kargolanmış (verisi S3d; S3b'de hep yanlış).</param>
/// <param name="DecidedVia">Kararın verildiği yer (satırın <c>DecidedVia</c>'sı ya da ilk yanıtın olayının yüzeyi).</param>
/// <param name="DecidedAt">Kararın anı: yeni yazımda geri almanın anı, ilk yanıtta olayın, <c>already-decided</c>'da hareketin son
/// karar olayının anı (S3b planı Karar 19; hareketi silinmiş onayda son <c>Reverted</c> olayının).</param>
/// <param name="Replayed">Yanıt aynı <c>requestId</c>'nin ilk yanıtıdır (<c>Reverted</c> olayından), bu istek hiçbir şey yazmadı:
/// commit sonrası etiket yalnız yeni yazımda koşar (S3b planı Karar 5).</param>
public sealed record BankRevertReply(BankDecisionReplyKind Kind, PaymentMatchDecision? Decision, int? DecisionRevision,
    PaymentStatus? PaymentStatus, bool ShipmentDecisionKept, bool Shipped, BankDecisionSurface? DecidedVia,
    DateTimeOffset? DecidedAt, bool Replayed);

/// <summary>Tek tahsisin geri alınmasının sonucunun türü (<c>BankPaymentDecisionService.ReverseAllocationAsync</c>; tasarım §6
/// <c>allocations/{id}/reverse</c>; S3b planı Görev 14, Karar 17): uç onu HTTP yanıtına çevirir. Uç üç hâlde de açıktır (§2.7): hâl
/// 409'u yoktur.</summary>
public enum AllocationReverseKind
{
    /// <summary>Tahsis geri alındı ya da aynı <c>requestId</c>'nin ilk yanıtı (200; yinelenen istek hiçbir şey yazmaz).</summary>
    Ok,

    /// <summary>Tahsis yok, kiracının lisansında değil ya da türü <c>Payment</c> değil (404; ödemesiz türler S5'e dek yazılmaz).</summary>
    NotFound,

    /// <summary>Tahsisin ödemesi bankadan onaylanmış (onaylı ∧ <c>BankHuman</c>/<c>BankAuto</c>: banka satırı ya da "Evet" dekontu;
    /// S3b planı Karar 11 a): tahsisi yalnız havale onayının geri alınmasıyla geri alınır (409 <c>use-bank-revert</c>, §6: kargo adımı
    /// ve fazla ona bağlıdır). Hiçbir şey yazılmaz.</summary>
    UseBankRevert,

    /// <summary>Tahsis başka bir istekle geri alınmış ya da iki denemede de eşzamanlı bir yazıyla çakıştı (409 <c>stale</c>): liste
    /// yenilenir.</summary>
    Stale,
}

/// <summary>Tek tahsisin geri alınmasının sonucu (<c>BankPaymentDecisionService.ReverseAllocationAsync</c>; tasarım §6; S3b planı
/// Görev 14, Karar 17). Uç <see cref="AllocationReverseKind.Ok"/>'u 200 <c>{allocationId, reversedAt}</c>'ye çevirir.</summary>
/// <param name="Kind">Sonucun türü.</param>
/// <param name="AllocationId"><see cref="AllocationReverseKind.Ok"/>'ta geri alınan tahsis; öbürlerinde boş.</param>
/// <param name="ReversedAt"><see cref="AllocationReverseKind.Ok"/>'ta geri almanın anı (tahsisin <c>ReversedAt</c>'i; yinelenen
/// istekte ilk yanıtınki, <c>AllocationReversed</c> olayından); öbürlerinde boş.</param>
public sealed record AllocationReverseReply(AllocationReverseKind Kind, Guid? AllocationId, DateTimeOffset? ReversedAt);

/// <summary>"Evet"in girdisi (<c>BankPaymentDecisionService.ConfirmAsync</c>; tasarım §6 <c>confirm</c>, S3b planı Karar 5): uç gövdeyi
/// doğrulayıp müşteriyi kiracının banka lisansında bulduktan sonra kurar.</summary>
/// <param name="CustomerId">Seçilen müşteri (uçta asıl kayda çözülmüş; servis deneme içinde yeniden çözer: birleştirme yarışı,
/// Karar 6).</param>
/// <param name="Revision">Ekranda görülen karar jetonu.</param>
/// <param name="RequestId">İstemcinin ürettiği istek kimliği; yinelenen istek ilk yanıtı alır.</param>
/// <param name="ReceiptPaymentId">Dekont kolu ("Bu dekontu onayla", "Bu dekontun havalesi"; S3b planı Görev 9, Karar 10); düz "Evet"te
/// boş.</param>
/// <param name="ReceiptStatus">Dekontun ekranda görülen hâli (telin <c>receiptStatus</c>'u: <see cref="PaymentStatus.Pending"/> ya da
/// <see cref="PaymentStatus.Approved"/>): dekontun jetonu (Görev 9 eki K-9a), <paramref name="ReceiptPaymentId"/> ile birlikte dolu ya
/// da boş (uç ikisini birlikte doğrular). Her denemede dekontun okunan hâliyle karşılaştırılır; farklıysa 409 <c>stale</c>, hiçbir şey
/// yazılmaz. Jetonsuz dekont kolu hiçbir hâlle eşleşmez.</param>
/// <param name="Requests">Seçilen istekler sürümleriyle (<c>PaymentRequestRecord.Version</c>): her biri seçilen kişinin listesinde ve
/// sürümü eşit olmalı, değilse 409 <c>stale</c>; Id'ler yinelenmez (uç 400 döner).</param>
public sealed record BankConfirmInput(Guid CustomerId, int Revision, Guid RequestId, Guid? ReceiptPaymentId,
    PaymentStatus? ReceiptStatus, IReadOnlyList<RecordToken> Requests);
