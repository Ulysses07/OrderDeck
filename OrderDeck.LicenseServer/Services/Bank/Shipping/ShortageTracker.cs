using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// <c>Shortage</c> kargo sorusu isteğin kalanını izler (banka havalesi spec'i 2026-10-10 §4.6.1-3 son paragrafı, §18.10; S3d planı
/// Görev 9, Karar 19, 20; Görev 6 karşı denetiminin sözleşmeleri). İzlemeseydi 500 + 80 ödeyen müşterinin ilk adımı kartta "kargo
/// eksik" diye kalır, "Alıcı öder" denince ödenmiş kargo bir daha istenirdi. Kaydetmez: izleyiciye yazar, çağıranın kaydı (karar
/// servisinin tek SaveChanges'i, 5 dakikalık işin küçük kaydı, koşucunun denemesi) kaydeder; adım jetonla
/// (<see cref="PaymentShipmentStep.Version"/>) yazılır.
///
/// <para><b>Kişi ve birimler.</b> Kişi adımın müşteri satırının asıl kaydının kişisidir (okuyucunun kuralı,
/// <see cref="PaymentExpectationReader.ReadAsync"/>; GUID'siz yerel müşteride kişi yoktur, kalan bilinmez). Adımın seçtiği birimler
/// ödemenin canlı (<c>Reverting</c>/<c>Closed</c> olmayan) adımlarının bütün satırlarındaki kayıtların birimleridir (S3d Karar 1:
/// <c>Shortage</c> yalnız seçimi baştan sona kira + <c>session:</c> olan onayda doğar ve kalanı 0'ın üstündeki her birimin donmuş
/// satırı vardır). Kayıt okumanın tahsis görüntüsündeyse (<see cref="PersonExpectations.Allocation"/>) birimi oradandır; değilse
/// (aynı kapsamın daha yeni isteği onu "en yeni"den düşürdü, kayıt vazgeçildi) kişinin kaydıysa ve kapsamı okumanın bir kişi×kapsam
/// birimiyse o birimdir (birim kişi×kapsamdır: kalanı kapsamın en yeni isteğinin etkin tutarından ve kapsamın bütün tahsislerinden).
/// Birimin kalanı "Evet"in birimiyle aynı temsilciden (<see cref="PaymentAllocationWriter.ConfirmUnits"/>: seçilen satırların en
/// yenisi; yalnız kapsamdan bulunan birimde kapsamın en yeni satırı). Bir kayıt hiçbir birime bağlanamazsa (okuyucunun 20 kapsam ve süre
/// sınırının dışında, Birleştir/Ayır kapsamının okunmayan kaydı, başka kişinin kaydı) birim bilinmiyor sayılır: soru kalkmaz
/// (temkinli), saklı karar uygulanır; yeniden sormada o kayıt hiçbir birimi seçmiş sayılmaz (kalanı bilinmeyen birimde büyüme
/// görülmez).</para>
///
/// <para><b>Kalkma (Karar 19).</b> Ödemenin seçtiği her birimin kalanı 0 ya da altında. Yerleri: tahsis ("Evet" ve bayrak açıkken
/// dekont onayının tahsisi; <see cref="LiftOnAllocationAsync"/>, aynı SaveChanges: kalan adımın kişisinin jetondan sonraki okumasının
/// birim kalanına bu yazımın kaydedilmemiş tahsisi eklenerek; çağıranın ödeme öncesi okuması yalnız aday ödemeleri seçer), 5 dakikalık
/// iş (<see cref="LiftSettledAsync"/>: kümenin değişmesi, iptal ve fiyat indirimi; ödeme başına bir okuma) ve <c>decide</c> (Karar 20,
/// Görev 11; <see cref="LiftIfSettledAsync"/>). Kalkınca öbür nedenler yeniden bakılır: alıcı-öder sorusu tutarsa
/// (<see cref="PaymentShipmentSteps.RecipientPaysQuestionAsync"/>, lisansın bugünkü ayarıyla) adım <c>RecipientPays</c> ile sorulur:
/// bağsızsa <c>NeedsDecision</c>, bağlıysa yalnız dosyası açıkken <c>BoundNeedsDecision</c> ((d)'nin dosya koşulu). Yoksa bağlı adım
/// koşucunun (d) kuralıyla (<see cref="PaymentShipmentStepRules.AsksThreshold"/>; adımın dosyası açık, havuz müşteri satırının
/// <c>Pending</c>/<c>Held</c> dosyaları, ayar ve havuz kilitsiz okunur, yalnız soru doğurur) <c>Bound</c> ya da
/// <c>BoundNeedsDecision(Threshold)</c>; bağsız adım <c>Waiting</c>, sıradaki deneme ve hâl anı kaldırmanın anı (tetik çağıranındır).
/// "Bağlı" adım hâlidir: <c>Bound</c>/<c>BoundNeedsDecision</c> (kalan ödemesiyle bağlı, satırları bağsız adım dahil). Koşucu
/// <c>Bound</c> adımı işlemez, eşik burada sorulmazsa kaybolurdu; bağlı adımı <c>Waiting</c>'e döndürmek ise uygulanmış kararı saklı
/// sanıp yeniden uygulatırdı (Karar 13). Bağlı adımın sorusu dosyasınındır: kapanmış (alıcı ödemeli ya da kargolanmış) dosyaya karar
/// uygulanamaz, alıcı-öder orada sorulmaz (geri almanın yeniden sorması yalnız kargolanmış dosyayı atlar: alıcı ödemeli dosyalı adım da
/// buraya gelir). Soru açıkken dosya sonradan kapanırsa (kargolandı ya da masaüstünde "Alıcı öder") 5 dakikalık işin kapanış kuralı
/// onu da kaldırır, adım <c>Bound</c> olur (kontrolcü kararı 5; <see cref="PaymentShipmentStepJob"/>, "Kapanmış dosyada karar
/// sorusu").</para>
///
/// <para><b>Saklı karar da düşer (Karar 19; Görev 6 karşı denetiminin F1'i).</b> <c>Waiting</c>/<c>SessionLive</c> adımda saklanmış
/// karar <c>Shortage</c>'a verilmişse (adımın son <c>ShipmentDecided</c> olayının <c>ReasonCode</c>'u <c>Shortage</c>: kart kararı
/// yanıtladığı nedeni enum adıyla yazar) koşucu onu her uygulamadan önce kalanı yeniden okutur (<see cref="LiftIfSettledAsync"/>):
/// kalan 0 ya da altındaysa karar boşalır, hâli koşucu kurar ("kalkınca" dalı, <see cref="AsksRecipientPaysAsync"/> ve (d)). Okunmayan
/// birimde ve başka nedene verilmiş kararda karar uygulanır. Bekleyen sayılmayan bu adımı tahsis ve iş taramaz: karar yalnız
/// uygulanırken etkilidir. Okuma denemenin bellekteki bağlarını bindirmeyle görür (kontrolcü kararı 4;
/// <see cref="ExpectationStepOverlay"/>): koşucunun (c) yolunda deneme adımın satırlarını bu okumadan önce bağlar ama kaydetmez
/// (Karar 17 a: <c>Collect</c> kayıttan önce kalır); okuyucu adımın veritabanındaki satırları yerine bellektekileri okur, bağlı satırın
/// onay fiyatı etkin tutara girer (Karar 8e). Bindirmesiz okuma onaydan önce indirilip sonra yeniden artan fiyatta kalanı yüksek okur,
/// karar uygulanır, müşteri ödediği kargoyu kapıda bir daha öderdi. "Kalkınca" dalının alıcı-öder sorusu da aynı bindirmeyle okunur.
/// Tahsis, iş ve yeniden sorma bindirmesiz okur: orada kaydedilmemiş bağ yoktur.</para>
///
/// <para><b>Yeniden sorma (Karar 19; §4.6.5).</b> Onayın geri alınması ya da tek tahsisin geri alınması
/// (<see cref="ReaskOnReversalAsync"/>; geri alınan tahsisler izlenmiş, kaydedilmemiştir: okuyucu "önce"yi görür, kalan = önceki +
/// geri alınan) bir birimin kalanını büyütüp 0'ın üstünde bırakınca (−100 → −20 eksik değildir) o birimi seçmiş, başka ödemenin,
/// dosyası kargolanmamış canlı adımı <c>Shortage</c> ile sorulur: bağlıysa <c>BoundNeedsDecision</c>, değilse <c>NeedsDecision</c>
/// (saklı karar düşer, sıradaki deneme ve deneme sayısı sıfırlanır). <c>OrderSetUnknown</c>/<c>OrdersChanged</c>/<c>NothingToBind</c>
/// bekleyen adım korunur (sipariş sorusu <c>Shortage</c>'tan önce gelir; <c>NothingToBind</c>'in donmuş kümesi zaten düşmüştür);
/// <c>RecipientPays</c> ve <c>Threshold</c>'un yerine geçer. Jeton koşulsuz + 1 (zaten <c>Shortage</c> soran adımda da: işin bayat
/// okumayla kaldırması jetonda düşer); olay yalnız hâl ya da neden değişince. Kişi geri alınan tahsisin kaydının üyelerinin asıl
/// kayıtlarının kişisidir; aday adımlar o kişinin kayıtlarından bulunur. İptalin geri alınması soru doğurmaz.</para>
///
/// <para><b>Okuma sırası (Karar 19: "Version koşulsuz + 1 (işin bayat okumayla kaldırması jetonda düşer)").</b> Kaldırma kararının
/// kalanı her yolda adım izlenerek yüklendikten (jeton) SONRA okunur: 5 dakikalık iş adımları yükleyip okur, koşucu adımı kilit
/// altında okuduktan sonra okutur, tahsis aday ödemenin adımının kişisini yeniden okur. RCSI'da her deyim kendi başındaki commit'leri
/// görür: jetondan önce commit eden geri alma okumada görünür, sonrakini jeton düşürür (yeniden sorma jetonu koşulsuz artırır). Karar
/// kilidi paylaşımlıdır, iki yazarı sıralamaz: tahsis "Evet"in ödeme öncesi okumasıyla karar verseydi, o okumayla adımın yüklenmesi
/// arasında commit eden başka birimin geri alınması kaçar, adım yeni jetonla yüklendiği için kayıt geçer, koşucu ödenmemiş birimin
/// siparişlerini bağlardı (yeniden soran yol kalmazdı).</para>
///
/// <para><b>Adımın dosyası</b> işin ve koşucunun tek kuralıdır (<see cref="PaymentShipmentSteps.StepFilesAsync"/>: kendi bağları,
/// yoksa kümenin bugünkü dosyaları, yoksa satırların kayıtlı bağı; <c>ProposedShipmentId</c> asla): açık olanların en yenisi, açık yoksa
/// en yenisi. Kalan ödemesinin kendi bağı olmayan adımında bu kümenin dosyasıdır.</para>
///
/// <para><b>Olay ve kalan.</b> Hâl değişiminin olayı <c>ShipmentStepChanged</c> (<see cref="PaymentShipmentSteps.StepChangedEvent"/>:
/// koşucunun aktörü, yalnız kod), <c>cause</c> kaldırmada <see cref="SettledCause"/>, yeniden sormada <see cref="ReopenedCause"/>.
/// Kalan ayrı hesaplanmaz: okuyucunun birim satırının etkin tutarı ve parası gelmiş tahsisleri, bu yazımın tahsis farkı eklenerek
/// <see cref="PaymentExpectationMath.Remaining"/> ile (ödemesiz türler S5'te).</para>
/// </summary>
public sealed class ShortageTracker(LicenseDbContext db, PaymentExpectationReader expectations, CustomerIdResolver customerIds)
{
    /// <summary><c>ShipmentStepChanged</c>'in nedeni: kalan kapandı, <c>Shortage</c> sorusu kalktı.</summary>
    public const string SettledCause = "shortage-settled";

