using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.Shared.Sales;

namespace OrderDeck.LicenseServer.Services.Sync.Commands;

/// <summary>
/// <c>POST sales/commands</c>'ın işleme hattı — spec 2026-10-13 §4.6. Devredilmiş yayının etiketini ya da kargo dosyasını
/// (<c>attach-shipment</c>, <c>shipment-decision</c>) değiştiren ve sahibi susmuş canlı yayını bitiren
/// (<c>force-end</c>) her komut buradan geçer; türün kuralını
/// <see cref="ISalesCommandHandler"/> uygular. Sıra:
/// <list type="number">
///   <item><b>İstek.</b> v2 zarfı (aksi 400 <c>invalid-envelope</c>), <c>commandId</c>, kayıtlı bir tür (aksi 400
///   <c>unknown-kind</c>), beklenen sürümler ve türün yükü (400). Lisans sahipliğini uç denetler (404).</item>
///   <item><b>İade kuralının sürüm kapısı</b> (iade planı G15, <see cref="OrderReturnsClientGate"/>): lisansın iade kuralı
///   açıksa istemcinin <c>User-Agent</c> sürümü <c>OrderReturns:MinClientVersion</c>'ı karşılamalı ve zarf açıkça
///   <c>catalogAware = false</c> taşımamalı; aksi 409 <c>client-update-required</c>. Kalp atışından ve yeniden oynatmadan
///   ÖNCE: uyumsuz istek kopya kaydı yazmaz, kayıtlı komutun tekrarı da reddedilir.</item>
///   <item><b>Kalp atışı ve kapılar.</b> İstek kopyanın kalp atışıdır (<see cref="SalesReplicaService.AcceptAsync"/>).
///   Mod Off ise 409 <c>mode-off</c>: bugünkü (v0.9.10) davranış değişmez, komut hiçbir şey yazmaz. Alt sürüm
///   (<c>SalesSync:MinClientVersion</c>) tanımsız ya da ayrıştırılamıyorsa, ya da istemcinin <c>User-Agent</c>'taki sürümü
///   yok ya da eskiyse 409 <c>client-update-required</c> (kapalı-hata).</item>
///   <item><b>Yeniden oynatma.</b> <c>CommandId</c> günlükte varsa ve kanonik isteğin özeti aynıysa komut yeniden
///   uygulanmaz: kayıtlı durum ve sonuç, satırların GÜNCEL hâliyle döner. Yazmayan komutun (<c>reprint</c>) sonucu
///   kayıttan değil, komut yazmadan yeniden çalıştırılarak güncel satırlardan kurulur
///   (<see cref="ISalesCommand.RecomputesOnReplay"/>). Özet farklıysa ya da Id başka lisansın günlüğündeyse 409
///   <c>content-conflict</c>.</item>
///   <item><b>Banka kapısı</b> (yalnız <c>attach-shipment</c>; spec 2026-10-10 §4.6.7, S3d planı Karar 3): havale
///   soruları bir kez açılmış lisansta (<c>BankQuestionsSince</c> dolu) istemcinin sürümü
///   <c>OrderDeck:Bank:MinClientVersion</c>'dan eskiyse ya da okunamıyorsa, ya da alt sınır tanımsız veya
///   ayrıştırılamıyorsa 409 <c>client-update-required</c> (metin satış kapısınınki). Yeniden oynatmadan SONRA gelir:
///   uygulanmış komutun yinelenmesi kapıya takılmaz, ilk yanıtını alır. Mod Off'ta WPF sunucuya gitmez, kapı onu
///   etkilemez.</item>
///   <item><b>Yayın dışı satış kapısı</b> (yalnız <c>add-sale</c>; plan 2026-12-18 D05, tasarım §6 "Eski masaüstü
///   uyumu"): lisans On, açılış damgası (<c>License.OffBroadcastSalesEnabledAt</c>) dolu ve
///   <c>OffBroadcast:MinClientVersion</c> ayrıştırılabilir değilse 409 <c>off-broadcast-not-ready</c>
///   (<see cref="OffBroadcastGate.IsReadyAsync"/>). Masaüstünden gelen satış ayrıca <c>User-Agent</c> sürümünün o alt
///   sınırı karşılamasını ister (aksi 409 <c>client-update-required</c>). Banka kapısı gibi yeniden oynatmadan SONRA
///   gelir.</item>
///   <item><b>Uygulama</b>, tek işlemde ve tek SaveChanges'te: işleyici görünürlüğü (409 <c>session-live</c>) ve
///   beklenen sürümü (409 <c>stale</c>) denetler, alanları ve birim damgalarını sunucu saatiyle yazar; hat değişen
///   siparişlerin bağlı türetilmiş dosyalarını yeniden türetir (K7, <see cref="SalesCommandScope.RederiveAffectedAsync"/>;
///   dosyalar bağlı siparişlerden önce yüklenir), stok defterini birleşik durumdan yazar (yalnız ürünü bilinen siparişte)
///   ve günlük satırını ekler. İşleyici işlem kapsamlı uygulama kilidi alabilir
///   (<see cref="SalesCommandScope.AcquireLockAsync"/>).</item>
///   <item><b>Yarış.</b> Jeton çakışması (<see cref="DbUpdateConcurrencyException"/>) işlemi tümüyle geri alır, 409
///   <c>stale</c> ve taze satırlar döner. Aynı <c>CommandId</c>'nin eşzamanlı ikinci kopyası (jeton ya da günlüğün
///   birincil anahtarı) günlük yeniden okunarak oynatılır: komut bir kez uygulanır, iki istek de aynı sonucu alır.
///   Komutun eklediği siparişin Id'sini eşzamanlı başka bir istek aldıysa (<c>add-backup</c>; birincil anahtar ihlali)
///   409 <c>content-conflict</c>. <c>add-sale</c>'de aynı <c>CommandId</c>'nin eşzamanlı ikinci kopyası ilk isteği gün
///   kilidinde bekler ve kaydetmeden reddedilir (kimlik alınmış, ya da arada müşteri ya da katalog değişmiş);
///   <c>cancel-unshipped</c>'de müşterinin kargo kilidinde bekler ve satırların sürümünü ilerlemiş bulup reddedilir. İki
///   türde de servis geri almadan sonra günlüğü yeniden okur, ilk istek kaydettiyse onun sonucunu oynatır.</item>
/// </list>
/// <b>Bildirim yok:</b> komutlar push, WhatsApp etiket kuralı ya da shopper bildirimi üretmez (§10.2). Tek istisna
/// <c>shipment-decision</c>: bir dosyanın durumu gerçekten değiştiyse işlem commit edildikten sonra
/// <c>ShipmentStatusChanged</c> etiket kuralı uygulanır (<c>shipments/sync</c> ile eşlik; hata yutulur, yeniden
/// oynatmada tetiklenmez). Günlüğe yalnız sayı ve kimlik yazılır.
///
/// <para><b>Panel girişi</b> (<see cref="ExecutePanelAsync"/>, tasarım §6 "Panel ucu ve tekrar güvencesi"): yalnız
/// <see cref="PanelKinds"/>. Zarf, kalp atışı ve masaüstü sürüm kapısı yoktur (panel bir masaüstü kopyası değildir,
/// <c>WpfReplicas</c> satırı açmaz); kopya <see cref="PanelReplicaId"/>. Kip yeniden oynatmadan ÖNCE okunur (On değilse
/// 409 <c>mode-off</c>); yeniden oynatma, kapılar ve uygulama masaüstü girişiyle aynı yoldan geçer.</para>
/// </summary>
public sealed class SalesCommandService
{
    /// <summary>Bir komutun en çok sipariş sayısı (öğeler ve beklenen sürümler).</summary>
    public const int MaxOrders = 500;

