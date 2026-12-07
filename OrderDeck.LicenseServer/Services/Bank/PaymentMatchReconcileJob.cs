using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Dekont onayından sonra gecikmeli bağdaştırma (spec §6; banka havalesi spec'i 2026-10-10 §4.4). Onay isteği bağdaştırmayı
/// beklemez ve onun hatasıyla düşmez: <c>PaymentApprovalService.ApproveAsync</c> onay kaydedildikten sonra bu işi
/// <see cref="ApprovalDelay"/> sonrasına zamanlar.
/// <para>Yalnız hâlâ Approved olan ödeme ve eşleştirmeye açık Obifin bağlantısı
/// (<see cref="ObifinConnectionService.MatchingActive"/>) olan lisans işlenir: bağlantısız lisansta banka hareketi yoktur, her
/// onay anlamsız bir NoCandidate gap'i yazıp ölçümü kirletirdi. Durdurulmuş ya da yerel verisi silinmiş bağlantıda saklı hareket
/// işlenmez (KVKK K-6); verisi silinmiş bağlantıda her onay yeni bir gap yazardı.</para>
/// <para><b><c>enabled</c> dalı (tasarım §4.4: "<c>enabled</c> iken aynı doğrulama kuralına uyar"; S3b planı Görev 11, Karar 12).</b>
/// İş önce karar servisine sorar (<see cref="BankPaymentDecisionService.ReconcileReceiptAsync"/>). Lisans <c>enabled</c> ve onay
/// bağdaştırmasının tek adayı <c>Since</c>'ten yeniyse servis yazar, adayın hareketinde işlem ve paylaşımlı karar kilidi içinde:
/// doğrulanmış bağda (öneri dekontun kişisi ya da gönderen adı açıklamada; yöneticinin kaldırdığı bağ değil) ya da aynı kişiye elle
/// karar verilmiş <c>None</c> satırda bağ, IBAN (<c>HumanApproval</c>), <c>ClosedByReceipt</c> ve <c>Evaluated</c> olayı tek kayıtta
/// (ara <c>None</c> satırı yok, tarama beklenmez); doğrulanmamış ya da yöneticinin kaldırdığı adayda bağ kurulmaz, dekont
/// <c>AmbiguousCandidates</c> gap'ine düşer; arada planın tek adayı başka bir harekete dönerse ya da aday silinirse servis kapıyı ve
/// planı yeni aday için baştan okur. Öbür hâllerde (lisans <c>enabled</c> değil, aday yok ya da birden çok, aday <c>Since</c>'ten
/// eski) bugünkü gölge bağdaştırma koşar (<see cref="PaymentMatchReconciler.ReconcileApprovalAsync"/>): satır karar katmanının dışında
/// bağlanır ya da dekont gap'e düşer. Taramanın 1b'sinin "önceden dekonta bağlanmış <c>None</c> satır" dalı bayrak kapalıyken
/// kurulmuş bağlar ve şu bilinen kalıntı için yedek kalır: <c>enabled</c> lisansta servis false döndükten sonra gölge yolu planı
/// kilitsiz yeniden okur; arada bir değerlendirme adaylardan birini karar katmanına alırsa ya da sink'i henüz koşmamış yeni bir havale
/// gelirse gölge planda <c>Since</c>'ten yeni tek aday kalabilir ve gölge bağ ona doğrulanmamış bağı da kurar. 1b doğrulanmamış bağı
/// çözer, dekontun gap'i yoksa nedeni <c>UnlinkedByAdmin</c> olur (karar servisinin sınıf özeti; pencereyi kapatmak Karar 12'yi
/// değiştirir).</para>
/// <para>İdempotent (ödemenin gap'i ya da bağlı eşleşmesi varsa, ya da ödeme bir harekete bağlıysa bir şey yazılmaz; bkz.
/// <see cref="PaymentMatchReconciler.PlanApprovalAsync"/>): Hangfire yeniden denemesi ve çift teslim güvenli. Gölge yolda ikinci
/// eşzamanlılık çakışmasında bağdaştırıcı uyarı loglayıp vazgeçer, iş başarıyla biter. <c>enabled</c> dalı yazamazsa (iki denemede de
/// çakıştı ya da plan yine değişti) gölge yola düşülmez: servis <see cref="ReceiptReconcileConflictException"/> fırlatır, iş başarısız
/// olur ve Hangfire yeniden dener.</para></summary>
[AutomaticRetry(Attempts = 3)]
public sealed class PaymentMatchReconcileJob
{
    /// <summary>İş onaydan bu kadar sonra koşar. Dekontun kendi havalesi onay anında çoğu zaman henüz çekilmemiştir (çekim
    /// 5 dakikada bir, üstüne Obifin'in ve bankanın kayıt gecikmesi). Hemen koşsaydı, sabit fiyatlı satışta sık görülen
    /// aynı tutarlı BAŞKA bir müşterinin havalesi tek aday olarak bu dekonta bağlanırdı: öneri doğruyken Contradicted
    /// sayılır, ölçüm iz bırakmadan bozulurdu. Beklenince iki havale de adaydır; gönderen adı ayırır ya da dekont gap'e
    /// düşer. Bundan da geç gelen havale gap çözümüyle bağlanır.</summary>
    public static readonly TimeSpan ApprovalDelay = TimeSpan.FromMinutes(20);

    private readonly LicenseDbContext _db;
    private readonly PaymentMatchReconciler _reconciler;
    private readonly BankPaymentDecisionService _decisions;
    private readonly ILogger<PaymentMatchReconcileJob> _log;

    public PaymentMatchReconcileJob(LicenseDbContext db, PaymentMatchReconciler reconciler, BankPaymentDecisionService decisions,
        ILogger<PaymentMatchReconcileJob> log)
    {
        _db = db; _reconciler = reconciler; _decisions = decisions; _log = log;
    }

    public async Task RunAsync(Guid paymentId, CancellationToken ct)
    {
        var payment = await _db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == paymentId, ct);
        if (payment is null || payment.Status != PaymentStatus.Approved)
        {
            _log.LogInformation("Gölge bağdaştırma atlandı: ödeme {PaymentId} yok ya da onaylı değil", paymentId);
            return;
        }
        // KVKK K-6: durdurulmuş ya da yerel verisi silinmiş bağlantının lisansında dekont bağdaştırılmaz
        // (ObifinConnectionService.MatchingActive). Bağlantısız lisansta da koşulmaz: banka hareketi yoktur, her onay anlamsız bir
        // NoCandidate gap'i yazıp ölçümü kirletirdi.
        if (await ObifinConnectionService.MatchingStateAsync(_db, payment.LicenseId, ct) != true) return;
        // enabled dalı (Karar 12); dalın hâli değilse bugünkü gölge yolu. Dal yazamazsa istisna buradan çıkar (Hangfire yeniden dener).
        if (await _decisions.ReconcileReceiptAsync(paymentId, ct)) return;
        await _reconciler.ReconcileApprovalAsync(payment, ct);
    }
}
