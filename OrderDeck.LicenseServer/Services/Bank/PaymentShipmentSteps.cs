using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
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
/// Geri alma yanıtının kargo alanları (<see cref="PaymentShipmentSteps.RevertEffectsAsync"/>; banka havalesi spec'i 2026-10-10 §11.2;
/// S3d planı Görev 8, Karar 13, 17): geri alma anındaki tahmin; son söz koşucunun olaylarınındır.
/// </summary>
/// <param name="ShipmentDecisionKept">Adımlardan birinin uyguladığı kargo kararı bir dosyada dönmeyecek görünüyor (sonradan dokunulmuş
/// ya da kargolanmış), kayıtsız adımda önceki hâlden yedek.</param>
/// <param name="Shipped">Adımlardan birinin kurduğu bağın dosyası kargolanmış.</param>
/// <param name="RecipientPaysFlagSet">Adımlardan birinin kart kararı <c>recipient-pays</c> vermiş ve kişinin alıcı-öder bayrağı ondan
/// önce kapalıymış (masaüstü bayrağı kurdu).</param>
public sealed record RevertEffects(bool ShipmentDecisionKept, bool Shipped, bool RecipientPaysFlagSet);

/// <summary>
/// Bir adımın kargo kararı kaydı (<see cref="PaymentShipmentSteps.ShippingRecordsAsync"/>; S3d planı Karar 17 a, d): olaylarındaki
/// etkiler ve alıcı-öder ipucu.
/// </summary>
/// <param name="Recorded">Adımın bir olayında (<c>ShipmentDecided</c> ya da <c>ShipmentDecisionApplied</c>) <c>effects</c> anahtarı
/// var (boş liste dahil). Yanlışsa adım kayıtsızdır: geri alma yanıtı önceki hâlden tahmin eder, koşucu dosyaya dokunmaz.</param>
/// <param name="EffectsNewestFirst">Etkiler, olayların yeniden eskiye sırasıyla (aynı olayın etkileri yazıldığı sırayla).</param>
/// <param name="RecipientPaysFlagSet">Adımın bir <c>ShipmentDecided</c>'ı <c>recipient-pays</c> ve <c>recipientPaysFlagBefore</c>
/// yanlış: masaüstü bayrağı decide başarısında kurdu (Karar 17 d).</param>
public sealed record StepShippingRecord(bool Recorded, IReadOnlyList<ShipmentEffect> EffectsNewestFirst, bool RecipientPaysFlagSet);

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
/// <para><b>Geri alma (§4.6.5, §11.2; S3b planı Görev 12, Karar 13; S3d planı Görev 8, Karar 13-17).</b> Onayın geri alınması ödemenin
/// açık adımlarını aynı SaveChanges'te <see cref="Revert"/> ile <c>Reverting</c> yapar; adımın kurduğu bağı commit'ten sonra koşucu
/// çözer ya da kapsayan adıma devreder, adımın uyguladığı kargo kararını kargolanmamış ve sonradan dokunulmamış dosyada geri çevirir
/// (soru 8 = 2; kayıt olaydadır, <see cref="ShippingRecordsAsync"/>), adımı <c>Closed</c> yapar. Geri alma yanıtının kargo alanları
/// <see cref="RevertEffectsAsync"/>'tendir (<see cref="Revert"/>'ten önce). Adım <c>Reverting</c>'te beklerken aynı ödeme ve müşteri
/// satırına yeni adım yazılabilir: tekil adım indeksi <c>Reverting</c> ve <c>Closed</c>'u süzer (geri alınan dekont yeniden
/// onaylanabilir).</para>
/// </summary>
public static class PaymentShipmentSteps
{
    /// <summary>Kişi yalnız asıl kayıtlardan (GUID) oluşur: GUID'siz sipariş müşterisi kişide sayılmaz (okuyucunun kuralı).</summary>
    private static readonly IReadOnlySet<string> NoRawMembers = new HashSet<string>(StringComparer.Ordinal);

