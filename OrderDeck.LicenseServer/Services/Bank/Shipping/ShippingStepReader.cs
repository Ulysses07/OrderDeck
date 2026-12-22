using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// Bekleyen kargo adımlarının listesi (banka havalesi spec'i 2026-10-10 §6 <c>shipping-steps?state=pending</c>, §4.6.3, §2.7; S3d
/// planı Görev 10, Karar 22): B-W1'in "Kargo kararı bekleyenler" kartı ve çekmeceleri okur, panel yalnız okur. Salt okunur: izlemesiz
/// okur, yazmaz, okuma denetimi yazmaz (hareket metni ve IBAN dönmez; S3a Karar 18 emsali).
///
/// <para><b>Küme.</b> Lisansın bekleyen adımları: sayaç ve kartla tek ifade (<see cref="PaymentShipmentStepRules.Pending"/>:
/// <c>NeedsDecision</c>, <c>BoundNeedsDecision</c>, <c>Waiting</c>/<c>Reverting</c> + <c>ModeOff</c>/<c>RetryExhausted</c>);
/// <c>StateChangedAt</c> sırasıyla (eşitlikte Id), en çok <see cref="MaxItems"/>, sayfasız. Soruların hâline bakılmaz: üç hâlde de
/// açıktır.</para>
///
/// <para><b>Öğe.</b> Hâl ve neden küçük harf, karar kebab (Karar 13'ün anlamıyla: saklı ya da uygulanmış, olduğu gibi). Müşteri adımın
/// müşteri satırının asıl kaydıdır, Onaylananlar'ın kuralıyla (<see cref="BankTransferReader.CustomerRefsAsync(LicenseDbContext, Guid, IEnumerable{Guid}, CancellationToken)"/>:
/// Id, tanıtıcı (gösterilen handle), platform; silinmişte tanıtıcı boş; GUID'siz yerel müşteride yalnız Id). Ad ve mesaj metni ayrı
/// alan olarak dönmez. Tutar
/// ödemeninkidir. Sipariş sayısı adımın <c>Excluded</c> olmayan satırları.</para>
///
/// <para><b>Dosya</b> adımın dosyasının tek kuralıdır (<see cref="PaymentShipmentSteps.StepFilesAsync"/>: koşucu, 5 dakikalık iş ve
/// <see cref="ShortageTracker"/> aynısını okur): kurduğu bağların dosyaları (<c>SetBy</c> eşitliği), yoksa kümesinin bugünkü dosyaları
/// (kalan ödemesinde "kümesinin başka adımca bağlandığı" dosya), yoksa satırların kayıtlı bağı; birden çoksa koşucunun seçimi: açık
/// (<c>Pending</c>/<c>Held</c>) olanların en yenisi (<see cref="SalesCommandScope.NewestFirst"/>), açık yoksa en yenisi
/// (<see cref="PaymentShipmentSteps.StepFile"/>). <c>decide</c>'ın dosya yolu aynı dosyayı okur (Karar 22: masaüstünün gönderdiği
/// <c>shipmentVersion</c> bu dosyanınki). <c>ProposedShipmentId</c> okunmaz (yalnız son önerilen Id'nin izidir). Dosyası bilinmeyen
/// adımda boş.</para>
///
/// <para><b>Kartın girdileri (Karar 22).</b> <c>live</c>: adımın <c>Excluded</c> olmayan bir siparişi tek süzgeçte
/// (<see cref="ShippingOrderFilter.Classify"/>, beklenen küme adımın müşteri satırı) devredilmemiş yayında (karar saklanır).
/// <c>selectable</c>: <see cref="PaymentShipmentStepRules.IsSelective"/>. <c>allowedDecisions</c>: karar bekleyen hâlde
/// <see cref="PaymentShipmentStepRules.AllowedDecisions"/> (boş olmayan seçimle; boş seçimin tek kararını kart uygular), <c>Waiting</c>
/// ve <c>Reverting</c>'te boş (<c>decide</c> 409 <c>stale</c>). <c>pool</c>: gösterilen havuz, istemcinin kapsamıyla
/// (<see cref="PersonThresholdPool.ShowsPerson"/>; birleşik müşteri spec'i 2026-12-21 §7.1): kişi kapsamında (anahtar açık,
/// masaüstü 0.9.16+) eşik sorusunun kişi havuzu (<see cref="PersonThresholdPool.SumAsync"/>: satırın ve kişinin eylem üyelerinin açık
/// dosyaları), satır kapsamında (eski ya da sürümsüz istemci, panel, kapalı anahtar) müşteri satırının (asıl kaydın) açık dosyalarının
/// tutarı; ikisinde de adımın açık dosyası dahil, kilitsiz. <c>debt</c>: seçimin okuma anındaki güncel borcu (Karar
/// 5'in hesabı): onayda seçilen kayıtlar (ödemenin en yeni <c>Confirmed</c> olayı; Karar 1) adımın kişisinin okumasında birimlerine
/// <see cref="ShortageTracker"/>'ın kuralıyla bağlanır (<see cref="ShortageTracker.UnitMapAsync"/>, <see cref="ShortageTracker.UnitsOf"/>):
/// okumadaki kayıt kendi birimiyle; okumada olmayan kayıt (aynı kapsamın daha yeni isteği onu "en yeni"den düşürdü, kayıt vazgeçildi)
/// kişinin kaydıysa ve kapsamı okumanın bir kişi×kapsam birimiyse o birimle, temsilcisi kapsamın en yeni satırı. Borç birimlerin
/// kalanlarıyla <see cref="PaymentExpectationMath.CurrentDebt"/>; kalan ödemenin kendi tahsisi düşülmüş hâlidir (500 + 80'e 500 ⇒ 80;
/// aynı kapsamdan yeniden istenince de 80). Liste ile <c>Shortage</c> izleyicisi aynı birimi ve aynı kalanı okur: izleyici soruyu
/// açık tutarken liste borcu bilinmiyor demez. Kişi başına bir okuma ve bir birim haritası (bindirmesiz: kaydedilmemiş değişiklik yok).
/// Seçimli nedende, boş seçimde, GUID'siz yerel müşteride (kişi yok), hiçbir birime bağlanamayan seçili kayıtta (Karar 19'un okunmayan
/// birimi: okuyucunun 20 kapsam ve süre sınırının dışı; Birleştir/Ayır kapsamının okunmayan kaydı, başka kişinin kaydı),
/// <c>session:</c> olmayan birimde (<c>cumulative</c>/<c>legacy</c>) ve kalanı bilinmeyen birimde boş: borç bilinmiyor. Görev 9'un
/// <c>BoundNeedsDecision(RecipientPays)</c>'i doğumdaki <c>RecipientPays</c>'in kuralıyla aynıdır.</para>
/// </summary>
public sealed class ShippingStepReader(LicenseDbContext db, CustomerIdResolver customerIds, PaymentExpectationReader expectations,
    PersonThresholdPool thresholdPool)
{
    /// <summary>Listenin tek durumu (<c>?state=pending</c>).</summary>
    public const string PendingState = "pending";

    /// <summary>Listenin en çok öğe sayısı (sayfasız).</summary>
    public const int MaxItems = 200;

    /// <summary>Bekleyen adımların listesi (sınıf özeti).</summary>
    /// <param name="licenseId">Banka lisansı.</param>
    /// <param name="now">Okuma anı: beklenti okumasının etkin hâli ve süresi buna göre.</param>
    /// <param name="ct">İptal.</param>
    /// <param name="userAgent">İstemcinin <c>User-Agent</c>'ı: <c>pool</c>'un kapsamı (<see cref="PersonThresholdPool.ShowsPerson"/>);
    /// null ya da boş: satır kapsamı.</param>
    public async Task<ShippingStepListDto> ListAsync(Guid licenseId, DateTimeOffset now, CancellationToken ct, string? userAgent = null)
    {
        var steps = await db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.LicenseId == licenseId)
            .Where(PaymentShipmentStepRules.Pending)
            .OrderBy(s => s.StateChangedAt).ThenBy(s => s.Id)
            .Take(MaxItems)
            .Select(s => new Head(s.Id, s.Version, s.State, s.Reason, s.Decision, s.PaymentId, s.Payment.Amount, s.CustomerKey,
                s.StateChangedAt))
            .ToListAsync(ct);
        if (steps.Count == 0) return new ShippingStepListDto([]);

        var stepIds = steps.Select(s => s.Id).ToList();
        var rows = (await db.PaymentShipmentStepOrders.AsNoTracking()
                .Where(o => stepIds.Contains(o.StepId) && !o.Excluded)
                .Select(o => new { o.StepId, o.OrderId })
                .ToListAsync(ct))
            .ToLookup(r => r.StepId, r => r.OrderId);
        var orderIds = rows.SelectMany(g => g).Distinct().ToList();
        var orders = orderIds.Count == 0
            ? new Dictionary<Guid, Order>()
            : await db.Orders.AsNoTracking()
                .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.Id))
                .ToDictionaryAsync(o => o.Id, ct);
        var sessionIds = orders.Values.Select(o => o.SessionId).OfType<Guid>().Distinct().ToList();
        var sessions = sessionIds.Count == 0
            ? new Dictionary<Guid, StreamSession>()
            : await db.StreamSessions.AsNoTracking()
                .Where(s => s.LicenseId == licenseId && sessionIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);
        var canonical = await customerIds.CanonicalHexOfAsync(licenseId,
            steps.Select(s => s.CustomerKey).Concat(orders.Values.Select(o => o.CustomerId)), ct);
        var files = await FilesAsync(licenseId, stepIds, ct);
        var customers = await CustomersAsync(licenseId, steps.Select(s => canonical[s.CustomerKey]), ct);

        var pools = new Dictionary<string, IReadOnlyList<Shipment>>(StringComparer.Ordinal);
        // Gösterilen havuzun kapsamı istek başınadır (yalnız ayar ve UA): satır kapsamında kişi okuması hiç yapılmaz. Kişi kapsamında
        // üyelerin açık dosyaları müşteri başına bir kez okunur, her adım kendi satır dosyalarıyla bellekte toplanır.
        var person = thresholdPool.ShowsPerson(userAgent);
        var members = new Dictionary<string, IReadOnlyList<Shipment>>(StringComparer.Ordinal);
        var selections = new Dictionary<Guid, IReadOnlyList<Guid>>();
        var persons = new Dictionary<string, PersonUnits>(StringComparer.Ordinal);
        var items = new List<ShippingStepItemDto>(steps.Count);
        foreach (var step in steps)
        {
            var customer = canonical[step.CustomerKey];
            var file = files.GetValueOrDefault(step.Id);
            var selectable = PaymentShipmentStepRules.IsSelective(step.State, step.Reason);
            var stepRows = rows[step.Id].ToList();

            if (!pools.TryGetValue(customer, out var open)) pools[customer] = open = await OpenFilesAsync(licenseId, customer, ct);
            var rowFiles = file is not null && IsOpen(file) ? open.Append(file) : open;
            decimal pool;
            if (person)
            {
                if (!members.TryGetValue(customer, out var memberFiles))
                    members[customer] = memberFiles = await thresholdPool.MemberFilesAsync(licenseId, customer, ct);
                pool = PersonThresholdPool.Sum(rowFiles, memberFiles);
            }
            else pool = rowFiles.DistinctBy(s => s.Id).Sum(s => s.CumulativeAmount);
            var debt = selectable ? null : await DebtAsync(licenseId, step.PaymentId, customer, now, selections, persons, ct);
            var expected = new HashSet<string>(StringComparer.Ordinal) { KeyOf(customer) };
            var live = stepRows.Any(id => orders.TryGetValue(id, out var o)
                                          && ShippingOrderFilter.Classify(o,
                                              o.SessionId is { } session ? sessions.GetValueOrDefault(session) : null,
                                              canonical[o.CustomerId], expected) == ShippingOrderVerdict.Live);
            IReadOnlyList<string> allowed = step.State is PaymentShipmentStepState.NeedsDecision
                or PaymentShipmentStepState.BoundNeedsDecision
                ? PaymentShipmentStepRules.AllowedDecisions(step.Reason, emptySelection: false).Select(PaymentShipmentStepRules.Wire).ToList()
                : [];

            items.Add(new ShippingStepItemDto(step.Id, step.Version, Lower(step.State), step.Reason is { } reason ? Lower(reason) : null,
                step.Decision is { } decision ? PaymentShipmentStepRules.Wire(decision) : null, step.PaymentId, step.Amount,
                customers[customer],
                file is null ? null : new ShippingStepShipmentDto(file.Id, file.Version, Lower(file.Status), file.CumulativeAmount),
                stepRows.Count, live, selectable, allowed, debt, pool, step.StateChangedAt));
        }

        return new ShippingStepListDto(items);
    }

    /// <summary>
    /// Adımların dosyası (sınıf özeti, "Dosya"): tek kuralın dosyalarından açık olanların en yenisi, açık yoksa en yenisi; dosyası
    /// bilinmeyen adım sözlükte yok. İzlemesiz okur.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, Shipment>> FilesAsync(Guid licenseId, IReadOnlyList<Guid> stepIds, CancellationToken ct)
    {
        var byStep = await PaymentShipmentSteps.StepFilesAsync(db, stepIds, ct);
        var fileIds = byStep.Values.SelectMany(f => f).Distinct().ToList();
        if (fileIds.Count == 0) return new Dictionary<Guid, Shipment>();
        var files = await db.Shipments.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && fileIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);
        var chosen = new Dictionary<Guid, Shipment>();
        foreach (var (stepId, ids) in byStep)
            if (PaymentShipmentSteps.StepFile(ids.Where(files.ContainsKey).Select(id => files[id])) is { } file)
                chosen[stepId] = file;

        return chosen;
    }

    /// <summary>Müşteri satırlarının başvuruları (sınıf özeti, "Öğe"): GUID'li asıl kayıt Onaylananlar'ın kuralıyla, GUID'siz yerel
    /// müşteri yalnız Id'siyle.</summary>
    private async Task<IReadOnlyDictionary<string, BankCustomerRef>> CustomersAsync(Guid licenseId, IEnumerable<string> canonical,
        CancellationToken ct)
    {
        var keys = canonical.Distinct(StringComparer.Ordinal).ToList();
        var guids = keys
            .Select(k => PaymentPersonKey.TryParseGuid(k, out var id) ? id : (Guid?)null)
            .OfType<Guid>()
            .ToList();
        var refs = await BankTransferReader.CustomerRefsAsync(db, licenseId, guids, ct);
        return keys.ToDictionary(k => k, k => PaymentPersonKey.TryParseGuid(k, out var id) ? refs[id] : new BankCustomerRef(k, null, null),
            StringComparer.Ordinal);
    }

    /// <summary>Müşteri satırının (asıl kaydın) açık dosyaları (sınıf özeti, "Kartın girdileri", <c>pool</c>; koşucunun ve
    /// <see cref="ShortageTracker"/>'ın sorgusu). Kilitsiz, izlemesiz okur.</summary>
    private async Task<IReadOnlyList<Shipment>> OpenFilesAsync(Guid licenseId, string customer, CancellationToken ct) =>
        await db.Shipments.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && s.CustomerId == customer
                        && (s.Status == ShipmentStatus.Pending || s.Status == ShipmentStatus.Held))
            .ToListAsync(ct);

    /// <summary>
    /// Seçimin güncel borcu (sınıf özeti, "Kartın girdileri", <c>debt</c>; Karar 5, 19, 22): ödemenin seçimi (ödeme başına bir okuma)
    /// adımın kişisinin okumasında <see cref="ShortageTracker"/>'ın birim kuralıyla (kişi başına bir okuma ve bir birim haritası); boş
    /// seçimde, hiçbir birime bağlanamayan seçili kayıtta, <c>session:</c> olmayan birimde ya da kalanı bilinmeyen birimde boş. GUID'siz
    /// yerel müşteride kişi yoktur: boş.
    /// </summary>
    private async Task<decimal?> DebtAsync(Guid licenseId, Guid paymentId, string customer, DateTimeOffset now,
        Dictionary<Guid, IReadOnlyList<Guid>> selections, Dictionary<string, PersonUnits> persons, CancellationToken ct)
    {
        if (!PaymentPersonKey.TryParseGuid(customer, out var canonical)) return null;
        if (!selections.TryGetValue(paymentId, out var selection))
            selections[paymentId] = selection = await PaymentShipmentSteps.SelectionOfAsync(db, licenseId, paymentId, ct);
        if (selection.Count == 0) return null;

        var key = (await expectations.PersonOfAsync(licenseId, canonical, ct)).PersonKey;
        if (!persons.TryGetValue(key, out var person))
        {
            var read = await expectations.ReadAsync(licenseId, canonical, 0m, now, ct);
            persons[key] = person = new PersonUnits(read, await ShortageTracker.UnitMapAsync(db, customerIds, licenseId, read, ct));
        }

        return ShortageTracker.DebtOf(ShortageTracker.UnitsOf(person.Read, person.Map, selection));
    }

    private static bool IsOpen(Shipment shipment) => shipment.Status is ShipmentStatus.Pending or ShipmentStatus.Held;

    /// <summary>Asıl kaydın adım anahtarı biçimi: GUID'li kayıt küçük harf "N", GUID'siz yerel müşteri ham.</summary>
    private static string KeyOf(string canonicalCustomer) =>
        PaymentPersonKey.TryParseGuid(canonicalCustomer, out var id) ? id.ToString("N") : canonicalCustomer;

    /// <summary>Telde enum değeri: küçük harf adı.</summary>
    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    /// <summary>Adımın listede okunan alanları (ödemenin tutarıyla).</summary>
    private sealed record Head(Guid Id, int Version, PaymentShipmentStepState State, PaymentShipmentStepReason? Reason,
        PaymentShipmentStepDecision? Decision, Guid PaymentId, decimal Amount, string CustomerKey, DateTimeOffset StateChangedAt);

    /// <summary>Kişinin okuması (bindirmesiz) ve kayıtlarının birim haritası (<see cref="ShortageTracker.UnitMapAsync"/>); kişi başına
    /// bir kez (<see cref="DebtAsync"/>).</summary>
    private sealed record PersonUnits(PersonExpectations Read, IReadOnlyDictionary<Guid, string> Map);
}