    /// <summary>
    /// Küme eşitliği isteyen türlerin (<c>attach-shipment</c>'ın aday kümesi, <c>set-code-price</c>'ın planı) beklenen
    /// küme tavanı. Kümeyi istemci değil sunucu kurar ve <c>expected</c> onun tamamını taşımak zorundadır.
    /// </summary>
    public const int MaxSetOrders = 10_000;

    public const string CodeInvalidEnvelope = "invalid-envelope";
    public const string CodeInvalidCommand = "invalid-command";
    public const string CodeUnknownKind = "unknown-kind";
    public const string CodeInvalidExpected = "invalid-expected";
    public const string CodeInvalidPayload = "invalid-payload";
    public const string CodeModeOff = "mode-off";
    public const string CodeClientUpdateRequired = "client-update-required";
    public const string CodeContentConflict = "content-conflict";
    public const string CodeOffBroadcastNotReady = "off-broadcast-not-ready";

    /// <summary>
    /// Panel girişinin kopyası: <see cref="Guid.Empty"/> (banka koşucusunun emsali, <c>ShippingOrderFilter</c>). Günlük
    /// satırına ve özete girer. v2 zarfı boş kopyayı reddettiği için (<see cref="SalesEnvelope"/>) hiçbir masaüstü isteği
    /// bu kimliği taşımaz.
    /// </summary>
    public static readonly Guid PanelReplicaId = Guid.Empty;

    /// <summary>
    /// Panel girişinin kabul ettiği türler: yayın dışı satış ve kargoya çıkmamış satırların toplu iptali. Öbürleri
    /// (masaüstünün türleri dahil) 400 <c>unknown-kind</c>.
    /// </summary>
    public static readonly IReadOnlySet<string> PanelKinds =
        new HashSet<string>(StringComparer.Ordinal)
        {
            AddSaleCommandHandler.KindName, CancelUnshippedCommandHandler.KindName,
        };

    /// <summary>İki sürüm kapısının (satış senkronu ve banka) ortak metni: bugünkü WPF ikisini aynı tanır.</summary>
    internal const string ClientUpdateRequiredDetail = "Bu işlem için uygulamanın güncel sürümü gerekiyor.";

    private static readonly JsonSerializerOptions ResultJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly LicenseDbContext _db;
    private readonly SalesReplicaService _replicas;
    private readonly ShipmentAmountDeriver _shipmentAmounts;
    private readonly SessionReleaser _releaser;
    private readonly StockLedgerWriter _ledger;
    private readonly IReadOnlyDictionary<string, ISalesCommandHandler> _handlers;
    private readonly LabelRuleApplier _labels;
    private readonly SalesSyncOptions _options;
    private readonly BankOptions _bank;
    private readonly OffBroadcastOptions _offBroadcast;
    private readonly OrderReturnsClientGate _returnsGate;
    private readonly ILogger<SalesCommandService> _log;
    private readonly TimeProvider _clock;

