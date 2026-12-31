using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.Shared.Sales;
using SyncOrderItem = OrderDeck.LicenseServer.Controllers.Licenses.LicensesSessionsSyncController.SyncOrderItem;
using SyncSessionItem = OrderDeck.LicenseServer.Controllers.Licenses.LicensesSessionsSyncController.SyncSessionItem;

namespace OrderDeck.LicenseServer.Controllers.Licenses;

/// <summary>
/// Yayın ve etiket senkronunun kopya uçları — spec 2026-10-13 §4.5. Desen satış gönderim uçlarıyla aynı
/// (<see cref="LicensesSessionsSyncController"/>): <c>Bearer-Customer</c> + rotadaki lisans çağırana ait olmalı,
/// değilse 404.
/// <list type="bullet">
///   <item><c>POST sales/hello</c> — kopyanın kimliği, yetenek düzeyi, bildirdiği kargo ayarı ve geçiş bayrakları.</item>
///   <item><c>GET sales/state</c> — her turda (30 sn) okunan lisans durumu; <c>replicaId</c> ve <c>seenMode</c>
///   verilirse kalp atışı sayılır.</item>
///   <item><c>GET sales/changes</c> — değişiklik akışı (§4.4, <see cref="SalesChangesFeed"/>); kalp atışı state ile
///   aynı.</item>
///   <item><c>POST sales/backfill</c> — Ws'nin ilk açılışındaki geri doldurma (§4.3): yalnız boşu doldurur,
///   bildirimsiz, birim ayrışmasını döner.</item>
/// </list>
/// </summary>
[ApiController]
[Route("api/v1/licenses/{licenseId:guid}/sales")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class LicensesSalesController : ControllerBase
{
    /// <summary>Mod kapısının "son 14 günde görülen" penceresi (§4.10-1, -2); eski sürüm listesi de bununla.</summary>
    private static readonly TimeSpan RecentWindow = TimeSpan.FromDays(14);

    private const int MaxNameLength = 128;

    private readonly LicenseDbContext _db;
    private readonly SalesReplicaService _replicas;
    private readonly SalesChangesFeed _feed;
    private readonly SessionReleaser _releaser;
    private readonly ShipmentAmountDeriver _shipmentAmounts;
    private readonly StockLedgerWriter _ledger;
    private readonly CustomerIdResolver _customerIds;
    private readonly BankTransferReader _bank;
    private readonly SalesSyncOptions _options;
    private readonly OffBroadcastOptions _offBroadcast;
    private readonly OrderReturnsClientGate _returnsGate;
    private readonly ILogger<LicensesSalesController> _log;

    public LicensesSalesController(
        LicenseDbContext db,
        SalesReplicaService replicas,
        SalesChangesFeed feed,
        SessionReleaser releaser,
        ShipmentAmountDeriver shipmentAmounts,
        StockLedgerWriter ledger,
        CustomerIdResolver customerIds,
        BankTransferReader bank,
        IOptions<SalesSyncOptions> options,
        IOptions<OffBroadcastOptions> offBroadcast,
        OrderReturnsClientGate returnsGate,
        ILogger<LicensesSalesController> log)
    {
        _db = db;
        _replicas = replicas;
        _feed = feed;
        _releaser = releaser;
        _shipmentAmounts = shipmentAmounts;
        _ledger = ledger;
        _customerIds = customerIds;
        _bank = bank;
        _options = options.Value;
        _offBroadcast = offBroadcast.Value;
        _returnsGate = returnsGate;
        _log = log;
    }

    // ─── hello ────────────────────────────────────────────────────────────

    public sealed record ReportedShippingDto(decimal? Threshold, decimal? Fee);

    /// <param name="PreviousReplicaId">Geri yüklemeden önceki kimlik (§8.7); bir kez yazılır.</param>
    /// <param name="FeatureLevel">Derlemenin yetenek düzeyi; mod kapısı 3 ister (§4.10-2).</param>
    /// <param name="ReportedShipping">Kopyanın yerel kargo ayarı; lisans geneli ayar yazılmadan önce yan yana
    /// gösterilir (§6.2). Verilmezse saklanan değer değişmez.</param>
    /// <param name="BackfillCompleted">Geri doldurma ve birim ayrışması onarımı bitti (§8.2-5). Yalnız
    /// <c>true</c> etkilidir; damga hiç silinmez.</param>
    /// <param name="PaymentHistoryCompleted">Ödeme geçmişi geri doldurması bitti (§8.2-6).</param>
    public sealed record HelloRequest(
        Guid? ReplicaId,
        Guid? PreviousReplicaId,
        string? MachineName,
        string? HardwareFingerprint,
        int? Protocol,
        int? FeatureLevel,
        int? SeenMode,
        ReportedShippingDto? ReportedShipping,
        bool? BackfillCompleted,
        bool? PaymentHistoryCompleted);

    [HttpPost("hello")]
    public async Task<IActionResult> Hello(Guid licenseId, [FromBody] HelloRequest req, CancellationToken ct)
    {
        if (!await OwnsLicenseAsync(licenseId, ct)) return NotFound();

        // hello yalnız v2 konuşur: protokolsüz istek burada zarf hatasıdır.
        if (!SalesEnvelope.TryRead(req.ReplicaId, req.Protocol, req.SeenMode, out var envelope, out var error)
            || !envelope.IsV2)
            return Problem(title: "invalid-envelope", detail: error ?? "hello v2 isteğidir.", statusCode: 400);

        if (req.PreviousReplicaId == Guid.Empty || req.PreviousReplicaId == envelope.ReplicaId)
            return Problem(title: "invalid-previous-replica",
                detail: "previousReplicaId boş GUID ya da kopyanın kendisi olamaz.", statusCode: 400);
        if (req.MachineName is { Length: > MaxNameLength } || req.HardwareFingerprint is { Length: > MaxNameLength })
            return Problem(title: "field-too-long",
                detail: $"machineName ve hardwareFingerprint en çok {MaxNameLength} karakter.", statusCode: 400);
        if (req.FeatureLevel is not { } featureLevel || featureLevel is < 0 or > byte.MaxValue)
            return Problem(title: "invalid-feature-level", detail: "featureLevel 0–255 olmalı.", statusCode: 400);
        if (req.ReportedShipping is { } shipping && (shipping.Threshold < 0 || shipping.Fee < 0))
            return Problem(title: "invalid-shipping", detail: "Kargo eşiği ve ücreti negatif olamaz.", statusCode: 400);

        await _replicas.HelloAsync(
            licenseId,
            new ReplicaHello(
                envelope,
                req.PreviousReplicaId,
                req.MachineName,
                req.HardwareFingerprint,
                (byte)featureLevel,
                ReportsShipping: req.ReportedShipping is not null,
                req.ReportedShipping?.Threshold,
                req.ReportedShipping?.Fee,
                BackfillCompleted: req.BackfillCompleted == true,
                PaymentHistoryCompleted: req.PaymentHistoryCompleted == true),
            Request.Headers.UserAgent.ToString(),
            ct);

        return NoContent();
    }

    // ─── state ────────────────────────────────────────────────────────────

    /// <param name="State"><c>live</c> (<c>EndedAt</c> boş) ya da <c>handing-over</c> (bitti, devredilmedi).</param>
    /// <param name="OwnerLastSeenAt">Sahip kopyanın son kalp atışı (<c>WpfReplicas.LastSeenAt</c>); oturum
    /// satırına yazılmaz.</param>
    public sealed record LiveSessionDto(
        Guid Id,
        string? Title,
        DateTimeOffset StartedAt,
        DateTimeOffset? EndedAt,
        string? OwnerMachineName,
        DateTimeOffset? OwnerLastSeenAt,
        string State,
        int? UnsentLabelCount);

    /// <summary>Lisans geneli kargo ayarı (§6.2, <see cref="LicenseShippingSettings"/>). İki kipte satırdan dolar:
    /// istemci mod On'da kullanır, <c>disable</c> turunda yerele kopyalar (§8.5). Satır yoksa (ayar hiç yazılmadı)
    /// <see cref="SalesStateDto.Shipping"/> null.</summary>
    public sealed record ShippingSettingsDto(int Version, decimal? FreeShippingThreshold, decimal? Fee);

    public sealed record LegacyMachineDto(string? MachineName, string? AppVersion, DateTimeOffset LastSeenAt);

    /// <param name="Mode">0 = Off, 1 = On (<see cref="SalesSyncMode"/>).</param>
    /// <param name="MinClientVersion">Tanımsız ya da ayrıştırılamıyorsa null (kapı kapalı).</param>
    /// <param name="ForceEndSilenceMinutes">Sunucunun <c>force-end</c> ve Y8 devralma kararında kullandığı sahip
    /// sessizliği eşiği (<c>SalesSync:ForceEndSilenceMinutes</c>). İstemci "Yayını bitir…" eylemini bu değere göre
    /// açar (§5.7); sabit 15 yazılırsa ayar değiştiğinde çip ile sunucu ayrışır.</param>
    /// <param name="SupportsShipmentSubset">Sunucu seçili siparişlerle kargo işlemine izin veren sözleşmeyi destekler.</param>
    /// <param name="SupportsManualShipmentCandidateProof">Sunucu Elle gir seçicisinin salt okunur aday ucunu destekler.</param>
    /// <param name="Bank">Havale sayacı (banka havalesi spec'i 2026-10-10 §6, §8; S3a planı Karar 16, S3b planı Karar 18): bu
    /// lisansın kendi sayacı, sahip penceresiyle (<see cref="BankTransferReader.LicenseCountAsync"/>). Eklemeli ve sonda: eski WPF
    /// bilinmeyen alanı yok sayar. Bağlantısız, <c>Since</c>'siz ve banka ödemesiz lisansta ya da sayaç düşerse null.</param>
    /// <param name="BankCountFailed">Sayaç okunamadıysa true. Banka bulunmamasından ayırır.</param>
    /// <param name="OffBroadcastReady">Yayın dışı satış ("Ürün ekle") bu lisansta açık: sunucunun açılış kapısı
    /// (<see cref="OffBroadcastGate"/> — mod On, açılış damgası dolu, <c>OffBroadcast:MinClientVersion</c>
    /// ayrıştırılabilir; plan 2026-12-18 D15). Masaüstü "Ürün ekle"yi buna göre gösterir. Eklemeli ve sonda: eski WPF
    /// bilinmeyen alanı yok sayar.</param>
    public sealed record SalesStateDto(
        int Mode,
        DateTimeOffset? ModeChangedAt,
        string? MinClientVersion,
        IReadOnlyList<LiveSessionDto> LiveSessions,
        ShippingSettingsDto? Shipping,
        bool ScrubOrderTextOnPurge,
        int ForceEndSilenceMinutes,
        IReadOnlyList<LegacyMachineDto> LegacyMachines,
        bool SupportsShipmentSubset,
        bool SupportsManualShipmentCandidateProof,
        bool BankCountFailed,
        BankCountDto? Bank,
        bool OffBroadcastReady = false);

    /// <summary>
    /// Lisansın satış senkronu durumu (§4.5). Kalp atışı oturum satırına değil kopya satırına yazılır: canlı
    /// yayının <c>ownerLastSeenAt</c>'i sahip kopyanın <c>LastSeenAt</c>'inden okunur, böylece her 30 sn'lik tur
    /// oturumun rowversion'ını ve değişiklik akışını ilerletmez.
    /// </summary>
    [HttpGet("state")]
    public async Task<IActionResult> State(
        Guid licenseId, [FromQuery] Guid? replicaId, [FromQuery] int? seenMode, CancellationToken ct)
    {
        if (!await OwnsLicenseAsync(licenseId, ct)) return NotFound();
        if (await HeartbeatAsync(licenseId, replicaId, seenMode, "sales/state", ct) is { } invalid) return invalid;

        var license = await _db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => new { l.SalesSyncMode, l.SalesSyncModeChangedAt })
            .SingleAsync(ct);

        // Devredilmemiş oturumlar: filtreli IX_StreamSessions_LicenseId_Unreleased.
        var liveSessions = await _db.StreamSessions.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && s.ReleasedAt == null)
            .OrderBy(s => s.StartedAt).ThenBy(s => s.Id)
            .Select(s => new LiveSessionDto(
                s.Id,
                s.Title,
                s.StartedAt,
                s.EndedAt,
                s.OwnerMachineName,
                _db.WpfReplicas
                    .Where(r => r.LicenseId == s.LicenseId && r.ReplicaId == s.OwnerReplicaId)
                    .Select(r => (DateTimeOffset?)r.LastSeenAt)
                    .FirstOrDefault(),
                s.EndedAt == null ? "live" : "handing-over",
                s.UnsentLabelCount))
            .ToListAsync(ct);

        var minClientVersion = _options.ParseMinClientVersion() is null ? null : _options.MinClientVersion!.Trim();
        var shipping = await _db.LicenseShippingSettings.AsNoTracking()
            .Where(s => s.LicenseId == licenseId)
            .Select(s => new ShippingSettingsDto(s.Version, s.FreeShippingThreshold, s.ShippingFee))
            .SingleOrDefaultAsync(ct);
        var legacyMachines = await LegacyMachinesAsync(licenseId, ct);

        var (bank, countFailed) = await BankCountAsync(licenseId, ct);
        var offBroadcastReady = await OffBroadcastGate.IsReadyAsync(_db, licenseId, _offBroadcast, ct);
        return Ok(new SalesStateDto(
            (int)license.SalesSyncMode,
            license.SalesSyncModeChangedAt,
            minClientVersion,
            liveSessions,
            shipping,
            _options.ScrubOrderTextOnPurge,
            _options.ForceEndSilenceMinutes,
            legacyMachines,
            SupportsShipmentSubset: true,
            SupportsManualShipmentCandidateProof: true,
            BankCountFailed: countFailed,
            Bank: bank,
            OffBroadcastReady: offBroadcastReady));
    }

    /// <summary>
    /// <c>sales/state</c>'in <c>bank</c> alanı (banka havalesi spec'i 2026-10-10 §8; S3a planı Karar 16): WPF sayacı ayrı yoklamasız
    /// bu 30 saniyelik kalp atışından okur. İsteğin kendi lisansının sayacıdır (panelin kiracı kuralı değil), sahip penceresiyle;
    /// okuma denetimi yazmaz (Karar 18). WPF kapsamı, sayaç lisansı panel lisansıyla eşleşince doğrulanır.
    /// Banka okuması düşerse alan null döner ve uyarı logu yalnız lisans Id'sini ve istisna türünü yazar
    /// (§12: istisna metni veri taşıyabilir): kalp atışı ve eski alanlar banka yüzünden düşmez. İptal yutulmaz.
    /// </summary>
    private async Task<(BankCountDto? Bank, bool Failed)> BankCountAsync(Guid licenseId, CancellationToken ct)
    {
        try
        {
            var count = await _bank.LicenseCountAsync(licenseId, DateTimeOffset.UtcNow, ct);
            if (count is null) return (null, false);

            var panelLicense = await _bank.BankLicenseAsync(User.GetTenantCustomerId(), ct);
            return (count with { WpfScopeVerified = panelLicense == licenseId }, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(
                "sales/state: havale sayacı hesaplanamadı, bank alanı boş döndü (lisans {LicenseId}, {ExceptionType})",
                licenseId, ex.GetType().Name);
            return (null, true);
        }
    }

    public sealed record ManualShipmentCandidatesRequest(string? CustomerId, string? ReplicaId);

    public sealed record ManualShipmentCandidatesDto(IReadOnlyList<ManualShipmentCandidateDto> Orders, bool CanSuggestSelection);

    /// <summary>Seçilebilir siparişin jetonu ve ödeme isteğinin kapanış kanıtı. İstek geçmişi yoksa false, geçmişin kalanı bilinmiyorsa boş.</summary>
    public sealed record ManualShipmentCandidateDto(Guid OrderId, int Version, Guid SessionId, bool? PaidRequest);

    /// <summary>
    /// Elle gir seçicisinin salt okunur aday kanıtı. Kalp atışı yazmaz; müşteri anahtarı bağlama komutuyla aynı kuralla,
    /// kişi kapsamında çözülür (birleşik müşteri spec'i 2026-12-21 §6, §8): adaylar <c>attach-shipment</c>'ınkilerle aynı
    /// kümedir, kişi kapsamı yalnız istemci sürümü <c>CustomerPersonScope:DesktopMinClientVersion</c>'ı karşılıyorsa (aksi
    /// satır kapsamı). Ödeme kanıtı kişinin sipariş anahtarlarından, ön işaret eylem sipariş anahtarlarından okunur; ön
    /// işaretin kapısı "kişide canlı bir üye var". Satır kapsamında ikisi de bugünkü ödeme kişisinden (grubun bütün üyeleri
    /// ve kopyaları) okunur; yalnız adaylar tek satırdır.
    /// </summary>
    [HttpPost("manual-shipment-candidates")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> ManualShipmentCandidates(
        Guid licenseId, [FromBody] ManualShipmentCandidatesRequest req,
        [FromServices] PaymentExpectationReader expectations, [FromServices] PersonScopeReader people,
        [FromServices] PaymentPersonResolver payers, CancellationToken ct)
    {
        var tenant = User.GetTenantCustomerId();
        var mode = await _db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId && l.CustomerId == tenant)
            .Select(l => (SalesSyncMode?)l.SalesSyncMode)
            .SingleOrDefaultAsync(ct);
        if (mode is null) return NotFound();

        var customerId = req.CustomerId;
        if (string.IsNullOrWhiteSpace(customerId) || customerId.Length > AttachShipmentCommandHandler.MaxCustomerIdLength
            || !Guid.TryParse(req.ReplicaId, out var replica) || replica == Guid.Empty)
            return Problem(title: "invalid-request", detail: "Müşteri anahtarı veya kopya kimliği geçersiz.", statusCode: 400);
        if (!await _db.WpfReplicas.AsNoTracking().AnyAsync(r => r.LicenseId == licenseId && r.ReplicaId == replica, ct))
            return NotFound();
        if (mode != SalesSyncMode.On)
            return Problem(title: "mode-off", detail: "Satış senkronu bu lisansta kapalı.", statusCode: 409);

        var person = await people.ReadAsync(
            licenseId, customerId, ct, desktopUserAgent: Request.Headers.UserAgent.ToString());
        var canReadPayment = Guid.TryParseExact(person.CanonicalKey, "N", out var customer) && customer != Guid.Empty;
        // Anahtar kümesi ve tavanın uygulandığı küme bağlama komutuyla aynı kalmalı.
        var orders = await SalesCommandScope.AttachCandidates(_db, licenseId, replica, person)
            .AsNoTracking()
            .OrderBy(o => o.Id)
            .Select(o => new ManualShipmentCandidateDto(o.Id, o.SyncVersion, o.SessionId!.Value,
                canReadPayment && !_db.PaymentRequestRecordOrders.Any(r => r.LicenseId == licenseId && r.OrderId == o.Id)
                    ? false : null))
            .Take(SalesCommandService.MaxSetOrders + 1)
            .ToListAsync(ct);
        if (orders.Count > SalesCommandService.MaxSetOrders)
            return Problem(title: "too-many-candidates", detail: "Aday sayısı tek komutun sınırını aşıyor.", statusCode: 409);
        if (!canReadPayment) return Ok(new ManualShipmentCandidatesDto(orders, false));

        // Kişide canlı bir üye var (spec §5): projeksiyonu olmayan (sunucunun tanımadığı) anahtar canlı sayılmaz.
        var hasCustomer = person.RepresentativeHasProjection && person.Members.Any(m => !m.Purged);
        var requested = orders.Where(o => o.PaidRequest is null).Select(o => o.OrderId).ToHashSet();
        if (!hasCustomer && requested.Count == 0) return Ok(new ManualShipmentCandidatesDto(orders, false));

        // Satır kapsamında (0.9.15, sürümü bilinmeyen istemci, kapalı anahtar; spec §12) ödeme kişisi bugünkü gibi bütün
        // gruptur (silinmişler dahil) artı kopyaları: PersonScope o zaman yalnız asıl kaydı ve kopyalarını taşır.
        IReadOnlyList<string> actionLookup = person.ActionOrderKeys, proofLookup = person.OrderKeys;
        if (person.IsRowScope)
        {
            var payer = await expectations.PersonOfAsync(licenseId, customer, ct);
            actionLookup = proofLookup = await payers.WithCopiesAsync(
                licenseId, payer.Members.Select(m => m.ToString("N")).ToList(), ct);
        }

        var canSuggest = hasCustomer && await CanSuggestManualShipmentAsync(licenseId, actionLookup, orders, ct);
        if (requested.Count == 0) return Ok(new ManualShipmentCandidatesDto(orders, canSuggest));

        var paid = await expectations.ReadOrderProofAsync(licenseId, proofLookup, requested, DateTimeOffset.UtcNow, ct);
        return Ok(new ManualShipmentCandidatesDto(orders.Select(o => o with
        {
            PaidRequest = paid.GetValueOrDefault(o.OrderId, o.PaidRequest),
        }).ToList(), canSuggest));
    }

    private async Task<bool> CanSuggestManualShipmentAsync(Guid licenseId, IReadOnlyList<string> lookup,
        IReadOnlyList<ManualShipmentCandidateDto> orders, CancellationToken ct)
    {
        var candidates = orders.Select(o => o.OrderId).ToHashSet();
        // Aday sayısından bir fazla sipariş bile kümenin sığmadığını gösterir. Karşılaştırma bu yanıtın jetonlarıyladır.
        var unattached = await SalesCommandScope.UnattachedOrders(_db, licenseId).AsNoTracking()
            .Where(o => lookup.Contains(o.CustomerId))
            .OrderBy(o => o.Id)
            .Select(o => o.Id)
            .Take(candidates.Count + 1)
            .ToListAsync(ct);
        return unattached.All(candidates.Contains);
    }

    // ─── changes ──────────────────────────────────────────────────────────

    /// <summary>
    /// Değişiklik akışı (§4.4): devredilmiş yayınlar, siparişleri ve kargo dosyaları ChangeSeq sırasıyla; yan listede
    /// sayfadaki siparişlerin oturumları ve müşteri taslakları. Mod Off'ta da çalışır. Ayrıntı
    /// <see cref="SalesChangesFeed"/>'te.
    /// </summary>
    /// <param name="take">Sayfa boyu; 1–500 aralığına kırpılır.</param>
    /// <param name="replicaId">Verilirse (<paramref name="seenMode"/> ile) kalp atışı sayılır, state ile aynı.</param>
    [HttpGet("changes")]
    public async Task<IActionResult> Changes(
        Guid licenseId,
        [FromQuery] long afterSeq = 0,
        [FromQuery] int take = SalesChangesFeed.MaxTake,
        [FromQuery] Guid? replicaId = null,
        [FromQuery] int? seenMode = null,
        CancellationToken ct = default)
    {
        if (!await OwnsLicenseAsync(licenseId, ct)) return NotFound();
        if (await HeartbeatAsync(licenseId, replicaId, seenMode, "sales/changes", ct) is { } invalid) return invalid;

        return Ok(await _feed.ReadAsync(licenseId, afterSeq, take, ct));
    }

    // ─── backfill ─────────────────────────────────────────────────────────

    /// <summary>Geri doldurma partisinde her listenin üst sınırı (§4.3).</summary>
    public const int MaxBackfillBatch = 200;

    private const string BackfillInserted = "inserted";
    private const string BackfillFilled = "filled";
    private const string BackfillUnchanged = "unchanged";
    private const string BackfillRejected = "rejected";

    /// <summary>Geri doldurma öğesinin Id'si (ya da siparişin oturumu) sunucuda başka bir lisansa ait (§4.3): lisans
    /// değiştiren PC'nin eski lisans geçmişi. Satır yazılmaz; son durumdur, istemci yeniden göndermez.</summary>
    public const string ReasonForeignLicense = "foreign-license";

    /// <summary>Bir kargo dosyası ve bu kopyada ona bağlı etiketler (§4.3 dosya bağları).</summary>
    public sealed record BackfillShipmentDto(Guid Id, List<Guid>? LabelIds);

    /// <summary>
    /// Geri doldurma partisi (§4.3, §8.2-3). Oturum ve sipariş öğeleri <c>sessions/sync</c> ve <c>orders/sync</c> v2
    /// öğeleriyle aynı biçimdedir (siparişte <c>baseVersion</c> okunmaz).
    /// </summary>
    /// <param name="CatalogAware">orders/sync ile aynı: istemci katalog kimliklerini doldurabiliyor; eklemede ve iptalin
    /// kargo kararı çözülen mevcut siparişte stok defterine yazılır.</param>
    public sealed record BackfillRequest(
        List<SyncSessionItem>? Sessions,
        List<SyncOrderItem>? Orders,
        List<BackfillShipmentDto>? Shipments,
        bool CatalogAware = false,
        Guid? ReplicaId = null,
        int? Protocol = null,
        int? SeenMode = null) : ISalesEnvelopeFields;

    /// <summary>Oturumun yazımdan sonraki sahiplik ve devir hâli.</summary>
    /// <param name="ReleasedAt">Devir anı (bu çağrıda ya da önceden). Mod Off'ta istemci yalnız bunu saklar (§5.2).</param>
    /// <param name="Reason">Doluysa öğe reddedildi ve hiçbir şey yazılmadı (<c>foreign-license</c>: Id başka bir lisansın
    /// oturumu); öbür alanlar boştur.</param>
    public sealed record BackfillSessionResultDto(
        Guid Id, Guid? OwnerReplicaId, DateTimeOffset? EndedAt, DateTimeOffset? ReleasedAt, string? Reason = null);

    /// <param name="Version">Satırın sürümü (<see cref="Order.SyncVersion"/>, v2 push'unun <c>baseVersion</c>'ı);
    /// reddedilen eklemede satır yoktur: null.</param>
    /// <param name="Status"><c>inserted</c>, <c>filled</c> (boş alanlar doldu), <c>unchanged</c> ya da <c>rejected</c>
    /// (<c>session-owned-elsewhere</c>: başka kopyanın canlı yayını; <c>foreign-license</c>: siparişin ya da oturumunun
    /// Id'si başka bir lisansın).</param>
    public sealed record BackfillOrderResultDto(Guid Id, int? Version, string Status, string? Reason);

    /// <summary>Mevcut siparişte yerel değeri sunucudakinden farklı birimler (§4.3); sunucu yazmadı.</summary>
    /// <param name="Units"><c>price</c>, <c>cancel</c>, <c>backup</c>, <c>print</c>.</param>
    /// <param name="LocalWins">Yerel değer doğru sayılır: istemci satırı olağan kuyruğa yeniden alır ve v2 push'uyla
    /// gönderir (§8.2-4). Yalnız mod Off'ta, geri yüklenmemiş ve kopyalanmamış kopyada ve ayrışan her birimi push
    /// yazabiliyorsa (damgasız; baskıda sunucu satırı basılmamış ve komutla iptal edilmemiş, K3); aksi hâlde sunucu
    /// kazanır, istemci yalnız kaydeder.</param>
    public sealed record BackfillDivergedDto(Guid Id, IReadOnlyList<string> Units, bool LocalWins);

    public sealed record BackfillResponse(
        IReadOnlyList<BackfillSessionResultDto> Sessions,
        IReadOnlyList<BackfillOrderResultDto> Orders,
        IReadOnlyList<BackfillDivergedDto> Diverged);

    /// <summary>
    /// Ws'nin ilk açılışındaki geri doldurma (spec 2026-10-13 §4.3, §8.2-3): yerelde duran geçmişi sunucuda
    /// tamamlar. <b>Yalnız boşu doldurur</b> — sunucuda dolu bir alan ya da damgalı bir birim yazılmaz; moddan
    /// bağımsız ve idempotenttir (aynı parti ikinci kez hiçbir satırı ve sürümü değiştirmez).
    /// <list type="bullet">
    ///   <item><b>Oturum:</b> yoksa eklenir (sahip çağıran). Sahip boşsa çağıran yazılır; çağıran sahipse boş
    ///   <c>EndedAt</c> ve makine adı dolar (kaçmış kapanış). Devir yalnız öğe <c>Release = true</c> taşıyorsa ve
    ///   çağıran sahipse, <see cref="SessionReleaser"/> ile. Başka kopyanın oturumuna dokunulmaz (Y1, §4.1).</item>
    ///   <item><b>Sipariş:</b> yoksa eklenir — oturum denetimi, asıl kayıt, v2 alanları, kaynak kopya, devir anı ve
    ///   KVKK boşaltması orders/sync'in ekleme dalıyla aynı; başka kopyanın canlı yayınına ekleme reddedilir. Varsa
    ///   <see cref="OrderBackfillRule"/>: yalnız boş yeni alanlar ve kaynak kopya dolar; birimler karşılaştırılır,
    ///   yazılmaz, fark <c>diverged</c> döner ve kopya satırına sayılır. Sürüm yalnız satır değiştiyse artar.</item>
    ///   <item><b>Dosya bağları:</b> sipariş yalnız <c>ShipmentId</c> ve <c>ShipmentSetAt</c> boşsa bağlanır; dosyanın
    ///   boş kaynağı çağıranla dolar. Mod On'da yazılan bağ türetilmiş dosyayı aynı yazımda türetir (K7).</item>
    ///   <item><b>Başka lisansın Id'si:</b> oturum ya da sipariş Id'si sunucuda başka bir lisansa aitse (lisans
    ///   değiştiren PC'nin eski geçmişi; birincil anahtar yalnız Id) satır yazılmaz, satır başına
    ///   <c>foreign-license</c> döner; o oturuma bağlı siparişler de. Parti düşmez. Hiçbir lisansta olmayan oturuma
    ///   bağlı sipariş ise orders/sync gibi partinin tamamını 400 <c>unknown-session</c> ile düşürür.</item>
    /// </list>
    /// <b>Bildirim yok:</b> yayıncıya push, WhatsApp <c>OrderReceived</c> etiket kuralı, shopper push ve "Yayın
    /// başladı" üretilmez — geçmiş yeniden oynatılmaz (D1'in Replay deseni, §10.2). Katalog bilen istekte eklenen
    /// siparişler, ürün bağı tamamlanan yedekler ve iptalinin kargo kararı bu partide çözülen mevcut siparişler (iade
    /// planı G14) aynı yazımda stok defterine girer.
    /// </summary>
    [HttpPost("backfill")]
    public async Task<IActionResult> Backfill(Guid licenseId, [FromBody] BackfillRequest req, CancellationToken ct)
    {
        if (!await OwnsLicenseAsync(licenseId, ct)) return NotFound();

        // Geri doldurma çağıranı bilmek zorunda (sahip, kaynak kopya, yerel kazanır): yalnız v2.
        if (!SalesEnvelope.TryRead(req, out var envelope, out var envelopeError) || !envelope.IsV2)
            return Problem(title: "invalid-envelope", detail: envelopeError ?? "backfill v2 isteğidir.", statusCode: 400);
        // İade planı G17: yazım, devir ve ayrışma sayısının tek SQL işlemi kapıdan ve kalp atışından önce açılır; kapı
        // lisansın iade kaynağını paylaşımlı alıp damgayı onun altında okur, kalp atışı ayrı bağlamda yazılır.
        await using var transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;
        // İade planı G15: katalog bilmeyen parti de reddedilir; kalp atışından ve ilk yazımdan önce.
        try
        {
            if (!await _returnsGate.AllowsAsync(licenseId, "sales/backfill", Request.Headers.UserAgent.ToString(),
                    catalogDenied: !req.CatalogAware, ct))
                return Problem(title: SalesCommandService.CodeClientUpdateRequired,
                    detail: OrderReturnsClientGate.Detail, statusCode: 409);
        }
        catch (SalesCommandRejection rejection) when (rejection.Code == SalesCommandRejection.CodeStale)
        {
            return Problem(
                title: "sync-conflict",
                detail: "Bu lisansta iade kuralı şu anda güncelleniyor; partiyi yeniden gönderin.",
                statusCode: 409);
        }
        var context = await _replicas.AcceptAsync(
            licenseId, envelope, Request.Headers.UserAgent.ToString(), "sales/backfill", ct);

        var sessionItems = req.Sessions ?? [];
        var orderItems = req.Orders ?? [];
        var links = req.Shipments ?? [];
        if (sessionItems.Count > MaxBackfillBatch || orderItems.Count > MaxBackfillBatch || links.Count > MaxBackfillBatch)
            return Problem(
                title: "batch-too-large", detail: $"Her listede en çok {MaxBackfillBatch} öğe.", statusCode: 400);
        if (sessionItems.FirstOrDefault(s =>
                s.MachineName is { Length: > MaxNameLength } || s.UnsentLabelCount is < 0) is { } invalidSession)
            return Problem(
                title: "invalid-session",
                detail: $"Oturum {invalidSession.Id}: machineName en çok {MaxNameLength} karakter, unsentLabelCount "
                    + "negatif olamaz.",
                statusCode: 400);
        if (orderItems.FirstOrDefault(o => o.PrintBatchId is
                { Length: > LicensesSessionsSyncController.PrintBatchIdMaxLength }) is { } invalidOrder)
            return Problem(
                title: "invalid-order",
                detail: $"Sipariş {invalidOrder.Id}: printBatchId en çok "
                    + $"{LicensesSessionsSyncController.PrintBatchIdMaxLength} karakter.",
                statusCode: 400);

        var now = DateTimeOffset.UtcNow;
        var caller = envelope.ReplicaId;
        var modeOn = context.Mode == SalesSyncMode.On;
        // Aynı Id iki kez gelirse son giriş kazanır (orders/sync ile aynı; aksi hâlde aynı satır iki kez eklenirdi).
        var sessions = sessionItems.GroupBy(s => s.Id).Select(g => g.Last()).ToList();
        var orders = orderItems.GroupBy(o => o.Id).Select(g => g.Last()).ToList();

        // K7 sırası (ShipmentAmountDeriver): dosyalar türetmenin okuduğu siparişlerden ÖNCE yüklenir. Etkilenebilecek
        // dosyalar istekten bellidir — geri doldurma yalnız boş bağı doldurur, eski bağ yoktur.
        var shipments = await _shipmentAmounts.LoadAsync(
            licenseId,
            links.Select(l => l.Id)
                .Concat(modeOn ? orders.Where(o => o.ShipmentId != null).Select(o => o.ShipmentId!.Value) : []),
            ct);

        // Oturum denetimi orders/sync ile aynı (F01): siparişin oturumu bu lisansın olmalı — sunucuda ya da bu
        // partide (eksik oturum aynı partide eklenir). Hiçbir lisansta olmayan oturum paketin tamamını reddeder,
        // hiçbir şey yazılmaz. Başka lisansta var olan oturum ise satır başına reddedilir (aşağıda): StreamSessions'ın
        // birincil anahtarı yalnız Id; onu "eksik" sanıp eklemek 500 olurdu ve parti her denemede aynı yerde düşerdi.
        // Oturumlar kilitli okunur (ReadCommittedLock; orders/sync'in gerekçesi, DM3): uçuştaki bir devrin commit'i
        // beklenir, ekleme devir anını kopyalar. Okuma ilk yazımdan önce: bekleyen istek yalnız lisansın iade kaynağını
        // (paylaşımlı, G17) tutar, satır kilidi tutmaz.
        var requestSessionIds = sessions.Select(s => s.Id).ToHashSet();
        var sessionKeys = requestSessionIds
            .Concat(orders.Where(o => o.SessionId != null).Select(o => o.SessionId!.Value))
            .Distinct()
            .ToList();
        var serverSessions = sessionKeys.Count == 0
            ? new Dictionary<Guid, StreamSession>()
            : await _db.StreamSessions.WithReadCommittedLock()
                .Where(s => s.LicenseId == licenseId && sessionKeys.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);
        var foreignSessions = await ForeignIdsAsync(
            _db.StreamSessions.Where(s => s.LicenseId != licenseId).Select(s => s.Id), sessionKeys, ct);
        if (orders.Any(o => o.SessionId is { } sid && !serverSessions.ContainsKey(sid)
                && !requestSessionIds.Contains(sid) && !foreignSessions.Contains(sid)))
            return Problem(
                title: "unknown-session",
                detail: "Pakette bu lisansa ait olmayan SessionId var.",
                statusCode: 400);

        // ── Oturumlar ──
        var toRelease = new List<Guid>();
        var sessionsOwnedElsewhere = 0;

        // EndedAt tekdüze (§4.1), yarışta da — sessions/sync'in kuralı: ilişkisel sağlayıcıda boş EndedAt izlenen satırın
        // koşulsuz SET'iyle değil, kaydetmeden sonra aynı işlemde koşullu bir UPDATE ile (yalnız hâlâ boşsa) doldurulur.
        // Okumadan sonra commit olan bir force-end'in EndedAt'ini (ve devrini) geri doldurma böylece ezemez; kazanan ilk
        // commit edendir (§4.6, §10.1-11). InMemory'de ExecuteUpdate yok: aynı kural izlenen satıra uygulanır. Devir
        // kararı bekleyen dolumu görür (EndedAtOf); devri SessionReleaser yine veritabanındaki koşulla yazar.
        var relational = _db.Database.IsRelational();
        var endedAtFills = new Dictionary<Guid, DateTimeOffset>();
        DateTimeOffset? EndedAtOf(StreamSession s) =>
            s.EndedAt ?? (endedAtFills.TryGetValue(s.Id, out var pending) ? pending : null);
        foreach (var item in sessions)
        {
            // Başka lisansın oturumu: yazılmaz, yanıtta reddedilir (ve siparişleri de).
            if (foreignSessions.Contains(item.Id)) continue;

            if (!serverSessions.TryGetValue(item.Id, out var session))
            {
                // Bildirimsiz ekleme: "Yayın başladı" yalnız sessions/sync'in canlı eklemesinde.
                session = new StreamSession
                {
                    Id = item.Id,
                    LicenseId = licenseId,
                    Title = item.Title,
                    StartedAt = item.StartedAt,
                    EndedAt = item.EndedAt,
                    Platforms = item.Platforms,
                    Notes = item.Notes,
                    UpdatedAt = now,
                    OwnerReplicaId = caller,
                    OwnerMachineName = item.MachineName,
                };
                _db.StreamSessions.Add(session);
                serverSessions[item.Id] = session;
            }
            else
            {
                var changed = false;
                // Günün yayın dışı oturumu (OffBroadcastDay dolu, plan 2026-12-18 D03) sunucuda sahipsiz doğar, hiçbir
                // bilgisayarın yayını değildir: sahibi doldurulmaz (F3), aşağıda başka kopyanınki gibi dokunulmaz.
                if (session.OwnerReplicaId is null && session.OffBroadcastDay is null)
                {
                    session.OwnerReplicaId = caller;
                    changed = true;
                }
                if (session.OwnerReplicaId != caller)
                {
                    // Başka kopyanın yayını (Y1, §4.1): kapanışı yalnız sahibi ya da force-end yazar, devri yalnız
                    // sahibi ister. Geri doldurma sahipliği de devralmaz (yalnız boşu doldurur; geri yüklenmiş
                    // kopyanın devralması sessions/sync'te, §8.7).
                    if ((session.EndedAt is null && item.EndedAt is not null) || (item.Release && session.ReleasedAt is null))
                        sessionsOwnedElsewhere++;
                    continue;
                }
                if (session.OwnerMachineName is null && item.MachineName is not null)
                {
                    session.OwnerMachineName = item.MachineName;
                    changed = true;
                }
                // Kaçmış kapanış: sunucuda açık kalmış, yerelde bitmiş yayın. Dolu EndedAt değişmez (tekdüze); boşsa
                // ilişkisel sağlayıcıda koşullu UPDATE ile dolar (yukarıda).
                if (EndedAtOf(session) is null && item.EndedAt is { } endedAt)
                {
                    if (relational) endedAtFills[session.Id] = endedAt;
                    else session.EndedAt = endedAt;
                    changed = true;
                }
                if (changed) session.UpdatedAt = now;
            }

            // Devir yalnız bayrakla (M2: istemci onu yayının etiket kuyruğu boşken gönderir).
            if (item.Release && EndedAtOf(session) is not null && session.ReleasedAt is null)
                toRelease.Add(session.Id);
        }

        // ── Siparişler ──
        var lookupIds = orders.Select(o => o.Id)
            .Concat(links.SelectMany(l => l.LabelIds ?? []))
            .Distinct()
            .ToList();
        var serverOrders = lookupIds.Count == 0
            ? new Dictionary<Guid, Order>()
            : await _db.Orders
                .Where(o => o.LicenseId == licenseId && lookupIds.Contains(o.Id))
                .ToDictionaryAsync(o => o.Id, ct);
        // Orders'ın da birincil anahtarı yalnız Id: başka lisansta var olan sipariş "yeni" sanılıp eklenmez.
        var foreignOrders = await ForeignIdsAsync(
            _db.Orders.Where(o => o.LicenseId != licenseId).Select(o => o.Id), orders.Select(o => o.Id).ToList(), ct);
        // Satır başına ret nedeni; yalnız ekleme adaylarında (mevcut satırın oturumu bu lisansındır).
        var rejected = new Dictionary<Guid, string>();
        foreach (var item in orders.Where(o => !serverOrders.ContainsKey(o.Id)))
        {
            if (foreignOrders.Contains(item.Id) || (item.SessionId is { } sid && foreignSessions.Contains(sid)))
                rejected[item.Id] = ReasonForeignLicense;
        }

        var insertItems = orders
            .Where(o => !serverOrders.ContainsKey(o.Id) && !rejected.ContainsKey(o.Id))
            .ToList();
        // A5b: eski sürüm birleştirmeden sonra da kopyanın Id'sini taşır; ekleme asıl kaydın hex'iyle yazılır.
        var canonicalHex = insertItems.Count == 0
            ? new Dictionary<string, string>()
            : await _customerIds.CanonicalHexOfAsync(licenseId, insertItems.Select(o => o.CustomerId), ct);
        // KVKK (§9, §4.3 = §4.2 ekleme dalı): ayar açıkken silinmiş müşteriye geç gelen ekleme metni geri getirmez.
        var purgeDirectory = _options.ScrubOrderTextOnPurge && insertItems.Count > 0
            ? await SalesCustomerDirectory.LoadAsync(_db, licenseId, insertItems.Select(o => o.CustomerId), ct)
            : SalesCustomerDirectory.Empty;

        // Yerel kazanır (§4.3, M20): yalnız mod Off'ta ve özgün kopyada — geri yüklenmemiş (PreviousReplicaId boş),
        // klonu görülmemiş (HardwareFingerprintConflictAt boş; hello'da yazılır, hiç silinmez). Kopya satırı bu
        // istekle doğduysa (hello'suz ilk istek) geçmişi bilinmez: sunucu kazanır.
        var localWinsAllowed = !modeOn
            && context.ReplicaBefore is { PreviousReplicaId: null, FingerprintConflict: false };

        var inserted = new Dictionary<Guid, Order>();
        var backupCandidates = new List<Order>();
        var changedOrders = new HashSet<Guid>();
        var diverged = new List<BackfillDivergedDto>();
        var affectedShipments = new List<Guid>();
        foreach (var item in orders)
        {
            if (rejected.ContainsKey(item.Id)) continue;

            if (serverOrders.TryGetValue(item.Id, out var current))
            {
                var server = current.ToServerRow();
                var wasTentative = current.IsTentativeBackup;
                var rule = OrderBackfillRule.Apply(server, item.ToUnitValues());
                if (rule.Values != server.Values)
                {
                    current.ApplyUnits(rule.Values);
                    changedOrders.Add(current.Id);
                    if (current.ShipmentId != server.Values.ShipmentId && current.ShipmentId is { } filledLink)
                        affectedShipments.Add(filledLink);
                }
                if (wasTentative) backupCandidates.Add(current);
                // Kaynak kopya kargo bağının bilindiğini söyler (M22).
                if (current.OriginReplicaId is null)
                {
                    current.OriginReplicaId = caller;
                    changedOrders.Add(current.Id);
                }
                if (rule.Diverged.Count > 0)
                    diverged.Add(new BackfillDivergedDto(
                        item.Id,
                        rule.Diverged.Select(u => u.WireName()).ToList(),
                        localWinsAllowed && !rule.DivergedLocked));
                continue;
            }

            var session = item.SessionId is { } sessionId ? serverSessions[sessionId] : null;
            // §4.2 ekleme dalı (Y1): başka kopyanın CANLI yayınına ekleme reddedilir; önceki kopyası susan geri
            // yüklenmiş kopya, Y8 izin veriyorsa (aynı makine ya da sahibi ForceEndSilenceMinutes susmuş), o yayının
            // kuyruğunu taşır (§8.7; sessions/sync ve orders/sync ile aynı yol).
            if (session is { EndedAt: null, OwnerReplicaId: { } owner } && owner != caller
                && !await _replicas.CanInheritAsync(
                    licenseId, caller, context.ReplicaBefore, session.Id, owner, TakeoverPhase.Live, now, ct))
            {
                rejected[item.Id] = LicensesSessionsSyncController.ReasonOwnedElsewhere;
                continue;
            }

            var order = item.ToNewOrder(
                licenseId, canonicalHex.GetValueOrDefault(item.CustomerId, item.CustomerId), v2: true, now);
            // DM3: devredilmiş oturuma ekleme devir anını kopyalar; bu partide devredilecek oturumun siparişlerini
            // devir kendisi damgalar.
            order.SessionReleasedAt = session?.ReleasedAt;
            order.OriginReplicaId = caller;
            order.ShipmentId = item.ShipmentId;
            if (order.ShipmentId is { } link) affectedShipments.Add(link);
            if (OrderTextScrub.AppliesOnInsert(
                    _options.ScrubOrderTextOnPurge, purgeDirectory.Resolve(item.CustomerId).Canonical?.PurgedAt))
                OrderTextScrub.Apply(order, now);
            _db.Orders.Add(order);
            inserted[order.Id] = order;
            if (order.IsBackupPromoted) backupCandidates.Add(order);
        }

        // ── Dosya bağları ──
        var linkConflicts = 0;
        var unknownLabels = 0;
        foreach (var link in links)
        {
            foreach (var labelId in (link.LabelIds ?? []).Distinct())
            {
                var order = inserted.GetValueOrDefault(labelId) ?? serverOrders.GetValueOrDefault(labelId);
                if (order is null)
                {
                    unknownLabels++;
                    continue;
                }
                if (order.ShipmentId == link.Id) continue;
                // Başka dosyaya bağlı ya da bağı komutla değişmiş sipariş: yalnız boşu doldururuz. Bugün bağ yalnız
                // etiketin kendi bilgisayarında kurulabildiği için beklenmez; sayılır.
                if (order.ShipmentId is not null || order.ShipmentSetAt is not null)
                {
                    linkConflicts++;
                    continue;
                }
                order.ShipmentId = link.Id;
                if (!inserted.ContainsKey(order.Id)) changedOrders.Add(order.Id);
                affectedShipments.Add(link.Id);
            }

            // Dosyanın mod Off'taki tek yazıcısı (§3.1); dolu kaynağı yalnız disable turu yeniden yazar.
            if (shipments.TryGetValue(link.Id, out var shipment) && shipment.OriginReplicaId is null)
            {
                shipment.OriginReplicaId = caller;
                shipment.UpdatedAt = now;
                shipment.Version++;
            }
        }

        var localWins = diverged.Count(d => d.LocalWins);
        var serverWins = diverged.Count - localWins;
        IReadOnlyList<Guid> derivedShipments;
        IReadOnlyList<Guid> released = Array.Empty<Guid>();
        try
        {
            // Yazım, devir ve ayrışma sayısı tek işlemde (girişte açıldı, G17): biri düşerse hiçbiri yazılmaz, istemci
            // partiyi yeniden gönderir (geri doldurma idempotent).
            IReadOnlyList<Order> filledBackups = [];
            StockLedgerWriter.Batch? batch = null;
            // İptalin kargo kararı (iade planı G14), dosya bağlarından ve kaynak kopyadan sonra: eklemede ilk iptal
            // sınıflanır, mevcut siparişte bekleyen karar çözülür (geri doldurma birimleri yazmaz, iptali değişmez).
            // Kararı çözülen mevcut siparişler eklemelerle birlikte hazırlanır ve mutabakata girer; ekleme olmasa da.
            var resolved = await StockCancellationPolicy.ApplyAsync(_db, licenseId,
                inserted.Values.Select(o => new StockCancellationPolicy.Evidence(o, WasCancelled: false))
                    .Concat(serverOrders.Values.Select(o =>
                        new StockCancellationPolicy.Evidence(o, WasCancelled: o.CancelledAt is not null)))
                    .ToList(),
                ct);
            var rows = inserted.Values
                .Concat(resolved.Where(o => !inserted.ContainsKey(o.Id)))
                .ToList();
            foreach (var order in rows.Where(o => !inserted.ContainsKey(o.Id))) changedOrders.Add(order.Id);
            if (req.CatalogAware)
            {
                // Ters sorgunun asılları yalnız gerçek eklemelerdir.
                (filledBackups, batch) = await new BackupProductLink(_db).PrepareAsync(
                    _ledger, licenseId, rows, backupCandidates, inserted.Values.ToList(), ct);
            }
            foreach (var backup in filledBackups)
            {
                if (inserted.ContainsKey(backup.Id)) continue;
                serverOrders[backup.Id] = backup;
                changedOrders.Add(backup.Id);
            }

            // Bağ ile başka bir alan aynı partide dolsa da sürüm yalnız bir kez ilerler.
            var updatedAt = filledBackups.Count == 0 ? now : DateTimeOffset.UtcNow;
            foreach (var id in changedOrders)
            {
                var order = serverOrders[id];
                order.UpdatedAt = updatedAt;
                order.SyncVersion++;
            }

            // K7 (mod On): yazılan bağ ilgili türetilmiş dosyaları aynı yazımda yeniden türetir.
            derivedShipments = modeOn
                ? await _shipmentAmounts.DeriveAsync(
                    licenseId, shipments, affectedShipments, serverOrders.Values.Concat(inserted.Values), now, ct)
                : Array.Empty<Guid>();

            if (batch is not null && (rows.Count > 0 || filledBackups.Count > 0))
                await _ledger.ApplyAsync(batch, BackupProductLink.LedgerRows(rows, filledBackups),
                    DateTimeOffset.UtcNow, ct);

            // Kargo kararı beklemeden çıkan ya da beklemeye giren ürünler (G17), yapı kilitlerinden sonra.
            await StockCancellationPolicy.LockAwaitingChangesAsync(_db, licenseId, ct);
            await _db.SaveChangesAsync(ct);
            foreach (var (sessionId, endedAt) in endedAtFills)
            {
                var filled = await _db.StreamSessions
                    .Where(s => s.LicenseId == licenseId && s.Id == sessionId && s.EndedAt == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.EndedAt, endedAt), ct);
                if (filled == 0)
                    _log.LogInformation(
                        "sales/backfill: oturum {SessionId} kapanışı yazılmadı, EndedAt bu arada dolmuş (force-end) "
                        + "(license={LicenseId})",
                        sessionId, licenseId);
            }
            if (toRelease.Count > 0)
                released = await _releaser.ReleaseAsync(licenseId, toRelease, now, ct);
            await _replicas.AddBackfillDivergenceAsync(licenseId, caller, localWins, serverWins, ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException
            or SalesCommandRejection { Code: SalesCommandRejection.CodeStale })
        {
            // Yayın kilidi alınamadı ya da sipariş veya dosya sürümü değişti. İşlem tümüyle geri alındı.
            _log.LogInformation(
                "sales/backfill çakışması, istemci yeniden denemeli (license={LicenseId}, replica={ReplicaId})",
                licenseId, caller);
            return Problem(
                title: "sync-conflict",
                detail: "Bu satırlar eşzamanlı başka bir istekle yazıldı; partiyi yeniden gönderin.",
                statusCode: 409);
        }

        // Gözlem (§10.5): yalnız sayı ve kimlik; ad ya da metin yazılmaz.
        var foreignSessionItems = sessions.Count(s => foreignSessions.Contains(s.Id));
        _log.LogInformation(
            "sales/backfill: {Inserted} sipariş eklendi, {Filled} siparişte boş alan doldu, {Rejected} ekleme reddedildi "
            + "({ForeignOrders} başka lisansın); ayrışma {LocalWins} yerel / {ServerWins} sunucu kazanır; {Released} oturum "
            + "devredildi, {OwnedElsewhere} oturum başka kopyanın, {ForeignSessions} oturum başka lisansın; "
            + "{LinkConflicts} bağ çakışması, {UnknownLabels} bilinmeyen etiket, {Derived} dosya türetildi "
            + "(license={LicenseId}, replica={ReplicaId})",
            inserted.Count, changedOrders.Count, rejected.Count, rejected.Values.Count(r => r == ReasonForeignLicense),
            localWins, serverWins, released.Count, sessionsOwnedElsewhere, foreignSessionItems, linkConflicts,
            unknownLabels, derivedShipments.Count, licenseId, caller);

        // Devir koşullu UPDATE ile yazıldıysa izlenen oturum onu görmez: değerler veritabanından.
        var sessionRows = requestSessionIds.Count == 0
            ? new Dictionary<Guid, BackfillSessionResultDto>()
            : await _db.StreamSessions.AsNoTracking()
                .Where(s => s.LicenseId == licenseId && requestSessionIds.Contains(s.Id))
                .Select(s => new BackfillSessionResultDto(s.Id, s.OwnerReplicaId, s.EndedAt, s.ReleasedAt, null))
                .ToDictionaryAsync(s => s.Id, ct);

        return Ok(new BackfillResponse(
            sessions
                .Select(s => foreignSessions.Contains(s.Id)
                    ? new BackfillSessionResultDto(s.Id, null, null, null, ReasonForeignLicense)
                    : sessionRows.GetValueOrDefault(s.Id))
                .OfType<BackfillSessionResultDto>()
                .ToList(),
            orders.Select(item =>
                rejected.TryGetValue(item.Id, out var reason)
                    ? new BackfillOrderResultDto(item.Id, null, BackfillRejected, reason)
                    : inserted.TryGetValue(item.Id, out var added)
                        ? new BackfillOrderResultDto(item.Id, added.SyncVersion, BackfillInserted, null)
                        : new BackfillOrderResultDto(
                            item.Id,
                            serverOrders[item.Id].SyncVersion,
                            changedOrders.Contains(item.Id) ? BackfillFilled : BackfillUnchanged,
                            null))
                .ToList(),
            diverged));
    }

    /// <summary>
    /// <paramref name="ids"/>'ten başka lisansta var olanlar (yalnız Id; satırlar izlenmez, içerikleri okunmaz).
    /// <paramref name="foreignIds"/> çağıranın lisansı dışındaki satırların Id sorgusudur.
    /// </summary>
    private static async Task<IReadOnlySet<Guid>> ForeignIdsAsync(
        IQueryable<Guid> foreignIds, List<Guid> ids, CancellationToken ct) =>
        ids.Count == 0
            ? new HashSet<Guid>()
            : (await foreignIds.Where(id => ids.Contains(id)).ToListAsync(ct)).ToHashSet();

    /// <summary>
    /// Okuma uçlarının kalp atışı: <c>replicaId</c> ya da <c>seenMode</c> verildiyse ikisi birlikte v2 zarfıdır ve
    /// kopya satırına yazılır; hiçbiri yoksa hiçbir şey yazılmaz (protokolsüz okuma iz bırakmaz). Yarım zarf 400.
    /// </summary>
    private async Task<IActionResult?> HeartbeatAsync(
        Guid licenseId, Guid? replicaId, int? seenMode, string endpoint, CancellationToken ct)
    {
        if (replicaId is null && seenMode is null) return null;
        if (!SalesEnvelope.TryRead(replicaId, SalesEnvelope.V2, seenMode, out var envelope, out var error))
            return Problem(title: "invalid-envelope", detail: error, statusCode: 400);
        await _replicas.AcceptAsync(licenseId, envelope, Request.Headers.UserAgent.ToString(), endpoint, ct);
        return null;
    }

    /// <summary>
    /// Eski sürüm makineler: son 14 günde görülmüş, devre dışı bırakılmamış etkinleştirmeler (§4.10-1).
    /// <c>MinClientVersion</c> tanımlıysa sürümü bilinmeyen ya da ondan eski olanlar. Tanımsızsa (Ws henüz
    /// yayımlanmadı) sürümle ayırmak mümkün değil: aynı donanım parmak izinde v2 konuşmuş bir kopyası
    /// olmayanlar.
    /// </summary>
    private async Task<IReadOnlyList<LegacyMachineDto>> LegacyMachinesAsync(Guid licenseId, CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow - RecentWindow;
        var activations = await _db.Activations.AsNoTracking()
            .Where(a => a.LicenseId == licenseId && a.DeactivatedAt == null && a.LastSeenAt >= since)
            .OrderByDescending(a => a.LastSeenAt)
            .Select(a => new { a.HardwareFingerprint, a.MachineName, a.AppVersion, a.LastSeenAt })
            .ToListAsync(ct);
        if (activations.Count == 0) return Array.Empty<LegacyMachineDto>();

        var min = _options.ParseMinClientVersion();
        IEnumerable<LegacyMachineDto> legacy;
        if (min is not null)
        {
            legacy = activations
                .Where(a => !ClientVersion.IsAtLeast(ClientVersion.Parse(a.AppVersion), min))
                .Select(a => new LegacyMachineDto(a.MachineName, a.AppVersion, a.LastSeenAt));
        }
        else
        {
            var v2Fingerprints = (await _db.WpfReplicas.AsNoTracking()
                    .Where(r => r.LicenseId == licenseId
                        && r.Protocol == SalesEnvelope.V2
                        && r.HardwareFingerprint != null)
                    .Select(r => r.HardwareFingerprint!)
                    .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            legacy = activations
                .Where(a => !v2Fingerprints.Contains(a.HardwareFingerprint))
                .Select(a => new LegacyMachineDto(a.MachineName, a.AppVersion, a.LastSeenAt));
        }

        return legacy.ToList();
    }

    private async Task<bool> OwnsLicenseAsync(Guid licenseId, CancellationToken ct)
    {
        var customerId = User.GetTenantCustomerId();
        return await _db.Licenses.AnyAsync(l => l.Id == licenseId && l.CustomerId == customerId, ct);
    }
}
