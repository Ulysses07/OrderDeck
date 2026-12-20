using Microsoft.AspNetCore.Http;

namespace OrderDeck.LicenseServer.Services.Sync.Commands;

/// <summary>
/// Komut uygulanırken verilen ret (spec 2026-10-13 §4.6, §10.2): işleyici ya da <see cref="SalesCommandScope"/> yardımcısı
/// atar, <see cref="SalesCommandService"/> işlemi geri alır ve ProblemDetails'e çevirir (<c>title</c> = <see cref="Code"/>).
/// Ret hiçbir şey yazmaz: işlem tümüyle geri alınır, komut günlüğe girmez.
/// </summary>
public sealed class SalesCommandRejection : Exception
{
    public const string CodeStale = "stale";
    public const string CodeSessionLive = "session-live";
    public const string CodeUnknownOrder = "unknown-order";
    public const string CodePlanStale = "plan-stale";
    public const string CodeUnknownSession = "unknown-session";
    public const string CodeShipmentShipped = "shipment-shipped";
    public const string CodeContentConflict = "content-conflict";
    public const string CodeUnknownShipment = "unknown-shipment";
    public const string CodeHandingOver = "handing-over";
    public const string CodeOwnerActive = "owner-active";
    public const string CodeTooManyCandidates = "too-many-candidates";
    public const string CodeProductUnavailable = "product-unavailable";
    public const string CodeCustomerUnavailable = "customer-unavailable";
    public const string CodeOffBroadcastPrice = "off-broadcast-price";
    public const string CodeSelectionChanged = "selection-changed";
    public const string CodeOrderReturned = "order-returned";

    private SalesCommandRejection(
        int statusCode,
        string code,
        string detail,
        IReadOnlyDictionary<string, object?> extensions,
        bool withCurrent,
        IReadOnlyList<Guid>? currentOrderIds = null,
        IReadOnlyList<Guid>? currentShipmentIds = null)
        : base(detail)
    {
        StatusCode = statusCode;
        Code = code;
        Extensions = extensions;
        WithCurrentOrders = withCurrent;
        CurrentOrderIds = currentOrderIds;
        CurrentShipmentIds = currentShipmentIds;
    }

    public int StatusCode { get; }

    public string Code { get; }

    public IReadOnlyDictionary<string, object?> Extensions { get; }

    /// <summary>Ret, komutun siparişlerinin güncel hâlini (<c>current</c>) taşır; servis işlem geri alındıktan sonra
    /// taze okur.</summary>
    public bool WithCurrentOrders { get; }

    /// <summary><see cref="WithCurrentOrders"/>'ın siparişleri komutunkilerden (<c>ISalesCommand.OrderIds</c>) farklıysa
    /// onlar; null = komutunkiler.</summary>
    public IReadOnlyList<Guid>? CurrentOrderIds { get; }

    /// <summary>
    /// Ret, bu dosyaların güncel hâlini <c>currentShipments</c> olarak taşır (akış öğesi biçiminde); null =
    /// <see cref="WithCurrentOrders"/> ise komutun dosyaları (<c>ISalesCommand.ShipmentIds</c>), değilse hiçbiri.
    /// </summary>
    public IReadOnlyList<Guid>? CurrentShipmentIds { get; }

    /// <summary>
    /// 409 <c>stale</c> (§4.6 adım 4, 6): istemcinin gördüğü sürüm güncel değil ya da eşzamanlı bir yazım (jeton, kilit
    /// zaman aşımı) araya girdi. Yanıt güncel satırları taşır; istemci onları uygular, niyeti idempotent olan komutu
    /// (iptal, geri alma) taze sürümlerle bir kez yeniden dener (§5.3).
    /// </summary>
    public static SalesCommandRejection Stale(string detail) =>
        new(StatusCodes.Status409Conflict, CodeStale, detail, new Dictionary<string, object?>(), withCurrent: true);

    /// <summary>
    /// 409 <c>stale</c> (<c>attach-shipment</c>, §4.6): sunucunun aday kümesi (bağlanmamış siparişler ve sürümleri)
    /// istemcinin gördüğü kümeden (<c>expected</c>) farklı. Yanıt güncel kümeyi (<c>candidates</c>, sipariş Id'sine göre
    /// sıralı) ve adayların ve istemcinin beklediği siparişlerin güncel hâlini (<c>current</c>) taşır; hiçbir şey
    /// yazılmaz. İstemci güncel satırları uygulayıp kümeyi yeniden kurar.
    /// </summary>
    public static SalesCommandRejection CandidatesStale(
        IReadOnlyList<SalesCommandExpected> candidates, IReadOnlyList<Guid> currentOrderIds) =>
        new(StatusCodes.Status409Conflict, CodeStale,
            "Müşterinin bağlanmamış etiketleri bu arada değişti; güncel kümeyle yeniden deneyin.",
            new Dictionary<string, object?> { ["candidates"] = candidates },
            withCurrent: true,
            currentOrderIds);