    /// <summary><c>Confirmed</c> olayının <c>DetailsJson</c>'ı tel adlarıyla (karar servisinin yazdığı biçim).</summary>
    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Olayı olmayan ya da hiçbir olayında etki kaydı bulunmayan adımın kaydı.</summary>
    private static readonly StepShippingRecord Unrecorded = new(false, [], false);

    /// <summary><c>recipient-pays</c> kararının teli (kart kararının <c>decision</c>'ı).</summary>
    private static readonly string RecipientPaysWire = PaymentShipmentStepRules.Wire(PaymentShipmentStepDecision.RecipientPays);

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
        var recipientPaysQuestion = await RecipientPaysQuestionAsync(db, licenseId, person, units, settings, ct);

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
    /// Alıcı-öder sorusu (Karar 6; sınıf özeti, "Doğum"): kişinin herhangi bir asıl kaydındaki alıcı ödemeli bayrağı (izlemesiz) ve
    /// birim başına temsilcinin olgusu, verilen bugünkü kargo ayarıyla <see cref="PaymentShipmentStepRules.RecipientPaysQuestion"/>'a.
    /// Doğum ve kalkan <c>Shortage</c>'ın "öbür nedenler yeniden bakılır"ı (<see cref="ShortageTracker"/>, S3d Karar 19) aynı okumayı
    /// kullanır. Yazmaz.
    /// </summary>
    /// <param name="db">Bağlam.</param>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="person">Kişinin okuması (olgular ve asıl kayıtlar).</param>
    /// <param name="units">Seçimin birimleri (<see cref="PaymentAllocationWriter.ConfirmUnits"/>): temsilcileri okumadadır.</param>
    /// <param name="settings">Lisansın bugünkü kargo ayarı.</param>
    /// <param name="ct">İptal.</param>
    public static async Task<bool> RecipientPaysQuestionAsync(LicenseDbContext db, Guid licenseId, PersonExpectations person,
        IReadOnlyList<AllocationUnit> units, LicenseShippingSettingsStore.Snapshot settings, CancellationToken ct)
    {
        var personRecipientPays = await HasActiveRecipientPaysAsync(db, licenseId, person.Person.Members, ct);
        return PaymentShipmentStepRules.RecipientPaysQuestion(personRecipientPays,
            settings.FreeShippingThreshold, settings.Fee, units.Select(u => person.Facts[u.Representative]).ToList());
    }

    /// <summary>Alıcı ödemeli bayrağı açık, silinmemiş bir asıl üye var mı?</summary>
    internal static Task<bool> HasActiveRecipientPaysAsync(LicenseDbContext db, Guid licenseId,
        IReadOnlyCollection<Guid> members, CancellationToken ct)
    {
        if (members.Count == 0) return Task.FromResult(false);

        var ids = members.ToList();
        return db.WpfCustomerProjections.AsNoTracking()
            .AnyAsync(p => p.LicenseId == licenseId && ids.Contains(p.Id)
                && p.PurgedAt == null && p.RecipientPaysActive, ct);
    }

