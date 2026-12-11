using Hangfire;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.WhatsApp;

namespace OrderDeck.LicenseServer.Services.Payments;

/// <summary>Ödeme kararının sonucu; HTTP karşılığını çağıran verir.</summary>
public enum PaymentDecisionOutcome
{
    /// <summary>Karar kaydedildi ve yan etkileri yürütüldü; kuyruk, etiket kaydı ve bildirim arızası yalnız uyarıdır. Etiketin
    /// telefon sorgusu istek jetonunu kullanır ve korumasızdır: istemci kayıttan sonra koparsa sonuç yerine istisna çıkar,
    /// karar yine kalıcıdır.</summary>
    Decided,

    /// <summary>Bu yayıncının böyle bir ödemesi yok.</summary>
    NotFound,

    /// <summary>Ödeme zaten karara bağlanmış ya da yarışan başka bir karar kazandı; veritabanına hiçbir şey yazılmadı, yan etki
    /// yok. Yarış kaybında ödeme bağlamda değişmiş hâlde kalır: aynı <c>LicenseDbContext</c> ile yeniden kaydedilmez.</summary>
    NotPending,

    /// <summary>Dekont onayında aynı tutarda, ±2 gün içinde, dekontun kişisinde banka kaynaklı onaylı ödeme var ve istek seçim
    /// taşımıyor ya da "Ayrı ödeme"nin gösterdiği adaylar güncel değil (banka havalesi spec'i 2026-10-10 §4.4; S3b planı Karar 11
    /// d): hiçbir şey yazılmadı, yan etki yok; güncel adaylar <see cref="ReceiptApprovalResult.Candidates"/>'tadır (409
    /// <c>bank-payment-choice-required</c>).</summary>
    BankChoiceRequired,

    /// <summary>"Aynı ödeme": dekont banka ödemesinin tekrarı sayılıp sabit gerekçeyle reddedildi, olay iki ödemeyi bağladı (§4.4);
    /// gölge bağdaştırma işi, etiket ve push yok (204).</summary>
    SameAsBank,

    /// <summary>Bayat seçim ya da iki denemede de eşzamanlı yazı (S3b planı Karar 11 d, f; kontrolcü kararı K-10a): "Aynı ödeme"nin
    /// taşıdığı Id güncel aday değil ya da kilitli okumada artık onaylı ve banka kaynaklı değil, ya da yeniden denenebilir hata iki
    /// kez düştü; hiçbir şey yazılmadı (409 <c>stale</c>).</summary>
    Conflict,
}

/// <summary>Dekont onayında Aynı/Ayrı ödeme seçimi (banka havalesi spec'i 2026-10-10 §4.4; S3b planı Karar 11 d; uç gövdesi
/// <c>bankChoice</c>, <c>bankPaymentIds</c>, kontrolcü kararı K-10a).</summary>
/// <param name="Same">"Aynı ödeme" (<c>same</c>); yanlışsa "Ayrı ödeme" (<c>separate</c>).</param>
/// <param name="BankPaymentIds">"Aynı"da tek Id: dekontun tekrarı olduğu banka ödemesi (güncel aday olmalı). "Ayrı"da ekranda
/// gösterilen adayların Id'leri (güncel adaylar bunların alt kümesi olmalı).</param>
public sealed record ReceiptBankChoice(bool Same, IReadOnlyList<Guid> BankPaymentIds);

/// <summary>Dekont onayının sonucu (<see cref="PaymentApprovalService.ApproveAsync"/>,
/// <see cref="BankPaymentDecisionService.ApproveReceiptAsync"/>).</summary>
/// <param name="Outcome">Sonucun türü.</param>
/// <param name="Candidates"><see cref="PaymentDecisionOutcome.BankChoiceRequired"/>'da güncel banka kaynaklı adaylar (ödeme anı,
/// eşitlikte Id sırasıyla); öbür sonuçlarda boş.</param>
public sealed record ReceiptApprovalResult(PaymentDecisionOutcome Outcome, IReadOnlyList<BankApprovedCandidate> Candidates);