    /// <summary>
    /// 409 <c>too-many-candidates</c> (<c>attach-shipment</c>, <c>set-code-price</c>; §4.6): sunucunun kurduğu küme
    /// (aday kümesi ya da plan) beklenen kümenin taşıyabileceğinden (<see cref="SalesCommandService.MaxSetOrders"/>)
    /// büyük — istemci kümeyi eksiksiz gönderemez, her deneme aynı sonucu verirdi. Kalıcıdır, yeniden denenmez; ret
    /// satır taşımaz (küme çok büyük), yalnız sayıyı ve tavanı. Hiçbir şey yazılmaz.
    /// </summary>
    public static SalesCommandRejection TooManyCandidates(int count, int max) =>
        new(StatusCodes.Status409Conflict, CodeTooManyCandidates,
            "Bu işlemin kapsadığı etiket sayısı tek komutun sınırını aşıyor.",
            new Dictionary<string, object?> { ["count"] = count, ["max"] = max },
            withCurrent: false);

    /// <summary>
    /// 409 <c>stale</c> (<c>shipment-decision</c>, §4.6 adım 4): dosyanın istemcinin gördüğü sürümü
    /// (<c>expectedVersion</c>) güncel değil. Yanıt dosyanın güncel hâlini (<c>currentShipments</c>) taşır; hiçbir şey
    /// yazılmaz.
    /// </summary>
    public static SalesCommandRejection ShipmentStale(Guid shipmentId) =>
        new(StatusCodes.Status409Conflict, CodeStale,
            "Kargo dosyası bu arada değişti; güncel sürümle yeniden deneyin.",
            new Dictionary<string, object?> { ["shipmentId"] = shipmentId },
            withCurrent: true,
            currentShipmentIds: [shipmentId]);

    /// <summary>400 <c>unknown-shipment</c>: komutun kargo dosyası bu lisansta yok (istemci hatası).</summary>
    public static SalesCommandRejection UnknownShipment(Guid shipmentId) =>
        new(StatusCodes.Status400BadRequest, CodeUnknownShipment, "Komutun kargo dosyası bu lisansta yok.",
            new Dictionary<string, object?> { ["shipmentId"] = shipmentId },
            withCurrent: false);

    /// <summary>
    /// 409 <c>shipment-shipped</c> (<c>shipment-decision</c>, §4.6, §7.1): dosya zaten kargoya verilmiş — Shipped son
    /// durumdur, yeni karar alınmaz. Ret dosyanın güncel hâlini (<c>currentShipments</c>) taşır.
    /// </summary>
    public static SalesCommandRejection ShipmentAlreadyShipped(Guid shipmentId) =>
        new(StatusCodes.Status409Conflict, CodeShipmentShipped,
            "Kargo dosyası zaten kargoya verilmiş; karar değişmez.",
            new Dictionary<string, object?> { ["shipmentId"] = shipmentId },
            withCurrent: true,
            currentShipmentIds: [shipmentId]);

    /// <summary>
    /// 409 <c>content-conflict</c> (<c>attach-shipment</c>, §4.6): açılacak dosyanın Id'si (<c>proposedShipmentId</c>)
    /// sunucuda zaten var — bu lisansta (ör. kabul edilmiş ya da kargoya verilmiş bir dosya) ya da başka bir lisansta
    /// (Shipments'ın birincil anahtarı yalnız Id). Ret satır taşımaz: Id başka lisansın olabilir. İstemci hatasıdır;
    /// istemci yeni bir Id üretir.
    /// </summary>
    public static SalesCommandRejection ShipmentContentConflict(Guid shipmentId) =>
        new(StatusCodes.Status409Conflict, CodeContentConflict, "Bu kargo dosyası Id'si sunucuda zaten kullanılıyor.",
            new Dictionary<string, object?> { ["shipmentId"] = shipmentId },
            withCurrent: false);

