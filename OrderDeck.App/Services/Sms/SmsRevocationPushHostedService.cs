using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace OrderDeck.App.Services.Sms;

/// <summary>
/// <see cref="SmsRevocationService"/>'in kuyruğunu kart kapalıyken de boşaltır: çevrimdışı girilen ret bağlantı
/// gelince arka planda gider. Kart reddi girer girmez kendisi de bir tur dener; bu servis yedektir.
/// PeriodicTimer kalıbı (<c>WpfCustomerProjectionSyncHostedService</c> ile aynı). İlk tur açılışta, beklemeden:
/// önceki oturumda gönderilemeyen ret bir dakika daha beklemesin. AppHost'ta kayıtlı; genel başlatma döngüsü
/// (<c>WpfStartupEnvironment</c>) bütün <see cref="IHostedService"/> kayıtlarını başlatır.
/// </summary>
public sealed class SmsRevocationPushHostedService : BackgroundService
{
    private static readonly TimeSpan DefaultCadence = TimeSpan.FromSeconds(60);

    private readonly SmsRevocationService _service;
    private readonly ILogger<SmsRevocationPushHostedService> _log;
    private readonly TimeSpan _interval;

    public SmsRevocationPushHostedService(SmsRevocationService service, ILogger<SmsRevocationPushHostedService> log)
        : this(service, log, DefaultCadence) { }

    /// <summary>Testler için kısa aralık.</summary>
    internal SmsRevocationPushHostedService(
        SmsRevocationService service, ILogger<SmsRevocationPushHostedService> log, TimeSpan interval)
    {
        _service = service;
        _log = log;
        _interval = interval;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("SmsRevocationPushHostedService starting (cadence={Cadence})", _interval);

        using var timer = new PeriodicTimer(_interval);
        do
        {
            try
            {
                await _service.PushDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "SMS reddi gönderim turu düştü; sonraki turda yeniden denenecek");
            }
        }
        while (await WaitSafe(timer, stoppingToken));
    }

    private static async Task<bool> WaitSafe(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }
}
