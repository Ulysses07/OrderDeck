using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.Shared.Sales;

namespace OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

/// <summary>
/// <c>payment-requests</c> uçlarının ortak sınırları, kapsam ve tutar kuralları ve telde kullanılan hata kodları (spec
/// 2026-10-13 §4.7, §6.4). <c>begin</c>, <c>finish</c>, liste ve <c>backfill</c> aynı doğrulamayı kullanır: bir ucun kabul
/// ettiği üye, sipariş ya da tutar öbüründe de aynı anlamı taşır.
/// </summary>
public static class PaymentRequestRules
{
    /// <summary>Bir isteğin en çok üye sayısı.</summary>
    public const int MaxMembers = 100;

    /// <summary>Bir isteğin en çok sipariş sayısı; küme eşitliği isteyen komutların tavanıyla aynı (§4.6).</summary>
    public const int MaxOrders = SalesCommandService.MaxSetOrders;

    /// <summary>decimal(18,2)'ye sığan en büyük tutar.</summary>
    public const decimal MaxAmount = 9_999_999_999_999_999.99m;

    /// <summary>Bir geri doldurma partisinin en çok kayıt sayısı (risk 9: 100 istek/dk/IP bütçesi).</summary>
    public const int MaxBackfillBatch = 200;

    /// <summary>Listenin en çok kayıt sayısı: en yeni 200.</summary>
    public const int MaxListRecords = 200;

    /// <summary>
    /// <c>begin</c>'in ve geri doldurmanın müşteri satırı kilidini (<see cref="SalesCommandLock.CustomerResource"/>, paylaşımlı)
    /// bekleme süresi (yazım düzeltmesi spec'i 2026-12-22 §10): kısa. Yalnız aynı satırları özel tutan yazım düzeltmesini bekler;
    /// dolarsa yolun bugünkü meşgul yanıtı (409 <c>in-progress-elsewhere</c>, makine adı yok) döner. <c>begin</c>'de masaüstü
    /// kendiliğinden yinelemez: mesaj gönderilmez, operatör ödeme isteğinin başka yerde sürdüğünü söyleyen uyarıyı görür (asıl
    /// neden bir yazım düzeltmesi olsa da) ve yeniden dener; geri doldurmada parti kuyrukta kalır, masaüstü sonraki gönderim
    /// turunda kendiliğinden yineler.
    /// </summary>
    public static readonly TimeSpan CustomerLockTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Kilit altında kurulan kişinin kilitlenmemiş bir asıl kayda varması (arada bir birleştirme) üzerine denemenin en çok
    /// sayısı: deneme geri alınır, küme genişletilir ve bir kez daha denenir (müşteri senkronu itişinin deseni). Kilitler her
    /// denemede baştan ve sıralı alınır.
    /// </summary>
    public const int MaxCustomerLockAttempts = 2;

    public const string CumulativeScope = "cumulative";
    public const string SessionScopePrefix = "session:";
    public const string LegacyScope = "legacy";
    public const string LegacyScopePrefix = "legacy:";

    public const string CodeInvalidEnvelope = "invalid-envelope";
    public const string CodeInvalidBatch = "invalid-batch";
    public const string CodeInvalidRecord = "invalid-record";
    public const string CodeInvalidOutcome = "invalid-outcome";
    public const string CodeInvalidState = "invalid-state";
    public const string CodeInvalidAt = "invalid-at";
    public const string CodeRecordNotFound = "record-not-found";
    public const string CodeInvalidMembers = "invalid-members";
    public const string CodeInvalidScope = "invalid-scope";
    public const string CodeInvalidOrders = "invalid-orders";
    public const string CodeInvalidAmount = "invalid-amount";
    public const string CodeInvalidShipping = "invalid-shipping";
    public const string CodeInvalidConfirmedPriors = "invalid-confirmed-priors";
    public const string CodeInvalidPriorsDigest = "invalid-priors-digest";
    public const string CodeModeOff = "mode-off";
    public const string CodeClientUpdateRequired = "client-update-required";
    public const string CodeContentConflict = "content-conflict";
    public const string CodeMembersStale = "members-stale";
    public const string CodeInProgressElsewhere = "in-progress-elsewhere";
    public const string CodeAlreadyRequested = "already-requested";
    public const string CodeStaleTotal = "stale-total";
    public const string CodeSettingsStale = "settings-stale";

