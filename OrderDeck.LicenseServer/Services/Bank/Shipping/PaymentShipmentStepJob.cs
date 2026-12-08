using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Observability;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// Kargo adımının 5 dakikalık işi ve günlük uyarısı (banka havalesi spec'i 2026-10-10 §4.6.1-4/5, §4.6.2, §4.6.3, §14 "Gözlem",
/// §2.7; S3d planı Görev 7, Karar 7, 8, 9, 25, 26). Üç giriş:
/// <list type="bullet">
/// <item><see cref="RunAsync"/> (<see cref="JobId"/>, 5 dakikada bir): önce kapanmış dosyada karar sorusu, sonra vadesi gelen adımlar
/// koşucuya. Commit sonrası tetiğin kaçırdığını (süreç kuyruğa almadan çöktü, kuyruk yazılamadı), yayın devrini (<c>SessionLive</c>:
/// sıradaki deneme +4 dk, işin bir sonraki tıkında vadeli; Karar 8; devir tetik değildir), mod On'a dönüşü (<c>ModeOff</c>), deneme
/// sınırını (<c>RetryExhausted</c>: saatte bir; Karar 9) ve geri alınan onayın adımını (<c>Reverting</c>) yakalar.</item>
/// <item><see cref="RunStepsAsync"/> (commit sonrası tetiğin işi, <see cref="ShippingStepTrigger"/>): verilen adımları koşucuya
/// verir.</item>
/// <item><see cref="AlertAsync"/> (<see cref="AlertJobId"/>, günde bir): bir günü geçen adımlar yöneticiye (Karar 25).</item>
/// </list>
///
/// <para><b>Vadeli tarama.</b> <c>Waiting</c> ya da <c>Reverting</c> ve sıradaki denemesi (<c>NextAttemptAt</c>) gelmiş adımlar;
/// neden süzülmez (<c>RetryExhausted</c>, <c>ModeOff</c>, <c>SessionLive</c> dahil); en eski vadeden başlayarak koşu başına en çok
/// <see cref="BatchSize"/>. Sorgu <c>IX_PaymentShipmentSteps_Due</c>'nun süzgecini sabit hâllerle taşır. Id'ler önce izlemesiz okunur,
/// sonra Id başına koşucu (<see cref="PaymentShipmentStepRunner.RunAsync"/>: kendi işlemi, kilidi ve denemeleri). Koşucu her denemede
/// izleyiciyi temizler: iş onu çağırırken bekleyen değişiklik bırakmaz, kendi yazımlarını önceki geçişte kendi kaydıyla yapar.
/// Soruların bayrağına, banka anahtarına, bağlantıya ve lisansın süresine bakılmaz (§2.7, §4.6.1-4; Karar 26): onaylanmış ya da geri
/// alınmış ödemenin adımı her durumda biter.</para>
///
/// <para><b>Kapanmış dosyada karar sorusu (§4.6.2).</b> <c>Threshold</c> ya da <c>Shortage</c> bekleyen bağlı adımın
/// (<c>BoundNeedsDecision</c>) dosyası artık <c>Pending</c> ya da <c>Held</c> değilse ("Elle gir" ya da başka adımın kararı kargoladı
/// ya da alıcı ödemeli yaptı) soru kalkar: adım <c>Bound</c>, neden boşalır, hâl anı koşunun anı, jeton + 1, olay
/// <c>ShipmentStepChanged</c> (<c>{fromState, fromReason, state, reason, cause}</c>, yalnız kod). Adımın dosyası kurduğu bağların
/// dosyalarıdır (satırların <c>BoundShipmentId</c>'si); kendi bağı olmayan adımda (kalan ödemesiyle bağlı) kümenin bağlı olduğu
/// dosyalardır (siparişlerin bugünkü <c>ShipmentId</c>'si, Karar 22'nin "kümesinin başka adımca bağlandığı" dosyası). Biri açıksa
/// soru kalır; dosyası bilinmeyen adımda kural uygulanmaz. <c>OrdersChanged</c> operatör görmeden kapanmaz. Okuma kilitsizdir, yazım
/// adımın jetonuyla: arada adıma başka yazım (kart kararı) dokunduysa kayıt düşer, adım bu koşuda atlanır (hata sayılmaz), sonraki
/// koşu taze okur.</para>
///
/// <para><b>Hata yalıtımı</b> (<see cref="BankMatchSweepJob"/>'ın kalıbı): bir adımın hatası sıradakini bekletmez. Hata adımın
/// Id'siyle loglanır (ilk <see cref="MaxReportedFailures"/>'i Error, gerisi Debug), sıradakine geçilir, sonda tek
/// <see cref="AggregateException"/> (Hangfire koşuyu <c>Failed</c> gösterir); düşen adımın yazımı kalmaz, sonraki koşu yeniden alır.
/// Koşucunun yeniden denenebilir çakışmaları kendi içindedir (deneme sınırı, Karar 9): buraya yalnız kalıcı hata çıkar. Yalnız işin
/// kendi iptali döngüyü hemen keser, hata sayılmaz.</para>
///
/// <para><b>Günlük uyarı (Karar 25; §14 "Gözlem").</b> Bir günü geçen (<c>StateChangedAt</c>; <c>NextAttemptAt</c> saatte bir ilerler)
/// bekleyen adım (<see cref="PaymentShipmentStepRules.Pending"/>: kart, menü sayısı ve liste aynı ifadeyi okur) ve bir günü geçen
/// <c>Waiting</c>/<c>SessionLive</c> adım (bekleyen sayılmaz, devirde biter) lisans başına sayılır, yöneticiye tek e-posta
/// (<see cref="AdminJobAlerts.SendAsync"/>: adres boşsa uyarı logu, gönderim hatası yutulur; uyarı işi düşürmez); sorular kapalıyken
/// de. Böyle adım yoksa e-posta yok. Tekilleştirme deposu yok: sayı sıfırlanana dek her gün gelir. Gövdede yalnız lisans Id'si ve iki
/// sayı. "Yazan 5 dakikalık kargo işidir": uyarı aynı işin günlük girişidir.</para>
///
/// <para>Takvim <see cref="Program.ScheduleShippingStepJobs"/>'ta. Eşzamanlılık kilidi yöntem başınadır: vadeli tarama ile uyarı
/// birbirini beklemez; tetiğin işi kilitsizdir (koşucu adımı <c>ship</c> kilidi ve jetonla korur). Log yalnız sayı ve Id yazar.</para>
/// </summary>
[AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
public sealed class PaymentShipmentStepJob(
    LicenseDbContext db,
    PaymentShipmentStepRunner runner,
    AdminJobAlerts alerts,
    ILogger<PaymentShipmentStepJob> log)
{
    /// <summary>Vadeli taramanın Hangfire işi (recurring Id).</summary>
    public const string JobId = "shipping-steps";

    /// <summary>5 dakikada bir, dakika 1, 6, … 56'da (<see cref="Program.ScheduleShippingStepJobs"/>'taki gerekçe).</summary>
    public const string Cron = "1-59/5 * * * *";

    /// <summary>Günlük uyarının Hangfire işi (recurring Id).</summary>
    public const string AlertJobId = "shipping-steps-alert";

    /// <summary>Günde bir, 05:23 UTC.</summary>
    public const string AlertCron = "23 5 * * *";

    /// <summary>Koşu başına en çok bu kadar vadeli adım (ve bu kadar karar sorusu) işlenir; kalanı sonraki tık alır.</summary>
    public const int BatchSize = 200;

    /// <summary>Koşu başına Error düzeyinde loglanan ve <see cref="AggregateException"/>'a konan en fazla hata.</summary>
    public const int MaxReportedFailures = 5;

    /// <summary>Günlük uyarının konusu.</summary>
    public const string AlertSubject = "[OrderDeck] Kargo adımları bekliyor";

    /// <summary>Bu kadar süredir hâli değişmeyen adım uyarıya girer ("bir günü geçen").</summary>
    public static readonly TimeSpan AlertAge = TimeSpan.FromDays(1);

    /// <summary><c>ShipmentStepChanged</c>'in nedeni: adımın dosyası kapandı, karar sorusu kalktı.</summary>
    private const string ShipmentClosedCause = "shipment-closed";

    /// <summary>Olayların <c>DetailsJson</c>'ı (karar servisinin ve koşucunun biçimi).</summary>
    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Vadeli tarama (sınıf özeti): önce kapanmış dosyada karar sorusu, sonra vadesi gelen adımlar koşucuya. Bir adım düştüyse sonda
    /// <see cref="AggregateException"/>.
    /// </summary>
    /// <param name="ct">İşin iptali.</param>
    [DisableConcurrentExecution(300)]
    public async Task RunAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var failures = new Failures();
        var closed = await CloseQuestionsOnClosedFilesAsync(now, failures, ct);

        // IX_PaymentShipmentSteps_Due: süzgeci ([State] IN (N'Waiting', N'Reverting')) sabit hâller taşır, NextAttemptAt anahtardır.
        var due = await db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => (s.State == PaymentShipmentStepState.Waiting || s.State == PaymentShipmentStepState.Reverting)
                        && s.NextAttemptAt <= now)
            .OrderBy(s => s.NextAttemptAt).ThenBy(s => s.Id)
            .Select(s => s.Id)
            .Take(BatchSize)
            .ToListAsync(ct);
        await RunEachAsync(due, failures, ct);

        if (closed > 0 || due.Count > 0)
            log.LogInformation(
                "Kargo adımı işi: {Due} vadeli adım koşucuya verildi, {Closed} karar sorusu dosyası kapandığı için kalktı, {Failed} adım düştü",
                due.Count, closed, failures.Count);
        ThrowIfFailed(failures);
    }

    /// <summary>
    /// Commit sonrası tetiğin işi (<see cref="ShippingStepTrigger"/>): verilen adımları sırayla koşucuya verir (vadeye bakılmaz:
    /// koşucu işlemeyeceği hâldeki adımı atlar). Bir adım düştüyse sonda <see cref="AggregateException"/>; düşen adımı vadesi geldiğinde
    /// 5 dakikalık iş yeniden alır.
    /// </summary>
    /// <param name="stepIds">Adımlar (Hangfire arayüz tipini açamaz: dizi).</param>
    /// <param name="ct">İşin iptali.</param>
    public async Task RunStepsAsync(Guid[] stepIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stepIds);
        var failures = new Failures();
        await RunEachAsync(stepIds.Distinct().ToList(), failures, ct);
        ThrowIfFailed(failures);
    }

    /// <summary>
    /// Günlük uyarı (sınıf özeti, Karar 25): bir günü geçen bekleyen ve <c>Waiting</c>/<c>SessionLive</c> adımlar lisans başına,
    /// yöneticiye tek e-posta; yoksa hiçbir şey.
    /// </summary>
    /// <param name="ct">İşin iptali.</param>
    [DisableConcurrentExecution(300)]
    public async Task AlertAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - AlertAge;
        var pending = await CountByLicenseAsync(db.PaymentShipmentSteps.Where(PaymentShipmentStepRules.Pending), cutoff, ct);
        var live = await CountByLicenseAsync(
            db.PaymentShipmentSteps.Where(s => s.State == PaymentShipmentStepState.Waiting
                                              && s.Reason == PaymentShipmentStepReason.SessionLive),
            cutoff, ct);
        var licenses = pending.Keys.Union(live.Keys).Order().ToList();
        if (licenses.Count == 0) return;

        var lines = new List<string>(licenses.Count);
        foreach (var licenseId in licenses)
        {
            var (waiting, handover) = (pending.GetValueOrDefault(licenseId), live.GetValueOrDefault(licenseId));
            log.LogWarning(
                "Kargo adımları bekliyor: lisans {LicenseId} — {Pending} bekleyen, {Live} yayın devri bekleyen adım bir günü geçti",
                licenseId, waiting, handover);
            lines.Add($"lisans {licenseId}: {waiting} bekleyen, {handover} yayın devri bekleyen");
        }

        var body = "Bir günden uzun süredir hâli değişmeyen kargo adımları, lisans başına (yalnız sayılar; kişisel veri yok):\n"
            + string.Join("\n", lines)
            + "\n\n\"bekleyen\": kargo kartında karar bekleyen ya da satış senkronu kapalıyken (ModeOff) veya deneme sınırı aşılınca "
            + "(RetryExhausted) duran adım. \"yayın devri bekleyen\": siparişinin yayını devredilmemiş adım; yayın devredilince 5 dakika "
            + "içinde bağlanır. Bu uyarı sayılar sıfırlanana dek her gün gelir.";
        await alerts.SendAsync(AlertSubject, body, CancellationToken.None);
    }

    /// <summary>
    /// Kapanmış dosyada karar sorusu (sınıf özeti): <c>Threshold</c> ya da <c>Shortage</c> bekleyen bağlı adımlardan dosyalarının hiçbiri
    /// açık olmayanlar <c>Bound</c> olur. Adımları ve dosyaları izlemesiz okur; her kapanış kendi kaydıyla, adımın jetonuyla. Kalkan soru
    /// sayısını döner.
    /// </summary>
    private async Task<int> CloseQuestionsOnClosedFilesAsync(DateTimeOffset now, Failures failures, CancellationToken ct)
    {
        var asking = await db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.State == PaymentShipmentStepState.BoundNeedsDecision
                        && (s.Reason == PaymentShipmentStepReason.Threshold || s.Reason == PaymentShipmentStepReason.Shortage))
            .OrderBy(s => s.StateChangedAt).ThenBy(s => s.Id)
            .Select(s => s.Id)
            .Take(BatchSize)
            .ToListAsync(ct);
        if (asking.Count == 0) return 0;

        var files = await StepFilesAsync(asking, ct);
        var fileIds = files.Values.SelectMany(f => f).Distinct().ToList();
        var open = (await db.Shipments.AsNoTracking()
                .Where(s => fileIds.Contains(s.Id) && (s.Status == ShipmentStatus.Pending || s.Status == ShipmentStatus.Held))
                .Select(s => s.Id)
                .ToListAsync(ct))
            .ToHashSet();

        var closed = 0;
        foreach (var stepId in asking.Where(id => files[id].Count > 0 && !files[id].Any(open.Contains)))
        {
            try
            {
                if (await CloseQuestionAsync(stepId, now, ct)) closed++;
            }
            catch (Exception ex) when (BankPaymentDecisionService.IsRetryable(ex) && !ct.IsCancellationRequested)
            {
                // Adıma bu arada başka bir yazım (kart kararı, geri alma) dokundu: hata değil, sonraki koşu taze okur.
                log.LogInformation(
                    "Kargo adımı {StepId}: karar sorusu kaldırılamadı, eşzamanlı yazım (sql={SqlNumber}); sonraki koşu taze okur",
                    stepId, BankPaymentDecisionService.SqlNumberOf(ex));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                Fail(failures, ex, stepId);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }

        return closed;
    }

    /// <summary>
    /// Adımların dosyaları (sınıf özeti, "Kapanmış dosyada karar sorusu"): kurduğu bağların dosyaları; kendi bağı yoksa kümesinin
    /// (<c>Excluded</c> olmayan satırlarının siparişlerinin) bağlı olduğu dosyalar. Her adım için bir giriş (bilinmiyorsa boş).
    /// İzlemesiz okur.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> StepFilesAsync(
        IReadOnlyList<Guid> stepIds, CancellationToken ct)
    {
        var rows = await db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(o => stepIds.Contains(o.StepId) && !o.Excluded)
            .Select(o => new { o.StepId, o.OrderId, o.BoundShipmentId })
            .ToListAsync(ct);
        var own = rows.Where(r => r.BoundShipmentId is not null)
            .GroupBy(r => r.StepId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Guid>)g.Select(r => r.BoundShipmentId!.Value).Distinct().ToList());

        var unboundOrders = rows.Where(r => !own.ContainsKey(r.StepId)).Select(r => r.OrderId).Distinct().ToList();
        Dictionary<Guid, Guid> orderFiles = unboundOrders.Count == 0
            ? new()
            : (await db.Orders.AsNoTracking()
                    .Where(o => unboundOrders.Contains(o.Id) && o.ShipmentId != null)
                    .Select(o => new { o.Id, o.ShipmentId })
                    .ToListAsync(ct))
                .ToDictionary(o => o.Id, o => o.ShipmentId!.Value);

        return stepIds.ToDictionary(id => id, id => own.TryGetValue(id, out var files)
            ? files
            : rows.Where(r => r.StepId == id && orderFiles.ContainsKey(r.OrderId))
                .Select(r => orderFiles[r.OrderId])
                .Distinct()
                .ToList());
    }

    /// <summary>
    /// Adımın karar sorusunu kaldırır (sınıf özeti): adım izlenerek yeniden okunur, hâli değiştiyse dokunulmaz (false); değilse
    /// <c>Bound</c>, neden boş, hâl anı <paramref name="now"/>, jeton + 1 ve <c>ShipmentStepChanged</c>, tek kayıtta.
    /// </summary>
    private async Task<bool> CloseQuestionAsync(Guid stepId, DateTimeOffset now, CancellationToken ct)
    {
        var step = await db.PaymentShipmentSteps.SingleOrDefaultAsync(s => s.Id == stepId, ct);
        if (step is not
            {
                State: PaymentShipmentStepState.BoundNeedsDecision,
                Reason: PaymentShipmentStepReason.Threshold or PaymentShipmentStepReason.Shortage
            })
            return false;

        var from = step.Reason!.Value;
        step.State = PaymentShipmentStepState.Bound;
        step.Reason = null;
        step.StateChangedAt = now;
        step.Version++;
        db.BankDecisionEvents.Add(new BankDecisionEvent
        {
            Id = Guid.NewGuid(),
            LicenseId = step.LicenseId,
            CreatedAt = now,
            PaymentId = step.PaymentId,
            StepId = step.Id,
            ActorKind = BankDecisionActorKind.System,
            Surface = BankDecisionSurface.Runner,
            Action = BankDecisionActions.ShipmentStepChanged,
            RuleVersion = BankAutoApproveRule.Version,
            DetailsJson = JsonSerializer.Serialize(
                new StepChangedDetails(Code(PaymentShipmentStepState.BoundNeedsDecision), Code(from),
                    Code(PaymentShipmentStepState.Bound), null, ShipmentClosedCause),
                DetailsJsonOptions),
        });
        await db.SaveChangesAsync(ct);

        log.LogInformation("Kargo adımı {StepId}: dosyası kapandı, {Reason} sorusu kalktı, adım Bound (license={LicenseId})",
            stepId, from, step.LicenseId);
        return true;
    }

    /// <summary>Adımları sırayla koşucuya verir; hata yalıtımı sınıf özetinde. İzleyici her adımdan sonra boşaltılır.</summary>
    private async Task RunEachAsync(IReadOnlyCollection<Guid> stepIds, Failures failures, CancellationToken ct)
    {
        foreach (var stepId in stepIds)
        {
            try
            {
                await runner.RunAsync(stepId, ct);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                Fail(failures, ex, stepId);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>Bir adımın hatasını sayar ve loglar (sınıf özeti, "Hata yalıtımı").</summary>
    private void Fail(Failures failures, Exception ex, Guid stepId)
    {
        failures.Count++;
        var level = failures.Reported.Count < MaxReportedFailures ? LogLevel.Error : LogLevel.Debug;
        if (level == LogLevel.Error) failures.Reported.Add(ex);
        log.Log(level, ex, "Kargo adımı işi: adım {StepId} işlenemedi; sıradaki adıma geçildi, sonraki koşu yeniden dener", stepId);
    }

    /// <summary>Koşuda düşen adım varsa tek istisna (Hangfire koşuyu <c>Failed</c> gösterir).</summary>
    private static void ThrowIfFailed(Failures failures)
    {
        if (failures.Count > 0)
            throw new AggregateException(
                $"Kargo adımı işi {failures.Count} adımda düştü (ilk {failures.Reported.Count} hata içeride).", failures.Reported);
    }

    /// <summary>Hâli <paramref name="cutoff"/>'tan önce değişmiş adımların lisans başına sayısı, izlemesiz.</summary>
    private static Task<Dictionary<Guid, int>> CountByLicenseAsync(
        IQueryable<PaymentShipmentStep> steps, DateTimeOffset cutoff, CancellationToken ct) =>
        steps.AsNoTracking()
            .Where(s => s.StateChangedAt < cutoff)
            .GroupBy(s => s.LicenseId)
            .Select(g => new { LicenseId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.LicenseId, x => x.Count, ct);

    /// <summary>Hâlin ya da nedenin küçük harf kodu (olayların tel kuralı).</summary>
    private static string Code(Enum value) => value.ToString().ToLowerInvariant();

    /// <summary>Koşunun hata sayaçları: toplam ve raporlananlar.</summary>
    private sealed class Failures
    {
        public int Count { get; set; }

        public List<Exception> Reported { get; } = [];
    }

    /// <summary><c>ShipmentStepChanged</c> olayının <c>DetailsJson</c>'ı: önceki ve yeni hâl ile neden (küçük harf kod) ve değişimin
    /// nedeni (<c>shipment-closed</c>). Yalnız kod (§2.6).</summary>
    private sealed record StepChangedDetails(string FromState, string? FromReason, string State, string? Reason, string Cause);
}
