using System.Text.Json;
using System.Text.Json.Serialization;

namespace OrderDeck.Licensing.Api.Models;

// Satış senkronunun kopya uçları (spec 2026-10-13 §4.5). Sunucudaki karşılıkları
// LicensesSalesController.HelloRequest, ReportedShippingDto, SalesStateDto, LiveSessionDto,
// ShippingSettingsDto ve LegacyMachineDto; alan adları ve tipleri onların aynası.

/// <summary>Kopyanın yerel kargo ayarı (§6.2). Özellik kapalıyken iki alan da <c>null</c>.</summary>
public sealed record ReportedShippingDto(decimal? Threshold, decimal? Fee);

/// <summary>
/// <c>POST sales/hello</c> gövdesi. İsteğe bağlı alanlar boşken telde hiç yazılmaz: sunucu yalnız dolu
/// değeri işler ve "bekleyen önceki kimlik yok" boş alanla değil alanın yokluğuyla anlatılır.
/// </summary>
/// <param name="PreviousReplicaId">Geri yüklemeden önceki kimlik (§8.7); sunucu bir kez yazar.</param>
/// <param name="FeatureLevel">Derlemenin yetenek düzeyi; mod kapısı 3 ister (§4.10-2, §8.1-4).</param>
/// <param name="SeenMode">Görülen kip (§2): 0 ya da 1.</param>
/// <param name="BackfillCompleted">Geri doldurma ve ayrışma onarımı bitti (§8.2-5); yalnız true etkili.</param>
/// <param name="PaymentHistoryCompleted">Ödeme geçmişi geri doldurması bitti (§8.2-6); yalnız true etkili.</param>
public sealed record SalesHelloRequest(
    Guid ReplicaId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PreviousReplicaId,
    string? MachineName,
    string? HardwareFingerprint,
    int Protocol,
    int FeatureLevel,
    int SeenMode,
    ReportedShippingDto? ReportedShipping,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? BackfillCompleted = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PaymentHistoryCompleted = null);

/// <summary>Başka bilgisayarın canlı ya da devrediliyor yayını (<c>ReleasedAt</c> boş).</summary>
/// <param name="State"><c>live</c> ya da <c>handing-over</c>.</param>
/// <param name="OwnerLastSeenAt">Sahip kopyanın son kalp atışı.</param>
/// <param name="UnsentLabelCount">Devrediliyor yayında sahibin bildirdiği gönderilmemiş etiket sayısı.</param>
public sealed record LiveSessionDto(
    Guid Id,
    string? Title,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? OwnerMachineName,
    DateTimeOffset? OwnerLastSeenAt,
    string State,
    int? UnsentLabelCount);

/// <summary>Lisans geneli kargo ayarı (§6.2); ayar hiç yazılmadıysa state yanıtında <c>null</c>.</summary>
public sealed record ShippingSettingsDto(int Version, decimal? FreeShippingThreshold, decimal? Fee);

public sealed record LegacyMachineDto(string? MachineName, string? AppVersion, DateTimeOffset LastSeenAt);

/// <summary><c>GET sales/state</c> yanıtı (§4.5).</summary>
/// <param name="Mode">0 = Off, 1 = On.</param>
/// <param name="MinClientVersion">Tanımsızsa <c>null</c> (mod kapısı kapalı).</param>
/// <param name="ForceEndSilenceMinutes">Sunucunun sahip sessizliği eşiği; istemci 15'i sabit yazmaz (§5.7).</param>
/// <param name="OffBroadcastReady">Yayın dışı satış bu lisansta açık (plan 2026-12-18 D15: açılış damgası dolu ve
/// kapı sağlanıyor). Alanı tanımayan sunucunun yanıtında false.</param>
public sealed record SalesStateDto(
    int Mode,
    DateTimeOffset? ModeChangedAt,
    string? MinClientVersion,
    IReadOnlyList<LiveSessionDto>? LiveSessions,
    ShippingSettingsDto? Shipping,
    bool ScrubOrderTextOnPurge,
    int ForceEndSilenceMinutes,
    IReadOnlyList<LegacyMachineDto>? LegacyMachines,
    [property: JsonConverter(typeof(SalesStateBankCountConverter))] BankCountDto? Bank = null,
    bool SupportsShipmentSubset = false,
    bool SupportsManualShipmentCandidateProof = false,
    bool BankCountFailed = false,
    bool OffBroadcastReady = false);