    /// <summary><c>ShipmentStepChanged</c>'in nedeni: geri alma kalanı büyüttü, adım <c>Shortage</c> ile yeniden soruldu.</summary>
    public const string ReopenedCause = "shortage-reopened";

    /// <summary>
    /// Tahsiste kalkma (sınıf özeti, "Kalkma"): lisansın başka ödemelerinin bekleyen <c>Shortage</c> adımlarından birimleri bu yazımın
    /// tahsis aldığı birimlerden birini içeren ve bütün birimlerinin kalanı bu yazımla 0'a ya da altına inenler kalkar. Adımlar izlenerek
    /// yüklenir (jeton bu okumadandır), izleyiciye yazılır. Kalan jetondan SONRA okunur (sınıf özeti, "Okuma sırası"): aday ödeme başına
    /// adımın kişisi yeniden okunur, bu yazımın kaydedilmemiş tahsisi eklenir.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="person">Ödeyen kişinin ödeme öncesi okuması (tahsis yazılmadan, adımlar yüklenmeden önce): yalnız aday ödemeleri
    /// seçer (bu yazımın tahsis aldığı bir birimi seçmiş olanlar; birim üyeliği). Kalkma kararı ona dayanmaz: kalanı bayat olabilir.</param>
    /// <param name="lines">Bu yazımın tahsis satırları (<see cref="PaymentExpectationMath.AllocateConfirm"/>,
    /// <see cref="PaymentExpectationMath.AllocateReceipt"/>).</param>
    /// <param name="payingPaymentId">Tahsisi yazan ödeme: kendi adımları taranmaz.</param>
    /// <param name="now">Yazımın anı.</param>
    /// <param name="ct">İptal.</param>
    /// <returns><c>Waiting</c>'e dönen adımlar: çağıran commit'ten sonra kuyruklar.</returns>
    public async Task<IReadOnlyList<Guid>> LiftOnAllocationAsync(Guid licenseId, PersonExpectations person,
        IReadOnlyList<AllocationLine> lines, Guid payingPaymentId, DateTimeOffset now, CancellationToken ct)
    {
        if (lines.Count == 0) return [];
        var asking = await db.PaymentShipmentSteps
            .Where(s => s.LicenseId == licenseId && s.PaymentId != payingPaymentId
                        && (s.State == PaymentShipmentStepState.NeedsDecision || s.State == PaymentShipmentStepState.BoundNeedsDecision)
                        && s.Reason == PaymentShipmentStepReason.Shortage)
            .ToListAsync(ct);
        if (asking.Count == 0) return [];

        // Adaylar çağıranın okumasıyla seçilir (yalnız birim üyeliği, kalana bakılmaz): birimine dokunulmayan ödemede kişi yeniden
        // okunmaz.
        var map = await UnitMapAsync(db, customerIds, licenseId, person, ct);
        var added = AddedOf(lines, map);
        if (added.Count == 0) return [];

        var records = await RecordsOfPaymentsAsync(licenseId, asking.Select(s => s.PaymentId).Distinct().ToList(), ct);
        var waiting = new List<Guid>();
        foreach (var payment in asking.GroupBy(s => s.PaymentId))
        {
            if (!UnitsOf(person, map, records[payment.Key]).Units.Any(u => added.ContainsKey(u.Key))) continue;

            // Karar jetondan sonraki okumayla (Okuma sırası): ödeme öncesi okuma adımdan önceydi; aradaki geri alma başka birimin kalanını
            // büyütüp adımın jetonunu artırdıysa adım yeni jetonla yüklendi, bayat kalanla verilen karar kayıtta düşmezdi.
            var steps = payment.ToList();
            var fresh = await PersonOfAsync(steps[0], now, ct);
            if (fresh is null) continue;
            var freshMap = await UnitMapAsync(db, customerIds, licenseId, fresh, ct);
            var delta = AddedOf(lines, freshMap);
            var units = UnitsOf(fresh, freshMap, records[payment.Key]);
            if (!units.Units.Any(u => delta.ContainsKey(u.Key)) || !Settled(fresh, units, delta)) continue;
            await LiftAsync(steps, fresh, units, now, ct);
            waiting.AddRange(steps.Where(s => s.State == PaymentShipmentStepState.Waiting).Select(s => s.Id));
        }

        return waiting;
    }

