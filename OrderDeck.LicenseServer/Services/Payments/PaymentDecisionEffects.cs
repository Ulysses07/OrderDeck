using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Services.WhatsApp;

namespace OrderDeck.LicenseServer.Services.Payments;

/// <summary>
/// Ödeme kararının commit sonrası etkileri (banka havalesi spec'i 2026-10-10 §4.1; S3b planı Görev 8): müşterinin sohbetine
/// otomatik etiket ve shopper'a bildirim. Dekont kararı (<see cref="PaymentApprovalService"/>) ve havale onayı ("Evet",
/// <see cref="Bank.BankPaymentDecisionService.ConfirmAsync"/>) aynı yerden çağırır: kod kopyalansaydı iki yol zamanla ayrışırdı.
/// Adımların sırası çağıranındır; dekont kararının sırası (kayıt, gecikmeli iş, etiket, push) değişmez.
/// <para>Yalnız karar kaydı commit edildikten SONRA çağrılır: etiket yazılamasa ya da bildirim gitmese bile karar yerinde kalır.
/// Etiket kaydının ve bildirimin arızası uyarıdır, çağırana çıkmaz. Etiketin telefon sorgusu istek jetonunu kullanır ve
/// korumasızdır (bugünkü davranış): istemci kayıttan sonra koparsa istisna çağırana çıkar, karar yine kalıcıdır.</para>
/// </summary>
public sealed class PaymentDecisionEffects(
    LicenseDbContext db,
    INotificationSender push,
    LabelRuleApplier labels,
    ILogger<PaymentDecisionEffects> log)
{
    /// <summary>
    /// Karar sonrası müşterinin WhatsApp sohbetine otomatik etiket. Telefon kaynağı <c>Shopper.Phone</c>. ShopperId yoksa
    /// (eski WhatsApp akışından gelen dekont ya da shopper'ı çözülemeyen banka satırı) <paramref name="customerFallback"/>
    /// verilmişse onun "N" hex'iyle WPF müşteri yolu kullanılır
    /// (<see cref="LabelRuleApplier.TryApplyAndSaveByWpfCustomersAsync"/>: projeksiyonun telefonu; tasarım §4.1); ikisi de yoksa
    /// sessizce atlanır. Panelden dekont kararı (<see cref="PaymentApprovalService"/>) yedek vermez (bugünkü davranış); "Evet"
    /// onaylanan asıl kaydı verir, "Bu dekontu onayla"nın dekontunda da (S3b planı Karar 10).
    /// </summary>
    /// <param name="payment">Kararı commit edilmiş ödeme.</param>
    /// <param name="customerFallback">Shopper'sız ödemede etiketin müşterisi (asıl kayıt); yoksa null.</param>
    /// <param name="e">Etiketin olayı.</param>
    /// <param name="ct">İptal.</param>
    public async Task LabelAsync(Payment payment, Guid? customerFallback, WaLabelEvent e, CancellationToken ct)
    {
        if (payment.ShopperId is { } shopperId)
        {
            var phone = await db.Shoppers
                .Where(s => s.Id == shopperId)
                .Select(s => s.Phone)
                .FirstOrDefaultAsync(ct);

            await labels.TryApplyAndSaveAsync(payment.LicenseId, e, phone, ct);
            return;
        }

        if (customerFallback is { } customer)
            await labels.TryApplyAndSaveByWpfCustomersAsync(payment.LicenseId, e, [customer.ToString("N")], ct);
    }

    /// <summary>
    /// Yayıncı dekontu onayladıktan / reddettikten sonra shopper'a push. ShopperId NULL ise legacy WhatsApp akışından gelen
    /// dekont — kimseye bildirim yok. NotificationsEnabledPayments kapalıysa skip. Best-effort: fail throw etmez, çağıranın
    /// yanıtını engellemez. Gövdede tutar ve ret gerekçesi yok (KVKK K-5): FCM üçüncü taraf, ayrıntı uygulamada. Banka
    /// satırının push'u S3c'de (tasarım §15): "Evet" banka satırı için bunu çağırmaz; "Bu dekontu onayla" (bekleyen dekontun
    /// "Evet"le onayı) dekont onayı olduğu için çağırır (S3b planı Karar 10).
    /// </summary>
    /// <param name="payment">Kararı commit edilmiş ödeme.</param>
    /// <param name="approved">Onay mı, ret mi.</param>
    /// <param name="ct">İptal.</param>
    public async Task NotifyShopperAsync(Payment payment, bool approved, CancellationToken ct)
    {
        if (payment.ShopperId is null) return;

        try
        {
            var shopper = await db.Shoppers
                .Where(s => s.Id == payment.ShopperId.Value
                    && s.DeletedAt == null
                    && s.NotificationsEnabledPayments)
                .Select(s => new { s.Id })
                .FirstOrDefaultAsync(ct);
            if (shopper is null) return;

            var broadcasterName = await db.Licenses
                .Where(l => l.Id == payment.LicenseId)
                .Select(l => l.Customer.Name)
                .FirstOrDefaultAsync(ct) ?? "Yayıncı";

            // KVKK K-5: tutar ve ret gerekçesi FCM'ye gitmez; yayıncı adı (başlık) ve olgu kalır.
            var title = broadcasterName;
            var body = approved ? PaymentPushTexts.PaymentApprovedPushBody : PaymentPushTexts.PaymentRejectedPushBody;

            await push.SendToShoppersAsync(
                new[] { shopper.Id },
                title: title,
                body: body,
                data: new Dictionary<string, string>
                {
                    ["type"] = approved ? "payment-approved" : "payment-rejected",
                    ["paymentId"] = payment.Id.ToString(),
                    ["licenseId"] = payment.LicenseId.ToString(),
                },
                ct: ct);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex,
                "Shopper payment decision push failed for payment={PaymentId}", payment.Id);
        }
    }
}