    /// <summary>
    /// Adımların dosyaları (5 dakikalık işin, <see cref="ShortageTracker"/>'ın, listenin <c>shipment</c>'ının ve <c>decide</c>'ın dosya
    /// yolunun tek kuralı, seçimi <see cref="StepFile"/>; koşucunun bağ eşitliği, S3d Görev 7, 9-11),
    /// <c>Excluded</c> olmayan satırlardan, sırayla: (1) kurduğu bağların dosyaları (satırın bağı siparişin bugünkü bağına eşit:
    /// koşucunun ve okuyucunun <c>SetBy</c> eşitliği, §4.6.5); yoksa (2) kümenin siparişlerinin bugünkü dosyaları (kalan ödemesiyle bağlı
    /// adımda "kümesinin başka adımca bağlandığı" dosya; mod Off push'unun başka dosyaya taşıdığı sipariş de buradan: push
    /// <c>ShipmentSetAt</c>'e dokunmaz, K4, satır eski dosyayı gösterir); o da yoksa (3) satırların kayıtlı bağı (kargoya verilirken
    /// iptal edilmiş siparişin bağı çözülür, <c>ShipmentShipping</c>). <c>ProposedShipmentId</c> okunmaz: yalnız son önerilen Id'nin
    /// izidir. Her adım için bir giriş (bilinmiyorsa boş). İzlemesiz okur.
    /// </summary>
    /// <param name="db">Bağlam.</param>
    /// <param name="stepIds">Adımlar.</param>
    /// <param name="ct">İptal.</param>
    public static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> StepFilesAsync(LicenseDbContext db,
        IReadOnlyList<Guid> stepIds, CancellationToken ct)
    {
        var rows = (await db.PaymentShipmentStepOrders.AsNoTracking()
                .Where(o => stepIds.Contains(o.StepId) && !o.Excluded)
                .Select(o => new StepRow(o.StepId, o.OrderId, o.BoundShipmentId, o.BoundSetAt))
                .ToListAsync(ct))
            .ToLookup(r => r.StepId);
        var orderIds = rows.SelectMany(g => g).Select(r => r.OrderId).Distinct().ToList();
        var orders = orderIds.Count == 0
            ? new Dictionary<Guid, OrderBond>()
            : await db.Orders.AsNoTracking()
                .Where(o => orderIds.Contains(o.Id))
                .Select(o => new OrderBond(o.Id, o.ShipmentId, o.ShipmentSetAt))
                .ToDictionaryAsync(o => o.Id, ct);

        return stepIds.Distinct().ToDictionary(id => id, id => FilesOf(rows[id], orders));
    }

    /// <summary>
    /// Adımın dosyası, <see cref="StepFilesAsync"/>'in dosyalarından: açık (<c>Pending</c>/<c>Held</c>) olanların en yenisi, açık yoksa
    /// en yenisi (<see cref="SalesCommandScope.NewestFirst"/>); dosya yoksa boş. Listenin <c>shipment</c>'ı, <c>decide</c>'ın dosya yolu
    /// ve <see cref="ShortageTracker"/> bunu okur (S3d Karar 22: liste doluysa seçimsiz nedende <c>decide</c> onun sürümünü ister):
    /// ayrı yazılan seçim ayrışınca masaüstünün listeden aldığı sürüm <c>decide</c>'da her denemede 409 <c>stale</c> alırdı.
    /// </summary>
    /// <param name="files">Adımın dosyaları (<see cref="StepFilesAsync"/>'in Id'leri; bulunanlar).</param>
    public static Shipment? StepFile(IEnumerable<Shipment> files)
    {
        var list = files.ToList();
        return SalesCommandScope.NewestFirst(list.Where(s => s.Status is ShipmentStatus.Pending or ShipmentStatus.Held)).FirstOrDefault()
               ?? SalesCommandScope.NewestFirst(list).FirstOrDefault();
    }