    /// <param name="clock">Komutun sunucu anının (<see cref="SalesCommandScope.Now"/>) kaynağı; yayın dışı satışın günü
    /// bu andan belirlenir. Varsayılan <see cref="TimeProvider.System"/>; testler sabit saat verir.</param>
    public SalesCommandService(
        LicenseDbContext db,
        SalesReplicaService replicas,
        ShipmentAmountDeriver shipmentAmounts,
        SessionReleaser releaser,
        StockLedgerWriter ledger,
        IEnumerable<ISalesCommandHandler> handlers,
        LabelRuleApplier labels,
        IOptions<SalesSyncOptions> options,
        IOptions<BankOptions> bankOptions,
        IOptions<OffBroadcastOptions> offBroadcastOptions,
        OrderReturnsClientGate returnsGate,
        ILogger<SalesCommandService> log,
        TimeProvider? clock = null)
    {
        _db = db;
        _replicas = replicas;
        _shipmentAmounts = shipmentAmounts;
        _releaser = releaser;
        _ledger = ledger;
        _handlers = handlers.ToDictionary(h => h.Kind, StringComparer.Ordinal);
        _labels = labels;
        _options = options.Value;
        _bank = bankOptions.Value;
        _offBroadcast = offBroadcastOptions.Value;
        _returnsGate = returnsGate;
        _log = log;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Bir komutu işler. Lisans sahipliği çağıran uçta denetlenmiş olmalı.</summary>
    /// <param name="userAgent">İsteğin <c>User-Agent</c>'ı: istemci sürümü ve kalp atışı.</param>
    public async Task<SalesCommandReply> ExecuteAsync(
        Guid licenseId, SalesCommandRequest request, string? userAgent, CancellationToken ct)
    {
        if (!SalesEnvelope.TryRead(request, out var envelope, out var envelopeError) || !envelope.IsV2)
            return Fail(StatusCodes.Status400BadRequest, CodeInvalidEnvelope,
                envelopeError ?? "Komutlar v2 isteğidir (replicaId, protocol = 2, seenMode).");
        if (request.CommandId is not { } commandId || commandId == Guid.Empty)
            return Fail(StatusCodes.Status400BadRequest, CodeInvalidCommand, "commandId boş olamaz.");
        if (request.Kind is null || !_handlers.TryGetValue(request.Kind, out var handler))
            return UnknownKind();

        return await RunAsync(
            licenseId, commandId, envelope.ReplicaId, userAgent, handler, request.Expected, request.Payload ?? default,
            async () =>
            {
                // İade planı G15: kalp atışından ve yeniden oynatmadan önce; panel girişi masaüstü değildir, geçmez.
                if (!await _returnsGate.AllowsAsync(
                        licenseId, "sales/commands", userAgent, catalogDenied: request.CatalogAware == false, ct))
                    return ClientUpdateRequired();
                var context = await _replicas.AcceptAsync(licenseId, envelope, userAgent, "sales/commands", ct);
                if (context.Mode != SalesSyncMode.On) return ModeOff();
                return ClientVersion.IsAtLeast(ClientVersion.FromUserAgent(userAgent), _options.ParseMinClientVersion())
                    ? null
                    : ClientUpdateRequired();
            },
            ct);
    }

    /// <summary>
    /// Panelin komut girişi (tasarım §6 "Panel ucu ve tekrar güvencesi"). Kiracı denetimini ve lisansı çağıran uç yapar;
    /// <paramref name="commandId"/> panelin istemcide ürettiği istek kimliğidir. Yalnız <see cref="PanelKinds"/>; zarf,
    /// kalp atışı ve masaüstü sürüm kapısı yok, kopya <see cref="PanelReplicaId"/>. Lisansın kipi yeniden oynatmadan ÖNCE
    /// okunur: On değilse 409 <c>mode-off</c>. Gerisi (yeniden oynatma, kapılar, uygulama) masaüstü girişiyle ortaktır.
    /// </summary>
    public Task<SalesCommandReply> ExecutePanelAsync(
        Guid licenseId,
        Guid commandId,
        string kind,
        JsonElement payload,
        IReadOnlyList<SalesCommandExpectedDto>? expected,
        CancellationToken ct)
    {
        if (commandId == Guid.Empty)
            return Task.FromResult<SalesCommandReply>(
                Fail(StatusCodes.Status400BadRequest, CodeInvalidCommand, "commandId boş olamaz."));
        if (!PanelKinds.Contains(kind) || !_handlers.TryGetValue(kind, out var handler))
            return Task.FromResult<SalesCommandReply>(UnknownKind());

        return RunAsync(
            licenseId, commandId, PanelReplicaId, userAgent: null, handler, expected, payload,
            async () =>
            {
                // İade planı G17: panelde sürüm kapısı yok, ilk kilit yine lisansın iade kaynağı (paylaşımlı); sıra
                // lisans → gün (add-sale) ya da müşterinin kargo kilidi (cancel-unshipped) → ürünler.
                await SalesCommandLock.AcquireOrderReturnsSharedAsync(_db, licenseId, ct);
                return await ReadModeAsync(licenseId, ct) == SalesSyncMode.On ? null : ModeOff();
            },
            ct);
    }

    /// <summary>
    /// İki girişin ortak yolu: beklenen sürümler ve yük (400), girişin kip ve sürüm kapıları (<paramref name="admit"/>;
    /// reddederse o yanıt), yeniden oynatma, yeniden oynatmadan SONRA gelen türe özgü kapılar (banka, yayın dışı satış)
    /// ve uygulama.
    ///
    /// <para><b>Tek işlem</b> (iade planı G17): SQL işlemi kapılardan ve kalp atışından ÖNCE açılır, uygulama aynı işlemde
    /// yazar (ikinci işlem yok). Kapı ilk kilit olarak lisansın iade kaynağını paylaşımlı alır ve damgayı onun altında okur;
    /// kalp atışı ayrı bağlamda yazılır, retin geri alması onu silmez. Ret, geri alma ve yeniden oynatma yolu aynıdır: geri
    /// alınan işlemden sonra günlük yeniden okunur.</para>
    /// </summary>
    /// <param name="replicaId">Komutu gönderen kopya; panelde <see cref="PanelReplicaId"/>.</param>
    /// <param name="userAgent">Masaüstünün <c>User-Agent</c>'ı; panelde null.</param>
    private async Task<SalesCommandReply> RunAsync(
        Guid licenseId,
        Guid commandId,
        Guid replicaId,
        string? userAgent,
        ISalesCommandHandler handler,
        IReadOnlyList<SalesCommandExpectedDto>? rawExpected,
        JsonElement payload,
        Func<Task<SalesCommandFailed?>> admit,
        CancellationToken ct)
    {
        if (!TryReadExpected(rawExpected, handler.MaxExpected, out var expected, out var expectedError))
            return Fail(StatusCodes.Status400BadRequest, CodeInvalidExpected, expectedError);
        if (!handler.TryParse(payload, expected, out var command, out var payloadError))
            return Fail(StatusCodes.Status400BadRequest, CodeInvalidPayload, payloadError);

        var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            SalesCommandFailed? refused;
            try
            {
                refused = await admit();
            }
            catch (SalesCommandRejection rejection)
            {
                // İade kaynağının açılış kilidi zamanında bırakılmadı: hiçbir şey yazılmadı, istemci yeniden dener.
                return Fail(rejection.StatusCode, rejection.Code, rejection.Message);
            }
            if (refused is not null) return refused;

            var hash = SalesCommandHash.Compute(handler.Kind, replicaId, command.CanonicalPayload, expected);
            if (await FindLogAsync(commandId, ct) is { } logged)
                return await ReplayAsync(licenseId, commandId, logged, hash, expected, command, ct);

            // Banka ve yayın dışı satış kapıları yeniden oynatmadan SONRA: uygulanmış komutun yinelenmesi yazmaz, ilk
            // yanıtını alır.
            if (handler.Kind == AttachShipmentCommandHandler.KindName
                && !await BankClientAllowedAsync(licenseId, replicaId, commandId, userAgent, ct))
                return ClientUpdateRequired();
            if (handler.Kind == AddSaleCommandHandler.KindName
                && await OffBroadcastRefusalAsync(licenseId, replicaId, commandId, userAgent, ct) is { } notReady)
                return notReady;

            return await ApplyAsync(
                licenseId, commandId, replicaId, handler.Kind, hash, expected, command, transaction, userAgent, ct);
        }
        finally
        {
            if (transaction is not null) await transaction.DisposeAsync();
        }
    }