    /// <summary>Kira kapsamı (§6.3): <c>cumulative</c> ya da <c>session:</c> + yayının "N" hex Id'si (WPF'in
    /// yazımı).</summary>
    public static bool IsLeaseScope(string? scopeKey) =>
        scopeKey is not null
        && scopeKey.Length <= PaymentRequestRecord.ScopeKeyMaxLength
        && (string.Equals(scopeKey, CumulativeScope, StringComparison.Ordinal)
            || (scopeKey.StartsWith(SessionScopePrefix, StringComparison.Ordinal)
                && Guid.TryParseExact(scopeKey.AsSpan(SessionScopePrefix.Length), "N", out _)));

    /// <summary>
    /// Kayıt kapsamı (geri doldurma ve liste): kira kapsamı (<see cref="IsLeaseScope"/>) ya da yerel <c>PaymentJob</c>'un
    /// miras kapsamı — <c>legacy</c> ya da <c>legacy:{anahtar}</c> (<c>PaymentJob.IsLegacyScope</c>; anahtar boş olamaz).
    /// Miras biçimi yalnız asıl kapsamı bilinmeyen iş içindir; asıl kapsamı bilinen miras iş kira kapsamıyla gelir
    /// (<see cref="PaymentRequestBackfillItem"/>). Ordinal, en çok <see cref="PaymentRequestRecord.ScopeKeyMaxLength"/>
    /// karakter.
    /// </summary>
    public static bool IsRecordScope(string? scopeKey) =>
        IsLeaseScope(scopeKey)
        || (scopeKey is not null
            && scopeKey.Length <= PaymentRequestRecord.ScopeKeyMaxLength
            && (string.Equals(scopeKey, LegacyScope, StringComparison.Ordinal)
                || (scopeKey.StartsWith(LegacyScopePrefix, StringComparison.Ordinal)
                    && scopeKey.Length > LegacyScopePrefix.Length)));

    /// <summary><c>session:{"N" hex}</c> kapsamının yayını; başka kapsam için null. Kapsam doğrulanmış olmalı.</summary>
    public static Guid? SessionOf(string scopeKey) =>
        scopeKey.StartsWith(SessionScopePrefix, StringComparison.Ordinal)
            ? Guid.ParseExact(scopeKey.AsSpan(SessionScopePrefix.Length), "N")
            : null;

    /// <summary>Üye Id'si: boş ya da yalnız boşluk değil, en çok
    /// <see cref="PaymentRequestRecord.WpfCustomerIdMaxLength"/> karakter. GUID'li ("N" hex) ya da GUID'siz ham yerel
    /// Id olabilir.</summary>
    public static bool IsMemberId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= PaymentRequestRecord.WpfCustomerIdMaxLength;

    /// <summary>
    /// Süresi dolmuş canlı kira (§6.4-c, "Teslim kaydı olmadan dolan kira"): <c>Sending</c> ve <c>LeaseUntil ≤ şimdi</c>
    /// (sunucu saati). Satırı yazılmamış olsa da okuyucuya <c>unconfirmed</c> görünür: liste ucu ve <c>begin</c>'in
    /// yeniden oynatması aynı kuralı kullanır, yazımı <c>begin</c>'in c adımı yapar.
    /// </summary>
    public static bool IsExpiredLease(PaymentRequestState state, DateTimeOffset? leaseUntil, DateTimeOffset now) =>
        state == PaymentRequestState.Sending && (leaseUntil is null || leaseUntil <= now);