    /// <summary>
    /// Geri almada yeniden sorma (sınıf özeti, "Yeniden sorma"): geri alınan tahsislerin birimlerinden kalanı 0'ın üstüne çıkanları seçmiş
    /// başka ödemelerin canlı adımları <c>Shortage</c> ile sorulur. Adımlar izlenerek yüklenir, izleyiciye yazılır.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="reversed">Geri alınan tahsisler: izlenmiş, <c>ReversedAt</c>'leri yazılmış, kaydedilmemiş (okuyucu "önce"yi
    /// görür).</param>
    /// <param name="revertedPaymentId">Geri alınan onayın ya da tahsisin ödemesi: kendi adımları sorulmaz.</param>
    /// <param name="now">Geri almanın anı.</param>
    /// <param name="ct">İptal.</param>
    public async Task ReaskOnReversalAsync(Guid licenseId, IReadOnlyList<PaymentExpectationAllocation> reversed,
        Guid revertedPaymentId, DateTimeOffset now, CancellationToken ct)
    {
        var paid = reversed.Where(a => a.Kind is PaymentAllocationKind.Payment or PaymentAllocationKind.OffBank).ToList();
        if (paid.Count == 0) return;

        foreach (var person in await PersonsOfRecordsAsync(licenseId, paid.Select(a => a.ExpectationId).Distinct().ToList(), now, ct))
        {
            var map = await UnitMapAsync(db, customerIds, licenseId, person, ct);
            var removed = paid
                .Where(a => map.ContainsKey(a.ExpectationId))
                .GroupBy(a => map[a.ExpectationId], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => -g.Sum(a => a.Amount), StringComparer.Ordinal);
            if (removed.Count == 0) continue;

            var unitRecords = map.Where(kv => removed.ContainsKey(kv.Value)).Select(kv => kv.Key).ToList();
            var paymentIds = await db.PaymentShipmentStepOrders.AsNoTracking()
                .Where(o => o.LicenseId == licenseId && o.RecordId != null && unitRecords.Contains(o.RecordId.Value)
                            && o.Step.PaymentId != revertedPaymentId
                            && o.Step.State != PaymentShipmentStepState.Reverting && o.Step.State != PaymentShipmentStepState.Closed)
                .Select(o => o.Step.PaymentId)
                .Distinct()
                .ToListAsync(ct);
            if (paymentIds.Count == 0) continue;

            var records = await RecordsOfPaymentsAsync(licenseId, paymentIds, ct);
            var steps = await db.PaymentShipmentSteps
                .Where(s => s.LicenseId == licenseId && paymentIds.Contains(s.PaymentId)
                            && s.State != PaymentShipmentStepState.Reverting && s.State != PaymentShipmentStepState.Closed)
                .ToListAsync(ct);
            foreach (var payment in steps.GroupBy(s => s.PaymentId))
            {
                var units = UnitsOf(person, map, records[payment.Key]);
                if (!units.Units.Any(u => removed.TryGetValue(u.Key, out var delta) && RemainingAfter(person, u, delta) is > 0m))
                    continue;
                foreach (var step in payment) await ReaskAsync(step, now, ct);
            }
        }
    }

