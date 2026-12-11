using Hangfire;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// Kargo koşucusunun commit sonrası tetiği (banka havalesi spec'i 2026-10-10 §4.6.1-4; S3d planı Görev 7, Karar 7): adımı yazan
/// kayıt commit edildikten sonra adım Id'lerini Hangfire kuyruğuna alır
/// (<see cref="PaymentShipmentStepJob.RunStepsAsync"/>; Hangfire'ın DI kapsamında koşar). İstek içinde koşucu çağrılmaz: yanıt
/// <c>ship</c> kilidinin beklemesine bağlanmaz; <c>Testing</c>'de Hangfire sunucusu yok, kuyruktaki iş koşmaz (testler koşucuyu
/// doğrudan çağırır). Çağıranlar yalnız yeni yazımda, commit'ten sonra kuyruklar; dört çağıran var:
/// <list type="bullet">
/// <item>"Evet" (<see cref="BankPaymentDecisionService.ConfirmAsync"/>): nedensiz <c>Waiting</c> adımlar ve tahsisin kaldırdığı
/// <c>Shortage</c> sorusundan <c>Waiting</c>'e dönen adımlar (S3d planı Görev 7 ve 9, Karar 19).</item>
/// <item>Geri alma (<see cref="BankPaymentDecisionService.RevertAsync"/>): <c>Reverting</c> yapılan adımlar (Görev 8).</item>
/// <item>Dekont onayının tahsis kolu (<see cref="BankPaymentDecisionService.ApproveReceiptAsync"/>, banka lisansında bayrak
/// açıkken): tahsisin kaldırdığı <c>Shortage</c> sorusundan <c>Waiting</c>'e dönen adımlar (Görev 9, Karar 19).</item>
/// <item><c>decide</c> (<see cref="ShippingStepDecisionService.DecideAsync"/>): kararı saklanan adım, kişinin başka müşteri
/// satırı için doğan yeni kardeş adımlar ve <c>Shortage</c>'ın kalanı kapandığı için kalkıp <c>Waiting</c>'e dönen adım (409
/// <c>stale</c>, Karar 20) (Görev 11).</item>
/// </list>
/// <para><b>Kuyruğa alınamazsa</b> (Hangfire deposu yazılamadı) hata yutulur ve günlüğe yazılır: karar commit edilmiştir, geri
/// alınmaz; adım <c>Waiting</c> ya da <c>Reverting</c> olarak durur, 5 dakikalık iş
/// (<see cref="PaymentShipmentStepJob.RunAsync"/>) vadesi gelince onu alır.
/// Günlük yalnız sayı, adım Id'si, hatanın türü ve SQL numarasını yazar: istisnanın iletisi değer taşıyabilir. Tür ve numara
/// istemcinin sarmalayıcısından (<see cref="BackgroundJobClientException"/>) değil, sarılan nedenden okunur.</para>
/// </summary>
public sealed class ShippingStepTrigger(IBackgroundJobClient jobs, ILogger<ShippingStepTrigger> log)
{
    /// <summary>Adımları tek Hangfire işinde koşucuya verir (sınıf özeti); boşsa hiçbir şey yapmaz. Hata çağırana çıkmaz.</summary>
    /// <param name="stepIds">Commit edilmiş adımların Id'leri (yinelenen bir kez).</param>
    public void Enqueue(IReadOnlyCollection<Guid> stepIds)
    {
        if (stepIds.Count == 0) return;

        // Hangfire arayüz tipini açamaz: işin girdisi dizidir.
        var ids = stepIds.Distinct().ToArray();
        try
        {
            jobs.Enqueue<PaymentShipmentStepJob>(j => j.RunStepsAsync(ids, CancellationToken.None));
        }
        catch (Exception ex)
        {
            // Mesaj DEĞİL yalnız tür adı ve SQL numarası (karar servisinin commit sonrası kuralı). Hangfire'ın istemcisi deponun
            // hatasını hep BackgroundJobClientException'a sarar (IBackgroundJobClient.Create'in sözleşmesi): sarmalayıcının adı ve
            // numarasızlığı teşhise bir şey katmaz, ikisi sarılan nedenden okunur.
            var cause = ex is BackgroundJobClientException { InnerException: { } inner } ? inner : ex;
            log.LogWarning(
                "Kargo tetiği: {Count} adım kuyruğa alınamadı ({Error}, sql={SqlNumber}); karar kalıcı, 5 dakikalık iş ({JobId}) " +
                "vadesi gelen adımı alır — adımlar={StepIds}",
                ids.Length, cause.GetType().Name, BankPaymentDecisionService.SqlNumberOf(cause), PaymentShipmentStepJob.JobId,
                string.Join(",", ids));
        }
    }
}