    /// <summary>
    /// Yayın dışı satış kapısı (yalnız <c>add-sale</c>; tasarım §6 "Eski masaüstü uyumu"). Lisans açılmamışsa
    /// (<see cref="OffBroadcastGate.IsReadyAsync"/>: kip, açılış damgası ya da <c>OffBroadcast:MinClientVersion</c>) 409
    /// <c>off-broadcast-not-ready</c>. Masaüstünden gelen satışta istemcinin sürümü o alt sınırı karşılamalı (kapalı-hata,
    /// <see cref="ClientVersion.IsAtLeast"/>), aksi 409 <c>client-update-required</c>: yayın dışı oturumu tanımayan
    /// masaüstü satış yazmasın. Panel masaüstü değildir, sürüm kapısı ona uygulanmaz. Geçerse null.
    /// </summary>
    private async Task<SalesCommandFailed?> OffBroadcastRefusalAsync(
        Guid licenseId, Guid replicaId, Guid commandId, string? userAgent, CancellationToken ct)
    {
        if (!await OffBroadcastGate.IsReadyAsync(_db, licenseId, _offBroadcast, ct))
        {
            _log.LogInformation(
                "sales/commands: add-sale yayın dışı satış bu lisansta açık değil (kip, açılış damgası ya da "
                + "OffBroadcast:MinClientVersion), 409 off-broadcast-not-ready (license={LicenseId}, replica={ReplicaId}, "
                + "command={CommandId})",
                licenseId, replicaId, commandId);
            return Fail(StatusCodes.Status409Conflict, CodeOffBroadcastNotReady,
                "Yayın dışı satış bu lisansta henüz açılmadı.");
        }
        if (replicaId == PanelReplicaId
            || ClientVersion.IsAtLeast(ClientVersion.FromUserAgent(userAgent), _offBroadcast.ParseMinClientVersion()))
            return null;

        _log.LogInformation(
            "sales/commands: add-sale istemci sürümü {Version} OffBroadcast:MinClientVersion alt sınırının altında ya da "
            + "bilinmiyor, 409 client-update-required (license={LicenseId}, replica={ReplicaId}, command={CommandId})",
            ClientVersion.RawFromUserAgent(userAgent) ?? "yok", licenseId, replicaId, commandId);
        return ClientUpdateRequired();
    }