    /// <summary>
    /// Adımın kalanını yeniden okur (sınıf özeti; <c>decide</c> ve koşucunun saklı karar uygulaması; 5 dakikalık iş ödeme başına
    /// <see cref="LiftSettledAsync"/> ile). Bekleyen <c>Shortage</c> adımında kalan kapandıysa adım kalkar ("Kalkma"; olay yazılır).
    /// <c>Waiting</c> adımda yalnız <c>Shortage</c>'a verilmiş saklı kararı boşaltır, hâli koşucu kurar ("Saklı karar da düşer"). Öbür
    /// adımlarda hiçbir şey yapmaz. Okuma her çağrıda adımın bellekteki satırlarını bindirir (<see cref="OverlayOfAsync"/>; kontrolcü
    /// kararı 4): koşucunun denemesi satırları bu okumadan önce bellekte bağlar, kaydetmez (Karar 17 a); kaydedilmemiş değişiklik yoksa
    /// okuma veritabanınınkiyle aynıdır. İzlenen adıma yazar.
    /// </summary>
    /// <param name="tracked">İzlenen adım.</param>
    /// <param name="now">Okumanın ve yazımın anı.</param>
    /// <param name="ct">İptal.</param>
    /// <returns>Kalan kapandı ve adım kalktı (ya da saklı kararı düştü).</returns>
    public async Task<bool> LiftIfSettledAsync(PaymentShipmentStep tracked, DateTimeOffset now, CancellationToken ct)
    {
        if (tracked.State != PaymentShipmentStepState.Waiting)
            return IsAskingShortage(tracked)
                   && (await LiftSettledCoreAsync([tracked], now, await OverlayOfAsync(tracked, ct), ct)).Count > 0;
        if (tracked.Decision is null || !await DecidedForShortageAsync(tracked, ct)) return false;

        var person = await PersonOfAsync(tracked, now, ct, await OverlayOfAsync(tracked, ct));
        if (person is null) return false;
        var units = await UnitsOfPaymentAsync(tracked, person, ct);
        if (!Settled(person, units, null)) return false;

        tracked.Decision = null;
        return true;
    }