/// <summary>Elle gir seçicisindeki yerel siparişleri doğrulayan salt okunur sunucu görüntüsü.</summary>
public sealed record ManualShipmentCandidatesDto(
    IReadOnlyList<ManualShipmentCandidateDto> Orders, bool CanSuggestSelection = false);

/// <param name="PaidRequest">İsteğin kapanışı sipariş düzeyinde doğrulandıysa true. Kanıt eksikse null.</param>
public sealed record ManualShipmentCandidateDto(Guid OrderId, int Version, Guid SessionId, bool? PaidRequest);

// Sayaç bağımsız bir gözlemdir. Şeması bozulursa satış durumu yine geçerlidir.
internal sealed class SalesStateBankCountConverter : JsonConverter<BankCountDto>
{
    private static readonly JsonSerializerOptions CountOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        RespectRequiredConstructorParameters = true
    };

    public override BankCountDto? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var bank = JsonDocument.ParseValue(ref reader);
        try { return bank.RootElement.Deserialize<BankCountDto>(CountOptions); }
        catch (JsonException) { return null; }
    }

    public override void Write(Utf8JsonWriter writer, BankCountDto value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}

// Akış öğesi biçimi (§4.4; sunucuda Services/Sync/SalesFeedItems.cs). Gönderim uçlarının v2 yanıtındaki `current`
// (§4.2), kargo gönderiminin v2 yanıtı (§7.1) ve W2'nin akışı aynı biçimi taşır; alan adları ve tipleri sunucudaki
// kayıtların aynası.

/// <summary>Sipariş (etiket) öğesi: sunucu satırının tamamı; birim damgaları bilgi amaçlı.</summary>
/// <param name="CustomerId">Asıl kaydın hex'i; GUID olmayan değer ham gelir.</param>
/// <param name="Version">Satırın sürümü: komutların beklenen sürümü ve v2 gönderiminin <c>baseVersion</c>'ı.</param>
public sealed record SalesOrderItem(
    Guid Id,
    Guid? SessionId,
    string CustomerId,
    string Platform,
    string Username,
    string? DisplayName,
    string MessageText,
    string? Code,
    decimal Price,
    DateTimeOffset AddedAt,
    DateTimeOffset? PrintedAt,
    DateTimeOffset? CancelledAt,
    string? CancelReason,
    bool IsShippingFee,
    bool IsBackupPromoted,
    bool IsTentativeBackup,
    Guid? ProductId,
    Guid? ProductVariantId,
    DateTimeOffset UpdatedAt,
    int Version,
    Guid? ParentOrderId,
    Guid? ShipmentId,
    Guid? OriginReplicaId,
    string? PrintBatchId,
    int? PrintSeq,
    DateTimeOffset? PriceCorrectedAt,
    decimal? PaidPrice,
    DateTimeOffset? SessionReleasedAt,
    DateTimeOffset? PriceSetAt,
    DateTimeOffset? CancelSetAt,
    DateTimeOffset? BackupSetAt,
    DateTimeOffset? ShipmentSetAt,
    DateTimeOffset? TextScrubbedAt,
    long ChangeSeq);

