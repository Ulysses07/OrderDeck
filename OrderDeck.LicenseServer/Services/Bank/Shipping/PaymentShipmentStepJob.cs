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
/// <c>ShipmentStepChanged</c> (<c>{fromState, fromReason, state, reason, cause}</c>, yalnız kod). Adımın dosyası, <c>Excluded</c>
/// olmayan satırlardan, sırayla: (1) kurduğu bağların dosyaları (satırın bağı siparişin bugünkü bağına eşit: koşucunun ve okuyucunun
/// <c>SetBy</c> eşitliği, §4.6.5); yoksa (2) kümenin siparişlerinin bugünkü dosyaları (kalan ödemesiyle bağlı adımda Karar 22'nin
/// "kümesinin başka adımca bağlandığı" dosyası; mod Off push'unun başka dosyaya taşıdığı sipariş de buradan: push
/// <c>ShipmentSetAt</c>'e dokunmaz, K4, satır eski dosyayı gösterir); o da yoksa (3) satırların kayıtlı bağı (kargoya verilirken
/// iptal edilmiş siparişin bağı çözülür, <c>ShipmentShipping</c>). Biri açıksa soru kalır; dosyası bilinmeyen adımda kural
/// uygulanmaz. <c>OrdersChanged</c> operatör görmeden kapanmaz. Sorular <c>StateChangedAt</c> sırasıyla, <see cref="BatchSize"/>'lık
/// sayfalarla sonuna dek taranır: dosyası açık (yanıt bekleyen) eski sorular yenilerin kapanışını bekletmez. Okuma kilitsizdir;
/// kapanış seçimde görülen jetonla yazılır: seçimden sonra adıma başka yazım (kart kararı, bağ devri, sorunun yeniden sorulması)
/// dokunduysa kayıt yazılmaz, adım atlanır (hata sayılmaz), sonraki koşu taze okur. Siparişin ve dosyanın sonraki değişimi adımın
/// jetonunu artırmaz: kural okunduğu andaki hâle uygulanır.</para>
///
/// <para><b>Hata yalıtımı</b> (<see cref="BankMatchSweepJob"/>'ın kalıbı): bir adımın hatası sıradakini bekletmez. Hata adımın
/// Id'siyle loglanır (ilk <see cref="MaxReportedFailures"/>'i Error, gerisi Debug), sıradakine geçilir, sonda tek
/// <see cref="AggregateException"/> (Hangfire koşuyu <c>Failed</c> gösterir); düşen denemenin yazımı kalmaz, sonraki koşu yeniden alır.
/// Koşucunun yeniden denenebilir çakışmaları kendi içindedir (deneme sınırı, Karar 9): buraya yalnız kalıcı hata çıkar. Koşucu onu da
/// önce koşu sayar (kontrolcü kararı, Karar 9'a ek: deneme sayısı + 1, sıradaki deneme 4 dk sonra, 12'de <c>RetryExhausted</c> ile
/// bekleyen sayılır, listede ve günlük uyarıda görünür, saatte bir denenir; bu küçük yazım da düşerse yalnız uyarı logu), sonra özgün
/// istisnayı aynen fırlatır. Yalnız işin kendi iptali döngüyü hemen keser, hata sayılmaz.</para>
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

    /// <summary>Koşu başına en çok bu kadar vadeli adım işlenir, kalanı sonraki tık alır; karar sorusu geçişinin sayfa boyu (sorular
    /// sonuna dek taranır).</summary>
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
    /// Kapanmış dosyada karar sorusu (sınıf özeti): <c>Threshold</c> ya da <c>Shortage</c> bekleyen bağlı adımlar <c>StateChangedAt</c>
    /// sırasıyla (eşitlikte Id), <see cref="BatchSize"/>'lık sayfalarla sonuna dek taranır; dosyalarının hiçbiri açık olmayanlar
    /// <c>Bound</c> olur. Adımları ve dosyaları izlemesiz okur; her kapanış kendi kaydıyla, seçimde görülen jetonla. Kalkan soru sayısını
    /// döner.
    /// </summary>
    private async Task<int> CloseQuestionsOnClosedFilesAsync(DateTimeOffset now, Failures failures, CancellationToken ct)
    {
        var closed = 0;
        AskingStep? last = null;
        while (true)
        {
            var asking = db.PaymentShipmentSteps.AsNoTracking()
                .Where(s => s.State == PaymentShipmentStepState.BoundNeedsDecision
                            && (s.Reason == PaymentShipmentStepReason.Threshold || s.Reason == PaymentShipmentStepReason.Shortage));
            if (last is not null)
            {
                var (afterAt, afterId) = (last.StateChangedAt, last.Id);
                asking = asking.Where(s => s.StateChangedAt > afterAt
                                           || (s.StateChangedAt == afterAt && s.Id.CompareTo(afterId) > 0));
            }

            var page = await asking
                .OrderBy(s => s.StateChangedAt).ThenBy(s => s.Id)
                .Select(s => new AskingStep(s.Id, s.Version, s.StateChangedAt))
                .Take(BatchSize)
                .ToListAsync(ct);
            closed += await ClosePageAsync(page, now, failures, ct);
            if (page.Count < BatchSize) return closed;
            last = page[^1];
        }
    }

    /// <summary>Bir sayfanın kapanışları (sınıf özeti): dosyası bilinen ve hiçbiri açık olmayan adımlar, hata yalıtımıyla. Kalkan soru
    /// sayısını döner.</summary>
    private async Task<int> ClosePageAsync(
        IReadOnlyList<AskingStep> page, DateTimeOffset now, Failures failures, CancellationToken ct)
    {
        if (page.Count == 0) return 0;

        var files = await StepFilesAsync(page.Select(s => s.Id).ToList(), ct);
        var fileIds = files.Values.SelectMany(f => f).Distinct().ToList();
        var open = (await db.Shipments.AsNoTracking()
                .Where(s => fileIds.Contains(s.Id) && (s.Status == ShipmentStatus.Pending || s.Status == ShipmentStatus.Held))
                .Select(s => s.Id)
                .ToListAsync(ct))
            .ToHashSet();

        var closed = 0;
        foreach (var seen in page.Where(s => files[s.Id].Count > 0 && !files[s.Id].Any(open.Contains)))
        {
            try
            {
                if (await CloseQuestionAsync(seen, now, ct)) closed++;
            }
            catch (Exception ex) when (BankPaymentDecisionService.IsRetryable(ex) && !ct.IsCancellationRequested)
            {
                // Adıma yeniden okumadan sonra başka bir yazım (kart kararı, geri alma) dokundu: hata değil, sonraki koşu taze okur.
                log.LogInformation(
                    "Kargo adımı {StepId}: karar sorusu kaldırılamadı, eşzamanlı yazım (sql={SqlNumber}); sonraki koşu taze okur",
                    seen.Id, BankPaymentDecisionService.SqlNumberOf(ex));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                Fail(failures, ex, seen.Id);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }

        return closed;
    }

    /// <summary>
    /// Adımların dosyaları (sınıf özeti, "Kapanmış dosyada karar sorusu"), <c>Excluded</c> olmayan satırlardan: kurduğu bağların
    /// dosyaları; yoksa kümenin siparişlerinin bugünkü dosyaları; o da yoksa satırların kayıtlı bağı. Her adım için bir giriş
    /// (bilinmiyorsa boş). İzlemesiz okur.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> StepFilesAsync(
        IReadOnlyList<Guid> stepIds, CancellationToken ct)
    {
        var rows = (await db.PaymentShipmentStepOrders.AsNoTracking()
                .Where(o => stepIds.Contains(o.StepId) && !o.Excluded)
                .Select(o => new StepRow(o.StepId, o.OrderId, o.BoundShipmentId, o.BoundSetAt))
                .ToListAsync(ct))
            .ToLookup(r => r.StepId);
        var orderIds = rows.SelectMany(g => g).Select(r => r.OrderId).Distinct().ToList();
        var orders = orderIds.Count == 0
            ? new Dictionary<Guid, OrderBond>()
            : await db.Orders.AsNoTracking()
                .Where(o => orderIds.Contains(o.Id))
                .Select(o => new OrderBond(o.Id, o.ShipmentId, o.ShipmentSetAt))
                .ToDictionaryAsync(o => o.Id, ct);

        return stepIds.ToDictionary(id => id, id => FilesOf(rows[id], orders));
    }

    /// <summary>Bir adımın dosyaları, <see cref="StepFilesAsync"/>'in sırasıyla: kurduğu bağlar, kümenin bugünkü dosyaları, satırların
    /// kayıtlı bağı.</summary>
    private static IReadOnlyList<Guid> FilesOf(IEnumerable<StepRow> rows, IReadOnlyDictionary<Guid, OrderBond> orders)
    {
        var lines = rows.Select(r => (Row: r, Order: orders.GetValueOrDefault(r.OrderId))).ToList();
        var own = lines.Where(l => SetByStep(l.Row, l.Order)).Select(l => l.Row.BoundShipmentId!.Value).Distinct().ToList();
        if (own.Count > 0) return own;

        var current = lines.Where(l => l.Order?.ShipmentId is not null).Select(l => l.Order!.ShipmentId!.Value).Distinct().ToList();
        if (current.Count > 0) return current;

        return lines.Where(l => l.Row.BoundShipmentId is not null).Select(l => l.Row.BoundShipmentId!.Value).Distinct().ToList();
    }

    /// <summary>Satırın bağı siparişin bugünkü bağı mı: adımın kurduğu bağ (§4.6.5'in eşitliği; koşucunun ve okuyucunun
    /// <c>SetBy</c>'ı). Bulunmayan siparişte hayır.</summary>
    private static bool SetByStep(StepRow row, OrderBond? order) =>
        order is not null
        && row.BoundShipmentId is not null && row.BoundShipmentId == order.ShipmentId
        && row.BoundSetAt is not null && row.BoundSetAt == order.ShipmentSetAt;

    /// <summary>
    /// Adımın karar sorusunu kaldırır (sınıf özeti): adım izlenerek yeniden okunur; jetonu seçimde görülenden farklıysa (seçimden sonra
    /// başka yazım dokundu, dosya kümesi bayat olabilir) ya da hâli değiştiyse dokunulmaz (false); değilse <c>Bound</c>, neden boş, hâl
    /// anı <paramref name="now"/>, jeton + 1 ve <c>ShipmentStepChanged</c>, tek kayıtta (kaydı da jeton korur).
    /// </summary>
    private async Task<bool> CloseQuestionAsync(AskingStep seen, DateTimeOffset now, CancellationToken ct)
    {
        var step = await db.PaymentShipmentSteps.SingleOrDefaultAsync(s => s.Id == seen.Id, ct);
        if (step is not
            {
                State: PaymentShipmentStepState.BoundNeedsDecision,
                Reason: PaymentShipmentStepReason.Threshold or PaymentShipmentStepReason.Shortage
            }
            || step.Version != seen.Version)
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
            seen.Id, from, step.LicenseId);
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

    /// <summary>Karar sorusu geçişinin seçtiği adım: Id, seçimde görülen jeton ve hâl anı (sayfa imleci).</summary>
    private sealed record AskingStep(Guid Id, int Version, DateTimeOffset StateChangedAt);

    /// <summary>Adımın <c>Excluded</c> olmayan satırının sipariş ve bağ alanları.</summary>
    private sealed record StepRow(Guid StepId, Guid OrderId, Guid? BoundShipmentId, DateTimeOffset? BoundSetAt);

    /// <summary>Siparişin bugünkü bağı.</summary>
    private sealed record OrderBond(Guid Id, Guid? ShipmentId, DateTimeOffset? ShipmentSetAt);

    /// <summary><c>ShipmentStepChanged</c> olayının <c>DetailsJson</c>'ı: önceki ve yeni hâl ile neden (küçük harf kod) ve değişimin
    /// nedeni (<c>shipment-closed</c>). Yalnız kod (§2.6).</summary>
    private sealed record StepChangedDetails(string FromState, string? FromReason, string State, string? Reason, string Cause);
}