    /// <summary>
    /// Bir ödemenin bekleyen <c>Shortage</c> adımlarını kaldırmayı dener (sınıf özeti, "Kalkma"; 5 dakikalık iş): okuyucu bir kez okunur
    /// (ilk adımın kişisi), ödemenin birimlerinin hepsinin kalanı kapandıysa hepsi kalkar. Bekleyen <c>Shortage</c> olmayan adım atlanır.
    /// İzlenen adımlara yazar.
    /// </summary>
    /// <param name="tracked">İzlenen adımlar, hepsi aynı ödemenin.</param>
    /// <param name="now">Okumanın ve yazımın anı.</param>
    /// <param name="ct">İptal.</param>
    /// <returns>Kalkan adımlar.</returns>
    /// <exception cref="ArgumentException">Adımlar farklı ödemelerin.</exception>
    public Task<IReadOnlyList<Guid>> LiftSettledAsync(IReadOnlyList<PaymentShipmentStep> tracked, DateTimeOffset now,
        CancellationToken ct) =>
        LiftSettledCoreAsync(tracked, now, overlay: null, ct);

    /// <summary><see cref="LiftSettledAsync"/>'in gövdesi; okuma verilen bindirmeyle (<see cref="LiftIfSettledAsync"/>'in izlenen
    /// adımı; 5 dakikalık işte boş: orada kaydedilmemiş bağ yok).</summary>
    private async Task<IReadOnlyList<Guid>> LiftSettledCoreAsync(IReadOnlyList<PaymentShipmentStep> tracked, DateTimeOffset now,
        ExpectationStepOverlay? overlay, CancellationToken ct)
    {
        var asking = tracked.Where(IsAskingShortage).ToList();
        if (asking.Count == 0) return [];
        var first = asking[0];
        if (asking.Any(s => s.LicenseId != first.LicenseId || s.PaymentId != first.PaymentId))
            throw new ArgumentException("Kaldırılacak adımlar tek ödemenin olmalı.", nameof(tracked));

        var person = await PersonOfAsync(first, now, ct, overlay);
        if (person is null) return [];
        var units = await UnitsOfPaymentAsync(first, person, ct);
        if (!Settled(person, units, null)) return [];

        await LiftAsync(asking, person, units, now, ct);
        return asking.Select(s => s.Id).ToList();
    }

    /// <summary>
    /// Kalkan <c>Shortage</c>'tan sonra alıcı-öder sorusu tutuyor mu (sınıf özeti, "Kalkma"; koşucu saklı kararı düşürdükten sonra
    /// "kalkınca" dalında sorar): adımın kişisi ve ödemenin birimleriyle, lisansın bugünkü ayarıyla. Kişi yoksa hayır. Dosyaya bakmaz:
    /// bağlı adımda sorunun yalnız açık dosyada sorulması çağıranındır (koşucunun verdiği dosya açıktır). Okuma
    /// <see cref="LiftIfSettledAsync"/> gibi adımın bellekteki satırlarını bindirir (kontrolcü kararı 4): sonuç bağa bağlıdır, çünkü
    /// istekte ücret istenmemiş kayıtta ücret etkin tutarın sayılan toplamından doğar (Karar 6: doğup ödenen ücret "istenip ödenmiş"
    /// sayılır) ve denemenin bellekte bağladığı satırın onay fiyatı o toplamı eşiğin altına indirebilir. Yazmaz.
    /// </summary>
    /// <param name="step">İzlenen adım.</param>
    /// <param name="now">Okumanın anı.</param>
    /// <param name="ct">İptal.</param>
    public async Task<bool> AsksRecipientPaysAsync(PaymentShipmentStep step, DateTimeOffset now, CancellationToken ct)
    {
        var person = await PersonOfAsync(step, now, ct, await OverlayOfAsync(step, ct));
        if (person is null) return false;
        var units = await UnitsOfPaymentAsync(step, person, ct);
        var settings = await LicenseShippingSettingsStore.ReadAsync(db, step.LicenseId, ct);
        return await PaymentShipmentSteps.RecipientPaysQuestionAsync(db, step.LicenseId, person, units.Units, settings, ct);
    }

    /// <summary>Kalkan adımların yeni hâli (sınıf özeti, "Kalkma"): alıcı-öder sorusu (bağlı adımda yalnız dosyası açıkken), yoksa
    /// bağlı adımda (d), bağsız adımda <c>Waiting</c>; hâl anı, jeton + 1, olay.</summary>
    private async Task LiftAsync(IReadOnlyList<PaymentShipmentStep> steps, PersonExpectations person, PaymentUnits units,
        DateTimeOffset now, CancellationToken ct)
    {
        var licenseId = steps[0].LicenseId;
        var settings = await LicenseShippingSettingsStore.ReadAsync(db, licenseId, ct);
        var recipientPays = await PaymentShipmentSteps.RecipientPaysQuestionAsync(db, licenseId, person, units.Units, settings, ct);
        foreach (var step in steps)
        {
            var (fromState, fromReason) = (step.State, step.Reason);
            var bound = step.State == PaymentShipmentStepState.BoundNeedsDecision;
            // Bağlı adımın sorusu dosyasınındır: kapanmış (alıcı ödemeli ya da kargolanmış) dosyaya karar uygulanamaz; alıcı-öder de
            // (d) gibi yalnız açık dosyada sorulur.
            var file = bound ? await StepFileAsync(step, ct) : null;
            var fileOpen = file is not null && IsOpen(file);
            if (recipientPays && (!bound || fileOpen))
            {
                step.State = bound ? PaymentShipmentStepState.BoundNeedsDecision : PaymentShipmentStepState.NeedsDecision;
                step.Reason = PaymentShipmentStepReason.RecipientPays;
                step.NextAttemptAt = null;
            }
            else if (bound)
            {
                var asks = PaymentShipmentStepRules.AsksThreshold(step.Decision, fileOpen, await PoolAsync(step, file, ct), settings);
                step.State = asks ? PaymentShipmentStepState.BoundNeedsDecision : PaymentShipmentStepState.Bound;
                step.Reason = asks ? PaymentShipmentStepReason.Threshold : null;
                step.NextAttemptAt = null;
            }
            else
            {
                step.State = PaymentShipmentStepState.Waiting;
                step.Reason = null;
                step.NextAttemptAt = now;
                step.Attempts = 0;
            }

            step.StateChangedAt = now;
            step.Version++;
            db.BankDecisionEvents.Add(PaymentShipmentSteps.StepChangedEvent(step, fromState, fromReason, SettledCause, now));
        }
    }