/// <summary>Kargo dosyası öğesi. v2 <c>shipments/sync</c> yanıtı bunun listesidir (§7.1); eski sunucunun v1 yanıtı
/// (<see cref="SyncedShipmentDto"/>) da bu tiple okunur — v2'ye özgü alanlar o zaman varsayılan değerde kalır.</summary>
/// <param name="Status"><c>pending</c>, <c>held</c>, <c>recipientpays</c> ya da <c>shipped</c>.</param>
/// <param name="AmountDerivedAt">Doluysa tutar bağlı siparişlerden türetilir (DM7).</param>
/// <param name="CommandedAt">Dosyaya sunucu komutu dokundu (§7.1).</param>
/// <param name="OriginReplicaId">Mod Off'ta dosyanın tek yazıcısı (§3.1).</param>
public sealed record SalesShipmentItem(
    Guid Id,
    string CustomerId,
    string Status,
    decimal CumulativeAmount,
    DateTimeOffset CreatedAt,
    DateTimeOffset? HeldAt,
    DateTimeOffset? ShippedAt,
    DateTimeOffset UpdatedAt,
    int Version,
    DateTimeOffset? AmountDerivedAt,
    DateTimeOffset? CommandedAt,
    Guid? OriginReplicaId,
    long ChangeSeq);

/// <summary>Yayın oturumu öğesi (akışta devredilmiş oturum, yan listede sayfadaki siparişlerin oturumu).</summary>
/// <param name="Platforms">Virgülle ayrılmış platformlar (<c>sessions/sync</c> ile aynı yazım).</param>
/// <param name="ReleasedAt">Devir anı; akıştaki ve yan listedeki oturumda dolu.</param>
/// <param name="ChangeSeq">Satırın rowversion'ı; yan listede imleci etkilemez.</param>
/// <param name="OffBroadcastDay">Günlük yayın dışı oturumun İstanbul günü (telde <c>yyyy-MM-dd</c>, plan 2026-12-18
/// D08); yayın oturumunda boş. Alanı tanımayan sunucunun yanıtında da boş kalır.</param>
public sealed record SalesSessionItem(
    Guid Id,
    string? Title,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string Platforms,
    string? Notes,
    DateTimeOffset UpdatedAt,
    Guid? OwnerReplicaId,
    string? OwnerMachineName,
    string? ForceEndedBy,
    DateTimeOffset? ReleasedAt,
    int? UnsentLabelCount,
    long ChangeSeq,
    DateOnly? OffBroadcastDay = null);

/// <summary>Yan listedeki müşteri taslağı (§4.4, §5.4): siparişin müşterisi yerelde yoksa bu taslaktan açılır.</summary>
/// <param name="Id">Asıl kaydın hex'i; projeksiyonu olmayan müşteride siparişin ham <c>CustomerId</c>'si.</param>
/// <param name="PurgedAt">Asıl kayıt KVKK ile silindiyse dolu; taslak o zaman takma adsız gelir.</param>
public sealed record SalesCustomerDraft(
    string Id,
    string Platform,
    string Username,
    string? DisplayName,
    DateTimeOffset? PurgedAt);

/// <summary>Akış sayfasının bir öğesi: türü ve satırı. Tam olarak biri dolu.</summary>
/// <param name="Kind"><see cref="KindSession"/>, <see cref="KindOrder"/> ya da <see cref="KindShipment"/>.</param>
public sealed record SalesChangeItem(
    string Kind,
    long ChangeSeq,
    SalesSessionItem? Session,
    SalesOrderItem? Order,
    SalesShipmentItem? Shipment)
{
    public const string KindSession = "session";
    public const string KindOrder = "order";
    public const string KindShipment = "shipment";
}

/// <summary><c>GET sales/changes</c> sayfası (§4.4).</summary>
/// <param name="Items">Üç kaynağın ChangeSeq sırasıyla birleşimi.</param>
/// <param name="NextAfterSeq">Son öğenin seq'i; boş sayfada verilen imleç (sıfırlandıysa 0).</param>
/// <param name="CursorReset">İmleç geçersizdi ve sayfa baştan verildi.</param>
/// <param name="SideSessions">Sayfadaki siparişlerin oturumları, güncel hâliyle; imleci etkilemez.</param>
/// <param name="CustomerDrafts">Sayfadaki siparişlerin müşterileri; imleci etkilemez.</param>
public sealed record SalesChangesPage(
    IReadOnlyList<SalesChangeItem>? Items,
    long NextAfterSeq,
    bool CursorReset,
    IReadOnlyList<SalesSessionItem>? SideSessions,
    IReadOnlyList<SalesCustomerDraft>? CustomerDrafts);

