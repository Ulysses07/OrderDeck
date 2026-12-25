using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace OrderDeck.App.Services.IntakeForm;

/// <summary>
/// PeriodicTimer loop calling IntakeFormSyncService.SyncOnceAsync.
/// Phase 4b HeartbeatHostedService pattern.
///
/// UI freeze fix (2026-05-13): adaptive backoff. Auth hatası art arda gelirse
/// normal aralık 2 dk yerine 15 dk'ya çıkar — 401 exception storm UI thread'e
/// yansıyıp donma yapıyordu (dünkü 20:09-20:41 yayın penceresinde 13 art arda
/// 401 hatası vardı). Kullanıcı tekrar login olunca veya başka bir sync başarılı
/// olunca normal aralığa döner.
/// </summary>
public sealed class IntakeFormSyncHostedService : BackgroundService
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AuthFailureInterval = TimeSpan.FromMinutes(15);

    private readonly IntakeFormSyncService _syncService;
    private readonly ILogger<IntakeFormSyncHostedService> _log;
    private readonly TimeSpan _normalInterval;
    private readonly TimeSpan _authFailureInterval;

    public IntakeFormSyncHostedService(
        IntakeFormSyncService syncService,
        ILogger<IntakeFormSyncHostedService> log)
        : this(syncService, log, DefaultInterval, AuthFailureInterval) { }

    internal IntakeFormSyncHostedService(
        IntakeFormSyncService syncService,
        ILogger<IntakeFormSyncHostedService> log,
        TimeSpan normalInterval,
        TimeSpan? authFailureInterval = null)
    {
        _syncService = syncService;
        _log = log;
        _normalInterval = normalInterval;
        _authFailureInterval = authFailureInterval ?? AuthFailureInterval;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Tek seferlik: eski müşterilerde boş FullName'i sunucudaki form verisinden
        // doldur (migration 022 öncesi kayıtlar). Bir kez çalışır, sonra no-op (taze
        // bilgisayarda ilk tam müşteri akışını bekler — aşağıdaki döngü yeniden dener, U14).
        try
        {
            await _syncService.BackfillFullNamesOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "FullName backfill failed; will retry next launch");
        }

        // Tek seferlik fatura yetişmesi (plan 2026-12-23 Görev 9): eski sürümün geçtiği formların fatura bloğu. Bitene dek
        // aşağıdaki döngü her turda kaldığı yerden yeniden dener (işaret varken tek imleç okuması).
        try
        {
            await _syncService.BackfillInvoiceBlocksOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Fatura yetişmesi başarısız; sonraki turda yeniden");
        }

        // PeriodicTimer ile değil, dinamik aralıklı Task.Delay kullanıyoruz
        // çünkü auth-failure sonrası aralık 2 dk yerine 15 dk olmalı.
        while (!stoppingToken.IsCancellationRequested)
        {
            var nextDelay = _syncService.LastSyncWasAuthFailure
                ? _authFailureInterval
                : _normalInterval;

            try
            {
                await Task.Delay(nextDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // Önce yeni formlar (asıl iş): hız sınırı bütçesini backfill tüketmesin.
            try
            {
                await _syncService.SyncOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Intake form sync tick failed; will retry next interval");
            }

            // U14: taze bilgisayarda backfill ilk tam müşteri akışını bekler; işareti yazılana kadar
            // her tur kaldığı yerden sınırlı sayfa çeker (işaret varken tek imleç okuması —
            // maliyetsiz). Ayrı korunur: backfill'in hatası form senkronunu durdurmasın.
            try
            {
                await _syncService.BackfillFullNamesOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "FullName backfill failed; will retry next interval");
            }

            // Fatura yetişmesi de ayrı korunur: hatası ad backfill'ini ve form senkronunu durdurmasın.
            try
            {
                await _syncService.BackfillInvoiceBlocksOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Fatura yetişmesi başarısız; sonraki turda yeniden");
            }
        }
    }
}