/// <summary>
/// Dekont kararının (onay/ret) tek girişi (spec 2026-10-10 §4.1). Adımların sırası sözleşmedir:
/// <list type="number">
/// <item>Karar kaydı, <c>Payment.Status</c> eşzamanlılık jetonuyla: tek karar kazanır. Onayın yazımını ve banka yan etkilerini
/// (Aynı/Ayrı ödeme, sorunun dekontla kapanması, dekont tahsisi; §4.4, §2.7) karar servisi yapar
/// (<see cref="BankPaymentDecisionService.ApproveReceiptAsync"/>, S3b planı Görev 10, Karar 11); ret burada yazılır.</item>
/// <item>Yalnız onayda: gecikmeli gölge bağdaştırma (<see cref="ScheduleShadowReconcile"/>).</item>
/// <item>Müşterinin sohbetine otomatik etiket (<see cref="PaymentDecisionEffects.LabelAsync"/>; dekont yedek müşteri
/// vermez).</item>
/// <item>Shopper'a bildirim (<see cref="PaymentDecisionEffects.NotifyShopperAsync"/>).</item>
/// </list>
/// 2-4 yalnız kazanan karardan sonra çalışır ve onu geri almaz; "Aynı ödeme"de (<see cref="PaymentDecisionOutcome.SameAsBank"/>) ve
/// seçim istenen ya da bayat istekte hiçbiri koşmaz. Etiket ve bildirim ödeme kararının ortak etkileridir
/// (<see cref="PaymentDecisionEffects"/>, S3b planı Görev 8): havale onayı ("Evet") ikisini de kullanır, push'un metni ödemenin
/// kaynağından (banka satırında "Ödemen alındı.", tasarım §10, S3c planı Karar 3); adımlar ve sıraları burada aynıdır.
/// </summary>
public sealed class PaymentApprovalService
{
    private readonly LicenseDbContext _db;
    private readonly PaymentDecisionEffects _effects;
    private readonly ILogger<PaymentApprovalService> _log;
    private readonly IBackgroundJobClient _jobs;
    private readonly BankPaymentDecisionService _decisions;

    public PaymentApprovalService(
        LicenseDbContext db,
        PaymentDecisionEffects effects,
        ILogger<PaymentApprovalService> log,
        IBackgroundJobClient jobs,
        BankPaymentDecisionService decisions)
    {
        _db = db;
        _effects = effects;
        _log = log;
        _jobs = jobs;
        _decisions = decisions;
    }

    /// <summary>Dekont onayı (sınıf özeti): yazımı ve banka yan etkileri karar servisinde
    /// (<see cref="BankPaymentDecisionService.ApproveReceiptAsync"/>: bankasız lisansta bugünkü yol; banka lisansında Aynı/Ayrı
    /// araması, bayrak açıkken soru kapanışı ve tahsis). Yalnız onay yazıldıysa (<see cref="PaymentDecisionOutcome.Decided"/>)
    /// commit'ten sonra bugünkü sırayla gölge bağdaştırma işi, etiket (yedeksiz) ve push.</summary>
    /// <param name="customerId">Yayıncının (lisans sahibinin) kimliği; personel oturumunda da odur
    /// (<c>TenantClaims.GetTenantCustomerId</c>).</param>
    /// <param name="operatorId">Personel oturumunda personelin Id'si (<c>TenantClaims.GetOperatorId</c>), sahipte boş: onayın
    /// <c>ApprovedByOperatorId</c>'si ve banka olaylarının aktörü (personel <c>Staff</c>, sahip <c>Owner</c>; yüzey
    /// <see cref="BankDecisionSurface.ReceiptApproval"/>).</param>
    /// <param name="choice">Aynı/Ayrı ödeme seçimi; gövdesiz istekte boş.</param>
    public async Task<ReceiptApprovalResult> ApproveAsync(Guid paymentId, Guid customerId, Guid? operatorId,
        ReceiptBankChoice? choice, CancellationToken ct)
    {
        var actor = new BankActor(operatorId is null ? BankDecisionActorKind.Owner : BankDecisionActorKind.Staff, operatorId,
            BankDecisionSurface.ReceiptApproval);
        var result = await _decisions.ApproveReceiptAsync(paymentId, customerId, choice, actor, ct);
        if (result.Outcome != PaymentDecisionOutcome.Decided) return result;

        // Onay commit edildi. Ölçüm etiket ve bildirimden ÖNCE zamanlanır (bkz. ScheduleShadowReconcile). Ödeme karar servisinin
        // izlediği satırdır (aynı kapsamlı bağlam): okuma yinelenmez.
        ScheduleShadowReconcile(paymentId);
        var payment = await _db.Payments.FindAsync([paymentId], ct)
            ?? throw new InvalidOperationException("Onaylanan dekont izleyicide yok.");
        await _effects.LabelAsync(payment, customerFallback: null, WaLabelEvent.PaymentApproved, ct);
        await _effects.NotifyShopperAsync(payment, approved: true, ct);
        return result;
    }