    /// <summary>
    /// Panel girişinde lisansın kipi, kilitli okunur (<see cref="ReadCommittedLock"/>): <c>sales-sync
    /// disable</c>/<c>enable</c> modu tek işlemde yazar; bundan sonra okuyan istek commit'i bekleyip yeni modu görmeli
    /// (masaüstü girişinin <see cref="SalesReplicaService.AcceptAsync"/> okumasıyla aynı sözleşme). Komutun işleminde,
    /// lisansın iade kaynağından (G17) sonra ve hiçbir yazımdan önce okunur: beklerken yalnız o paylaşımlı kilidi tutar.
    /// </summary>
    private Task<SalesSyncMode> ReadModeAsync(Guid licenseId, CancellationToken ct) =>
        _db.Licenses.WithReadCommittedLock().AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => l.SalesSyncMode)
            .SingleAsync(ct);

    /// <summary>
    /// Banka kapısı (spec 2026-10-10 §4.6.7, §2.7; S3d planı Karar 3), yalnız <c>attach-shipment</c>: havale soruları bir
    /// kez açılmış lisansta (<c>BankQuestionsSince</c> dolu) istemci <c>OrderDeck:Bank:MinClientVersion</c>'ı
    /// karşılamalı. Eski WPF mod On'da "Elle gir"de bütün bağsızları gönderir; sorular açılmışken hepsini bağlamasın.
    /// Kapalı-hata (<see cref="ClientVersion.IsAtLeast"/>): sürüm yok, okunamıyor ya da eski, ya da alt sınır tanımsız
    /// veya ayrıştırılamıyorsa false. Lisans düz okunur: <c>BankQuestionsSince</c> bir kez yazılır, silinmez (kapatmak
    /// sıfırlamaz). Günlük havuz kapısı gibi ayırır (<c>LicensesCustomerBalanceApplyController</c>): tanımsız alt sınır
    /// yapılandırma hatasıdır (Error), eski ya da sürümsüz istemci Information.
    /// </summary>
    private async Task<bool> BankClientAllowedAsync(
        Guid licenseId, Guid replicaId, Guid commandId, string? userAgent, CancellationToken ct)
    {
        var since = await _db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => l.BankQuestionsSince)
            .SingleOrDefaultAsync(ct);
        if (since is null) return true;

        var min = _bank.ParseMinClientVersion();
        if (ClientVersion.IsAtLeast(ClientVersion.FromUserAgent(userAgent), min)) return true;

        if (min is null)
            _log.LogError(
                "sales/commands: attach-shipment havale soruları açılmış lisansta Bank:MinClientVersion tanımsız ya da "
                + "ayrıştırılamıyor, 409 client-update-required (license={LicenseId}, replica={ReplicaId}, "
                + "command={CommandId})",
                licenseId, replicaId, commandId);
        else
            _log.LogInformation(
                "sales/commands: attach-shipment havale soruları açılmış lisansta istemci sürümü {Version} "
                + "Bank:MinClientVersion alt sınırının altında ya da bilinmiyor, 409 client-update-required "
                + "(license={LicenseId}, replica={ReplicaId}, command={CommandId})",
                ClientVersion.RawFromUserAgent(userAgent) ?? "yok", licenseId, replicaId, commandId);
        return false;
    }

    /// <param name="transaction">Girişin açtığı işlem (<see cref="RunAsync"/>); komut ikinci işlem açmaz.</param>
    /// <param name="userAgent">Masaüstünün <c>User-Agent</c>'ı; panelde null. Kapsama geçer
    /// (<see cref="SalesCommandScope.ClientUserAgent"/>): kişi kapsamının masaüstü sürüm kapısı.</param>
    private async Task<SalesCommandReply> ApplyAsync(
        Guid licenseId,
        Guid commandId,
        Guid replicaId,
        string kind,
        byte[] hash,
        IReadOnlyList<SalesCommandExpected> expected,
        ISalesCommand command,
        IDbContextTransaction? transaction,
        string? userAgent,
        CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        string status;
        string resultJson;
        SalesCommandResult result;
        IReadOnlyList<string> statusChangedCustomers;
        var scope = new SalesCommandScope(
            _db, _shipmentAmounts, _releaser, licenseId, replicaId, now, expected, clientUserAgent: userAgent);
        try
        {
            var outcome = await command.ExecuteAsync(scope, ct);
            var changes = scope.Changes;

            // İptalin kargo kararı (iade planı G14) komutun kabul ettiği değişikliklerden ve dosyaların son durumundan;
            // yayın dışı satış ve toplu iptal (panel girişi) de buradan geçer. Kural açılmamış lisansta dokunmaz. Karar
            // verilecekse müşterinin kargo kilidi durum okumasından önce alınır (G17); K7 türetmesi ondan SONRA yüklediği
            // dosyaları kilit altında görür (kargolanmış dosya türetilmez, jetona çarpmaz).
            await StockCancellationPolicy.ApplyAsync(_db, licenseId, changes
                .Select(c => new StockCancellationPolicy.Evidence(
                    c.Order,
                    WasCancelled: !scope.InsertedOrderIds.Contains(c.Order.Id)
                        && _db.Entry(c.Order).Property(o => o.CancelledAt).OriginalValue is not null,
                    PreviousLink: c.ShipmentBefore))
                .ToList(), ct);

            // K7: değişen birimin bağlı türetilmiş dosyaları aynı yazımda; dosyalar türetmenin okuduğu bağlı
            // siparişlerden ÖNCE yüklenir, işleyicinin bu komutta kendisi türettiği dosya yeniden türetilmez. Kural
            // kapsamdadır (RederiveAffectedAsync): banka havalesinin kargo adımı (koşucu, decide) aynısını çağırır.
            var (shipments, derived) = await scope.RederiveAffectedAsync(ct);

            // Defter birleşik durumdan ve siparişlerle aynı SaveChanges'te (orders/sync'in gerekçesi): ürünü bilinmeyen
            // siparişin defterde satırı yoktur.
            var confirmed = changes.Where(c => c.Units.Contains(OrderUnit.Backup) && !c.Order.IsTentativeBackup)
                .Select(c => c.Order).ToList();
            var inserted = scope.TrackedOrders.Where(o => scope.InsertedOrderIds.Contains(o.Id)).ToList();
            var candidates = confirmed.Concat(inserted.Where(scope.BackupProducts.CanFillFromTrackedParent))
                .DistinctBy(o => o.Id).ToList();
            var rows = changes.Select(c => c.Order).Where(o => o.ProductId is not null).ToList();
            var (filled, batch) = await scope.BackupProducts.PrepareAsync(
                _ledger, licenseId, rows, candidates, inserted, ct);
            BackupProductLink.StampAdditional(filled, changes.Select(c => c.Order.Id));
            var ledgerRows = BackupProductLink.LedgerRows(rows, filled);
            if (ledgerRows.Count > 0)
                await _ledger.ApplyAsync(batch, ledgerRows, DateTimeOffset.UtcNow, ct);
            // Kargo kararı beklemeye giren, geçen ya da çıkan ürünler (G17), yapı kilitlerinden sonra.
            await StockCancellationPolicy.LockAwaitingChangesAsync(_db, licenseId, ct);

            SalesCommandShipmentAmount AmountOf(Guid id)
            {
                var s = shipments[id];
                return new SalesCommandShipmentAmount(s.Id, s.Version, s.CumulativeAmount);
            }

            result = ResultOf(outcome, changes, derived, AmountOf);
            statusChangedCustomers = outcome.ShipmentStatusChangedCustomers ?? [];
            status = changes.Count > 0 || scope.ShipmentsChanged || scope.EndedSessionIds.Count > 0
                ? SalesCommandLog.StatusApplied
                : SalesCommandLog.StatusUnchanged;
            resultJson = JsonSerializer.Serialize(result, ResultJsonOptions);
            _db.SalesCommandLogs.Add(new SalesCommandLog
            {
                CommandId = commandId,
                LicenseId = licenseId,
                ReplicaId = replicaId,
                Kind = kind,
                RequestHash = hash,
                Status = status,
                ResultJson = resultJson,
                CreatedAt = now,
            });

            await _db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);

            _log.LogInformation(
                "sales/commands: {Kind} {Status} — {Changed} sipariş yazıldı, {Skipped} atlandı, {Derived} dosya "
                + "türetildi, {Ledger} sipariş deftere, {Ended} yayın bitirilip devredildi (license={LicenseId}, "
                + "replica={ReplicaId}, command={CommandId})",
                kind, status, outcome.Changed.Count, outcome.Skipped.Count, derived.Count, ledgerRows.Count,
                scope.EndedSessionIds.Count, licenseId, replicaId, commandId);
        }
        catch (SalesCommandRejection rejection)
        {
            await RollbackAsync(transaction);

            // add-sale (plan 2026-12-18 D06): ilk istek işlenirken gelen tekrar günlüğü boş bulmuş, sonra ilk isteği gün
            // kilidinde beklemiş olabilir; kimlik ya da katalog retti onun sonucunu açıklamaz (panel bu retlerde niyeti
            // bırakır). cancel-unshipped (D11) aynı yoldan: tekrar müşterinin kargo kilidinde bekler, satırları ilk
            // isteğin iptaliyle ilerlemiş bulup stale alırdı. İlk istek kaydettiyse onun sonucu oynatılır
            // (DbUpdateException yolunun yaptığı gibi): günlükte aynı CommandId varsa komut zaten uygulanmıştır.
            if (kind is AddSaleCommandHandler.KindName or CancelUnshippedCommandHandler.KindName
                && await FindLogAsync(commandId, ct) is { } applied)
            {
                _log.LogInformation(
                    "sales/commands: {Kind} reddi ({Code}) sonrası günlükte ilk istek bulundu, yeniden oynatılıyor "
                    + "(license={LicenseId}, replica={ReplicaId}, command={CommandId})",
                    kind, rejection.Code, licenseId, replicaId, commandId);
                return await ReplayAsync(licenseId, commandId, applied, hash, expected, command, ct);
            }

            _log.LogInformation(
                "sales/commands: {Kind} reddedildi: {Code} (license={LicenseId}, replica={ReplicaId}, "
                + "command={CommandId})",
                kind, rejection.Code, licenseId, replicaId, commandId);
            return await RejectedAsync(licenseId, rejection, command, ct);
        }
        catch (DbUpdateException ex)
        {
            await RollbackAsync(transaction);

            // Aynı CommandId'nin eşzamanlı kopyası bizden önce kaydetti mi (jeton ya da günlüğün birincil anahtarı)?
            // Kaydettiyse komut bir kez uygulandı: kayıtlı sonuç oynatılır.
            if (await FindLogAsync(commandId, ct) is { } winner)
                return await ReplayAsync(licenseId, commandId, winner, hash, expected, command, ct);

            // Eklenen siparişin Id'sini ön denetimden sonra eşzamanlı başka bir istek (başka bir komut, push ya da
            // başka lisans) aldıysa birincil anahtar ihlali 500 değil, ön denetimin vereceği 409 content-conflict olur.
            var inserted = scope.InsertedOrderIds.ToList();
            if (inserted.Count > 0
                && await _db.Orders.AsNoTracking()
                    .Where(o => inserted.Contains(o.Id))
                    .Select(o => (Guid?)o.Id)
                    .FirstOrDefaultAsync(ct) is { } taken)
            {
                _log.LogInformation(
                    "sales/commands: {Kind} eklediği sipariş Id'si eşzamanlı alındı, 409 content-conflict "
                    + "(license={LicenseId}, replica={ReplicaId}, command={CommandId})",
                    kind, licenseId, replicaId, commandId);
                return await RejectedAsync(licenseId, SalesCommandRejection.ContentConflict(taken), command, ct);
            }

            // Açılan dosyanın Id'si için aynı gerekçe (attach-shipment'ın proposedShipmentId'si).
            var insertedShipments = scope.InsertedShipmentIds.ToList();
            if (insertedShipments.Count > 0
                && await _db.Shipments.AsNoTracking()
                    .Where(s => insertedShipments.Contains(s.Id))
                    .Select(s => (Guid?)s.Id)
                    .FirstOrDefaultAsync(ct) is { } takenShipment)
            {
                _log.LogInformation(
                    "sales/commands: {Kind} açtığı dosyanın Id'si eşzamanlı alındı, 409 content-conflict "
                    + "(license={LicenseId}, replica={ReplicaId}, command={CommandId})",
                    kind, licenseId, replicaId, commandId);
                return await RejectedAsync(
                    licenseId, SalesCommandRejection.ShipmentContentConflict(takenShipment), command, ct);
            }
            if (ex is not DbUpdateConcurrencyException) throw;

            _log.LogInformation(
                "sales/commands: {Kind} eşzamanlı yazıma çarptı, 409 stale (license={LicenseId}, replica={ReplicaId}, "
                + "command={CommandId})",
                kind, licenseId, replicaId, commandId);
            return await RejectedAsync(
                licenseId,
                SalesCommandRejection.Stale("Satırlar eşzamanlı başka bir istekle yazıldı; güncel sürümlerle yeniden deneyin."),
                command,
                ct);
        }

        // İş kaydı commit edildi; etiket kuralı ondan sonra ve hatası yutularak (LabelRuleApplier'ın kuralı: karar
        // etiket yazılamadı diye geri alınmaz).
        if (statusChangedCustomers.Count > 0)
            await _labels.TryApplyAndSaveByWpfCustomersAsync(
                licenseId, WaLabelEvent.ShipmentStatusChanged, statusChangedCustomers, ct);

        return await SucceededAsync(licenseId, status, resultJson, command, result, ct);
    }

    /// <summary>
    /// Yeniden oynatma (§4.6 adım 2, A11 deseni): aynı lisans ve aynı özet → kayıtlı durum ve sonuç, satırların güncel
    /// hâliyle; hiçbir şey yazılmaz. Aksi hâlde 409 <c>content-conflict</c> (istemci hatası; yeniden denenmez). Yazmayan
    /// komutun (<see cref="ISalesCommand.RecomputesOnReplay"/>) sonucu kayıttan değil güncel satırlardan kurulur
    /// (<see cref="RecomputeAsync"/>).
    /// </summary>
    private async Task<SalesCommandReply> ReplayAsync(
        Guid licenseId,
        Guid commandId,
        SalesCommandLog logged,
        byte[] hash,
        IReadOnlyList<SalesCommandExpected> expected,
        ISalesCommand command,
        CancellationToken ct)
    {
        if (logged.LicenseId != licenseId || !logged.RequestHash.AsSpan().SequenceEqual(hash))
        {
            _log.LogWarning(
                "sales/commands: command {CommandId} farklı bir içerikle ya da başka bir lisansta zaten kayıtlı, 409 "
                + "content-conflict (license={LicenseId})",
                commandId, licenseId);
            return Fail(StatusCodes.Status409Conflict, CodeContentConflict,
                "Bu commandId farklı bir içerikle zaten kullanıldı.");
        }

        _log.LogInformation(
            "sales/commands: command {CommandId} yeniden oynatıldı ({Kind}, license={LicenseId})",
            commandId, logged.Kind, licenseId);
        if (command.RecomputesOnReplay)
            return await RecomputeAsync(licenseId, logged, expected, command, ct);

        var result = JsonSerializer.Deserialize<SalesCommandResult>(logged.ResultJson, ResultJsonOptions);
        return await SucceededAsync(licenseId, logged.Status, logged.ResultJson, command, result, ct);
    }

    /// <summary>
    /// Yazmayan komutun yeniden oynatması (<c>reprint</c>, §5.6): komut, günlükteki kopyanın adına, işlemsiz ve
    /// kaydetmeden yeniden çalışır; sonuç güncel satırlardan kurulur, kayıtlı durumla döner. Günlüğe ikinci satır
    /// yazılmaz (ilk satır denetim izidir). Görünürlük reddi ilk uygulamadaki gibi döner. Komut bir şey yazmaya
    /// kalkarsa programlama hatasıdır.
    /// </summary>
    private async Task<SalesCommandReply> RecomputeAsync(
        Guid licenseId,
        SalesCommandLog logged,
        IReadOnlyList<SalesCommandExpected> expected,
        ISalesCommand command,
        CancellationToken ct)
    {
        var scope = new SalesCommandScope(
            _db, _shipmentAmounts, _releaser, licenseId, logged.ReplicaId, DateTimeOffset.UtcNow, expected);
        SalesCommandOutcome outcome;
        try
        {
            outcome = await command.ExecuteAsync(scope, ct);
        }
        catch (SalesCommandRejection rejection)
        {
            return await RejectedAsync(licenseId, rejection, command, ct);
        }
        finally
        {
            // Yalnız okudu; izleyici boşalır, sonraki okumalar veritabanını görür.
            _db.ChangeTracker.Clear();
        }

        if (scope.Changes.Count > 0 || scope.ShipmentsChanged || scope.EndedSessionIds.Count > 0)
            throw new InvalidOperationException("Yeniden oynatmada yeniden çalışan komut yazmamalı.");

        var result = ResultOf(outcome, [], [], id => throw new InvalidOperationException(
            $"Yazmayan komutun sonucunda dosya ({id}) olamaz."));
        return await SucceededAsync(
            licenseId, logged.Status, JsonSerializer.Serialize(result, ResultJsonOptions), command, result, ct);
    }

    /// <summary>Komutun sonucu (<see cref="SalesCommandResult"/>): yazılan ve atlanan siparişler, yazılanların yeni
    /// sürümleri, türetilen dosyalar ve türe özgü listeler.</summary>
    private static SalesCommandResult ResultOf(
        SalesCommandOutcome outcome,
        IReadOnlyList<SalesCommandChange> changes,
        IReadOnlyList<Guid> derived,
        Func<Guid, SalesCommandShipmentAmount> amountOf) =>
        new(
            outcome.Changed,
            outcome.Skipped,
            changes.Select(c => new SalesCommandOrderVersion(c.Order.Id, c.Order.SyncVersion)).ToList(),
            derived.Select(amountOf).ToList())
        {
            Marked = outcome.Marked,
            AlreadyPrinted = outcome.AlreadyPrinted,
            Cancelled = outcome.Cancelled,
            ReprintIds = outcome.ReprintIds,
            CorrectionIds = outcome.CorrectionIds,
            ShipmentId = outcome.ShipmentId,
            Pool = outcome.Pool,
            PoolShipmentIds = outcome.PoolShipmentIds,
            Decided = outcome.DecidedShipmentIds?.Select(amountOf).ToList(),
            AlreadyReleased = outcome.AlreadyReleased,
        };

    /// <summary>
    /// Başarı yanıtı (uygulama ve yeniden oynatma aynı yoldan): siparişler komutunkiler ve ardından komutun yazdığı
    /// öbürleri (ör. kargoya verilirken bağı çözülenler), dosyalar komutunkiler ve sonucun dosyaları (türetilenler,
    /// havuz, kararın dosyaları), yayınlar siparişlerinkiler ve komutunkiler (<c>force-end</c>) — hepsi güncel
    /// hâlleriyle.
    /// </summary>
    private async Task<SalesCommandReply> SucceededAsync(
        Guid licenseId,
        string status,
        string resultJson,
        ISalesCommand command,
        SalesCommandResult? result,
        CancellationToken ct)
    {
        var orderIds = command.OrderIds.Concat(result?.Changed ?? []).Distinct().ToList();
        var shipmentIds = command.ShipmentIds.Concat(result?.ResponseShipmentIds() ?? []).Distinct().ToList();
        var (orders, shipments, sessions) =
            await CurrentRowsAsync(licenseId, orderIds, shipmentIds, command.SessionIds, ct);

        // Havuz (attach-shipment, §7.1): komut anında okunan tutarlardan değil, yanıtın güncel dosyalarından — commit'ten
        // (ve yeniden oynatmada ilk uygulamadan) sonra. Hedef dışındaki açık dosyayı ship kilidini almayan bir yazıcı
        // (cancel komutu, sahibin push'u, K7) komutla eşzamanlı türetebilir; kayıttaki değer o zaman hiç var olmamış bir
        // havuzdur ve eşik kararı onunla verilirdi. Günlükteki değer komut anının denetim izi olarak kalır.
        if (result is { PoolShipmentIds: { } poolIds })
        {
            var pool = shipments.Where(s => poolIds.Contains(s.Id) && IsOpen(s)).Sum(s => s.CumulativeAmount);
            if (pool != result.Pool)
            {
                result = result with { Pool = pool };
                resultJson = JsonSerializer.Serialize(result, ResultJsonOptions);
            }
        }

        using var document = JsonDocument.Parse(resultJson);
        return new SalesCommandSucceeded(
            new SalesCommandResponse(status, orders, shipments, sessions, document.RootElement.Clone()));
    }

    /// <summary>Ret yanıtı; <c>stale</c> ve <c>plan-stale</c> komutun (ya da retin verdiği) siparişlerin taze hâlini
    /// <c>current</c> olarak, komutun (ya da retin verdiği) dosyalarınkini <c>currentShipments</c> olarak taşır.</summary>
    private async Task<SalesCommandReply> RejectedAsync(
        Guid licenseId, SalesCommandRejection rejection, ISalesCommand command, CancellationToken ct)
    {
        var extensions = new Dictionary<string, object?>(rejection.Extensions);
        var shipmentIds = rejection.CurrentShipmentIds ?? (rejection.WithCurrentOrders ? command.ShipmentIds : []);
        if (rejection.WithCurrentOrders || shipmentIds.Count > 0)
        {
            var rows = await CurrentRowsAsync(
                licenseId, rejection.WithCurrentOrders ? rejection.CurrentOrderIds ?? command.OrderIds : [],
                shipmentIds, [], ct);
            if (rejection.WithCurrentOrders) extensions["current"] = rows.Orders;
            if (shipmentIds.Count > 0)
                extensions["currentShipments"] = rows.Shipments.Where(s => shipmentIds.Contains(s.Id)).ToList();
        }
        return new SalesCommandFailed(rejection.StatusCode, rejection.Code, rejection.Message, extensions);
    }

    /// <summary>
    /// Yanıtın satırları, veritabanındaki güncel hâlleriyle ve akış öğesi biçiminde: siparişler istenen sırayla (asıl
    /// kaydın Id'si ve KVKK okuma maskesiyle, <see cref="SalesOrderItem.From"/>), bağlı oldukları ve verilen dosyalar,
    /// siparişlerin oturumları ve verilen oturumlar.
    /// </summary>
    private async Task<(IReadOnlyList<SalesOrderItem> Orders, IReadOnlyList<SalesShipmentItem> Shipments,
        IReadOnlyList<SalesSessionItem> Sessions)> CurrentRowsAsync(
        Guid licenseId,
        IReadOnlyList<Guid> orderIds,
        IReadOnlyList<Guid> shipmentIds,
        IReadOnlyList<Guid> sessionIds,
        CancellationToken ct)
    {
        var rows = orderIds.Count == 0
            ? new Dictionary<Guid, Order>()
            : await _db.Orders.AsNoTracking()
                .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.Id))
                .ToDictionaryAsync(o => o.Id, ct);
        var orders = orderIds.Where(rows.ContainsKey).Select(id => rows[id]).ToList();
        var customers = orders.Count == 0
            ? SalesCustomerDirectory.Empty
            : await SalesCustomerDirectory.LoadAsync(_db, licenseId, orders.Select(o => o.CustomerId), ct);

        var shipmentKeys = orders.Where(o => o.ShipmentId != null).Select(o => o.ShipmentId!.Value)
            .Concat(shipmentIds)
            .Distinct()
            .ToList();
        var shipments = shipmentKeys.Count == 0
            ? new Dictionary<Guid, Shipment>()
            : await _db.Shipments.AsNoTracking()
                .Where(s => s.LicenseId == licenseId && shipmentKeys.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);

        var sessionKeys = orders.Where(o => o.SessionId != null).Select(o => o.SessionId!.Value)
            .Concat(sessionIds)
            .Distinct()
            .ToList();
        var sessions = sessionKeys.Count == 0
            ? new Dictionary<Guid, StreamSession>()
            : await _db.StreamSessions.AsNoTracking()
                .Where(s => s.LicenseId == licenseId && sessionKeys.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);

        return (
            orders.Select(o => SalesOrderItem.From(o, customers.Resolve(o.CustomerId))).ToList(),
            shipmentKeys.Where(shipments.ContainsKey).Select(id => SalesShipmentItem.From(shipments[id])).ToList(),
            sessionKeys.Where(sessions.ContainsKey).Select(id => SalesSessionItem.From(sessions[id])).ToList());
    }

    /// <summary>Havuza giren açık dosya (§7.1): Pending ya da Held.</summary>
    private static bool IsOpen(SalesShipmentItem shipment) =>
        Enum.TryParse<ShipmentStatus>(shipment.Status, ignoreCase: true, out var status)
        && status is ShipmentStatus.Pending or ShipmentStatus.Held;

    private Task<SalesCommandLog?> FindLogAsync(Guid commandId, CancellationToken ct) =>
        _db.SalesCommandLogs.AsNoTracking().SingleOrDefaultAsync(c => c.CommandId == commandId, ct);

    /// <summary>İşlemi geri alır ve izleyiciyi boşaltır: sonraki okumalar (yeniden oynatma, taze satırlar) veritabanını
    /// görür, bellekteki yarım yazımı değil.</summary>
    private async Task RollbackAsync(IDbContextTransaction? transaction)
    {
        if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None);
        _db.ChangeTracker.Clear();
    }

    /// <summary>Beklenen sürümler: sipariş Id'si dolu ve tekil, sürüm ≥ 0, en çok <paramref name="max"/> (türün
    /// tavanı, <see cref="ISalesCommandHandler.MaxExpected"/>).</summary>
    private static bool TryReadExpected(
        IReadOnlyList<SalesCommandExpectedDto>? raw,
        int max,
        out IReadOnlyList<SalesCommandExpected> expected,
        [NotNullWhen(false)] out string? error)
    {
        expected = [];
        error = null;
        if (raw is null) return true;
        if (raw.Count > max)
        {
            error = $"expected en çok {max} öğe taşır.";
            return false;
        }

        var list = new List<SalesCommandExpected>(raw.Count);
        var seen = new HashSet<Guid>();
        foreach (var item in raw)
        {
            if (item?.OrderId is not { } orderId || orderId == Guid.Empty || item.Version is not { } version
                || version < 0)
            {
                error = "expected öğesi orderId ve 0 ya da daha büyük bir version taşımalı.";
                return false;
            }
            if (!seen.Add(orderId))
            {
                error = "expected bir siparişi iki kez taşıyamaz.";
                return false;
            }
            list.Add(new SalesCommandExpected(orderId, version));
        }

        expected = list;
        return true;
    }

    private static SalesCommandFailed Fail(int statusCode, string code, string detail) =>
        new(statusCode, code, detail, new Dictionary<string, object?>());

    private static SalesCommandFailed UnknownKind() =>
        Fail(StatusCodes.Status400BadRequest, CodeUnknownKind, "Bu sunucu bu komut türünü tanımıyor.");

    /// <summary>409 <c>mode-off</c>'un metni: girişin retinde ve işlemin içindeki kilitli okumanın retinde
    /// (<see cref="SalesCommandRejection.ModeOff"/>) aynı.</summary>
    internal const string ModeOffDetail = "Satış senkronu bu lisansta kapalı; değişiklik yerel yoldan yapılır.";

    private static SalesCommandFailed ModeOff() =>
        Fail(StatusCodes.Status409Conflict, CodeModeOff, ModeOffDetail);

    private static SalesCommandFailed ClientUpdateRequired() =>
        Fail(StatusCodes.Status409Conflict, CodeClientUpdateRequired, ClientUpdateRequiredDetail);
}