    /// <summary>
    /// Kaydın okuyucuya görünen (etkin) hâli ve kapanış anı (§6.4 "Teslim kaydı olmadan dolan kira"; banka havalesi spec'i
    /// 2026-10-10 §2.1 "etkin hâl"): süresi dolmuş <c>Sending</c> kira (<see cref="IsExpiredLease"/>) satırı yazılmadan
    /// <c>Unconfirmed</c>'dır, kapanış anı kiranın dolduğu an (yoksa başlangıç); başka her kayıt olduğu gibi. Liste ucu ve
    /// beklenti okuyucusu (banka havalesi S3a) aynı kuralı buradan çağırır.
    /// </summary>
    public static (PaymentRequestState State, DateTimeOffset? FinishedAt) EffectiveState(
        PaymentRequestState state,
        DateTimeOffset? leaseUntil,
        DateTimeOffset startedAt,
        DateTimeOffset? finishedAt,
        DateTimeOffset now) =>
        IsExpiredLease(state, leaseUntil, now)
            ? (PaymentRequestState.Unconfirmed, leaseUntil ?? startedAt)
            : (state, finishedAt);

    /// <summary>
    /// Kişinin siparişi mi (§6.4-f): müşterisi kişinin üyesi (<see cref="IsMemberCustomer"/>) ve sipariş toplama giriyor
    /// (<see cref="Contributes"/>). <c>begin</c>'in sunucu toplamı (f), beklenti okuyucusu (banka havalesi S3a) ve kargo
    /// adımının donmuş kümesi (<c>PaymentShipmentSteps</c>; S3b'de bağlandı, S3d'nin doğumu da onu yazdı) "kişinin
    /// siparişi"ni aynı kuralla sayar; biri ayrışsaydı <c>begin</c>'in doğruladığı küme okumada başka görünürdü.
    /// </summary>
    /// <param name="canonicalCustomerId">Siparişin <c>CustomerId</c>'si asıl kayda çözülmüş
    /// (<c>CustomerIdResolver.CanonicalHexOfAsync</c>): kopyanın Id'siyle saklanmış sipariş de sayılır.</param>
    /// <param name="guidMembers">Kişinin GUID'li üyeleri (asıl kayıtlar).</param>
    /// <param name="rawMembers">Kişinin GUID'siz üyeleri, ordinal.</param>
    /// <param name="order">Sipariş.</param>
    public static bool IsPersonOrder(
        string canonicalCustomerId, IReadOnlySet<Guid> guidMembers, IReadOnlySet<string> rawMembers, Order order) =>
        IsMemberCustomer(canonicalCustomerId, guidMembers, rawMembers) && Contributes(order);

    /// <summary>
    /// <see cref="IsPersonOrder"/>'ın üyelik yarısı: GUID'li müşteri asıl kaydın Id'siyle GUID'li üyelerle, GUID'siz müşteri
    /// ham Id'siyle ORDINAL eşleşir (sunucu GUID olmayan değeri aynen saklıyor; SQL'in harf duyarsız getirdiği aday bellekte
    /// yeniden denetlenir).
    /// </summary>
    public static bool IsMemberCustomer(
        string canonicalCustomerId, IReadOnlySet<Guid> guidMembers, IReadOnlySet<string> rawMembers) =>
        PaymentPersonKey.TryParseGuid(canonicalCustomerId, out var id)
            ? guidMembers.Contains(id)
            : rawMembers.Contains(canonicalCustomerId);

    /// <summary>
    /// <see cref="IsPersonOrder"/>'ın katkı yarısı: sipariş hâlâ toplama giriyor (<see cref="LabelRules.Contribution"/>:
    /// basılmış, iptal edilmemiş, geçici yedek değil); kişiden bağımsız (banka havalesi S3a planı Karar 8d).
    /// </summary>
    public static bool Contributes(Order order) => LabelRules.Contribution(order.ToLabelFacts()).Count == 1;

    /// <summary>Tutar: 0 ya da daha büyük, en çok iki ondalıklı, decimal(18,2)'ye sığar.</summary>
    public static bool IsMoney(decimal? value) =>
        value is { } v && v >= 0 && v <= MaxAmount && decimal.Round(v, 2) == v;
}