    /// <summary>Onay damgası (banka havalesi spec'i 2026-10-10 §2.3, §11.1; S3b planı Görev 9-10, Karar 10, 11 h): durum
    /// <c>Approved</c>, onayın anı, onaylayan kiracı, personelde personel, onayın kaynağı ve güncelleme anı, tek anla. Yalnız bu
    /// alanları yazar; jeton (<c>Status</c>) çağıranın izlenen okumasının değeridir, kaydı çağıran yapar. Havale onayının "Bu dekontu
    /// onayla" kolu (<see cref="PaymentApprovalSource.BankHuman"/>, <see cref="Bank.BankPaymentDecisionService.ConfirmAsync"/>) ve
    /// düz dekont onayı (<see cref="PaymentApprovalSource.ReceiptHuman"/>,
    /// <see cref="Bank.BankPaymentDecisionService.ApproveReceiptAsync"/>) çağırır. Karar işlemlerinde ("Bu dekontu onayla" ve banka
    /// lisansında dekont onayının işlemli kaydı) ödemenin güncelleme anı kayıttan hemen önce yeniden damgalanır
    /// (<c>BankPaymentDecisionService.StampPaymentsAtSave</c>; son inceleme bulgusu B2): orada onayın anından biraz sonradır. Canlı
    /// dekont onaylarında (bankasız lisans; bayrağı kapalı, adaysız banka lisansı) ikisi eşittir.</summary>
    /// <param name="p">İzlenen ödeme.</param>
    /// <param name="tenant">Kiracı (lisans sahibi): <c>ApprovedByCustomerId</c>.</param>
    /// <param name="operatorId">Personel onayında personel, sahipte boş.</param>
    /// <param name="source">Onayın kaynağı.</param>
    /// <param name="now">Onayın anı.</param>
    public static void StampApproval(Payment p, Guid tenant, Guid? operatorId, PaymentApprovalSource source, DateTimeOffset now)
    {
        p.Status = PaymentStatus.Approved;
        p.ApprovedAt = now;
        p.ApprovedByCustomerId = tenant;
        p.ApprovedByOperatorId = operatorId;
        p.ApprovalSource = source;
        p.UpdatedAt = now;
    }

    /// <param name="customerId">Bkz. <see cref="ApproveAsync"/>.</param>
    /// <param name="reason">Serbest metin; boşsa gerekçesiz ret, 500 karakterden uzunu kesilir.</param>
    public async Task<PaymentDecisionOutcome> RejectAsync(
        Guid paymentId, Guid customerId, string? reason, CancellationToken ct)
    {
        var payment = await _db.Payments
            .Include(p => p.License)
            .FirstOrDefaultAsync(p => p.Id == paymentId && p.License.CustomerId == customerId, ct);
        if (payment is null) return PaymentDecisionOutcome.NotFound;

        if (payment.Status != PaymentStatus.Pending)
            return PaymentDecisionOutcome.NotPending;

        reason = (reason ?? "").Trim();
        if (reason.Length > 500) reason = reason[..500];

        var now = DateTimeOffset.UtcNow;
        payment.Status = PaymentStatus.Rejected;
        payment.RejectedAt = now;
        payment.RejectedByCustomerId = customerId;
        payment.RejectReason = reason.Length > 0 ? reason : null;
        payment.UpdatedAt = now;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Status jetonu (bkz. LicenseDbContext): biz okuduktan sonra yarışan başka bir karar kazandı. Etiket/push yalnız
            // kazanandan gider; pending kontrolündeki sonucun aynısı, istemci iki durumu ayırt etmek zorunda değil.
            return PaymentDecisionOutcome.NotPending;
        }

        await _effects.LabelAsync(payment, customerFallback: null, WaLabelEvent.PaymentRejected, ct);
        await _effects.NotifyShopperAsync(payment, approved: false, ct);
        return PaymentDecisionOutcome.Decided;
    }

    /// <summary>
    /// Gölge banka eşleştirmesi ölçümü (spec 2026-09-25 §6): onayı gölge öneriyle bağdaştıran işi
    /// <see cref="PaymentMatchReconcileJob.ApprovalDelay"/> sonrasına zamanlar — dekontun kendi havalesi çekilmeden
    /// koşsaydı aynı tutarlı başka bir havaleyi bağlardı. Onay isteğinde KOŞMAZ: eşleştirme onayı yavaşlatmamalı, hatası
    /// onayı düşürmemeli. Ödeme SaveChanges'inden SONRA: commit olmamış onay için koşan iş "onaylı değil" diye çıkardı.
    /// Etiket ve bildirimden ÖNCE: onlar istek jetonunu kullanır, etiketin telefon sorgusu da try dışında; istemci commit'ten
    /// sonra koparsa ya da o sorgu atarsa eylem orada biter ve onay Faz 2 ölçümünden sessizce düşerdi (ne iş, ne gap, ne
    /// günlük). Ret bağlanmaz (aynı bölüm, "ret öğretmez").
    /// </summary>
    private void ScheduleShadowReconcile(Guid paymentId)
    {
        try
        {
            _jobs.Schedule<PaymentMatchReconcileJob>(j => j.RunAsync(paymentId, CancellationToken.None),
                PaymentMatchReconcileJob.ApprovalDelay);
        }
        catch (Exception ex)
        {
            // Onay COMMIT EDİLDİ; kuyruk arızası onu geri almaz, 500 göstermek yalan olur. Bu onay ölçümden düşer (gap de
            // yazılmaz). Mesaj DEĞİL yalnız tür adı: kuyruk deposunun istisnası bağlantı ayrıntısı taşıyabilir.
            _log.LogWarning("Gölge eşleştirme işi zamanlanamadı (ödeme {PaymentId}): {ErrorType}",
                paymentId, ex.GetType().Name);
        }
    }
}
