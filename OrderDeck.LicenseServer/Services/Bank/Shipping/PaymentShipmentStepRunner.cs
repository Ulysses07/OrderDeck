using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.Shared.Sales;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>Bir koşunun sonucu (<see cref="PaymentShipmentStepRunner.RunAsync"/>).</summary>
public enum StepRunOutcome
{
    /// <summary>Adım yok ya da koşucunun işleyeceği hâlde değil (ya da kilit altında yeniden okununca hâli değişmiş): hiçbir şey
    /// yazılmadı.</summary>
    Skipped,

    /// <summary>Satış senkronu kapalı: adım <c>ModeOff</c> ile bekler (bekleyen sayılır), sıradaki deneme
    /// <see cref="PaymentShipmentStepRunner.RetryDelay"/> sonra.</summary>
    ModeOff,

    /// <summary>Devredilmemiş yayının siparişi kaldı: devredilenler bağlandı, adım <c>Waiting</c>/<c>SessionLive</c>.</summary>
    Waiting,

    /// <summary>Adım <c>Bound</c>.</summary>
    Bound,

    /// <summary>Adım karar bekliyor: <c>NeedsDecision</c> (<c>NothingToBind</c>) ya da <c>BoundNeedsDecision</c>
    /// (<c>OrdersChanged</c>, <c>Threshold</c>).</summary>
    NeedsDecision,

    /// <summary>Geri alınan onayın adımı kapandı.</summary>
    Closed,

    /// <summary>Denemelerin hepsi yeniden denenebilir hatayla düştü: deneme sayısı arttı, sıradaki deneme
    /// <see cref="PaymentShipmentStepRunner.RetryDelay"/> sonra.</summary>
    Retried,

    /// <summary>Deneme sınırı aşıldı: adım <c>RetryExhausted</c> ile bekler (bekleyen sayılır), saatte bir denenir.</summary>
    Exhausted,
}

