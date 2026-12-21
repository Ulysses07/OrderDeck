using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>Aday ucunun sonucu (<see cref="ShippingStepCandidates.ReadAsync"/>).</summary>
public enum ShippingCandidatesKind
{
    /// <summary>Adaylar döner.</summary>
    Ok,

    /// <summary>Adım bu lisansta yok.</summary>
    NotFound,

    /// <summary>Adım seçimli nedenli <c>NeedsDecision</c> değil (seçimsiz neden ya da hâl): 409 <c>stale</c>.</summary>
    Stale,

    /// <summary>Satış senkronu kapalı: 409 <c>mode-off</c>.</summary>
    ModeOff,

    /// <summary>Aday sayısı <see cref="SalesCommandService.MaxSetOrders"/>'ı aşıyor: 409 <c>too-many-candidates</c>.</summary>
    TooMany,
}

/// <summary>Aday ucunun sonucu; <paramref name="Candidates"/> yalnız <see cref="ShippingCandidatesKind.Ok"/>'ta dolu.</summary>
public sealed record ShippingCandidatesResult(ShippingCandidatesKind Kind, ShippingCandidatesDto? Candidates);

/// <summary>
/// Bir aday sipariş (<see cref="ShippingStepCandidates.LoadAsync"/>): kapsamın izlediği varlık (<c>decide</c> onu doğrudan bağlar,
/// sürümü <c>SyncVersion</c>) ve işaretleri.
/// </summary>
/// <param name="Order">Kapsamın <c>TryLoadOrdersAsync</c> ile izlediği sipariş.</param>
/// <param name="Live">Yayını devredilmemiş (tek süzgecin <see cref="ShippingOrderVerdict.Live"/>'ı): sürümü istenmez, bağ devirde.</param>
/// <param name="Blocked">Kişinin başka müşteri satırının bu ödemeye ait açık adımı var: seçilemez.</param>
/// <param name="InRequest">Onayda seçilen kayıtların siparişi (ödemenin en yeni <c>Confirmed</c> olayı; Karar 1).</param>
/// <param name="UnallocatedRequest">Siparişi içeren en yeni kayıt açık ve bu ödeme onun birimine tahsis yazmamış.</param>
/// <param name="PaidRequest">Onayda seçilen kayıtlarda olmayan, onu içeren en yeni kaydı kapanmış sipariş (Karar 24).</param>
public sealed record ShippingCandidate(Order Order, bool Live, bool Blocked, bool InRequest, bool UnallocatedRequest, bool PaidRequest);

/// <summary>Adımın aday kümesi (<see cref="ShippingStepCandidates.LoadAsync"/>): <paramref name="TooMany"/> doluysa küme
/// yüklenmez (boş).</summary>
public sealed record ShippingCandidateSet(bool TooMany, IReadOnlyList<ShippingCandidate> Orders);