    /// <summary>
    /// 409 <c>session-live</c> (§4.6 adım 3): fiyat, iptal ya da yedek birimine dokunulan siparişin yayını devredilmemiş
    /// (canlı ya da devrediliyor) ya da siparişin yayını yok. Canlı yayın yalnız sahibinde yazılır (Y1, DM1).
    /// </summary>
    /// <param name="machine">Yayının sahibi bilgisayarın adı; bilinmiyorsa null.</param>
    /// <param name="ownerLastSeenAt">Sahip kopyanın son kalp atışı (<c>WpfReplicas.LastSeenAt</c>); bilinmiyorsa null.</param>
    public static SalesCommandRejection SessionLive(Guid? sessionId, string? machine, DateTimeOffset? ownerLastSeenAt) =>
        new(StatusCodes.Status409Conflict, CodeSessionLive,
            "Bu yayın henüz sunucuya devredilmedi; yalnız onu açan bilgisayar değiştirebilir.",
            new Dictionary<string, object?>
            {
                ["machine"] = machine,
                ["ownerLastSeenAt"] = ownerLastSeenAt,
                ["sessionId"] = sessionId,
            },
            withCurrent: false);

    /// <summary>
    /// 409 <c>handing-over</c> (<c>force-end</c>, §4.6, sahip kararı Y8, §15-43): yayın bitti ama devredilmedi — sahibin
    /// etiketleri gönderilmeyi bekliyor. Başka bilgisayar onu sahip ne kadar sessiz olursa olsun bitiremez; devralma
    /// eksik etiketle ödeme isteği ve koli üretirdi. Sahip hiç dönmeyecekse kapatma Burak'ın CLI'ıyladır (§4.10). Ret,
    /// çipin ve istemci metninin (§5.3) gösterdiği sayıyı, makineyi ve son sinyali taşır.
    /// </summary>
    /// <param name="unsentLabelCount">Sahibin <c>Release = false</c> kapanışının bildirdiği gönderilmemiş etiket sayısı
    /// (<c>StreamSessions.UnsentLabelCount</c>); bilinmiyorsa null.</param>
    /// <param name="machine">Yayının sahibi bilgisayarın adı; bilinmiyorsa null.</param>
    /// <param name="ownerLastSeenAt">Sahip kopyanın son kalp atışı; bilinmiyorsa null.</param>
    public static SalesCommandRejection HandingOver(
        Guid sessionId, int? unsentLabelCount, string? machine, DateTimeOffset? ownerLastSeenAt) =>
        new(StatusCodes.Status409Conflict, CodeHandingOver,
            "Yayın bitti ama etiketleri henüz gönderilmedi; yayın bilgisayarı bağlanınca yayın düzenlenebilir olur.",
            new Dictionary<string, object?>
            {
                ["sessionId"] = sessionId,
                ["unsentLabelCount"] = unsentLabelCount,
                ["machine"] = machine,
                ["ownerLastSeenAt"] = ownerLastSeenAt,
            },
            withCurrent: false);

    /// <summary>
    /// 409 <c>owner-active</c> (<c>force-end</c>, §4.6, sahip kararı Y7): canlı yayının sahibi
    /// <c>SalesSync:ForceEndSilenceMinutes</c> içinde sinyal verdi — yayın başka bilgisayardan bitirilemez. Sahibi
    /// olmayan (eski sürümde açılmış) yayında sessizlik ölçülemez; ret <paramref name="lastSeenAt"/> boş olarak döner.
    /// </summary>
    /// <param name="machine">Yayının sahibi bilgisayarın adı; bilinmiyorsa null.</param>
    /// <param name="lastSeenAt">Sahip kopyanın son kalp atışı (<c>WpfReplicas.LastSeenAt</c>); bilinmiyorsa null.</param>
    public static SalesCommandRejection OwnerActive(Guid sessionId, string? machine, DateTimeOffset? lastSeenAt) =>
        new(StatusCodes.Status409Conflict, CodeOwnerActive,
            "Yayın bilgisayarı hâlâ sinyal veriyor; yayın buradan bitirilemez.",
            new Dictionary<string, object?>
            {
                ["sessionId"] = sessionId,
                ["machine"] = machine,
                ["lastSeenAt"] = lastSeenAt,
            },
            withCurrent: false);

    /// <summary>400 <c>unknown-order</c>: komutun siparişi bu lisansta yok. Akıştan inen ya da bu bilgisayarın
    /// gönderdiği satır her zaman sunucudadır; yoksa istemci hatasıdır.</summary>
    public static SalesCommandRejection UnknownOrders(IReadOnlyList<Guid> orderIds) =>
        new(StatusCodes.Status400BadRequest, CodeUnknownOrder, "Komutun siparişlerinden bazıları bu lisansta yok.",
            new Dictionary<string, object?> { ["orderIds"] = orderIds },
            withCurrent: false);