// Geri doldurma (spec 2026-10-13 §4.3, §8.2-3). Sunucudaki karşılıkları LicensesSalesController.BackfillRequest,
// BackfillShipmentDto, BackfillResponse, BackfillSessionResultDto, BackfillOrderResultDto ve BackfillDivergedDto.

/// <summary>Bir kargo dosyası ve bu kopyada ona bağlı etiketler (§4.3 dosya bağları).</summary>
public sealed record SalesBackfillShipment(Guid Id, IReadOnlyList<Guid> LabelIds);

/// <summary>
/// <c>POST sales/backfill</c> gövdesi: her listede en çok 200 öğe. Oturum ve sipariş öğeleri <c>sessions/sync</c> ve
/// <c>orders/sync</c> v2 öğeleriyle aynı biçimde (oturumda <c>Release</c>, <c>MachineName</c>,
/// <c>UnsentLabelCount</c>; siparişte <c>baseVersion</c> okunmaz). Geri doldurma yalnız v2 konuşur: zarf
/// (<paramref name="ReplicaId"/>, <paramref name="Protocol"/> = 2, <paramref name="SeenMode"/>) her zaman dolu.
/// </summary>
/// <param name="CatalogAware">orders/sync ile aynı: stok defteri yalnız eklemede.</param>
public sealed record SalesBackfillRequest(
    IReadOnlyList<SyncSessionItem> Sessions,
    IReadOnlyList<SyncOrderItem> Orders,
    IReadOnlyList<SalesBackfillShipment> Shipments,
    bool CatalogAware,
    Guid ReplicaId,
    int Protocol,
    int SeenMode);

/// <summary>Oturumun yazımdan sonraki sahiplik ve devir hâli.</summary>
/// <param name="ReleasedAt">Devir anı (bu çağrıda ya da önceden). Mod Off'ta istemci yalnız bunu saklar (§5.2).</param>
/// <param name="Reason">Doluysa öğe reddedildi, hiçbir şey yazılmadı (<see cref="SalesBackfillOrderResult.ReasonForeignLicense"/>).</param>
public sealed record SalesBackfillSessionResult(
    Guid Id, Guid? OwnerReplicaId, DateTimeOffset? EndedAt, DateTimeOffset? ReleasedAt, string? Reason);

/// <param name="Version">Satırın sürümü (sonraki push'un <c>baseVersion</c>'ı); reddedilen eklemede boş.</param>
/// <param name="Status"><c>inserted</c>, <c>filled</c>, <c>unchanged</c> ya da <see cref="StatusRejected"/>.</param>
/// <param name="Reason"><see cref="StatusRejected"/>'ın nedeni: <see cref="ReasonForeignLicense"/> ya da
/// <c>session-owned-elsewhere</c>.</param>
public sealed record SalesBackfillOrderResult(Guid Id, int? Version, string Status, string? Reason)
{
    public const string StatusRejected = "rejected";

    /// <summary>Id'si (ya da oturumu) sunucuda başka bir lisansın: lisans değiştiren PC'nin eski geçmişi. Son durum —
    /// yeniden gönderilmez (§4.3).</summary>
    public const string ReasonForeignLicense = "foreign-license";
}

/// <summary>Mevcut siparişte yerel değeri sunucudakinden farklı birimler (§4.3); sunucu yazmadı.</summary>
/// <param name="Units"><c>price</c>, <c>cancel</c>, <c>backup</c>, <c>print</c>.</param>
/// <param name="LocalWins">Yerel değer doğru: satır olağan kuyruğa yeniden alınır (§8.2-4). Değilse yalnız iz.</param>
public sealed record SalesBackfillDiverged(Guid Id, IReadOnlyList<string> Units, bool LocalWins);

/// <summary><c>sales/backfill</c> yanıtı.</summary>
public sealed record SalesBackfillResponse(
    IReadOnlyList<SalesBackfillSessionResult>? Sessions,
    IReadOnlyList<SalesBackfillOrderResult>? Orders,
    IReadOnlyList<SalesBackfillDiverged>? Diverged);
