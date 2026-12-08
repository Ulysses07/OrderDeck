using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Kendiliğinden bağlanan, kurala uyarak küçülmüş seçilen bir kaydın izi (banka havalesi spec'i 2026-10-10 §4.6.1-2: "olay
/// küçülmeyi ve düşen sipariş sayısını yazar"; S3d planı Görev 5, Karar 27): <c>Confirmed</c> olayının
/// <c>shrunk[{id, amount, dropped}]</c>'ı (adlar küçük harfle başlar). Yalnız Id, tutar ve sayı (§2.6).
/// </summary>
/// <param name="Id">Kayıt.</param>
/// <param name="Amount">Küçülme: kaydın istenen tutarı eksi etkin tutarı (<see cref="PaymentExpectationMath.Evaluate"/>).</param>
/// <param name="Dropped">İstekteki siparişlerden düşenlerin sayısı (<see cref="RecordFacts.DroppedOrders"/>; kurala uyarak küçülmüş
/// kümede düşenlerin hepsi iptal edilmiştir).</param>
public sealed record ShrinkTrace(Guid Id, decimal Amount, int Dropped);

/// <summary>
/// "Evet"in kargo adımının doğumu (<see cref="PaymentShipmentSteps.BirthAsync"/>; banka havalesi spec'i 2026-10-10 §4.6.1-2/3, §2.6;
/// S3d planı Görev 5, Karar 5, 6, 27).
/// </summary>
/// <param name="Reason">Ödemenin adımlarının nedeni (<see cref="PaymentShipmentStepRules.BirthReason"/>); boş: kendiliğinden
/// bağlanır.</param>
/// <param name="OrderSetReliable">İnsanın seçtiği kümenin <c>OrderSetReliable</c>'ı
/// (<see cref="PaymentExpectationMath.OrderSetReliable"/>): <c>Confirmed</c> olayının sütunu (S3a Karar 9; S3c ölçer).</param>
/// <param name="Shrunk">Neden yokken seçilen kayıtlardan kurala uyarak küçülmüş olanlar (H1 değil, H2); neden varsa boş.</param>
/// <param name="Difference">Fazla ödemeli <c>OrdersChanged</c>'da ödeme eksi seçimin güncel borcu; öbür hâllerde boş.</param>
public sealed record ShippingBirth(
    PaymentShipmentStepReason? Reason, bool OrderSetReliable, IReadOnlyList<ShrinkTrace> Shrunk, decimal? Difference);

/// <summary>
/// Onaylanan ödemenin kargo adımlarının doğumu ve yazıcı yardımcısı (banka havalesi spec'i 2026-10-10 §4.6.1-1/2/3, §4.6.3; S3b
/// planı Karar 25; S3d planı Görev 5, Karar 1, 5, 6): "Evet"in tek SaveChanges'i ödemeyle birlikte ödeme × müşteri satırı başına bir
/// adımı nedeniyle ve donmuş siparişlerini yazar, bağı commit'ten sonra koşucu kurar (S3d). Kaydetmez: izleyiciye ekler, karar
/// servisinin iskeleti kaydeder.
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
/// <para><b>Doğum: neden "Evet"in SaveChanges'inde (§4.6.1-2/3; S3d planı Karar 5, 6).</b> <see cref="BirthAsync"/> nedeni tek saf
/// kuraldan alır (<see cref="PaymentShipmentStepRules.BirthReason"/>; sıra <c>OrderSetUnknown</c>, <c>OrdersChanged</c>,
/// <c>Shortage</c>, <c>RecipientPays</c>, yoksa neden yok). Girdisi seçilen kayıtların okuyucudaki olgularıdır
/// (<see cref="PersonExpectations.Facts"/>: ödeme öncesi okuma, tahsisten önce çağrılır; kural yeniden yazılmaz) ve seçimin güncel
/// borcu: "Evet"in birimlerinin kalanları (<see cref="PaymentAllocationWriter.ConfirmUnits"/>; aynı kapsamın <c>Delivered</c>'ı ve ondan
/// yeni <c>Unconfirmed</c>'ı tek birimdir, bir kez sayılır). Alıcı-öder sorusu (<see cref="PaymentShipmentStepRules.RecipientPaysQuestion"/>)
/// burada okunan iki girdiyle: kişinin herhangi bir asıl kaydındaki alıcı ödemeli bayrağı (satırdan okunsaydı bayrağı IG satırında olan
/// kişinin TT adımı sorulmadan bağlanırdı) ve lisansın bugünkü kargo ayarı; ürün toplamı ve ücret birim başına temsilcinin olgusundan
/// (etkin tutarın ücreti istekteki ayardandır). Kurala uyarak küçülüp kuruşu kuruşuna ödenen küme nedensiz doğar ve kendiliğinden
/// bağlanır. Ödemenin her adımı aynı nedeni alır (<see cref="AddAsync"/>): neden yoksa <c>Waiting</c>, <c>NextAttemptAt</c> onayın
/// anı (koşucu alır; bekleyen sayılmaz, §4.6.3); varsa <c>NeedsDecision</c> + neden, <c>NextAttemptAt</c> boş (koşucu almaz; bekleyen,
/// kart sorar). Doğum ayrıca seçilen kümenin <c>OrderSetReliable</c>'ını (olayın sütunu), kendiliğinden bağlanan küçülmüş kayıtların
/// izini (<see cref="ShrinkTrace"/>) ve fazla ödemeli <c>OrdersChanged</c>'ın farkını (ödeme − borç) verir; <c>Confirmed</c> olayı
/// onları yazar. Fark bakiyeye yazılmaz (§4.3). Düz dekont onayı adım yazmaz (§1). S6'nın otomatik onayı da ikisini çağıracak.</para>
/// <para><b>Seçim olaydadır (Karar 1).</b> Onayda seçilen kayıtlar ödemenin en yeni <c>Confirmed</c> olayının
/// <c>expectations[].id</c>'sinden okunur (<see cref="SelectionOfAsync"/>): donmuş satırlar yalnız kira + <c>session:</c> kayıtlarını
/// taşır; <c>cumulative</c>, <c>legacy</c> ve kirasız seçimin tek izi olaydır.</para>
/// <para><b>Geri alma (§4.6.5, §11.2; S3b planı Görev 12, Karar 13).</b> Onayın geri alınması ödemenin açık adımlarını aynı
/// SaveChanges'te <see cref="Revert"/> ile <c>Reverting</c> yapar; adımın kurduğu bağı commit'ten sonra koşucu çözer ya da kapsayan
/// adıma devreder, bağlanmamış adımı <c>Closed</c> yapar (S3d). Adım <c>Reverting</c>'te beklerken aynı ödeme ve müşteri satırına yeni
/// adım yazılabilir: tekil adım indeksi <c>Reverting</c> ve <c>Closed</c>'u süzer (geri alınan dekont yeniden onaylanabilir).</para>
/// </summary>
public static class PaymentShipmentSteps
{
    /// <summary>Kişi yalnız asıl kayıtlardan (GUID) oluşur: GUID'siz sipariş müşterisi kişide sayılmaz (okuyucunun kuralı).</summary>
    private static readonly IReadOnlySet<string> NoRawMembers = new HashSet<string>(StringComparer.Ordinal);

    /// <summary><c>Confirmed</c> olayının <c>DetailsJson</c>'ı tel adlarıyla (karar servisinin yazdığı biçim).</summary>
    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// "Evet"in kargo adımının doğumu (sınıf özeti, "Doğum"): ödemenin adımlarının nedeni, seçilen kümenin <c>OrderSetReliable</c>'ı,
    /// küçülme izi ve fark. Lisansın bugünkü kargo ayarını ve kişinin alıcı-öder bayrağını izlemesiz okur; yazmaz.
    /// </summary>
    /// <param name="db">Karar servisinin bağlamı.</param>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="person">Onaylanan kişinin ödeme öncesi okuması (<see cref="PaymentExpectationReader.ReadAsync"/>): tahsis
    /// yazılmadan önce.</param>
    /// <param name="selected">Seçilen istek kayıtları (<c>paymentRequests</c>); okuyucunun okuduğu kayıtlar olmaları çağıranda
    /// sınanmıştır ("Evet" yalnız listedeki kaydı seçer). Boş: istek seçilmedi.</param>
    /// <param name="payment">Ödemenin tutarı.</param>
    /// <param name="ct">İptal.</param>
    /// <exception cref="ArgumentException">Seçilen bir kayıt okumada yok (çağıranın sınaması atlanmış).</exception>
    public static async Task<ShippingBirth> BirthAsync(LicenseDbContext db, Guid licenseId, PersonExpectations person,
        IReadOnlyCollection<Guid> selected, decimal payment, CancellationToken ct)
    {
        var chosen = selected.Distinct().ToList();
        var selection = chosen
            .Select(id => person.Facts.TryGetValue(id, out var facts)
                ? facts
                : throw new ArgumentException("Seçilen istek kaydı okuyucunun okumasında yok.", nameof(selected)))
            .ToList();

        // Güncel borç ve alıcı-öder sorusunun ürün toplamı "Evet"in birimlerinden: aynı kapsamın Delivered'ı ve ondan yeni
        // Unconfirmed'ı tek birimdir (temsilci seçilenlerin en yenisi), kayıt başına toplansaydı iki kez sayılırdı.
        var units = PaymentAllocationWriter.ConfirmUnits(person, chosen);
        var debt = PaymentExpectationMath.CurrentDebt(units.Select(u => u.Remaining));
        var settings = await LicenseShippingSettingsStore.ReadAsync(db, licenseId, ct);
        var members = person.Person.Members.ToList();
        var personRecipientPays = await db.WpfCustomerProjections.AsNoTracking()
            .AnyAsync(p => p.LicenseId == licenseId && members.Contains(p.Id) && p.RecipientPaysActive, ct);
        var recipientPaysQuestion = PaymentShipmentStepRules.RecipientPaysQuestion(personRecipientPays,
            settings.FreeShippingThreshold, settings.Fee, units.Select(u => person.Facts[u.Representative]).ToList());

        var reason = PaymentShipmentStepRules.BirthReason(selection, payment, debt, recipientPaysQuestion);
        var reliable = PaymentExpectationMath.OrderSetReliable(
            selection.Select(f => (f.Record, f.Amounts)).ToList(), payment, debt);
        // Kurala uyarak küçülmüş kayıtta (H2) istenen ve etkin tutar doludur: hesaplanamayan kayıt H2 olamaz.
        IReadOnlyList<ShrinkTrace> shrunk = reason is null
            ? selection
                .Where(f => f.Amounts is { H1: false, H2: true })
                .Select(f => new ShrinkTrace(f.Record.Id,
                    PaymentExpectationMath.Requested(f.Record)!.Value - f.Amounts.Effective!.Value, f.DroppedOrders))
                .ToList()
            : [];
        decimal? difference = reason == PaymentShipmentStepReason.OrdersChanged && payment > debt ? payment - debt : null;
        return new ShippingBirth(reason, reliable, shrunk, difference);
    }

    /// <summary>
    /// Ödemenin adımlarını ve donmuş siparişlerini doğumun nedeniyle izleyiciye ekler (sınıf özeti; kaydetmez): neden yoksa
    /// <c>Waiting</c> ve sıradaki deneme onayın anı, varsa <c>NeedsDecision</c> + neden ve sıradaki deneme boş; her adım aynı nedenle.
    /// </summary>
    /// <param name="db">Karar servisinin bağlamı.</param>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="paymentId">Onaylanan ödeme (banka satırı ya da dekont).</param>
    /// <param name="selectedRecords">Seçilen istek kayıtları (<c>paymentRequests</c>); okuyucunun listesinde oldukları çağıranda
    /// sınanmıştır.</param>
    /// <param name="approvedCanonical">Onaylanan asıl kayıt: kişinin kaynağı ve kümesiz onayda adımın müşterisi.</param>
    /// <param name="reason">Doğumun nedeni (<see cref="ShippingBirth.Reason"/>): boş ya da <c>OrderSetUnknown</c>,
    /// <c>OrdersChanged</c>, <c>Shortage</c>, <c>RecipientPays</c>.</param>
    /// <param name="now">Onayın anı.</param>
    /// <param name="ct">İptal.</param>
    /// <returns>Eklenen adımlar, müşteri satırına göre (ordinal) sırayla.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Neden doğum nedeni değil (koşucunun ya da kararın nedeni doğumda yazılmaz).</exception>
    public static async Task<IReadOnlyList<PaymentShipmentStep>> AddAsync(LicenseDbContext db, Guid licenseId, Guid paymentId,
        IReadOnlyCollection<Guid> selectedRecords, Guid approvedCanonical, PaymentShipmentStepReason? reason, DateTimeOffset now,
        CancellationToken ct)
    {
        if (reason is not (null or PaymentShipmentStepReason.OrderSetUnknown or PaymentShipmentStepReason.OrdersChanged
            or PaymentShipmentStepReason.Shortage or PaymentShipmentStepReason.RecipientPays))
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "Kargo adımı yalnız doğum nedeniyle doğar.");

        var frozen = await FrozenOrdersAsync(db, licenseId, selectedRecords, approvedCanonical, now, ct);
        var steps = frozen.Count == 0
            ? [NewStep(licenseId, paymentId, approvedCanonical.ToString("N"), [], reason, now)]
            : frozen
                .GroupBy(o => o.CustomerKey, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => NewStep(licenseId, paymentId, g.Key, g.ToList(), reason, now))
                .ToList();
        db.PaymentShipmentSteps.AddRange(steps);
        return steps;
    }

    /// <summary>
    /// Ödemenin onayda seçilen kayıtları (Karar 1; sınıf özeti, "Seçim olaydadır"): ödemenin en yeni <c>Confirmed</c> olayının
    /// <c>DetailsJson.expectations[].id</c>'si, istek sırasıyla ("Bu dekontu onayla"nın yeniden onayında en yeni olay). Olay yoksa
    /// boş. İzlemesiz okur (<c>PaymentId</c> indeksli); yazmaz.
    /// </summary>
    /// <param name="db">Bağlam.</param>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="paymentId">Onaylanan ödeme (banka satırı ya da dekont).</param>
    /// <param name="ct">İptal.</param>
    public static async Task<IReadOnlyList<Guid>> SelectionOfAsync(LicenseDbContext db, Guid licenseId, Guid paymentId,
        CancellationToken ct)
    {
        var details = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.PaymentId == paymentId && e.LicenseId == licenseId && e.Action == BankDecisionActions.Confirmed)
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
            .Select(e => e.DetailsJson)
            .FirstOrDefaultAsync(ct);
        if (details is null) return [];
        return JsonSerializer.Deserialize<ConfirmedSelection>(details, DetailsJsonOptions)?.Expectations is { } picks
            ? picks.Select(p => p.Id).ToList()
            : [];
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

    /// <summary>Doğan adım (sınıf özeti, "Doğum"): neden yoksa <c>Waiting</c> ve sıradaki deneme onayın anı, varsa
    /// <c>NeedsDecision</c> + neden ve sıradaki deneme boş; deneme sayısı 0, doğuş ve hâl anı onayın anı.</summary>
    private static PaymentShipmentStep NewStep(Guid licenseId, Guid paymentId, string customerKey,
        IReadOnlyList<FrozenOrder> orders, PaymentShipmentStepReason? reason, DateTimeOffset now)
    {
        var step = new PaymentShipmentStep
        {
            Id = Guid.NewGuid(),
            PaymentId = paymentId,
            LicenseId = licenseId,
            CustomerKey = customerKey,
            State = reason is null ? PaymentShipmentStepState.Waiting : PaymentShipmentStepState.NeedsDecision,
            Reason = reason,
            Attempts = 0,
            NextAttemptAt = reason is null ? now : null,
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

    /// <summary><c>Confirmed</c> olayının <c>DetailsJson</c>'ından yalnız seçilen kayıtlar (<c>expectations[].id</c>); öbür
    /// anahtarlar okunmaz.</summary>
    private sealed record ConfirmedSelection(IReadOnlyList<ConfirmedSelection.Pick>? Expectations)
    {
        public sealed record Pick(Guid Id);
    }
}