    /// <summary>Bir adımın yeniden sorulması (sınıf özeti, "Yeniden sorma"): korunan sipariş soruları ve kargolanmış dosya atlanır;
    /// jeton koşulsuz + 1, hâl ya da neden değiştiyse hâl anı ve olay.</summary>
    private async Task ReaskAsync(PaymentShipmentStep step, DateTimeOffset now, CancellationToken ct)
    {
        if (step.State is PaymentShipmentStepState.NeedsDecision or PaymentShipmentStepState.BoundNeedsDecision
            && step.Reason is PaymentShipmentStepReason.OrderSetUnknown or PaymentShipmentStepReason.OrdersChanged
                or PaymentShipmentStepReason.NothingToBind)
            return;
        if (await StepFileAsync(step, ct) is { Status: ShipmentStatus.Shipped }) return;

        var (fromState, fromReason) = (step.State, step.Reason);
        var bound = step.State is PaymentShipmentStepState.Bound or PaymentShipmentStepState.BoundNeedsDecision;
        step.State = bound ? PaymentShipmentStepState.BoundNeedsDecision : PaymentShipmentStepState.NeedsDecision;
        step.Reason = PaymentShipmentStepReason.Shortage;
        step.NextAttemptAt = null;
        if (!bound)
        {
            step.Decision = null;
            step.Attempts = 0;
        }

        step.Version++;
        if (step.State == fromState && step.Reason == fromReason) return;
        step.StateChangedAt = now;
        db.BankDecisionEvents.Add(PaymentShipmentSteps.StepChangedEvent(step, fromState, fromReason, ReopenedCause, now));
    }

    /// <summary>Adımın kişisinin okuması (sınıf özeti, "Kişi ve birimler"): müşteri satırının asıl kaydının kişisi; GUID'siz yerel
    /// müşteride boş. Bindirme verilirse okuyucuya geçer (<see cref="OverlayOfAsync"/>).</summary>
    private async Task<PersonExpectations?> PersonOfAsync(PaymentShipmentStep step, DateTimeOffset now, CancellationToken ct,
        ExpectationStepOverlay? overlay = null)
    {
        var canonical = (await customerIds.CanonicalHexOfAsync(step.LicenseId, [step.CustomerKey], ct))[step.CustomerKey];
        return PaymentPersonKey.TryParseGuid(canonical, out var id)
            ? await expectations.ReadAsync(step.LicenseId, id, 0m, now, ct, overlay)
            : null;
    }

    /// <summary>
    /// İzlenen adımın bindirmesi (sınıf özeti, "Saklı karar da düşer"; kontrolcü kararı 4): bellekteki bütün satırları bugünkü
    /// hâlleriyle (sipariş, kayıt, onay fiyatı, bağ), canlılık adımın bugünkü hâlinden (<c>Reverting</c>/<c>Closed</c> değil).
    /// Satırlar yüklenmemişse önce yüklenir: eksik bindirme adımın veritabanındaki satırlarını okumadan düşürürdü. Kaydedilmemiş
    /// değişiklik yoksa okuma veritabanınınkiyle aynıdır.
    /// </summary>
    private async Task<ExpectationStepOverlay> OverlayOfAsync(PaymentShipmentStep tracked, CancellationToken ct)
    {
        var rows = db.Entry(tracked).Collection(s => s.Orders);
        if (!rows.IsLoaded) await rows.LoadAsync(ct);
        var live = tracked.State is not (PaymentShipmentStepState.Reverting or PaymentShipmentStepState.Closed);
        return new ExpectationStepOverlay(tracked.Id, tracked.Orders
            .Select(o => new ExpectationStepOrder(o.OrderId, o.RecordId, o.PriceAtApproval, o.BoundShipmentId, o.BoundSetAt, live))
            .ToList());
    }

