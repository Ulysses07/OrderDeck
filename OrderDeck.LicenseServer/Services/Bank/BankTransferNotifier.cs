using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Push;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Bir koşuda (sink'in bağlantısı ya da tarama) yeni doğan <c>Awaiting</c> soruların lisans başına sayımı (S3c planı
/// Karar 4). Sayılan yalnız commit edilmiş sorudur: <see cref="BankPaymentDecisionService.EvaluateAsync"/>'in
/// <see cref="BankEvaluationOutcome.Awaiting"/>'i ve <see cref="BankPaymentDecisionService.ReevaluateUnmatchedAsync"/>'in
/// <c>true</c>'su, ikisi de commit'ten sonra döner. Tek iş parçacığından kullanılır (koşu sırayla değerlendirir).</summary>
public sealed class NewAwaitingTally
{
    private readonly Dictionary<Guid, int> _counts = new();

    /// <summary>Lisansta bir yeni soru.</summary>
    public void Add(Guid licenseId) => _counts[licenseId] = _counts.GetValueOrDefault(licenseId) + 1;

    /// <summary>Sayılmış soru yok.</summary>
    public bool IsEmpty => _counts.Count == 0;

    /// <summary>Lisans başına sayıları döner ve sayımı boşaltır (aynı sorular ikinci kez bildirilmez).</summary>
    public IReadOnlyDictionary<Guid, int> Drain()
    {
        var drained = new Dictionary<Guid, int>(_counts);
        _counts.Clear();
        return drained;
    }
}

/// <summary>
/// Yayıncıya havale bildirimi (banka havalesi spec'i 2026-10-10 §6 "Yayıncıya push"; S3c planı Karar 4-5): koşuda yeni doğan
/// <c>Awaiting</c> sorular lisans başına TEK bildirimde. Başlık <see cref="BroadcasterPushTexts.BankTransferTitle"/>, gövde yalnız
/// sayı (<see cref="BroadcasterPushTexts.BankTransferBody"/>; ad ve tutar yok, §12), data <c>{type=bank-transfer, licenseId}</c>
/// (sayı anahtarı yok). Alıcı lisansın kiracısı (<see cref="Domain.License.CustomerId"/>): tenant'ın bütün cihazları, stok personeli
/// dahil (<see cref="INotificationSender.SendToCustomerAsync"/> rol ayırmıyor; gövde yalnız sayı taşıdığı için kabul).
/// <para><b>Kaynaklar.</b> Yalnız tarama koşusu (<see cref="BankMatchSweepJob"/>, lisans başına 1. aşama, 1b ve 3. aşama toplamı)
/// ve sink (bağlantı başına; S3c planı Görev 5) çağırır, ikisi de <c>finally</c>'den ve <see cref="CancellationToken.None"/> ile:
/// sorular commit edildi, iptal ya da koşunun hatası bildirimi düşürseydi tarama onları bir daha değerlendirmez
/// (<c>AlreadyDecided</c>), kayıp kalıcı olurdu. "Evet"in yeniden değerlendirme tetiği bildirim üretmez (operatör listede). Geri
/// açılıp yeniden sorulan satır yeni soru sayılır: ikinci bildirim kabul. <c>AutoApproved</c> ve <c>Unmatched</c> bildirim üretmez
/// (sayılmaz).</para>
/// <para><b>Gönderim anında hâl.</b> Lisansın hâli gönderimden hemen önce yeniden okunur (<see cref="BankQuestionGate.ReadAsync"/>);
/// <see cref="BankQuestionState.Enabled"/> değilse (kill switch, bağlantının durdurulması, anahtar) bildirim gitmez, Information
/// günlüğü yazılır. Push hiçbir zaman karar işleminin içinde gitmez: çağıranlar soruları commit ettikten sonra çağırır.</para>
/// <para><b>Hata yalıtımı.</b> Lisans başına tek try/catch (kapı okuması, kiracının okunması ve gönderim içinde); hiç fırlatmaz,
/// sıradaki lisans yine gider (<c>FcmNotificationSender</c> DB hatasında fırlatır). Uyarı günlüğü yalnız lisans Id'sini, sayıyı ve
/// istisnanın tür adını taşır; istisna nesnesi logger'a GEÇİRİLMEZ (iletisi FCM'in ya da sağlayıcının serbest metnidir). İki günlük
/// biçimi sabittir (PR gövdesinin günlük sayımı bunları arar).</para>
/// </summary>
public sealed class BankTransferNotifier(
    LicenseDbContext db,
    INotificationSender push,
    IOptions<BankOptions> bank,
    ILogger<BankTransferNotifier> log)
{
    /// <summary>Lisans başına yeni soruları bildirir (sınıf özeti). Sayısı 1'den küçük lisans atlanır. Hiç fırlatmaz.</summary>
    /// <param name="newAwaiting">Lisans → koşuda yeni doğan soru sayısı (<see cref="NewAwaitingTally.Drain"/>).</param>
    /// <param name="ct">İptal; <c>finally</c>'den çağıranlar <see cref="CancellationToken.None"/> geçirir.</param>
    public async Task NotifyNewAwaitingAsync(IReadOnlyDictionary<Guid, int> newAwaiting, CancellationToken ct)
    {
        foreach (var (licenseId, count) in newAwaiting)
        {
            if (count < 1) continue;
            try
            {
                var status = await BankQuestionGate.ReadAsync(db, licenseId, bank.Value, ct);
                if (status.State != BankQuestionState.Enabled)
                {
                    log.LogInformation("Bank transfer push skipped (license={LicenseId}, count={Count}, state={State})",
                        licenseId, count, status.State);
                    continue;
                }

                var tenant = await db.Licenses.AsNoTracking().Where(l => l.Id == licenseId).Select(l => l.CustomerId)
                    .SingleAsync(ct);
                await push.SendToCustomerAsync(
                    tenant,
                    BroadcasterPushTexts.BankTransferTitle,
                    BroadcasterPushTexts.BankTransferBody(count),
                    new Dictionary<string, string>
                    {
                        ["type"] = BroadcasterPushTexts.BankTransferType,
                        ["licenseId"] = licenseId.ToString(),
                    },
                    ct);
            }
            catch (Exception ex)
            {
                // İstisna nesnesi DEĞİL yalnız tür adı: iletisi FCM'in ya da sağlayıcının serbest metnidir (sınıf özeti).
                log.LogWarning("Bank transfer push failed (license={LicenseId}, count={Count}, error={ErrorType})",
                    licenseId, count, ex.GetType().Name);
            }
        }
    }
}