    /// <summary>
    /// <c>ShipmentStepChanged</c> olayı (S3d Karar 27; tek biçim): adım ve ödeme dolu, hareket ve müşteri boş, koşucunun aktörü
    /// (<c>System</c>/<c>Runner</c>); <c>DetailsJson</c> <c>{fromState, fromReason, state, reason, cause}</c>, hâl ve neden küçük harf
    /// kod, <paramref name="cause"/> küçük harf kebab (5 dakikalık işin <c>shipment-closed</c>'ı, <see cref="ShortageTracker"/>'ın
    /// <c>shortage-settled</c> ve <c>shortage-reopened</c>'ı). Yeni hâl ve neden adımın bugünkü değerleridir (çağıran önce yazar).
    /// Yalnız kod (§2.6). İzleyiciye eklenmez: çağıran ekler.
    /// </summary>
    /// <param name="step">Hâli değişmiş adım.</param>
    /// <param name="fromState">Önceki hâl.</param>
    /// <param name="fromReason">Önceki neden.</param>
    /// <param name="cause">Değişimin nedeni.</param>
    /// <param name="now">Olayın anı.</param>
    public static BankDecisionEvent StepChangedEvent(PaymentShipmentStep step, PaymentShipmentStepState fromState,
        PaymentShipmentStepReason? fromReason, string cause, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        LicenseId = step.LicenseId,
        CreatedAt = now,
        PaymentId = step.PaymentId,
        StepId = step.Id,
        ActorKind = BankDecisionActorKind.System,
        Surface = BankDecisionSurface.Runner,
        Action = BankDecisionActions.ShipmentStepChanged,
        RuleVersion = BankAutoApproveRule.Version,
        DetailsJson = JsonSerializer.Serialize(
            new StepChangedDetails(Code(fromState), fromReason is { } from ? Code(from) : null, Code(step.State),
                step.Reason is { } reason ? Code(reason) : null, cause),
            DetailsJsonOptions),
    };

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
    /// deneme geri almanın anı, deneme sayısı 0 (koşucu hemen alır), neden (<see cref="PaymentShipmentStep.Reason"/>) boşalır: eski
    /// <c>ModeOff</c>/<c>RetryExhausted</c> bekleyen sayılmasın, karar sorusu kalmasın (S3d planı Karar 13). Verilmiş karara ve donmuş
    /// siparişlere (bağ alanları dahil) dokunulmaz: kargo bağının çözülmesi ya da devri ve kargo kararının geri çevrilmesi koşucuda
    /// (S3d planı Görev 8, Karar 14-17; soru 8 = 2). Yanıtın kargo alanları için <see cref="RevertEffectsAsync"/> bundan ÖNCE çağrılır
    /// (önceki hâli okur).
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
            step.Reason = null;
            step.Version++;
            step.StateChangedAt = now;
            step.NextAttemptAt = now;
            step.Attempts = 0;
        }
    }

    /// <summary>
    /// Adımların kargo kararı kayıtları (S3d planı Karar 17 a, d; sınıf özeti, "Geri alma"): ödemenin adımlara bağlı
    /// <c>ShipmentDecided</c> (decide) ve <c>ShipmentDecisionApplied</c> (koşucunun saklı kararı uygulaması) olaylarından, yeniden
    /// eskiye (<c>CreatedAt</c>, sonra Id azalan). Kayıt <see cref="ShipmentDecisionEffects.TryRead"/> ile okunur: bir olayda
    /// <c>effects</c> anahtarı varsa adım kayıtlıdır; bozuk JSON ya da bozuk kayıt kayıtsız sayılır ve <paramref name="log"/>'a Error
    /// (yalnız olay ve adım Id'si) yazılır. Alıcı-öder ipucu yalnız <c>ShipmentDecided</c>'dan (<c>decision</c>
    /// <c>recipient-pays</c> ∧ <c>recipientPaysFlagBefore</c> yanlış), adımın <c>Decision</c>'ından asla: kararı düşmüş adımda
    /// (<c>NothingToBind</c>, kapanmış dosya) bayrak yine masaüstünde açık kalmıştır. İzlemesiz okur (<c>PaymentId</c> indeksi),
    /// yazmaz; sınıf statiktir, çağıran (koşucu, karar servisi) kendi günlüğünü geçirir.
    /// </summary>
    /// <param name="db">Bağlam.</param>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="paymentId">Adımların ödemesi.</param>
    /// <param name="stepIds">Adımlar.</param>
    /// <param name="log">Bozuk kaydın günlüğü.</param>
    /// <param name="ct">İptal.</param>
    /// <returns>Her adım için bir kayıt (olayı olmayan adım kayıtsız).</returns>
    public static async Task<IReadOnlyDictionary<Guid, StepShippingRecord>> ShippingRecordsAsync(LicenseDbContext db,
        Guid licenseId, Guid paymentId, IReadOnlyCollection<Guid> stepIds, ILogger log, CancellationToken ct)
    {
        var ids = stepIds.Distinct().ToList();
        var records = ids.ToDictionary(id => id, _ => Unrecorded);
        if (ids.Count == 0) return records;

        var events = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.PaymentId == paymentId && e.LicenseId == licenseId && e.StepId != null && ids.Contains(e.StepId.Value)
                        && (e.Action == BankDecisionActions.ShipmentDecided
                            || e.Action == BankDecisionActions.ShipmentDecisionApplied))
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
            .Select(e => new { e.Id, StepId = e.StepId!.Value, e.Action, e.DetailsJson })
            .ToListAsync(ct);
        foreach (var group in events.GroupBy(e => e.StepId))
        {
            var recorded = false;
            var flagSet = false;
            var effects = new List<ShipmentEffect>();
            foreach (var e in group)
            {
                bool hasEffects;
                IReadOnlyList<ShipmentEffect> read;
                bool setsFlag;
                try
                {
                    hasEffects = ShipmentDecisionEffects.TryRead(e.DetailsJson, out read);
                    var decided = e.Action == BankDecisionActions.ShipmentDecided && e.DetailsJson is not null
                        ? JsonSerializer.Deserialize<DecidedFlag>(e.DetailsJson, DetailsJsonOptions)
                        : null;
                    setsFlag = decided is { RecipientPaysFlagBefore: false }
                               && string.Equals(decided.Decision, RecipientPaysWire, StringComparison.Ordinal);
                }
                catch (JsonException)
                {
                    log.LogError(
                        "Kargo adımı {StepId}: olay {EventId} kargo kararının kaydı okunamadı (bozuk ayrıntı); kayıtsız sayıldı",
                        e.StepId, e.Id);
                    continue;
                }

                recorded |= hasEffects;
                flagSet |= setsFlag;
                effects.AddRange(read);
            }

            records[group.Key] = new StepShippingRecord(recorded, effects, flagSet);
        }

        return records;
    }

    /// <summary>
    /// Geri alma yanıtının kargo alanları (S3d planı Görev 8, Karar 13, 17; sınıf özeti, "Geri alma"): <see cref="Revert"/>'ten ÖNCE
    /// (adımlar önceki hâliyle), <c>ship</c> kilidi alınmadan, izlemesiz okumayla; geri alma ile koşu arasındaki yazım tahmini iki yönde
    /// değiştirebilir, son söz koşucunun olaylarınındır. <c>ShipmentDecisionKept</c>: kayıtlı adımda (<see cref="ShippingRecordsAsync"/>)
    /// adımın etkileri dosya başına <see cref="ShipmentDecisionEffects.Plan"/>'a güncel dosya satırlarıyla verilir (koşucunun kuralı:
    /// bulunmayan ya da müşterisi adımın asıl kaydına çözülmeyen dosya hâlsiz), sonuçlardan biri <c>Kept</c> ya da <c>Shipped</c> ise
    /// doğru; kayıtsız adımda yedek <see cref="PaymentShipmentStepRules.DecisionKept"/> (önceki hâl ve karar). <c>Shipped</c>: adımın
    /// kurduğu bağın (<c>Excluded</c> olmayan satırın bağı siparişinkine eşit) dosyası kargolanmış. <c>RecipientPaysFlagSet</c>:
    /// kayıtlardan (Karar 17 d). Yazmaz.
    /// </summary>
    /// <param name="db">Karar servisinin bağlamı (açık işlemde olabilir).</param>
    /// <param name="steps">Ödemenin açık (geri alınmakta ya da kapanmış olmayan) adımları, önceki hâlleriyle; hepsi aynı ödemenin.</param>
    /// <param name="log">Bozuk kaydın günlüğü (<see cref="ShippingRecordsAsync"/>).</param>
    /// <param name="ct">İptal.</param>
    /// <exception cref="ArgumentException">Adımlar farklı ödemelerin.</exception>
    public static async Task<RevertEffects> RevertEffectsAsync(LicenseDbContext db, IReadOnlyList<PaymentShipmentStep> steps,
        ILogger log, CancellationToken ct)
    {
        if (steps.Count == 0) return new RevertEffects(false, false, false);
        var licenseId = steps[0].LicenseId;
        var paymentId = steps[0].PaymentId;
        if (steps.Any(s => s.LicenseId != licenseId || s.PaymentId != paymentId))
            throw new ArgumentException("Geri alma yanıtının adımları tek ödemenin olmalı.", nameof(steps));

        var stepIds = steps.Select(s => s.Id).ToList();
        var records = await ShippingRecordsAsync(db, licenseId, paymentId, stepIds, log, ct);
        var rows = await db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(o => stepIds.Contains(o.StepId) && !o.Excluded && o.BoundShipmentId != null && o.BoundSetAt != null)
            .Select(o => new { o.OrderId, o.BoundShipmentId, o.BoundSetAt })
            .ToListAsync(ct);
        var orderIds = rows.Select(r => r.OrderId).Distinct().ToList();
        var orders = await db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.Id))
            .Select(o => new { o.Id, o.ShipmentId, o.ShipmentSetAt })
            .ToDictionaryAsync(o => o.Id, ct);
        var ownFiles = rows
            .Where(r => orders.TryGetValue(r.OrderId, out var o) && o.ShipmentId == r.BoundShipmentId && o.ShipmentSetAt == r.BoundSetAt)
            .Select(r => r.BoundShipmentId!.Value)
            .Distinct()
            .ToList();
        var fileIds = ownFiles
            .Concat(records.Values.SelectMany(r => r.EffectsNewestFirst).Select(e => e.ShipmentId))
            .Distinct()
            .ToList();
        var files = await db.Shipments.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && fileIds.Contains(s.Id))
            .Select(s => new { s.Id, s.CustomerId, s.Status, s.HeldAt, s.CommandedAt })
            .ToDictionaryAsync(s => s.Id, ct);
        var shipped = ownFiles.Any(id => files.TryGetValue(id, out var f) && f.Status == ShipmentStatus.Shipped);

        // Müşteri tek çözümle (koşucunun kuralı): dosyanın müşterisi adımın asıl kaydına çözülmezse dosya hâlsiz, karar durur.
        var canonical = await new CustomerIdResolver(db).CanonicalHexOfAsync(licenseId,
            steps.Select(s => s.CustomerKey).Concat(files.Values.Select(f => f.CustomerId)), ct);
        var kept = false;
        foreach (var step in steps)
        {
            var record = records[step.Id];
            if (!record.Recorded)
            {
                kept |= PaymentShipmentStepRules.DecisionKept(step.State, step.Decision);
                continue;
            }

            var customer = CustomerKeyOf(canonical[step.CustomerKey]);
            foreach (var byFile in record.EffectsNewestFirst.GroupBy(e => e.ShipmentId))
            {
                var current = files.TryGetValue(byFile.Key, out var f)
                              && string.Equals(CustomerKeyOf(canonical[f.CustomerId]), customer, StringComparison.Ordinal)
                    ? new ShipmentFileState(f.Status, f.HeldAt, f.CommandedAt)
                    : null;
                var plan = ShipmentDecisionEffects.Plan(byFile.Key, current, byFile.ToList(), DateTimeOffset.UtcNow);
                kept |= plan.Outcome is DecisionUndoOutcome.Kept or DecisionUndoOutcome.Shipped;
            }
        }

        return new RevertEffects(kept, shipped, records.Values.Any(r => r.RecipientPaysFlagSet));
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

    /// <summary>Bir adımın dosyaları, <see cref="StepFilesAsync"/>'in sırasıyla: kurduğu bağlar, kümenin bugünkü dosyaları, satırların
    /// kayıtlı bağı.</summary>
    private static IReadOnlyList<Guid> FilesOf(IEnumerable<StepRow> rows, IReadOnlyDictionary<Guid, OrderBond> orders)
    {
        var lines = rows.Select(r => (Row: r, Order: orders.GetValueOrDefault(r.OrderId))).ToList();
        var own = lines.Where(l => SetByStep(l.Row, l.Order)).Select(l => l.Row.BoundShipmentId!.Value).Distinct().ToList();
        if (own.Count > 0) return own;

        var current = lines.Where(l => l.Order?.ShipmentId is not null).Select(l => l.Order!.ShipmentId!.Value).Distinct().ToList();
        if (current.Count > 0) return current;

        return lines.Where(l => l.Row.BoundShipmentId is not null).Select(l => l.Row.BoundShipmentId!.Value).Distinct().ToList();
    }

    /// <summary>Satırın bağı siparişin bugünkü bağı mı: adımın kurduğu bağ (§4.6.5'in eşitliği; koşucunun ve okuyucunun
    /// <c>SetBy</c>'ı). Bulunmayan siparişte hayır.</summary>
    private static bool SetByStep(StepRow row, OrderBond? order) =>
        order is not null
        && row.BoundShipmentId is not null && row.BoundShipmentId == order.ShipmentId
        && row.BoundSetAt is not null && row.BoundSetAt == order.ShipmentSetAt;

    /// <summary>Hâlin ya da nedenin küçük harf kodu (olayların tel kuralı).</summary>
    private static string Code(Enum value) => value.ToString().ToLowerInvariant();

    /// <summary>Donmuş kümenin bir siparişi: müşteri satırı, onu içeren seçilenlerin en yenisi ve onay anındaki fiyat.</summary>
    private sealed record FrozenOrder(Guid OrderId, string CustomerKey, Guid RecordId, decimal Price);

    /// <summary>Adımın <c>Excluded</c> olmayan satırının sipariş ve bağ alanları (<see cref="StepFilesAsync"/>).</summary>
    private sealed record StepRow(Guid StepId, Guid OrderId, Guid? BoundShipmentId, DateTimeOffset? BoundSetAt);

    /// <summary>Siparişin bugünkü bağı (<see cref="StepFilesAsync"/>).</summary>
    private sealed record OrderBond(Guid Id, Guid? ShipmentId, DateTimeOffset? ShipmentSetAt);

    /// <summary><c>ShipmentStepChanged</c> olayının <c>DetailsJson</c>'ı (<see cref="StepChangedEvent"/>): önceki ve yeni hâl ile neden
    /// (küçük harf kod) ve değişimin nedeni. Yalnız kod (§2.6).</summary>
    private sealed record StepChangedDetails(string FromState, string? FromReason, string State, string? Reason, string Cause);

    /// <summary>Kart kararının (<c>ShipmentDecided</c>) <c>DetailsJson</c>'ından yalnız karar ve kişinin alıcı-öder bayrağının
    /// karardan önceki değeri (Karar 17 d); öbür anahtarlar okunmaz.</summary>
    private sealed record DecidedFlag(string? Decision, bool? RecipientPaysFlagBefore);

    /// <summary><c>Confirmed</c> olayının <c>DetailsJson</c>'ından yalnız seçilen kayıtlar (<c>expectations[].id</c>); öbür
    /// anahtarlar okunmaz.</summary>
    private sealed record ConfirmedSelection(IReadOnlyList<ConfirmedSelection.Pick>? Expectations)
    {
        public sealed record Pick(Guid Id);
    }
}