    /// <summary>Kayıtların kişileri (sınıf özeti, "Yeniden sorma"): kayıtların üyelerinin asıl kayıtları, kişi başına bir okuma.</summary>
    private async Task<IReadOnlyList<PersonExpectations>> PersonsOfRecordsAsync(Guid licenseId, IReadOnlyList<Guid> recordIds,
        DateTimeOffset now, CancellationToken ct)
    {
        var members = await db.PaymentRequestMembers.AsNoTracking()
            .Where(m => m.LicenseId == licenseId && recordIds.Contains(m.RecordId))
            .Select(m => m.WpfCustomerId)
            .Distinct()
            .ToListAsync(ct);
        var ids = members
            .Select(m => PaymentPersonKey.TryParseGuid(m, out var id) ? id : (Guid?)null)
            .OfType<Guid>()
            .ToList();
        var persons = new List<PersonExpectations>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in (await customerIds.CanonicalOfAsync(licenseId, ids, ct)).Values.Distinct())
            if (keys.Add((await expectations.PersonOfAsync(licenseId, root, ct)).PersonKey))
                persons.Add(await expectations.ReadAsync(licenseId, root, 0m, now, ct));
        return persons;
    }

    /// <summary>
    /// Kaydın birimi (sınıf özeti, "Kişi ve birimler"): okumanın tahsis görüntüsündeki kayıtlar kendi birimleriyle; kişinin öbür kayıtları
    /// (her hâlde) kapsamı okumanın bir kişi×kapsam birimiyse o birimle. Kargo listesinin borcu (<see cref="ShippingStepReader"/>,
    /// <c>debt</c>) onayın seçimini aynı kuralla birimlere bağlar: liste ile izleyici aynı birimi ve kalanı okur. İzlemesiz okur.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<Guid, string>> UnitMapAsync(LicenseDbContext db, CustomerIdResolver customerIds,
        Guid licenseId, PersonExpectations person, CancellationToken ct)
    {
        var map = person.Allocation.ToDictionary(r => r.RecordId, r => r.UnitKey);
        var units = person.Allocation.Select(r => r.UnitKey).ToHashSet(StringComparer.Ordinal);
        var others = (await PaymentExpectationReader.MemberRecordIdsAsync(db, new PaymentPersonResolver(db, customerIds), licenseId,
                person.Person.Members, ct))
            .Where(id => !map.ContainsKey(id))
            .ToList();
        if (others.Count == 0) return map;

        var scopes = await db.PaymentRequestRecords.AsNoTracking()
            .Where(r => r.LicenseId == licenseId && others.Contains(r.Id))
            .Select(r => new { r.Id, r.ScopeKey })
            .ToListAsync(ct);
        foreach (var record in scopes)
        {
            var scope = PaymentExpectationReader.ScopeOf(record.ScopeKey);
            if (units.Contains(scope)) map[record.Id] = scope;
        }

        return map;
    }

    /// <summary>Adımın ödemesinin birimleri (<see cref="UnitsOf"/>), kişinin okumasıyla.</summary>
    private async Task<PaymentUnits> UnitsOfPaymentAsync(PaymentShipmentStep step, PersonExpectations person, CancellationToken ct)
    {
        var map = await UnitMapAsync(db, customerIds, step.LicenseId, person, ct);
        var records = await RecordsOfPaymentsAsync(step.LicenseId, new[] { step.PaymentId }, ct);
        return UnitsOf(person, map, records[step.PaymentId]);
    }

    /// <summary>Ödemelerin canlı adımlarının satırlarındaki kayıtlar (sınıf özeti, "Kişi ve birimler"), ödeme başına. İzlemesiz
    /// okur.</summary>
    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> RecordsOfPaymentsAsync(Guid licenseId,
        IReadOnlyList<Guid> paymentIds, CancellationToken ct)
    {
        var rows = await db.PaymentShipmentStepOrders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && o.RecordId != null && paymentIds.Contains(o.Step.PaymentId)
                        && o.Step.State != PaymentShipmentStepState.Reverting && o.Step.State != PaymentShipmentStepState.Closed)
            .Select(o => new { o.Step.PaymentId, RecordId = o.RecordId!.Value })
            .ToListAsync(ct);
        var byPayment = rows.ToLookup(r => r.PaymentId, r => r.RecordId);
        return paymentIds.Distinct().ToDictionary(id => id, id => (IReadOnlyList<Guid>)byPayment[id].Distinct().ToList());
    }

    /// <summary>
    /// Ödemenin seçtiği birimler (sınıf özeti, "Kişi ve birimler"): kayıtların (burada ödemenin adımlarının satırlarındaki kayıtlar,
    /// kargo listesinin borcunda onayın seçimi) birimleri, "Evet"in birim kuralıyla (<see cref="PaymentAllocationWriter.ConfirmUnits"/>;
    /// yalnız kapsamdan bulunan birimin temsilcisi kapsamın en yeni satırı). Bir kayıt birime bağlanamadıysa, kayıt yoksa ya da birim
    /// <c>session:</c> değilse eksiktir (kalan bilinmez).
    /// </summary>
    internal static PaymentUnits UnitsOf(PersonExpectations person, IReadOnlyDictionary<Guid, string> map, IReadOnlyList<Guid> records)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var complete = records.Count > 0;
        foreach (var id in records)
            if (map.TryGetValue(id, out var key)) keys.Add(key);
            else complete = false;

        var direct = person.Allocation.Where(r => records.Contains(r.RecordId)).ToList();
        var chosen = direct.Select(r => r.RecordId).ToHashSet();
        foreach (var key in keys.Where(k => direct.All(r => r.UnitKey != k)))
            chosen.Add(person.Allocation.Where(r => r.UnitKey == key).OrderBy(r => r.RequestedAt).ThenBy(r => r.RecordId).Last().RecordId);
        var units = PaymentAllocationWriter.ConfirmUnits(person, chosen);
        return new PaymentUnits(units, complete && units.Count == keys.Count);
    }

    /// <summary>Kalkma ölçütü (sınıf özeti, "Kalkma"): birimler eksiksiz ve her birimin kalanı (bu yazımın farkıyla) 0 ya da
    /// altında.</summary>
    private static bool Settled(PersonExpectations person, PaymentUnits units, IReadOnlyDictionary<string, decimal>? delta) =>
        units.Complete && units.Units.All(u => RemainingAfter(person, u, delta?.GetValueOrDefault(u.Key) ?? 0m) is <= 0m);

    /// <summary>Bu yazımın tahsis farkı, okumanın birimleri başına (sınıf özeti, "Olay ve kalan"): birime bağlanamayan satır
    /// sayılmaz.</summary>
    private static Dictionary<string, decimal> AddedOf(IReadOnlyList<AllocationLine> lines, IReadOnlyDictionary<Guid, string> map) =>
        lines
            .Where(l => map.ContainsKey(l.RecordId))
            .GroupBy(l => map[l.RecordId], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Amount), StringComparer.Ordinal);

    /// <summary>Birimin kalanı, parası gelmiş tahsislerine <paramref name="paidDelta"/> eklenerek (sınıf özeti, "Olay ve kalan"):
    /// temsilcinin etkin tutarı ve birimin parası gelmiş tahsisleriyle <see cref="PaymentExpectationMath.Remaining"/>. Etkin tutar
    /// bilinmiyorsa boş.</summary>
    private static decimal? RemainingAfter(PersonExpectations person, AllocationUnit unit, decimal paidDelta)
    {
        var row = person.Allocation.First(r => r.RecordId == unit.Representative);
        return PaymentExpectationMath.Remaining(row.Effective,
        [
            new ExpectationAllocation(row.RecordId, PaymentAllocationKind.Payment, row.Paid + paidDelta, DateTimeOffset.MinValue, null),
        ]);
    }

    /// <summary>Adımın son kart kararı <c>Shortage</c>'a mı verildi (sınıf özeti, "Saklı karar da düşer"): en yeni
    /// <c>ShipmentDecided</c> olayının <c>ReasonCode</c>'u nedenin enum adı. İzlemesiz okur.</summary>
    private async Task<bool> DecidedForShortageAsync(PaymentShipmentStep step, CancellationToken ct)
    {
        var (licenseId, paymentId, stepId) = (step.LicenseId, step.PaymentId, step.Id);
        var answered = await db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.LicenseId == licenseId && e.PaymentId == paymentId && e.StepId == stepId
                        && e.Action == BankDecisionActions.ShipmentDecided)
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
            .Select(e => e.ReasonCode)
            .FirstOrDefaultAsync(ct);
        return string.Equals(answered, nameof(PaymentShipmentStepReason.Shortage), StringComparison.Ordinal);
    }

    /// <summary>Adımın dosyası (sınıf özeti, "Adımın dosyası"): tek kuralın dosyalarından açık olanların en yenisi, açık yoksa en yenisi;
    /// bilinmiyorsa boş. İzlemesiz okur.</summary>
    private async Task<Shipment?> StepFileAsync(PaymentShipmentStep step, CancellationToken ct)
    {
        var ids = (await PaymentShipmentSteps.StepFilesAsync(db, new[] { step.Id }, ct))[step.Id].ToList();
        if (ids.Count == 0) return null;
        var licenseId = step.LicenseId;
        var files = await db.Shipments.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && ids.Contains(s.Id))
            .ToListAsync(ct);
        return SalesCommandScope.NewestFirst(files.Where(IsOpen)).FirstOrDefault()
               ?? SalesCommandScope.NewestFirst(files).FirstOrDefault();
    }

    /// <summary>Müşteri satırının havuzu (koşucunun (d)'si): adımın müşterisinin asıl kaydının açık dosyaları ve açıksa adımın dosyası,
    /// tutarlarının toplamı. Kilitsiz, izlemesiz okur.</summary>
    private async Task<decimal> PoolAsync(PaymentShipmentStep step, Shipment? file, CancellationToken ct)
    {
        var licenseId = step.LicenseId;
        var customer = (await customerIds.CanonicalHexOfAsync(licenseId, [step.CustomerKey], ct))[step.CustomerKey];
        var open = await db.Shipments.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && s.CustomerId == customer
                        && (s.Status == ShipmentStatus.Pending || s.Status == ShipmentStatus.Held))
            .ToListAsync(ct);
        return (file is not null && IsOpen(file) ? open.Append(file) : open).DistinctBy(s => s.Id).Sum(s => s.CumulativeAmount);
    }

    private static bool IsAskingShortage(PaymentShipmentStep step) =>
        step.State is PaymentShipmentStepState.NeedsDecision or PaymentShipmentStepState.BoundNeedsDecision
        && step.Reason == PaymentShipmentStepReason.Shortage;

    private static bool IsOpen(Shipment shipment) => shipment.Status is ShipmentStatus.Pending or ShipmentStatus.Held;

    /// <summary>Ödemenin seçtiği birimler ve hepsinin okumada bulunup bulunmadığı (sınıf özeti, "Kişi ve birimler").</summary>
    internal sealed record PaymentUnits(IReadOnlyList<AllocationUnit> Units, bool Complete);
}