    /// <summary>
    /// 409 <c>plan-stale</c> (§4.6 <c>set-code-price</c>, §10.1-4): sunucunun kurduğu plan (düzeltilebilir satırlar ve
    /// sürümleri) istemcinin gördüğü plandan (<c>expected</c>) farklı — bir satır eklendi, çıktı ya da sürümü ilerledi.
    /// Bu türde <c>expected</c> planın kendisidir; her uyuşmazlık plan-stale'dir. Yanıt güncel planı (<c>plan</c>) ve
    /// planın, istemcinin beklediği ve seçtiği satırların güncel hâlini (<c>current</c>) taşır. Fiyatta sessiz yeniden
    /// deneme yoktur: istemci planı yeniden gösterir (§5.3).
    /// </summary>
    /// <param name="plan">Sunucunun güncel planı, sipariş Id'sine göre sıralı.</param>
    /// <param name="currentOrderIds">Taze hâli dönecek siparişler.</param>
    public static SalesCommandRejection PlanStale(
        IReadOnlyList<SalesCommandExpected> plan, IReadOnlyList<Guid> currentOrderIds) =>
        new(StatusCodes.Status409Conflict, CodePlanStale,
            "Bu arada başka bir bilgisayarda değişti; plan yenilendi.",
            new Dictionary<string, object?> { ["plan"] = plan },
            withCurrent: true,
            currentOrderIds);

    /// <summary>400 <c>unknown-session</c>: komutun yayını bu lisansta yok (istemci hatası).</summary>
    public static SalesCommandRejection UnknownSession(Guid sessionId) =>
        new(StatusCodes.Status400BadRequest, CodeUnknownSession, "Komutun yayını bu lisansta yok.",
            new Dictionary<string, object?> { ["sessionId"] = sessionId },
            withCurrent: false);

    /// <summary>
    /// 409 <c>content-conflict</c> (<c>add-backup</c>, §4.6): eklenecek siparişin Id'si sunucuda zaten var — bu lisansta
    /// başka bir istekle ya da başka bir lisansta (Orders'ın birincil anahtarı yalnız Id). Aynı komutun yeniden
    /// gönderimi buraya gelmez, kayıtlı sonucu alır (yeniden oynatma). İstemci hatasıdır, yeniden denenmez (§5.3). Ret
    /// satırı taşımaz: Id başka lisansın olabilir.
    /// </summary>
    public static SalesCommandRejection ContentConflict(Guid orderId) =>
        new(StatusCodes.Status409Conflict, CodeContentConflict, "Bu sipariş Id'si sunucuda zaten kullanılıyor.",
            new Dictionary<string, object?> { ["orderId"] = orderId },
            withCurrent: false);

    /// <summary>
    /// 409 <c>product-unavailable</c> (<c>add-sale</c>, plan 2026-12-18 D06): satılan ürünlerden biri bu lisansta yok,
    /// arşivli, ya da satırın varyantı pasif, başka ürünün ya da eksenli üründe eksik. Katalog ürün kilidi altında okunur;
    /// tek uygun olmayan satır bütün satışı reddeder, hiçbir şey (günün oturumu dahil) yazılmaz. Ret satılamayan ürünleri
    /// (<c>productIds</c>) taşır; istemci seçimi yenileyip yeni istekle dener.
    /// </summary>
    public static SalesCommandRejection ProductUnavailable(IReadOnlyList<Guid> productIds) =>
        new(StatusCodes.Status409Conflict, CodeProductUnavailable,
            "Seçilen ürünlerden bazıları artık satılamıyor; ürün listesini yenileyip tekrar deneyin.",
            new Dictionary<string, object?> { ["productIds"] = productIds },
            withCurrent: false);

    /// <summary>
    /// 409 <c>mode-off</c> (<c>add-sale</c>, F1): girişin kapısından sonra, işlemin içinde kilitle yeniden okunan mod Off —
    /// <c>sales-sync disable</c> bu arada commit etti. Girişin kendi retiyle aynı kod ve metin
    /// (<see cref="SalesCommandService.CodeModeOff"/>); hiçbir şey yazılmaz.
    /// </summary>
    public static SalesCommandRejection ModeOff() =>
        new(StatusCodes.Status409Conflict, SalesCommandService.CodeModeOff, SalesCommandService.ModeOffDetail,
            new Dictionary<string, object?>(),
            withCurrent: false);