/// <summary>
/// Onaylanan ödemenin kargo adımını bağlayan koşucu (banka havalesi spec'i 2026-10-10 §4.6.1-4/5/6/7, §4.6.4, §4.6.6; S3d planı Görev 6,
/// Karar 7-12, 15, 17 a, 21 b). Adım "Evet"in SaveChanges'inde doğar; bağı commit'ten sonra, komut hattının dışında koşucu kurar:
/// kimlik ve sürüm kapısı panelden ve otomatik onaydan geçilemez, günlüğe sahte kopya yazılırdı. Çağıranı iş ve commit sonrası tetiktir
/// (Hangfire'ın DI kapsamında); istek içinde koşmaz, yanıt <c>ship</c> kilidinin beklemesine bağlanmaz (Karar 7). Soruların bayrağına,
/// banka anahtarına ve bağlantı durumuna bakmaz: onaylanmış ödemenin adımı her durumda biter. Yalnız <c>Waiting</c> adımı işler; geri
/// alınan onayın adımı (<c>Reverting</c>: çözme, bağ devri ve kararın geri çevrilmesi) bu sürümde işlenmez, öbür hâller atlanır.
///
/// <para><b>Bir deneme (tek işlem).</b> Adım izlemesiz okunur; işlem açılır, mod kilitli okunur (<see cref="ReadCommittedLock"/>:
/// uçuştaki <c>disable</c>'ın commit'ini bekler; işlemin başında, yazımdan önce). Mod Off ise adım <c>ModeOff</c> ile bekler
/// (§4.6.1-7). Müşteri asıl kayda çözülür (<see cref="CustomerIdResolver"/>), kapsam kurulur (kopya <see cref="Guid.Empty"/>, sunucu
/// anı), <c>ship</c> kilidi alınır (<see cref="SalesCommandLock.ShipmentResource"/>: ad tek yerde normalleştirilir, iki kargo komutu ve
/// <c>decide</c> aynı müşteride aynı kilidi alır; Karar 11), adım satırlarıyla izlenerek yeniden okunur ve müşteri bir daha çözülür
/// (birleştirici siparişin <c>SyncVersion</c>'ını artırmaz, jeton birleştirmeyi göstermez). Dosyalar siparişlerden ÖNCE yüklenir
/// (jeton sırası): müşterinin açık dosyaları ve adımın kurduğu bağların dosyaları; sonra satırların siparişleri ve yayınları.
/// Siparişler tek süzgeçten geçer (<see cref="ShippingOrderFilter.Classify"/>; Karar 10): müşteri asıl kayda çözülür, kopya Id'li
/// donmuş sipariş düşmez; adımın bağı siparişinkine eşit satır "adımın bağı"dır, kartta seçilmeyen (<c>Excluded</c>) satır atlanır.
/// Bağlanabilenler <see cref="ShipmentBindCore.BindAsync"/>'le en yeni türetilmiş açık dosyaya bağlanır; yoksa dosya her denemede
/// yeni bir Guid'le açılır (<c>ProposedShipmentId</c> yalnız son önerilen Id'nin izidir, yeniden kullanılmaz: kapanan dosyanın Id'siyle
/// <c>ShipmentContentConflict</c> doğmasın; Karar 9), kaynağı <see cref="SalesModeDisable"/>'ın kuralıyla (yayının sahibi, yoksa
/// siparişin kaynağı; zincir en yeniye). Satır siparişin bağını aynen taşır (<c>BoundShipmentId</c>/<c>BoundSetAt</c>); fiyatı onaydan
/// sonra düzeltilmiş ve <c>PaidPrice</c>'ı boş siparişe onay fiyatı ödendiği fiyat olarak yazılır, <c>PriceSetAt</c> bağ anı
/// (Karar 15). Dosya türetmesi K7'nin ortak kuralıdır (<c>RederiveAffectedAsync</c>; Karar 12); defter çağrılmaz.
/// <c>WpfReplicas</c> ve <c>SalesCommandLogs</c> satırı yazılmaz (§4.6.6-4).</para>
///
/// <para><b>Yeni hâl (§4.6.1-5/6).</b> Devredilmemiş yayının siparişi kaldıysa adım <c>Waiting</c>/<c>SessionLive</c>, sıradaki deneme
/// <see cref="LiveDelay"/> sonra (iş 5 dakikada bir koşar ve vadeyi başında okur; Karar 8); saklı karar bekler. Değilse sırayla:
/// (a) adımın hiçbir bağı yok ve hepsi düştü: kalan ödemesi ise <c>Bound</c>, değilse <c>NeedsDecision(NothingToBind)</c> (sessiz
/// kapanış yeni ödemenin siparişini bağsız bırakırdı; adımın dosyası yok, saklı karar düşer, operatör seçimli kartla yeniden karar
/// verir). Kalan ödemesi: düşenlerin hepsi başka canlı adımın kurduğu bağla bağlı (okuyucunun <c>SetBy</c> eşitliği), o satırın kaydı bu
/// satırınkiyle aynı normalleştirilmiş kapsamda ve bu ödemenin o kapsamın bir kaydına geri alınmamış tahsisi var. Bağlama yapılmaz;
/// saklı karar (c)'nin kuralıyla kümenin bağlı olduğu açık dosyaların en yenisine uygulanır (§4.6.2: "karar kümenin bağlı olduğu
/// dosyaya uygulanır"; Karar 23'ün seçimsiz <c>decide</c>'ı da öyle yapar): aynı kümede iki adımın saklı kararı işleme sırasından
/// bağımsız aynı dosya hâlini bırakır. Kümenin açık dosyası kalmadıysa (kargolanmış ya da alıcı ödemeli) karar düşer: kapanmış dosya
/// saklı kararla yeniden açılmaz, <c>Bound</c> adımda kalan karar uygulanmış okunurdu (Karar 13). (b) Onaydan sonra iptal edilip
/// düşen sipariş (Karar 21 b): <c>BoundNeedsDecision(OrdersChanged)</c> yalnız satırının biriminin kalanı 0'ın altındayken (ödenmiş
/// ürün iptal edildi), kart satırında (<c>RecordId</c> boş) ve kalan bilinmezken; "sonra" = <c>CancelSetAt</c> adımın son kart
/// kararının (<c>ShipmentDecided</c>) anından, yoksa adımın doğuşundan sonra, damgasız iptal sonra sayılır. Kalan "adım bağlandıktan
/// sonra" (§4.6.1-5) okunur: bu koşunun bağları kaydedildikten sonra, aynı işlemde; okuyucu onları ve onay fiyatlarını görür (bağsız
/// satırın onay fiyatı sayılmaz, kayıttan önceki okuma kalanı büyük gösterip soruyu kaçırırdı). Soru doğarsa hâl ikinci küçük kayıtla
/// yazılır (jeton bir kez artar), eşiğin yerine geçer (bekleyen neden önce sorulur, §4.6.1-6). Saklı karar yine uygulanır. (c) Saklı
/// karar (<c>normal</c> dışı) adımın açık dosyasına (bu koşunun bağı, yoksa adımın kurduğu bağların açık dosyalarının en yenisi)
/// <see cref="ShipmentDecisionCore.ApplyAsync"/>'le uygulanır. Adımın açık dosyası kalmadıysa (masaüstü bu arada kargoladı ya da
/// alıcı ödemeli yaptı) karar (a)'daki gibi düşer: kapanmış dosya saklı kararla yeniden açılmaz, masaüstünün sonraki kararı ezilmez;
/// bağlanacak sipariş kalsaydı da karar kapanmış dosyaya değil, bağla birlikte yeni dosyaya inerdi. Çekirdek koştuysa
/// <c>ShipmentDecisionApplied {decision, effects}</c> yazılır: etkiler
/// kapsamın izlediği dosyalardan, SaveChanges'ten önce (<see cref="ShipmentDecisionEffects.Collect"/>; bu koşunun bağı dahil;
/// Karar 17 a). Koşucu <c>ShipmentDecided</c> yazmaz. (d) Eşik: karar yok ya da <c>normal</c>, dosya açık, havuz (müşteri satırının
/// <c>Pending</c>/<c>Held</c> dosyaları) lisansın bugünkü eşiğinde ⇒ <c>BoundNeedsDecision(Threshold)</c>
/// (<see cref="PaymentShipmentStepRules.AsksThreshold"/>; ayar kilitsiz okunur). (e) <c>Bound</c>. Başarılı koşuda deneme sayısı 0.
/// Bağlanan, devir bekleyen ve nedenine göre düşen sayıları <c>ShipmentBound</c> olayına yazılır (bir şey bağlandıysa ya da adım
/// beklemekten çıktıysa).</para>
///
/// <para><b>Commit.</b> Son SaveChanges'ten sonra, commit'ten önce müşteri bir kez daha çözülür: değiştiyse işlem geri alınır, izleyici
/// temizlenir (<see cref="ShipmentDecisionEffects.Collect"/>'in özgün değerleri de) ve deneme baştan kurulur. Birleştirici <c>ship</c>
/// kilidi almaz: okumayla kayıt arasında bitmiş bir birleştirme dosyayı kopyada, siparişi asılda bırakırdı. Dosyanın durumu
/// değiştiyse commit'ten sonra <c>ShipmentStatusChanged</c> etiket kuralı uygulanır (komut hattıyla eşlik; hata yutulur).</para>
///
/// <para><b>Deneme sınırı (Karar 9).</b> Koşu başına en çok <see cref="AttemptsPerRun"/> deneme; jeton, 1205, 2601/2627 ve kilit zaman
/// aşımı yeniden denenir (izleyici temizlenir, baştan). Hepsi düşerse ayrı küçük yazımda adım jetonuyla deneme sayısı + 1, sıradaki
/// deneme <see cref="RetryDelay"/> sonra; sayı <see cref="ExhaustAfter"/>'a varınca neden <c>RetryExhausted</c> (bekleyen sayılır),
/// sıradaki deneme <see cref="ExhaustedDelay"/> sonra. Adım sessizce kapanmaz, listede görünür (§4.6.6-6).</para>
///
/// <para>Bağlam kapsamla paylaşılır: her deneme izleyiciyi temizleyerek başlar (aynı kapsamda sırayla koşan adımların izlenen
/// satırları birbirine karışmasın); çağıranın bekleyen değişikliği olmamalı. Log yalnız sayı ve Id yazar.</para>
/// </summary>
public sealed class PaymentShipmentStepRunner(
    LicenseDbContext db,
    ShipmentAmountDeriver shipmentAmounts,
    SessionReleaser releaser,
    CustomerIdResolver customerIds,
    PaymentExpectationReader expectations,
    LabelRuleApplier labels,
    ILogger<PaymentShipmentStepRunner> log)
{
    /// <summary>Koşu başına deneme sayısı.</summary>
    public const int AttemptsPerRun = 3;

    /// <summary>Bu kadar düşen koşudan sonra neden <c>RetryExhausted</c> (≈ bir saat).</summary>
    public const int ExhaustAfter = 12;

    /// <summary>Düşen koşudan ve mod Off'tan sonra sıradaki deneme.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(4);

    /// <summary>Deneme sınırı aşılınca sıradaki deneme (saatte bir).</summary>
    public static readonly TimeSpan ExhaustedDelay = TimeSpan.FromHours(1);

    /// <summary>Devredilmemiş yayını bekleyen adımın sıradaki denemesi: iş 5 dakikada bir koşar ve vadeyi başında okur; +5 dk her
    /// seferinde bir tık kaçırırdı (Karar 8).</summary>
    public static readonly TimeSpan LiveDelay = TimeSpan.FromMinutes(4);

    /// <summary>Olayların <c>DetailsJson</c>'ı (karar servisinin biçimi).</summary>
    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Adımı bir kez koşturur (sınıf özeti): en çok <see cref="AttemptsPerRun"/> deneme, sonra deneme sınırı yazımı.
    /// </summary>
    /// <param name="stepId">Adım.</param>
    /// <param name="ct">İptal.</param>
    public async Task<StepRunOutcome> RunAsync(Guid stepId, CancellationToken ct)
    {
        Exception? failure = null;
        for (var attempt = 1; attempt <= AttemptsPerRun; attempt++)
        {
            db.ChangeTracker.Clear();
            try
            {
                if (await AttemptAsync(stepId, ct) is { } run)
                {
                    await AfterCommitAsync(stepId, run, ct);
                    return run.Outcome;
                }

                log.LogInformation(
                    "Kargo adımı {StepId}: müşteri kayıttan sonra başka asıl kayda çözüldü (birleştirme), deneme {Attempt} geri alındı",
                    stepId, attempt);
            }
            catch (Exception ex) when (IsRetryable(ex) && !ct.IsCancellationRequested)
            {
                failure = ex;
                log.LogInformation(
                    "Kargo adımı {StepId}: deneme {Attempt} eşzamanlı yazıma çarptı ({Error}, sql={SqlNumber})",
                    stepId, attempt, ex.GetType().Name, BankPaymentDecisionService.SqlNumberOf(ex));
            }
        }

        db.ChangeTracker.Clear();
        return await RecordFailureAsync(stepId, failure, ct);
    }

    /// <summary>Bir deneme, tek işlemde (sınıf özeti, "Bir deneme"). Müşteri kayıttan sonra başka asıl kayda çözüldüyse boş: işlem
    /// geri alınır, deneme baştan.</summary>
    private async Task<Run?> AttemptAsync(Guid stepId, CancellationToken ct)
    {
        var head = await db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.Id == stepId)
            .Select(s => new { s.LicenseId, s.State, s.CustomerKey })
            .SingleOrDefaultAsync(ct);
        if (head is null || head.State != PaymentShipmentStepState.Waiting)
            return new Run(StepRunOutcome.Skipped, head?.LicenseId ?? Guid.Empty);

        var licenseId = head.LicenseId;
        var now = DateTimeOffset.UtcNow;
        await using IDbContextTransaction? transaction =
            db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        var mode = await db.Licenses.WithReadCommittedLock().AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => (SalesSyncMode?)l.SalesSyncMode)
            .SingleOrDefaultAsync(ct);
        if (mode != SalesSyncMode.On)
            return await WaitModeOffAsync(stepId, licenseId, now, transaction, ct);

        var customer = await CanonicalAsync(licenseId, head.CustomerKey, ct);
        var scope = new SalesCommandScope(db, shipmentAmounts, releaser, licenseId, Guid.Empty, now, []);
        await scope.AcquireLockAsync(SalesCommandLock.ShipmentResource(licenseId, customer), ct);

        var step = await db.PaymentShipmentSteps.Include(s => s.Orders).SingleOrDefaultAsync(s => s.Id == stepId, ct);
        if (step is null || step.State != head.State) return new Run(StepRunOutcome.Skipped, licenseId);
        if (await CanonicalAsync(licenseId, step.CustomerKey, ct) != customer) return null;

        // Dosyalar siparişlerden ÖNCE (jeton sırası, ShipmentAmountDeriver): müşterinin açık dosyaları ve adımın kurduğu bağların
        // dosyaları (bu koşuda bağlanacak bir şey kalmasa da saklı kararın ve eşiğin dosyası onlardandır).
        var open = (await scope.LoadOpenShipmentsAsync(customer, null, ct)).ToList();
        var bondFiles = await scope.LoadShipmentsAsync(
            step.Orders.Where(o => o.BoundShipmentId is not null).Select(o => o.BoundShipmentId!.Value), ct);
        var rows = step.Orders.Where(o => !o.Excluded).OrderBy(o => o.OrderId).ToList();
        var orders = await scope.TryLoadOrdersAsync(rows.Select(r => r.OrderId).ToList(), ct);
        var sessions = await SessionsAsync(licenseId, orders.Values, ct);
        var canonical = orders.Count == 0
            ? new Dictionary<string, string>()
            : await customerIds.CanonicalHexOfAsync(licenseId, orders.Values.Select(o => o.CustomerId), ct);
        var lines = Sort(rows, orders, sessions, canonical, KeyOf(customer));

        Shipment? target = null;
        if (lines.Bindable.Count > 0)
        {
            var proposed = Guid.NewGuid();
            var bound = lines.Bindable.Select(l => l.Order!).ToList();
            var origin = await OriginAsync(licenseId, proposed, bound, sessions, ct);
            target = await ShipmentBindCore.BindAsync(scope, customer, open, bound, proposed, origin, ct);
            step.ProposedShipmentId = proposed;
            foreach (var line in lines.Bindable)
            {
                var order = line.Order!;
                line.Row.BoundShipmentId = order.ShipmentId;
                line.Row.BoundSetAt = order.ShipmentSetAt;
                if (order.Price == line.Row.PriceAtApproval || order.PaidPrice is not null) continue;
                order.PaidPrice = line.Row.PriceAtApproval;
                order.PriceSetAt = scope.Now;
                scope.MarkChanged(order, OrderUnit.Shipment, OrderUnit.Price);
            }
        }

        PaymentShipmentStepState state;
        PaymentShipmentStepReason? reason = null;
        DateTimeOffset? next = null;
        string? statusChanged = null;
        var cancelled = false;
        if (lines.Live > 0)
        {
            state = PaymentShipmentStepState.Waiting;
            reason = PaymentShipmentStepReason.SessionLive;
            next = now + LiveDelay;
        }
        else if (target is null && lines.Own.Count == 0)
        {
            if (await SettledByOtherStepAsync(step, lines.Dropped, ct))
            {
                // Kalan ödemesi: bağlama yok, saklı karar kümenin bağlı olduğu açık dosyaya (§4.6.2). Açık dosyası kalmamış kümede düşer:
                // kapanmış dosya saklı kararla yeniden açılmaz, Bound adımda kalsa uygulanmış karar okunurdu (Karar 13).
                state = PaymentShipmentStepState.Bound;
                if (SettledFile(lines.Dropped, open) is { } file)
                    statusChanged = await ApplyStoredDecisionAsync(scope, step, customer, file, now, ct);
                else
                    step.Decision = null;
            }
            else
            {
                // Adımın dosyası yok: saklı karar uygulanamaz, düşer; operatör seçimli kartla yeniden karar verir.
                state = PaymentShipmentStepState.NeedsDecision;
                reason = PaymentShipmentStepReason.NothingToBind;
                step.Decision = null;
            }
        }
        else
        {
            state = PaymentShipmentStepState.Bound;
            // (b) bu koşunun bağları kaydedildikten sonra okunur (aşağıda): iptal edilip düşen sipariş varsa.
            cancelled = lines.Dropped.Any(l => l.Verdict == ShippingOrderVerdict.Cancelled);

            // (c) Saklı kararın dosyası: bu koşunun bağı, yoksa adımın kurduğu bağların açık dosyası. Açık dosyası kalmamış adımda (a)'daki
            // gibi düşer: kapanmış dosya saklı kararla yeniden açılmaz, Bound adımda kalsa uygulanmış karar okunurdu (Karar 13).
            var file = target ?? NewestOwnFile(lines.Own, bondFiles);
            if (file is not null)
                statusChanged = await ApplyStoredDecisionAsync(scope, step, customer, file, now, ct);
            else
                step.Decision = null;

            var settings = await LicenseShippingSettingsStore.ReadAsync(db, licenseId, ct);
            var poolFiles = file is null ? open : open.Append(file);
            var pool = poolFiles.DistinctBy(s => s.Id).Where(IsOpen).Sum(s => s.CumulativeAmount);
            if (PaymentShipmentStepRules.AsksThreshold(step.Decision, file is not null && IsOpen(file), pool, settings))
            {
                state = PaymentShipmentStepState.BoundNeedsDecision;
                reason = PaymentShipmentStepReason.Threshold;
            }
        }

        await scope.RederiveAffectedAsync(ct);
        if (target is not null || state != PaymentShipmentStepState.Waiting)
            AddEvent(step, BankDecisionActions.ShipmentBound, now,
                new BoundDetails(target?.Id, lines.Bindable.Count, lines.Live, DroppedCounts(lines.Dropped)));

        if (state != step.State) step.StateChangedAt = now;
        step.State = state;
        step.Reason = reason;
        step.NextAttemptAt = next;
        step.Attempts = 0;
        step.Version++;
        await db.SaveChangesAsync(ct);

        // (b) "adım bağlandıktan sonra" (§4.6.1-5): okuyucu aynı işlemde bu koşunun bağlarını ve onay fiyatlarını görür. Soru eşiğin
        // yerine geçer; hâl ikinci kayıtla yazılır, jeton bu işlemde bir kez artar (StateChangedAt bekleyişten çıkışta yazıldı).
        if (cancelled && await CancelAfterApprovalAsksAsync(step, customer, lines.Dropped, now, ct))
        {
            state = PaymentShipmentStepState.BoundNeedsDecision;
            reason = PaymentShipmentStepReason.OrdersChanged;
            step.State = state;
            step.Reason = reason;
            await db.SaveChangesAsync(ct);
        }

        if (await CanonicalAsync(licenseId, step.CustomerKey, ct) != customer) return null;
        if (transaction is not null) await transaction.CommitAsync(ct);
        return new Run(OutcomeOf(state), licenseId, statusChanged, lines.Bindable.Count, lines.Live, lines.Dropped.Count);
    }

    /// <summary>Mod Off (§4.6.1-7): adım <c>ModeOff</c> ile bekler, sıradaki deneme <see cref="RetryDelay"/> sonra, jeton + 1.</summary>
    private async Task<Run> WaitModeOffAsync(
        Guid stepId, Guid licenseId, DateTimeOffset now, IDbContextTransaction? transaction, CancellationToken ct)
    {
        var step = await db.PaymentShipmentSteps.SingleOrDefaultAsync(s => s.Id == stepId, ct);
        if (step is null || step.State != PaymentShipmentStepState.Waiting) return new Run(StepRunOutcome.Skipped, licenseId);

        step.Reason = PaymentShipmentStepReason.ModeOff;
        step.NextAttemptAt = now + RetryDelay;
        step.Version++;
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return new Run(StepRunOutcome.ModeOff, licenseId);
    }

    /// <summary>Deneme sınırı (sınıf özeti, "Deneme sınırı"): ayrı küçük yazımda, adım jetonuyla.</summary>
    private async Task<StepRunOutcome> RecordFailureAsync(Guid stepId, Exception? failure, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var step = await db.PaymentShipmentSteps.SingleOrDefaultAsync(s => s.Id == stepId, ct);
        if (step is null || step.State != PaymentShipmentStepState.Waiting) return StepRunOutcome.Skipped;

        step.Attempts++;
        step.Version++;
        var exhausted = step.Attempts >= ExhaustAfter;
        if (exhausted) step.Reason = PaymentShipmentStepReason.RetryExhausted;
        step.NextAttemptAt = now + (exhausted ? ExhaustedDelay : RetryDelay);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsRetryable(ex) && !ct.IsCancellationRequested)
        {
            // Adıma bu arada başka bir yazım (geri alma, başka bir koşu) dokundu: sayaç bu koşuda yazılmaz, sıradaki koşu taze okur.
            log.LogWarning(
                "Kargo adımı {StepId}: deneme sayısı yazılamadı, eşzamanlı yazım (sql={SqlNumber})",
                stepId, BankPaymentDecisionService.SqlNumberOf(ex));
            return StepRunOutcome.Retried;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        log.LogWarning(
            "Kargo adımı {StepId}: {Runs}. koşu da düştü ({Error}, sql={SqlNumber}), sıradaki deneme {NextAttemptAt:O}{Exhausted}",
            stepId, step.Attempts, failure?.GetType().Name ?? "birleştirme",
            failure is null ? null : BankPaymentDecisionService.SqlNumberOf(failure), step.NextAttemptAt,
            exhausted ? ", RetryExhausted" : "");
        return exhausted ? StepRunOutcome.Exhausted : StepRunOutcome.Retried;
    }

    /// <summary>Commit'ten sonra: durumu değişen dosyanın müşterisine etiket kuralı (hata yutulur) ve log.</summary>
    private async Task AfterCommitAsync(Guid stepId, Run run, CancellationToken ct)
    {
        if (run.StatusChangedCustomer is { } customer)
            await labels.TryApplyAndSaveByWpfCustomersAsync(run.LicenseId, WaLabelEvent.ShipmentStatusChanged, [customer], ct);
        if (run.Outcome == StepRunOutcome.Skipped) return;

        log.LogInformation(
            "Kargo adımı {StepId}: {Outcome} — {Bound} sipariş bağlandı, {Live} devir bekliyor, {Dropped} düştü (license={LicenseId})",
            stepId, run.Outcome, run.Bound, run.Live, run.Dropped, run.LicenseId);
    }

    /// <summary>Satırların sınıfı (sınıf özeti, "Bir deneme"): adımın bağı, bağlanabilir, devir bekleyen sayısı ve düşenler.</summary>
    private static Lines Sort(
        IReadOnlyList<PaymentShipmentStepOrder> rows,
        IReadOnlyDictionary<Guid, Order> orders,
        IReadOnlyDictionary<Guid, StreamSession> sessions,
        IReadOnlyDictionary<string, string> canonical,
        string customerKey)
    {
        var customers = new HashSet<string>(StringComparer.Ordinal) { customerKey };
        var own = new List<Line>();
        var bindable = new List<Line>();
        var dropped = new List<Line>();
        var live = 0;
        foreach (var row in rows)
        {
            var order = orders.GetValueOrDefault(row.OrderId);
            if (order is not null && SetByStep(row, order))
            {
                own.Add(new Line(row, order, null));
                continue;
            }

            var session = order?.SessionId is { } sessionId ? sessions.GetValueOrDefault(sessionId) : null;
            var verdict = ShippingOrderFilter.Classify(
                order, session, order is null ? null : canonical.GetValueOrDefault(order.CustomerId), customers);
            switch (verdict)
            {
                case ShippingOrderVerdict.Bindable:
                    bindable.Add(new Line(row, order, verdict));
                    break;
                case ShippingOrderVerdict.Live:
                    live++;
                    break;
                default:
                    dropped.Add(new Line(row, order, verdict));
                    break;
            }
        }

        return new Lines(own, bindable, live, dropped);
    }

    /// <summary>Satırın bağı siparişin bugünkü bağı mı: adımın kurduğu bağ (§4.6.5'in eşitliği, okuyucunun <c>SetBy</c>'ı).</summary>
    private static bool SetByStep(PaymentShipmentStepOrder row, Order order) =>
        row.BoundShipmentId is not null && row.BoundShipmentId == order.ShipmentId
        && row.BoundSetAt is not null && row.BoundSetAt == order.ShipmentSetAt;

    /// <summary>Adımın kurduğu bağların açık dosyalarının en yenisi (bu koşuda bağlanan yoksa saklı kararın ve eşiğin dosyası).
    /// Kargolanmış ya da alıcı ödemeli dosya hedef olmaz (<see cref="SettledFile"/>'ın kuralı): masaüstünün kapattığı dosyayı saklı
    /// karar yeniden açmaz.</summary>
    private static Shipment? NewestOwnFile(IEnumerable<Line> own, IReadOnlyDictionary<Guid, Shipment> files) =>
        SalesCommandScope.NewestFirst(own
                .Select(l => files.GetValueOrDefault(l.Order!.ShipmentId!.Value))
                .OfType<Shipment>()
                .Where(IsOpen)
                .DistinctBy(s => s.Id))
            .FirstOrDefault();

    /// <summary>Kalan ödemesinde kümenin bağlı olduğu dosya (sınıf özeti, "Yeni hâl" a): düşenlerin siparişlerinin bağlı olduğu açık
    /// dosyaların en yenisi. Açık dosyalar siparişlerden önce izlenerek yüklendi (jeton sırası); kargolanmış ya da alıcı ödemeli dosya
    /// hedef olmaz. Düşenlerin hepsinin bağı var (<see cref="SettledByOtherStepAsync"/>).</summary>
    private static Shipment? SettledFile(IEnumerable<Line> dropped, IEnumerable<Shipment> open)
    {
        var files = dropped.Select(l => l.Order!.ShipmentId!.Value).ToHashSet();
        return SalesCommandScope.NewestFirst(open.Where(s => files.Contains(s.Id))).FirstOrDefault();
    }

    /// <summary>
    /// Saklı kararı açık dosyaya uygular (sınıf özeti, "Yeni hâl" c): kararsız ya da <c>normal</c> adımda yazım yok. Dosyayı çağıran
    /// seçer, yalnız açık olanı (<see cref="SettledFile"/>, <see cref="NewestOwnFile"/>); açık dosyası kalmamış adımda kararı çağıran
    /// düşürür. Açık olmayan dosyada yazmamak savunmadır: kapanmış dosya yeniden açılmaz, çekirdeğin hedefi kargolanmamış olmalı.
    /// Çekirdek koşunca <c>ShipmentDecisionApplied {decision, effects}</c>: etkiler kapsamın izlediği dosyalardan, SaveChanges'ten önce
    /// (Karar 17 a). Bir dosyanın durumu değiştiyse müşteriyi döner (commit sonrası etiket kuralı).
    /// </summary>
    private async Task<string?> ApplyStoredDecisionAsync(
        SalesCommandScope scope, PaymentShipmentStep step, string customer, Shipment file, DateTimeOffset now, CancellationToken ct)
    {
        if (step.Decision is not { } decision || decision == PaymentShipmentStepDecision.Normal || !IsOpen(file))
            return null;

        var wire = PaymentShipmentStepRules.Wire(decision);
        var applied = await ShipmentDecisionCore.ApplyAsync(scope, customer, file, wire, ct);
        AddEvent(step, BankDecisionActions.ShipmentDecisionApplied, now, new AppliedDetails(
            wire, ShipmentDecisionEffects.ToDetails(ShipmentDecisionEffects.Collect(db, scope.TrackedShipments.Values))));
        return applied.StatusChanged ? customer : null;
    }

    /// <summary>
    /// Kalan ödemesi (§4.6.1-5; sınıf özeti, "Yeni hâl" a): düşenlerin hepsi başka canlı adımın kurduğu bağla bağlı, o adımın satırının
    /// kaydı bu satırınkiyle aynı normalleştirilmiş kapsamda ve bu ödemenin o kapsamın bir kaydına geri alınmamış tahsisi var. Satırı
    /// kayıtsız (kart satırı) ya da siparişi bağsız olan düşen istisnayı bozar; düşen yoksa istisna yok. İzlemesiz okur.
    /// </summary>
    private async Task<bool> SettledByOtherStepAsync(PaymentShipmentStep step, IReadOnlyList<Line> dropped, CancellationToken ct)
    {
        if (dropped.Count == 0
            || dropped.Any(l => l.Row.RecordId is null || l.Order is not { ShipmentId: not null, ShipmentSetAt: not null }))
            return false;

        var licenseId = step.LicenseId;
        var stepId = step.Id;
        var paymentId = step.PaymentId;
        var orderIds = dropped.Select(l => l.Row.OrderId).ToList();
        var others = await db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.OrderId) && o.StepId != stepId
                        && o.RecordId != null && o.BoundShipmentId != null && o.BoundSetAt != null
                        && o.Step.State != PaymentShipmentStepState.Reverting && o.Step.State != PaymentShipmentStepState.Closed)
            .Select(o => new { o.OrderId, RecordId = o.RecordId!.Value, o.BoundShipmentId, o.BoundSetAt })
            .ToListAsync(ct);
        if (others.Count == 0) return false;

        var allocated = await db.PaymentExpectationAllocations.AsNoTracking()
            .Where(a => a.LicenseId == licenseId && a.PaymentId == paymentId && a.ReversedAt == null)
            .Select(a => a.ExpectationId)
            .Distinct()
            .ToListAsync(ct);
        var recordIds = dropped.Select(l => l.Row.RecordId!.Value)
            .Concat(others.Select(o => o.RecordId))
            .Concat(allocated)
            .Distinct()
            .ToList();
        var scopes = (await db.PaymentRequestRecords.AsNoTracking()
                .Where(r => r.LicenseId == licenseId && recordIds.Contains(r.Id))
                .Select(r => new { r.Id, r.ScopeKey })
                .ToListAsync(ct))
            .ToDictionary(r => r.Id, r => PaymentExpectationReader.ScopeOf(r.ScopeKey));
        var paidScopes = allocated.Where(scopes.ContainsKey).Select(id => scopes[id]).ToHashSet(StringComparer.Ordinal);

        return dropped.All(l =>
            scopes.TryGetValue(l.Row.RecordId!.Value, out var scope)
            && paidScopes.Contains(scope)
            && others.Any(o => o.OrderId == l.Row.OrderId
                               && o.BoundShipmentId == l.Order!.ShipmentId
                               && o.BoundSetAt == l.Order.ShipmentSetAt
                               && scopes.TryGetValue(o.RecordId, out var otherScope)
                               && string.Equals(otherScope, scope, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Onaydan sonraki iptal soruyu doğurur mu (Karar 21 b; sınıf özeti, "Yeni hâl" b): düşen iptallerden "sonra" olan (damgasız ya da
    /// adımın son kart kararından, yoksa doğuşundan sonra) bir satır kart satırıysa ya da biriminin kalanı bilinmiyor veya 0'ın
    /// altındaysa. Kalan, adımın müşterisinin kişisinin okumasından (izlemesiz, kilitsiz); çağıran bu koşunun bağlarını kaydettikten
    /// sonra, aynı işlemde çağırır: okuyucu onları ve onay fiyatlarını görür. GUID'siz yerel müşteride kişi yoktur, kalan bilinmez.
    /// </summary>
    private async Task<bool> CancelAfterApprovalAsksAsync(
        PaymentShipmentStep step, string customer, IReadOnlyList<Line> dropped, DateTimeOffset now, CancellationToken ct)
    {
        var cancelled = dropped.Where(l => l.Verdict == ShippingOrderVerdict.Cancelled).ToList();
        if (cancelled.Count == 0) return false;

        var licenseId = step.LicenseId;
        var stepId = step.Id;
        var paymentId = step.PaymentId;
        var lastCard = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == licenseId && e.PaymentId == paymentId && e.StepId == stepId
                        && e.Action == BankDecisionActions.ShipmentDecided)
            .MaxAsync(e => (DateTimeOffset?)e.CreatedAt, ct);
        var cutoff = lastCard ?? step.CreatedAt;
        var after = cancelled.Where(l => l.Order!.CancelSetAt is not { } at || at > cutoff).ToList();
        if (after.Count == 0) return false;
        if (after.Any(l => l.Row.RecordId is null) || !PaymentPersonKey.TryParseGuid(customer, out var person)) return true;

        var read = await expectations.ReadAsync(licenseId, person, 0m, now, ct);
        return after.Any(l => read.Allocation.FirstOrDefault(r => r.RecordId == l.Row.RecordId) is not { Remaining: >= 0m });
    }

    /// <summary>Açılacak dosyanın kaynağı (§4.6.4): <see cref="SalesModeDisable"/>'ın kuralı, bağlanacak siparişlerle (yayının sahibi,
    /// yoksa siparişin kaynağı; zincir en yeniye; payı büyük olan). Bağlanabilir siparişin kaynağı ve yayını doludur.</summary>
    private async Task<Guid> OriginAsync(
        Guid licenseId, Guid proposed, IReadOnlyList<Order> orders, IReadOnlyDictionary<Guid, StreamSession> sessions,
        CancellationToken ct)
    {
        // Makine adı ve parmak izi okunmaz.
        var replicas = await db.WpfReplicas.AsNoTracking()
            .Where(r => r.LicenseId == licenseId)
            .Select(r => new SalesModeDisable.ReplicaLink(r.ReplicaId, r.PreviousReplicaId, r.LastSeenAt))
            .ToListAsync(ct);
        var linked = orders
            .Select(o => new SalesModeDisable.LinkedOrder(o.Id, proposed, sessions[o.SessionId!.Value].OwnerReplicaId,
                o.OriginReplicaId, o.Price, o.CancelledAt is not null, o.IsTentativeBackup))
            .ToList();
        return SalesModeDisable.Build([new Shipment { Id = proposed }], linked, replicas).Shipments[0].NewOriginReplicaId
               ?? throw new InvalidOperationException("Bağlanabilir siparişlerin kaynağı bilinir; açılacak dosyanın kaynağı bulunamadı.");
    }

    /// <summary>Siparişlerin yayınları, bu lisanstan, izlemesiz.</summary>
    private async Task<IReadOnlyDictionary<Guid, StreamSession>> SessionsAsync(
        Guid licenseId, IEnumerable<Order> orders, CancellationToken ct)
    {
        var ids = orders.Where(o => o.SessionId is not null).Select(o => o.SessionId!.Value).Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<Guid, StreamSession>();
        return await db.StreamSessions.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && ids.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);
    }

    private async Task<string> CanonicalAsync(Guid licenseId, string customerKey, CancellationToken ct) =>
        (await customerIds.CanonicalHexOfAsync(licenseId, [customerKey], ct))[customerKey];

    /// <summary>Kargo adımının olayı (Karar 27): adım ve ödeme dolu, hareket ve müşteri boş, koşucunun aktörü; ayrıntı yalnız Id, sayı,
    /// kod ve an.</summary>
    private void AddEvent(PaymentShipmentStep step, string action, DateTimeOffset now, object details) =>
        db.BankDecisionEvents.Add(new BankDecisionEvent
        {
            Id = Guid.NewGuid(),
            LicenseId = step.LicenseId,
            CreatedAt = now,
            PaymentId = step.PaymentId,
            StepId = step.Id,
            ActorKind = BankDecisionActorKind.System,
            Surface = BankDecisionSurface.Runner,
            Action = action,
            RuleVersion = BankAutoApproveRule.Version,
            DetailsJson = JsonSerializer.Serialize(details, details.GetType(), DetailsJsonOptions),
        });

    /// <summary>Düşen sayıları nedenine göre, nedenin küçük harf koduyla (sıra nedenlerin sırası).</summary>
    private static IReadOnlyDictionary<string, int> DroppedCounts(IEnumerable<Line> dropped) =>
        dropped
            .GroupBy(l => l.Verdict!.Value)
            .OrderBy(g => g.Key)
            .ToDictionary(g => g.Key.ToString().ToLowerInvariant(), g => g.Count(), StringComparer.Ordinal);

    /// <summary>Asıl kaydın adım anahtarı biçimi: GUID'li kayıt küçük harf "N", GUID'siz yerel müşteri ham.</summary>
    private static string KeyOf(string customer) =>
        PaymentPersonKey.TryParseGuid(customer, out var id) ? id.ToString("N") : customer;

    private static bool IsOpen(Shipment shipment) => shipment.Status is ShipmentStatus.Pending or ShipmentStatus.Held;

    private static StepRunOutcome OutcomeOf(PaymentShipmentStepState state) => state switch
    {
        PaymentShipmentStepState.Waiting => StepRunOutcome.Waiting,
        PaymentShipmentStepState.Bound => StepRunOutcome.Bound,
        _ => StepRunOutcome.NeedsDecision,
    };

    /// <summary>Yeniden denenebilir hata (Karar 9): karar servisinin kuralı (jeton, 2601/2627/547, 1205) ve <c>ship</c> kilidinin zaman
    /// aşımı (<c>stale</c>); önerilen dosya Id'si eşzamanlı alınmışsa (<c>content-conflict</c>) yeni Id'yle yeniden denenir.</summary>
    private static bool IsRetryable(Exception ex) =>
        BankPaymentDecisionService.IsRetryable(ex)
        || ex is SalesCommandRejection { Code: SalesCommandRejection.CodeStale or SalesCommandRejection.CodeContentConflict };

    /// <summary>Bir koşunun sonucu, commit sonrası işi ve logu için.</summary>
    /// <param name="StatusChangedCustomer">Saklı kararla bir dosyanın durumu değiştiyse müşteri (etiket kuralı).</param>
    private sealed record Run(
        StepRunOutcome Outcome, Guid LicenseId, string? StatusChangedCustomer = null, int Bound = 0, int Live = 0, int Dropped = 0);

    /// <summary>Bir satır, siparişi (bulunmadıysa boş) ve süzgecin sınıfı (adımın bağında boş).</summary>
    private sealed record Line(PaymentShipmentStepOrder Row, Order? Order, ShippingOrderVerdict? Verdict);

    /// <summary>Satırların sınıfı: adımın bağı, bağlanabilir, devir bekleyen sayısı ve düşenler.</summary>
    private sealed record Lines(IReadOnlyList<Line> Own, IReadOnlyList<Line> Bindable, int Live, IReadOnlyList<Line> Dropped);

    /// <summary><c>ShipmentBound</c> olayının <c>DetailsJson</c>'ı: bu koşuda bağlanan dosya (yoksa boş), bağlanan ve devir bekleyen
    /// sayıları, düşenler nedenine göre (küçük harf kod → sayı).</summary>
    private sealed record BoundDetails(Guid? ShipmentId, int Bound, int Live, IReadOnlyDictionary<string, int> Dropped);

    /// <summary><c>ShipmentDecisionApplied</c> olayının <c>DetailsJson</c>'ı (Karar 17 a): uygulanan karar (kebab) ve dosyalardaki
    /// etkiler (<see cref="ShipmentDecisionEffects.ToDetails"/>).</summary>
    private sealed record AppliedDetails(string Decision, IReadOnlyList<ShipmentDecisionEffects.EffectDetails> Effects);
}
