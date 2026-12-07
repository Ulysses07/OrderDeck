using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Onaylanan ödemenin kargo adımlarının yazıcı yardımcısı (banka havalesi spec'i 2026-10-10 §4.6.1-1/2, §4.6.3; S3b planı Karar 25):
/// "Evet"in tek SaveChanges'i ödemeyle birlikte ödeme × müşteri satırı başına bir <c>Waiting</c> adım ve donmuş siparişlerini yazar,
/// bağı commit'ten sonra koşucu kurar (S3d). Kaydetmez: izleyiciye ekler, karar servisinin iskeleti kaydeder.
/// <para><b>Donmuş küme sunucudan gelir (§4.6.1-2).</b> Seçilen kayıtlardan yalnız kira (<c>Lease</c>), <c>session:</c> kapsamlı ve
/// etkin hâli <c>Delivered</c> ya da <c>Unconfirmed</c> olanların güncel kümesi: istekteki siparişlerden (<c>RecordOrders</c>) kişide
/// kalan ve toplama giren (<see cref="PaymentRequestRules.IsPersonOrder"/>: basılmış, iptal edilmemiş, geçici yedek değil); §4.6.1-2'nin
/// iki kolunda da (değişmemiş ve kurala uyarak küçülmüş küme) donmuş küme kalan siparişlerdir. Kişi onaylanan asıl kaydın kişisidir
/// (beklenti okuyucusunun kuralı, <see cref="PaymentExpectationReader.ReadPersonAsync"/>; yalnız asıl kayıtlar). İstemci sipariş Id'si
/// göndermez; müşterinin öbür bağsız siparişleri kümeye girmez.</para>
/// <para><b>Müşteri satırı siparişin müşterisidir (§4.6.1-1).</b> <c>CustomerKey</c> siparişin müşterisinin asıl kaydı
/// (<see cref="CustomerIdResolver.CanonicalHexOfAsync"/>; GUID'li müşteri "N" hex, GUID'siz yerel müşteri ham): aynı kişinin IG ve TT
/// satırı iki adımdır, kopyanın Id'siyle saklanmış sipariş asıl kaydın adımına girer (ikinci adım doğurmaz). Satırın
/// <c>RecordId</c>'si siparişi içeren seçilenlerin en yenisi (istek anı, eşitlikte Id), <c>PriceAtApproval</c> onay anındaki fiyat.
/// Kümesiz onayda (istek seçilmedi, seçilen kayıt kirasız, <c>cumulative</c> ya da <c>legacy</c>, ya da kümeden sipariş kalmadı)
/// onaylanan müşteriye siparişsiz bir adım yazılır: iş kaybolmaz.</para>
/// <para><b>Neden yok.</b> Adım <c>Waiting</c>, <c>Reason</c> boş, <c>NextAttemptAt</c> onayın anı. Neden ve karar isteyen doğum
/// (<c>Shortage</c>, <c>OrderSetUnknown</c>, <c>OrdersChanged</c>, <c>RecipientPays</c>) S3d'dedir; nedensiz <c>Waiting</c> adım bekleyen
/// sayılmaz (<c>shippingPending</c>'e girmez, §4.6.3). Düz dekont onayı adım yazmaz (§1).</para>
/// <para><b>Geri alma (§4.6.5, §11.2; S3b planı Görev 12, Karar 13).</b> Onayın geri alınması ödemenin açık adımlarını aynı
/// SaveChanges'te <see cref="Revert"/> ile <c>Reverting</c> yapar; adımın kurduğu bağı commit'ten sonra koşucu çözer ya da kapsayan
/// adıma devreder, bağlanmamış adımı <c>Closed</c> yapar (S3d). Adım <c>Reverting</c>'te beklerken aynı ödeme ve müşteri satırına yeni
/// adım yazılabilir: tekil adım indeksi <c>Reverting</c> ve <c>Closed</c>'u süzer (geri alınan dekont yeniden onaylanabilir).</para>
/// </summary>
public static class PaymentShipmentSteps
{
    /// <summary>Kişi yalnız asıl kayıtlardan (GUID) oluşur: GUID'siz sipariş müşterisi kişide sayılmaz (okuyucunun kuralı).</summary>
    private static readonly IReadOnlySet<string> NoRawMembers = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Ödemenin <c>Waiting</c> adımlarını ve donmuş siparişlerini izleyiciye ekler (sınıf özeti; kaydetmez).
    /// </summary>
    /// <param name="db">Karar servisinin bağlamı.</param>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="paymentId">Onaylanan ödeme (banka satırı ya da dekont).</param>
    /// <param name="selectedRecords">Seçilen istek kayıtları (<c>paymentRequests</c>); okuyucunun listesinde oldukları çağıranda
    /// sınanmıştır.</param>
    /// <param name="approvedCanonical">Onaylanan asıl kayıt: kişinin kaynağı ve kümesiz onayda adımın müşterisi.</param>
    /// <param name="now">Onayın anı.</param>
    /// <param name="ct">İptal.</param>
    /// <returns>Eklenen adımlar, müşteri satırına göre (ordinal) sırayla.</returns>
    public static async Task<IReadOnlyList<PaymentShipmentStep>> AddWaitingAsync(LicenseDbContext db, Guid licenseId,
        Guid paymentId, IReadOnlyCollection<Guid> selectedRecords, Guid approvedCanonical, DateTimeOffset now, CancellationToken ct)
    {
        var frozen = await FrozenOrdersAsync(db, licenseId, selectedRecords, approvedCanonical, now, ct);
        var steps = frozen.Count == 0
            ? [NewStep(licenseId, paymentId, approvedCanonical.ToString("N"), [], now)]
            : frozen
                .GroupBy(o => o.CustomerKey, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => NewStep(licenseId, paymentId, g.Key, g.ToList(), now))
                .ToList();
        db.PaymentShipmentSteps.AddRange(steps);
        return steps;
    }

    /// <summary>
    /// Geri alınan ödemenin adımlarını <c>Reverting</c> yapar (sınıf özeti, "Geri alma"; kaydetmez): adım izlenen olmalıdır; jeton
    /// (<see cref="PaymentShipmentStep.Version"/>) +1 (koşucunun ya da kararın eşzamanlı yazısı kayıtta düşer), hâl anı ve sıradaki
    /// deneme geri almanın anı, deneme sayısı 0 (koşucu hemen alır). Verilmiş karara ve donmuş siparişlere (bağ alanları dahil)
    /// dokunulmaz: kargo bağı ve kararın etkisi koşucuda (S3d). Neden (<see cref="PaymentShipmentStep.Reason"/>) S3b'de değişmez;
    /// geri almadaki neden kuralı S3d'de.
    /// </summary>
    /// <param name="steps">Ödemenin açık (geri alınmakta ya da kapanmış olmayan), izlenen adımları.</param>
    /// <param name="now">Geri almanın anı.</param>
    /// <exception cref="ArgumentException">Adımlardan biri zaten <c>Reverting</c> ya da <c>Closed</c>: hâl anını ezmek denetim izini
    /// bozardı; hiçbir adım değiştirilmez.</exception>
    public static void Revert(IEnumerable<PaymentShipmentStep> steps, DateTimeOffset now)
    {
        var open = steps.ToList();
        if (open.Any(s => s.State is PaymentShipmentStepState.Reverting or PaymentShipmentStepState.Closed))
            throw new ArgumentException("Geri alınmakta olan ya da kapanmış adım yeniden geri alınmaz.", nameof(steps));
        foreach (var step in open)
        {
            step.State = PaymentShipmentStepState.Reverting;
            step.Version++;
            step.StateChangedAt = now;
            step.NextAttemptAt = now;
            step.Attempts = 0;
        }
    }

    /// <summary>Donmuş küme (sınıf özeti, "Donmuş küme sunucudan gelir"): seçilen kira kayıtlarının kişide kalan, toplama giren
    /// siparişleri, müşteri satırları ve satır kayıtlarıyla. İzlemesiz okur.</summary>
    private static async Task<List<FrozenOrder>> FrozenOrdersAsync(LicenseDbContext db, Guid licenseId,
        IReadOnlyCollection<Guid> selectedRecords, Guid approvedCanonical, DateTimeOffset now, CancellationToken ct)
    {
        var ids = selectedRecords.Distinct().ToList();
        if (ids.Count == 0) return [];

        var records = (await db.PaymentRequestRecords.AsNoTracking()
                .Where(r => r.LicenseId == licenseId && ids.Contains(r.Id) && r.Kind == PaymentRequestKind.Lease)
                .Select(r => new { r.Id, r.ScopeKey, r.State, r.LeaseUntil, r.StartedAt, r.FinishedAt })
                .ToListAsync(ct))
            .Where(r => PaymentRequestRules.SessionOf(r.ScopeKey) is not null
                        && PaymentRequestRules.EffectiveState(r.State, r.LeaseUntil, r.StartedAt, r.FinishedAt, now).State
                            is PaymentRequestState.Delivered or PaymentRequestState.Unconfirmed)
            .ToList();
        if (records.Count == 0) return [];

        // Siparişi içeren seçilenlerin en yenisi: istek anı, eşitlikte Id ("en yeni" okuyucunun kuralıyla).
        var rank = records
            .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id)
            .Select((r, i) => (r.Id, Rank: i))
            .ToDictionary(x => x.Id, x => x.Rank);
        var recordIds = rank.Keys.ToList();
        var newestContaining = (await db.PaymentRequestRecordOrders.AsNoTracking()
                .Where(o => recordIds.Contains(o.RecordId))
                .Select(o => new { o.RecordId, o.OrderId })
                .ToListAsync(ct))
            .GroupBy(o => o.OrderId)
            .ToDictionary(g => g.Key, g => g.MinBy(o => rank[o.RecordId])!.RecordId);
        if (newestContaining.Count == 0) return [];

        var orderIds = newestContaining.Keys.ToList();
        var orders = await db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.Id))
            .ToListAsync(ct);
        var person = await PaymentExpectationReader.ReadPersonAsync(db, licenseId, approvedCanonical, ct);
        // Siparişin müşterisi asıl kayda tek çözümle: kopyanın Id'siyle saklanmış olabilir.
        var canonical = await new CustomerIdResolver(db).CanonicalHexOfAsync(licenseId, orders.Select(o => o.CustomerId), ct);
        return orders
            .Where(o => PaymentRequestRules.IsPersonOrder(canonical[o.CustomerId], person.Members, NoRawMembers, o))
            .Select(o => new FrozenOrder(o.Id, CustomerKeyOf(canonical[o.CustomerId]), newestContaining[o.Id], o.Price))
            .ToList();
    }

    /// <summary>Müşteri satırının anahtarı: GUID'li asıl kayıt "N" hex (küçük harf; BIN2 karşılaştırma harf duyarlı, aynı kaydın iki
    /// yazımı iki adım doğurmasın), GUID'siz yerel müşteri ham.</summary>
    private static string CustomerKeyOf(string canonicalHex) =>
        PaymentPersonKey.TryParseGuid(canonicalHex, out var id) ? id.ToString("N") : canonicalHex;

    private static PaymentShipmentStep NewStep(Guid licenseId, Guid paymentId, string customerKey,
        IReadOnlyList<FrozenOrder> orders, DateTimeOffset now)
    {
        var step = new PaymentShipmentStep
        {
            Id = Guid.NewGuid(),
            PaymentId = paymentId,
            LicenseId = licenseId,
            CustomerKey = customerKey,
            State = PaymentShipmentStepState.Waiting,
            Reason = null,
            Attempts = 0,
            NextAttemptAt = now,
            CreatedAt = now,
            StateChangedAt = now,
        };
        step.Orders = orders
            .OrderBy(o => o.OrderId)
            .Select(o => new PaymentShipmentStepOrder
            {
                StepId = step.Id, OrderId = o.OrderId, LicenseId = licenseId, RecordId = o.RecordId, PriceAtApproval = o.Price,
            })
            .ToList();
        return step;
    }

    /// <summary>Donmuş kümenin bir siparişi: müşteri satırı, onu içeren seçilenlerin en yenisi ve onay anındaki fiyat.</summary>
    private sealed record FrozenOrder(Guid OrderId, string CustomerKey, Guid RecordId, decimal Price);
}