/// <summary>
/// Sipariş seçme kartının adayları (banka havalesi spec'i 2026-10-10 §4.6.2 "Sipariş seçimi", "Aday (H3)", "Doğrulama (H4)", §6
/// <c>candidates</c>; S3d planı Görev 10, Karar 1, 10, 22, 24). Aynı kod iki yerden koşar (H4): <c>decide</c> (Görev 11) adımın
/// satırının <c>ship</c> kilidi altında <see cref="LoadAsync"/>'i kendi kapsamıyla çağırır ve seçimi bu kümeyle doğrular;
/// <see cref="ReadAsync"/> aynısını kilitsiz bir kapsamla (kopya <see cref="Guid.Empty"/>, sunucu anı) çağırıp tele çevirir.
/// <see cref="LoadAsync"/> kendi kilidini ya da işlemini açmaz, yazmaz.
///
/// <para><b>Aday.</b> Kişi adımın müşteri satırının asıl kaydının kişisidir (beklenti okuyucusunun kuralı: grubun asıl kayıtları;
/// GUID'siz yerel müşteride yalnız kendisi). Siparişler kişinin asıl kayıtları ve kopyalarıyla
/// (<see cref="PaymentPersonResolver.WithCopiesAsync"/>) SQL'de sabit sütunlarla süzülür (lisans, müşteri, bağsız, iptalsiz, geçici
/// yedek değil, <c>OriginReplicaId</c> ve <c>SessionId</c> dolu); müşteri değerleri parametreyle girer, adımın <c>CustomerKey</c>'iyle
/// SQL'de karşılaştırılmaz (BIN2 ↔ varsayılan harman, 468). Sınıflama bellekte, tek süzgeçle (<see cref="ShippingOrderFilter.Classify"/>;
/// Karar 10): siparişin müşterisi asıl kayda çözülür (kopya Id'li sipariş asıl kaydın satırıyla gelir), beklenen küme kişinin asıl
/// kayıtları; <see cref="ShippingOrderVerdict.Bindable"/> ve <see cref="ShippingOrderVerdict.Live"/> adaydır, yani bütün yayınlardan
/// (devredilmemiş yayın, yayını açan PC'ninki de, <c>live</c> işaretiyle; "Elle gir" ise yalnız çağıranın kendi canlı yayınını aday
/// sayar). Ücret satırı adaydır. Devredilmiş yayınların bağlanabilir kümesi "Elle gir"in SQL süzgecininkiyle (aynı müşteri satırında)
/// yalnız iki yerde ayrılır (<see cref="ShippingOrderFilter"/>'ın özeti): kopya Id'li sipariş burada adaydır, orada değil; GUID'siz
/// Id'nin harmanın eşit saydığı ama ordinal olarak farklı yazımı orada adaydır, burada başka müşteri. Kart önek sırasını (yayının
/// başlangıcı, <c>AddedAt</c>, Id) okur.</para>
///
/// <para><b>Tavan.</b> SQL süzgecinden geçen sipariş sayısı <see cref="SalesCommandService.MaxSetOrders"/>'ı (<c>attach-shipment</c>'ın
/// aday tavanı) aşarsa küme yüklenmez (<see cref="ShippingCandidateSet.TooMany"/>): bellekteki sınıflama ondan yalnız yayını bu lisansta
/// bulunmayanı ve GUID'siz Id'nin harf farklı yazımını düşürür. Kümenin altındaki siparişler kapsama
/// (<see cref="SalesCommandScope.TryLoadOrdersAsync"/>) <see cref="LoadChunk"/>'lık parçalarla yüklenir: SQL Server'ın 2100 parametre
/// sınırı.</para>
///
/// <para><b>İşaretler.</b> <c>inRequest</c>: onayda seçilen kayıtların (<see cref="PaymentShipmentSteps.SelectionOfAsync"/>: ödemenin
/// en yeni <c>Confirmed</c> olayı) <c>RecordOrders</c>'ı. "Bu dekontun havalesi" de aynı ödemeyle boş seçimli bir <c>Confirmed</c> olayı
/// yazar; o, yalnız adımı geri alınıp kapanmış dekontta en yeni olabilir (onaylı ve bağsız dekont): seçimli canlı adımı yoktur, aday ucu
/// onu okumaz. <c>paidRequest</c> ve <c>unallocatedRequest</c> kişinin kayıtlarından (beklenti okuyucusu, bindirmesiz: kaydedilmemiş
/// değişiklik yok; Karar 24): siparişi içeren en yeni kayıt (istek anı, eşitlikte Id) okuyucunun okuduğu kapsamlardan; kalanı 0 ya da
/// altındaysa ve sipariş seçimde değilse <c>paidRequest</c>, kalanı açıksa (ya da bilinmiyorsa) ve bu ödemenin o kaydın birimine geri
/// alınmamış tahsisi yoksa <c>unallocatedRequest</c>. Okunmayan kapsamdaki sipariş işaretsizdir (para hareketi yok). <c>blocked</c>:
/// siparişin müşteri satırı kartın satırı değil ve o satırda bu ödemenin <c>Reverting</c>/<c>Closed</c> olmayan bir adımı var (başka
/// ödemenin adımı engellemez).</para>
///
/// <para><b>Tel</b> (<see cref="ReadAsync"/>): yalnız seçimli nedenli <c>NeedsDecision</c> adımda (<see cref="PaymentShipmentStepRules.IsSelective"/>);
/// sıra: adım (lisansın değilse <see cref="ShippingCandidatesKind.NotFound"/>), mod (Off ise <see cref="ShippingCandidatesKind.ModeOff"/>),
/// hâl ve neden (<see cref="ShippingCandidatesKind.Stale"/>), tavan. Ücret girdisi lisansın bugünkü kargo ayarı ve kişinin alıcı-öder
/// bayrağı (kişinin herhangi bir asıl kaydında); ön işaret ve işaretsiz bilgi <see cref="ShippingPreMark"/>'tan. Yayınlar en yenisi önce;
/// toplamları ücret satırını ve <c>paidRequest</c>'i saymaz. Ad ve mesaj metni dönmez; kullanıcı adı yalnız adaylar kişinin birden
/// çok müşteri satırından geliyorsa adayın tanıtıcısında (<see cref="CustomerIdentity.HandleOrPurged"/>; birleşik müşteri spec'i
/// 2026-12-21 §9.2). Yazmaz; izlediği siparişleri
/// izleyiciden ayırır (çağıranın bağlamına izlenen satır bırakmaz).</para>
/// </summary>
public sealed class ShippingStepCandidates(
    LicenseDbContext db,
    ShipmentAmountDeriver shipmentAmounts,
    SessionReleaser releaser,
    CustomerIdResolver customerIds,
    PaymentPersonResolver people,
    PaymentExpectationReader expectations)
{
    /// <summary>Kapsama tek seferde yüklenen en çok sipariş Id'si (SQL Server'ın 2100 parametre sınırının altında).</summary>
    public const int LoadChunk = 1000;

    /// <summary>
    /// Adımın aday ucu (sınıf özeti, "Tel"): kilitsiz bir kapsamla <see cref="LoadAsync"/>'in kümesi, ön işaret ve işaretsiz bilgiyle.
    /// </summary>
    /// <param name="licenseId">Banka lisansı.</param>
    /// <param name="stepId">Adım.</param>
    /// <param name="ct">İptal.</param>
    public async Task<ShippingCandidatesResult> ReadAsync(Guid licenseId, Guid stepId, CancellationToken ct)
    {
        var step = await db.PaymentShipmentSteps.AsNoTracking()
            .SingleOrDefaultAsync(s => s.LicenseId == licenseId && s.Id == stepId, ct);
        if (step is null) return new ShippingCandidatesResult(ShippingCandidatesKind.NotFound, null);
        var mode = await db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => (SalesSyncMode?)l.SalesSyncMode)
            .SingleOrDefaultAsync(ct);
        if (mode != SalesSyncMode.On) return new ShippingCandidatesResult(ShippingCandidatesKind.ModeOff, null);
        if (!PaymentShipmentStepRules.IsSelective(step.State, step.Reason))
            return new ShippingCandidatesResult(ShippingCandidatesKind.Stale, null);

        var scope = new SalesCommandScope(db, shipmentAmounts, releaser, licenseId, Guid.Empty, DateTimeOffset.UtcNow, []);
        var loaded = await LoadCoreAsync(scope, step, ct);
        try
        {
            if (loaded.Set.TooMany) return new ShippingCandidatesResult(ShippingCandidatesKind.TooMany, null);
            var payment = await db.Payments.AsNoTracking()
                .Where(p => p.Id == step.PaymentId)
                .Select(p => p.Amount)
                .SingleAsync(ct);
            var shipping = await ShippingOfAsync(licenseId, loaded.Members, ct);
            var handles = await HandlesAsync(licenseId, loaded.Rows.Values, ct);
            return new ShippingCandidatesResult(ShippingCandidatesKind.Ok, Wire(step, loaded, payment, shipping, handles));
        }
        finally
        {
            foreach (var order in loaded.Tracked) db.Entry(order).State = EntityState.Detached;
        }
    }

    /// <summary>
    /// Adımın aday kümesi (sınıf özeti, "Aday", "Tavan", "İşaretler"), önek sırasıyla: siparişler verilen kapsamın izlediği
    /// varlıklardır. <c>decide</c> bunu kilit altında çağırır; yazmaz, kilit ya da işlem açmaz.
    /// </summary>
    /// <param name="scope">Çağıranın kapsamı (lisans ve an ondan).</param>
    /// <param name="step">Adım (izlenen ya da izlemesiz).</param>
    /// <param name="ct">İptal.</param>
    internal async Task<ShippingCandidateSet> LoadAsync(SalesCommandScope scope, PaymentShipmentStep step, CancellationToken ct) =>
        (await LoadCoreAsync(scope, step, ct)).Set;

    /// <summary>Lisansın bugünkü kargo ayarı ve kişinin alıcı-öder bayrağı (sınıf özeti, "Tel"; Karar 22, Ç16): kişinin herhangi bir
    /// asıl kaydında bayrak açıksa. <c>decide</c>'ın farkı aynı girdiyle hesaplanır. İzlemesiz okur.</summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="members">Kişinin asıl kayıtları; GUID'siz yerel müşteride boş (bayrak yok).</param>
    /// <param name="ct">İptal.</param>
    internal async Task<ShippingRulesDto> ShippingOfAsync(Guid licenseId, IReadOnlyCollection<Guid> members, CancellationToken ct)
    {
        var settings = await LicenseShippingSettingsStore.ReadAsync(db, licenseId, ct);
        var recipientPays = await PaymentShipmentSteps.HasActiveRecipientPaysAsync(db, licenseId, members, ct);
        return new ShippingRulesDto(settings.FreeShippingThreshold, settings.Fee, recipientPays);
    }

    /// <summary><see cref="LoadAsync"/>'in gövdesi; teli kuracak ekleriyle (yayınlar, sipariş satırları, seçimin kapsamı, kişi ve
    /// izlenen bütün siparişler).</summary>
    private async Task<Loaded> LoadCoreAsync(SalesCommandScope scope, PaymentShipmentStep step, CancellationToken ct)
    {
        var licenseId = scope.LicenseId;

        // Kişi: adımın müşteri satırının asıl kaydının kişisi (okuyucunun kuralı); GUID'siz yerel müşteride yalnız kendisi.
        var stepCustomer = (await customerIds.CanonicalHexOfAsync(licenseId, [step.CustomerKey], ct))[step.CustomerKey];
        var person = PaymentPersonKey.TryParseGuid(stepCustomer, out var canonical)
            ? await expectations.PersonOfAsync(licenseId, canonical, ct)
            : null;
        IReadOnlyList<Guid> members = person?.Members.ToList() ?? [];
        var rows = person is null
            ? new HashSet<string>(StringComparer.Ordinal) { KeyOf(stepCustomer) }
            : members.Select(m => m.ToString("N")).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<string> lookup = person is null
            ? [stepCustomer]
            : await people.WithCopiesAsync(licenseId, rows.Order(StringComparer.Ordinal).ToList(), ct);

        // SQL süzgeci sabit sütunlarla, müşteri parametreyle; tavan yüklemeden önce.
        var ids = await db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && lookup.Contains(o.CustomerId) && o.ShipmentId == null && o.CancelledAt == null
                        && !o.IsTentativeBackup && o.OriginReplicaId != null && o.SessionId != null)
            .Select(o => o.Id)
            .ToListAsync(ct);
        if (ids.Count > SalesCommandService.MaxSetOrders)
            return new Loaded(new ShippingCandidateSet(true, []), Sessions: new Dictionary<Guid, StreamSession>(),
                Rows: new Dictionary<Guid, string>(), RequestAllSession: false, members, Tracked: []);

        var tracked = new List<Order>();
        foreach (var chunk in ids.Chunk(LoadChunk)) tracked.AddRange((await scope.TryLoadOrdersAsync(chunk, ct)).Values);
        var sessionIds = tracked.Select(o => o.SessionId).OfType<Guid>().Distinct().ToList();
        var sessions = sessionIds.Count == 0
            ? new Dictionary<Guid, StreamSession>()
            : await db.StreamSessions.AsNoTracking()
                .Where(s => s.LicenseId == licenseId && sessionIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);
        var canonicalOf = tracked.Count == 0
            ? new Dictionary<string, string>()
            : await customerIds.CanonicalHexOfAsync(licenseId, tracked.Select(o => o.CustomerId), ct);
        var candidates = tracked
            .Select(o => (Order: o, Verdict: ShippingOrderFilter.Classify(o,
                o.SessionId is { } session ? sessions.GetValueOrDefault(session) : null, canonicalOf[o.CustomerId], rows)))
            .Where(x => x.Verdict is ShippingOrderVerdict.Bindable or ShippingOrderVerdict.Live)
            .OrderBy(x => sessions[x.Order.SessionId!.Value].StartedAt).ThenBy(x => x.Order.AddedAt).ThenBy(x => x.Order.Id)
            .ToList();

        var blocked = await BlockedRowsAsync(licenseId, step, ct);
        var (requestOrders, requestAllSession) = await SelectionAsync(licenseId, step.PaymentId, ct);
        var records = person is null
            ? RecordMarks.None
            : await RecordMarksAsync(licenseId, canonical, step.PaymentId, scope.Now, ct);

        var set = candidates
            .Select(x =>
            {
                var inRequest = requestOrders.Contains(x.Order.Id);
                var (paid, unallocated) = records.Of(x.Order.Id, inRequest);
                return new ShippingCandidate(x.Order, x.Verdict == ShippingOrderVerdict.Live,
                    blocked.Contains(KeyOf(canonicalOf[x.Order.CustomerId])), inRequest, unallocated, paid);
            })
            .ToList();
        return new Loaded(new ShippingCandidateSet(false, set), sessions,
            candidates.ToDictionary(x => x.Order.Id, x => KeyOf(canonicalOf[x.Order.CustomerId])), requestAllSession, members,
            tracked);
    }

    /// <summary>
    /// Ödemenin öbür müşteri satırlarının açık adımları (sınıf özeti, "İşaretler", <c>blocked</c>): bu ödemenin <c>Reverting</c>/
    /// <c>Closed</c> olmayan öbür adımlarının müşteri satırları, asıl kayda çözülmüş, adım anahtarı biçiminde; adımın kendi satırı
    /// hariç. İzlemesiz okur.
    /// </summary>
    private async Task<IReadOnlySet<string>> BlockedRowsAsync(Guid licenseId, PaymentShipmentStep step, CancellationToken ct)
    {
        var (paymentId, stepId) = (step.PaymentId, step.Id);
        var others = await db.PaymentShipmentSteps.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && s.PaymentId == paymentId && s.Id != stepId
                        && s.State != PaymentShipmentStepState.Reverting && s.State != PaymentShipmentStepState.Closed)
            .Select(s => s.CustomerKey)
            .ToListAsync(ct);
        if (others.Count == 0) return new HashSet<string>(StringComparer.Ordinal);
        var canonical = await customerIds.CanonicalHexOfAsync(licenseId, others.Append(step.CustomerKey), ct);
        var own = KeyOf(canonical[step.CustomerKey]);
        return others.Select(k => KeyOf(canonical[k])).Where(k => k != own).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Onayda seçilen kayıtların siparişleri ve hepsinin <c>session:</c> kapsamlı olup olmadığı (sınıf özeti, "İşaretler"; Karar 1;
    /// ön işaretin (a)'sı): seçim ödemenin en yeni <c>Confirmed</c> olayından, siparişler kayıtların <c>RecordOrders</c>'ından.
    /// Bulunmayan seçili kayıt varsa hepsi <c>session:</c> sayılmaz (yeterlilik sınanır). İzlemesiz okur.
    /// </summary>
    private async Task<(IReadOnlySet<Guid> Orders, bool AllSession)> SelectionAsync(Guid licenseId, Guid paymentId,
        CancellationToken ct)
    {
        var selection = (await PaymentShipmentSteps.SelectionOfAsync(db, licenseId, paymentId, ct)).Distinct().ToList();
        if (selection.Count == 0) return (new HashSet<Guid>(), false);
        var scopes = await db.PaymentRequestRecords.AsNoTracking()
            .Where(r => r.LicenseId == licenseId && selection.Contains(r.Id))
            .Select(r => r.ScopeKey)
            .ToListAsync(ct);
        var orders = await db.PaymentRequestRecordOrders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && selection.Contains(o.RecordId))
            .Select(o => o.OrderId)
            .ToListAsync(ct);
        var allSession = scopes.Count == selection.Count && scopes.All(s => PaymentRequestRules.SessionOf(s) is not null);
        return (orders.ToHashSet(), allSession);
    }

    /// <summary>
    /// <c>paidRequest</c> ve <c>unallocatedRequest</c>'in girdisi (sınıf özeti, "İşaretler"; Karar 24): kişinin okuması (bindirmesiz),
    /// sipariş başına onu içeren en yeni kayıt ve tahsis satırı, bu ödemenin geri alınmamış tahsislerinin birimleri (okumadaki kayıt
    /// kendi birimiyle, okumada olmayan kayıt kişi×kapsam birimiyle). İzlemesiz okur.
    /// </summary>
    private async Task<RecordMarks> RecordMarksAsync(Guid licenseId, Guid canonical, Guid paymentId, DateTimeOffset now,
        CancellationToken ct)
    {
        var read = await expectations.ReadAsync(licenseId, canonical, 0m, now, ct);
        var (rowOf, newest) = RequestRows(read);

        var allocated = await db.PaymentExpectationAllocations.AsNoTracking()
            .Where(a => a.LicenseId == licenseId && a.PaymentId == paymentId && a.ReversedAt == null)
            .Select(a => a.ExpectationId)
            .Distinct()
            .ToListAsync(ct);
        var unread = allocated.Where(id => !rowOf.ContainsKey(id)).ToList();
        var unreadScopes = unread.Count == 0
            ? []
            : await db.PaymentRequestRecords.AsNoTracking()
                .Where(r => r.LicenseId == licenseId && unread.Contains(r.Id))
                .Select(r => r.ScopeKey)
                .ToListAsync(ct);
        var units = allocated.Where(rowOf.ContainsKey).Select(id => rowOf[id].UnitKey)
            .Concat(unreadScopes.Select(PaymentExpectationReader.ScopeOf))
            .ToHashSet(StringComparer.Ordinal);
        return new RecordMarks(newest, units);
    }

    /// <summary>Kargo seçicilerinde ortak kanıt: kayıt ve siparişi kapsayan en yeni değerlendirilen kaydın tahsis satırı.</summary>
    internal static (IReadOnlyDictionary<Guid, AllocationRow> ByRecord, IReadOnlyDictionary<Guid, AllocationRow> ByOrder)
        RequestRows(PersonExpectations read)
    {
        var byRecord = read.Allocation.ToDictionary(r => r.RecordId);
        var byOrder = new Dictionary<Guid, AllocationRow>();
        foreach (var facts in read.Facts.Values.OrderBy(f => f.Record.StartedAt).ThenBy(f => f.Record.Id))
            if (byRecord.TryGetValue(facts.Record.Id, out var row))
                foreach (var line in facts.Record.Orders)
                    byOrder[line.OrderId] = row;
        return (byRecord, byOrder);
    }

    internal static bool? IsPaidRequest(AllocationRow? row) =>
        row?.Remaining is { } remaining ? remaining <= 0m : null;

    /// <summary>
    /// Adayların müşteri satırlarının tanıtıcıları (sınıf özeti, "Tel"; birleşik müşteri spec'i 2026-12-21 §9.2), satırın adım
    /// anahtarı biçimiyle: yalnız adaylar birden çok satırdan geliyorsa, tek toplu projeksiyon sorgusuyla
    /// (<see cref="CustomerIdentity.HandleOrPurged"/>; silinmiş üyede "(silinmiş hesap)", kimlik alanları taşınmaz). GUID'siz yerel
    /// müşterinin ve projeksiyonu olmayan satırın tanıtıcısı yok. İzlemesiz okur.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string?>> HandlesAsync(Guid licenseId, IEnumerable<string> rows,
        CancellationToken ct)
    {
        var distinct = rows.Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (distinct.Count < 2) return result;
        var ids = distinct
            .Select(k => Guid.TryParseExact(k, "N", out var id) ? id : (Guid?)null)
            .OfType<Guid>()
            .ToList();
        if (ids.Count == 0) return result;
        foreach (var p in await db.WpfCustomerProjections.AsNoTracking()
                     .Where(p => p.LicenseId == licenseId && ids.Contains(p.Id))
                     .Select(p => new { p.Id, p.Platform, p.Username, p.DisplayName, p.FullName, p.PurgedAt })
                     .ToListAsync(ct))
            result[p.Id.ToString("N")] = CustomerIdentity.HandleOrPurged(
                p.PurgedAt is not null, p.Platform, p.Username, null, p.DisplayName, p.FullName);
        return result;
    }

    /// <summary>Tel (sınıf özeti, "Tel"): adaylar, yayınlar, ön işaret ve işaretsiz bilgi; adayın tanıtıcısı
    /// <paramref name="handles"/>'tan (<see cref="HandlesAsync"/>).</summary>
    private static ShippingCandidatesDto Wire(PaymentShipmentStep step, Loaded loaded, decimal payment, ShippingRulesDto shipping,
        IReadOnlyDictionary<string, string?> handles)
    {
        var orders = loaded.Set.Orders;
        var marks = orders
            .Select(c => new PreMarkOrder(c.Order.Id, c.Order.SessionId!.Value, loaded.Sessions[c.Order.SessionId!.Value].StartedAt,
                c.Order.AddedAt, c.Order.Price, c.Order.IsShippingFee, c.PaidRequest, c.Blocked))
            .ToList();
        var preMark = ShippingPreMark.Compute(marks, orders.Where(c => c.InRequest).Select(c => c.Order.Id).ToHashSet(),
            loaded.RequestAllSession, payment, shipping);
        var streams = marks
            .GroupBy(o => o.StreamId)
            .Select(g =>
            {
                var session = loaded.Sessions[g.Key];
                var counted = ShippingPreMark.Counted(g).ToList();
                return new ShippingStreamDto(g.Key, session.StartedAt, session.ReleasedAt is null, counted.Count,
                    counted.Sum(o => o.Price));
            })
            .OrderByDescending(s => s.StartedAt).ThenByDescending(s => s.Id)
            .ToList();
        var wire = orders
            .Select(c => new ShippingCandidateDto(c.Order.Id, c.Order.SyncVersion, loaded.Rows[c.Order.Id], c.Order.Platform,
                c.Order.Code, c.Order.Price, c.Order.SessionId!.Value, c.Order.IsShippingFee, c.InRequest, c.UnallocatedRequest,
                c.PaidRequest, c.Blocked, c.Live, handles.GetValueOrDefault(loaded.Rows[c.Order.Id])))
            .ToList();
        return new ShippingCandidatesDto(step.Version, step.Reason!.Value.ToString().ToLowerInvariant(), payment, shipping, streams,
            wire, preMark.PreMarked, preMark.ShortBy, preMark.OldestPrefix, preMark.LastStream);
    }

    /// <summary>Asıl kaydın adım anahtarı biçimi: GUID'li kayıt küçük harf "N", GUID'siz yerel müşteri ham.</summary>
    private static string KeyOf(string canonicalCustomer) =>
        PaymentPersonKey.TryParseGuid(canonicalCustomer, out var id) ? id.ToString("N") : canonicalCustomer;

    /// <summary><see cref="LoadCoreAsync"/>'in sonucu.</summary>
    /// <param name="Set">Aday kümesi (<see cref="LoadAsync"/>'in sonucu).</param>
    /// <param name="Sessions">Adayların yayınları.</param>
    /// <param name="Rows">Aday → müşteri satırı (asıl kayıt, adım anahtarı biçiminde).</param>
    /// <param name="RequestAllSession">Seçilen kayıtların hepsi <c>session:</c> kapsamlı.</param>
    /// <param name="Members">Kişinin asıl kayıtları (GUID'siz yerel müşteride boş).</param>
    /// <param name="Tracked">Kapsamın bu okumada izlediği bütün siparişler (aday olmayanlar dahil).</param>
    private sealed record Loaded(
        ShippingCandidateSet Set,
        IReadOnlyDictionary<Guid, StreamSession> Sessions,
        IReadOnlyDictionary<Guid, string> Rows,
        bool RequestAllSession,
        IReadOnlyList<Guid> Members,
        IReadOnlyList<Order> Tracked);

    /// <summary>Kayıtların işaretleri (<see cref="RecordMarksAsync"/>): sipariş → onu içeren en yeni kaydın tahsis satırı ve bu ödemenin
    /// tahsis aldığı birimler.</summary>
    private sealed record RecordMarks(IReadOnlyDictionary<Guid, AllocationRow> Newest, IReadOnlySet<string> AllocatedUnits)
    {
        /// <summary>Kişisi olmayan (GUID'siz yerel müşteri) adım: kalan bilinmez, işaret yok.</summary>
        public static readonly RecordMarks None = new(new Dictionary<Guid, AllocationRow>(), new HashSet<string>(StringComparer.Ordinal));

        /// <summary>Siparişin <c>paidRequest</c>'i ve <c>unallocatedRequest</c>'i (sınıf özeti, "İşaretler").</summary>
        public (bool Paid, bool Unallocated) Of(Guid orderId, bool inRequest) =>
            Newest.TryGetValue(orderId, out var row)
                ? (!inRequest && IsPaidRequest(row) == true, row.Remaining is not <= 0m && !AllocatedUnits.Contains(row.UnitKey))
                : (false, false);
    }
}