    /// <summary>
    /// 409 <c>customer-unavailable</c> (<c>add-sale</c>, plan 2026-12-18 D06): müşterinin bu lisansta satılabilir bir asıl
    /// kaydı yok — projeksiyonu hiç gelmemiş, başka lisansın, ya da asıl kaydı KVKK ile silinmiş. Hiçbir şey yazılmaz.
    /// </summary>
    public static SalesCommandRejection CustomerUnavailable() =>
        new(StatusCodes.Status409Conflict, CodeCustomerUnavailable,
            "Müşteri kaydı bulunamadı ya da silinmiş.",
            new Dictionary<string, object?>(),
            withCurrent: false);

    /// <summary>
    /// 409 <c>off-broadcast-price</c> (<c>set-code-price</c>, plan 2026-12-18 D09): komutun yayını ya da plan adaylarından
    /// birinin oturumu yayın dışı satış oturumudur (<c>OffBroadcastDay</c> dolu). O oturumda "bir kodun tek fiyatı" (DM5)
    /// yoktur: her satış ayrı anlaşmadır, fiyat satır başınadır; düzeltme iptal edip yeniden eklemektir. Kalıcıdır,
    /// yeniden denenmez; hiçbir şey yazılmaz (yayın oturumundaki plan satırları da). Ret adaylardaki yayın dışı
    /// siparişleri (<c>orderIds</c>, Id'ye göre sıralı) taşır.
    /// </summary>
    public static SalesCommandRejection OffBroadcastPrice(IReadOnlyList<Guid> orderIds) =>
        new(StatusCodes.Status409Conflict, CodeOffBroadcastPrice,
            "Yayın dışı satışın fiyatı satır başına. İptal edip yeniden ekleyin.",
            new Dictionary<string, object?> { ["orderIds"] = orderIds },
            withCurrent: false);

    /// <summary>
    /// 409 <c>selection-changed</c> (<c>cancel-unshipped</c>, plan 2026-12-18 D11, tasarım §6 "Toplu iptalin sunucu
    /// yolu"): müşterinin kargo kilidi altında yeniden okunan seçimden en az bir satır artık iptal edilebilir değil
    /// (<see cref="UnshippedCancellation.IsEligible"/>: bu arada kargoya çıktı, iptal edildi, ya da kişinin değil). Seçimin
    /// tamamı reddedilir, hiçbir şey yazılmaz. Ret uymayan satırları (<c>orderIds</c>, Id'ye göre sıralı) ve seçimin güncel
    /// hâlini (<c>current</c>) taşır; istemci listeyi yenileyip yeniden seçer.
    /// </summary>
    public static SalesCommandRejection SelectionChanged(IReadOnlyList<Guid> orderIds) =>
        new(StatusCodes.Status409Conflict, CodeSelectionChanged,
            "Seçilen satırlardan bazıları bu arada kargoya çıktı ya da değişti; listeyi yenileyip yeniden seçin.",
            new Dictionary<string, object?> { ["orderIds"] = orderIds },
            withCurrent: true);

    /// <summary>
    /// 409 <c>order-returned</c> (<c>cancel</c>, <c>uncancel</c>; iade planı 2026-12-16 G19): siparişin fiziksel dönüşü
    /// "İade geldi" ekranında işlendi, para ve stok etkisi paket kaydında sabitlendi. İade satışı iptal etmez, iptali de
    /// geri almaz; iptal ya da geri alma artık müşterinin borcunu değiştirirdi. Kalıcıdır, yeniden denenmez; hiçbir şey
    /// yazılmaz. Ret iadeli siparişleri (<c>orderIds</c>, Id'ye göre sıralı) ve komutun siparişlerinin güncel hâlini
    /// (<c>current</c>) taşır.
    /// </summary>
    public static SalesCommandRejection OrderReturned(IReadOnlyList<Guid> orderIds) =>
        new(StatusCodes.Status409Conflict, CodeOrderReturned,
            "Bu sipariş İade geldi ekranında işlendi; iptali artık değiştirilemez.",
            new Dictionary<string, object?> { ["orderIds"] = orderIds },
            withCurrent: true);

    /// <summary>
    /// 409 <c>shipment-shipped</c> (K6): kargoya verilmiş dosyaya bağlı siparişin fiyatı değişmez — dosyanın tutarı
    /// kargoya verildiği anda donmuştur. Ret güncel satırı taşır.
    /// </summary>
    public static SalesCommandRejection ShipmentShipped(Guid orderId, Guid shipmentId) =>
        new(StatusCodes.Status409Conflict, CodeShipmentShipped,
            "Sipariş kargoya verilmiş bir dosyada; fiyatı değişmez.",
            new Dictionary<string, object?> { ["orderId"] = orderId, ["shipmentId"] = shipmentId },
            withCurrent: true);
}
