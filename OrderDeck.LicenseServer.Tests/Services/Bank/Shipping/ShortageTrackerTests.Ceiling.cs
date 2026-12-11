using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// <see cref="ShortageTrackerTests"/>'in ücret tavanı kısmı (S3d kontrolcü kararı 11 eki (iv), kontrolcü kararı 13), InMemory; tohum ve
/// okuma yardımcıları ana dosyada. Ücretsiz istekte devir ücret doğurabiliyorsa yeniden sorma tavanla sorar; tavan devir sayılanı eşiğin
/// altına indiremiyorsa, ücret B okumasında zaten doğmuşsa ya da en küçük olası düşüş ücretten küçük değilse kurulmaz (fazla ödemiş
/// müşteriye sahte soru yok); düşüş siparişin B okumasındaki sayılanından ve en yakın alt adaydan, birimin düşüşü siparişlerin en
/// küçüğünden ölçülür; iç terim eşikle sınırlanır.
/// </summary>
public sealed partial class ShortageTrackerTests
{
    /// <summary>
    /// Ücretsiz istekte devir ücret doğurabiliyorsa yeniden sorma sorar (S3d kontrolcü kararı 11 eki (iv), ücret tavanı; iki çürütücünün
    /// major'ı). Örnek 2'nin sayıları: 4 IG + 2 TT × 100 (600, istekteki eşik 500, ücret 80: ücretsiz), bir IG onaydan önce iptal; P'nin
    /// IG ve TT adımı bağsız <c>Waiting</c> (TT onay fiyatı 80); X'in TT adımı TT siparişlerini onay fiyatı 100 ile bağlamış. Tahsisler P
    /// 500, X 20 (kalan −20). X geri alınınca düz okumada da B okumasında da kalan 0 (ürünler 500, eşikte, ücret yok); ama devir bağı P'nin
    /// TT satırına geçirecek (Karar 14'ün adayı, onay fiyatı 80 &lt; 100): en küçük aday onay fiyatıyla ürünler 460, eşiğin altında, 80
    /// ücret doğar. En küçük düşüş 100 − 80 = 20 (kontrolcü kararı 13): tavan min(600, max(500, min(500, 500 − 20) + 80)) = 560, kalan 60:
    /// P'nin iki adımı <c>Shortage</c> ile sorulur (<c>NeedsDecision</c>, jeton + 1, <c>shortage-reopened</c>). Gerçek son hâl: kalan 40.
    /// Tavan olmasaydı soru kaybolurdu (yeniden soran yol yok).
    /// </summary>
    [Fact]
    public async Task Yeniden_sormada_ucretsiz_istekte_devir_ucret_dogurabiliyorsa_sorar()
    {
        var kit = await BankKitAsync(_factory);
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 0m, igOrders: 4, cancelledIg: 1, paid: 500m, more: 0m);
        var (xStep, _) = await RunnerSeed.OtherPaymentBondAsync(kit, s.Tt, s.TtOrders, revert: false);
        var x = (await RunnerSeed.LoadStepAsync(kit, xStep)).PaymentId;
        await RunnerSeed.AllocateAsync(kit, x, s.Record, 20m, DateTimeOffset.UtcNow.AddHours(-1));
        var person = Guid.ParseExact(s.Ig, "N");
        (await AmountsAsync(_factory, kit, person, s.Record)).Should().Be(((decimal?)-20m, 0m),
            "ön koşul: X canlı (TT onay fiyatı 100), ürünler 500, ücret yok");
        var before = new Dictionary<Guid, PaymentShipmentStep>
        {
            [s.IgStep] = await RunnerSeed.LoadStepAsync(kit, s.IgStep),
            [s.TtStep] = await RunnerSeed.LoadStepAsync(kit, s.TtStep),
        };

        await ReaskRevertedAsync(_factory, kit, x);

        foreach (var (stepId, prior) in before)
        {
            var asked = await RunnerSeed.LoadStepAsync(kit, stepId);
            (asked.State, asked.Reason, asked.Version).Should().Be(
                (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, prior.Version + 1),
                "tavanın kalanı 60: devir ürünleri eşiğin altına indirip ücret doğurabilir");
            (await ChangesAsync(kit, stepId)).Should().Equal(new StepChange("waiting", null, "needsdecision", "shortage", Reopened));
        }
    }

    /// <summary>
    /// Ücretsiz istekte devir sayılanı eşiğin altına indiremiyorsa yeniden sorma sormaz: −100 → −20 eksik değildir (Karar 19; S3d
    /// kontrolcü kararı 11 eki (iv), tavanın daraltılması; iki çürütücünün major'ı). 6×100 (600, istekteki eşik 500, ücret 80: ücretsiz);
    /// X (80) altı siparişi onay fiyatı 100 ile bağlamış; P (520) kalan ödemesiyle <c>Bound</c>, satırları bağsız (onay fiyatı 100); bir
    /// sipariş iptal edildi (ürünler 500, kalan −100). X geri alınınca B okumasında −20; Karar 14'ün adaylarından (P'nin satırları, onay
    /// fiyatı 100) hiçbiri sayılanı düşürmez: tavan yok, sorulmaz (adım <c>Bound</c>, jeton aynı, olay yok). Daraltılmamış tavan (istekte
    /// ücret yok, okumada ücret yok ⇒ etkin + ücret) 580 okur, tam ödemiş müşteriye sahte soru doğururdu.
    /// </summary>
    [Fact]
    public async Task Yeniden_sormada_ucretsiz_istekte_devir_sayilani_esigin_altina_indiremiyorsa_sormaz()
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var (orders, record) = await SeedRequestAsync(kit, session, customer, count: 6, fee: 0m);
        var x = await PaymentWithStepAsync(kit, customer, record, 80m, orders.Select(o => (o, 100m)).ToList(), bound: true);
        var p = await PaymentWithStepAsync(kit, customer, record, 520m, orders.Select(o => (o, 100m)).ToList(), bound: false);
        await RunnerSeed.CancelAsync(kit, orders[5].Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)-100m, 0m), "ön koşul: ürünler 500, ücret yok");
        var before = await RunnerSeed.LoadStepAsync(kit, p.Step);

        await ReaskRevertedAsync(_factory, kit, x.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p.Step);
        (after.State, after.Reason, after.Version).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
            before.Version), "−100 → −20 eksik değildir; devir sayılanı düşüremez, tavan yok");
        (await ChangesAsync(kit, p.Step)).Should().BeEmpty();
    }

    /// <summary>
    /// Ücretsiz istekte ücret B okumasında zaten doğmuşsa yeniden sorma tavan kurmaz (S3d kontrolcü kararı 11 eki (iv), tavanın
    /// dayanağı: devir sayılanı yalnız düşürür, etkini B'ninkinin üstüne yalnız ücret doğumu çıkarır; Karar 19: −100 → −20 eksik
    /// değildir). 6×100 (600, istekteki eşik 500, ücret 80: ücretsiz); X (30) altı siparişi onay fiyatı 100 ile bağlamış; P (480) kalan
    /// ödemesiyle <c>Bound</c>, satırları bağsız (onay fiyatı 90); iki sipariş iptal edildi (ürünler 400, eşiğin altında: ücret 80
    /// doğmuş, etkin 480, kalan −30). X geri alınınca B okumasında kalan 0. Karar 14'ün adayı (P'nin satırı, onay fiyatı 90) sayılanı
    /// 360'a düşürebilir ama ücret zaten doğmuştur, ikinci kez doğmaz: gerçek son hâl etkin 440, kalan −40. Tavan yok, sorulmaz (adım
    /// <c>Bound</c>, jeton aynı, olay yok). B'deki ücreti sınamayan tavan sayılan_B'yi etkin_B'den 480 okur (gerçeği 400; kontrolcü kararı
    /// 13): min(600, max(480, min(500, 480 − 10) + 80)) = 550, kalan 70, fazla ödemiş müşteriye sahte soru doğururdu.
    /// </summary>
    [Fact]
    public async Task Yeniden_sormada_ucretsiz_istekte_ucret_B_okumasinda_dogmussa_tavan_yok_sormaz()
    {
        var kit = await BankKitAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var (orders, record) = await SeedRequestAsync(kit, session, customer, count: 6, fee: 0m);
        var x = await PaymentWithStepAsync(kit, customer, record, 30m, orders.Select(o => (o, 100m)).ToList(), bound: true);
        var p = await PaymentWithStepAsync(kit, customer, record, 480m, orders.Select(o => (o, 90m)).ToList(), bound: false);
        foreach (var order in orders.Skip(4))
            await RunnerSeed.CancelAsync(kit, order.Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)-30m, 80m),
            "ön koşul: ürünler 400, eşiğin altında, ücret B'den önce doğmuş");
        var before = await RunnerSeed.LoadStepAsync(kit, p.Step);

        await ReaskRevertedAsync(_factory, kit, x.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p.Step);
        (after.State, after.Reason, after.Version).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
            before.Version), "ücret B'de doğmuş, devir onu ikinci kez doğuramaz: tavan yok, B'de kalan 0, sorulmaz");
        (await ChangesAsync(kit, p.Step)).Should().BeEmpty();
    }

    /// <summary>
    /// Ücretsiz istekte devrin ücret tavanı en küçük olası düşüşle sınırlanır (S3d kontrolcü kararı 13; bütün dal incelemesinin
    /// shortage-1'i; Karar 19: fazla ödemiş müşteriye sahte soru yok, eksik ödemiş müşteri sorulur). Devir sayılanı sürekli değil, devirli
    /// siparişi Karar 14 adayının onay fiyatına indirerek düşürür. Bulgunun sayıları: istekteki eşik 760, ücret 80 (ücretsiz istek); A 500,
    /// B 300, C 300 (istenen 1100). Pr (300) üçünü onay fiyatlarıyla bağlamış; P1 (800) kalan ödemesiyle <c>Bound</c>, satırları bağsız
    /// (A 500, C 300; B'ninki vakaya göre); C iptal edildi (ürünler 800, eşikte, ücret yok; kalan −300). Pr geri alınınca B okumasında
    /// kalan 0; B'nin Karar 14 adayı P1'in satırıdır. (düşüş ücretten büyük) B'nin onay fiyatı 50: en küçük düşüş 250, ücretin doğduğu her
    /// sonuçta etkin tutar en çok min(760, 800 − 250) + 80 = 630; tavan min(1100, max(800, 630)) = 800, kalan 0: sorulmaz (adım
    /// <c>Bound</c>, jeton aynı, olay yok). Gerçek sonuçlar: devirle 630 (kalan −170), devirsiz 800 (kalan 0). Düşüşü saymayan tavan
    /// min(1100, max(800, 760 + 80)) = 840 okur, kalan 40: fazla ödemiş müşteriye sahte soru. (düşüş ücretten küçük) B'nin onay fiyatı 250:
    /// düşüş 50, tavan min(1100, max(800, min(760, 750) + 80)) = 830, kalan 30: P1'in adımı <c>BoundNeedsDecision(Shortage)</c>, jeton
    /// + 1, <c>shortage-reopened</c>. Devirle gerçek sonuç 750 + 80 = 830, kalan 30: eksik ödemiş müşteri sorulur.
    /// </summary>
    [Theory]
    [InlineData("düşüş ücretten büyük")]
    [InlineData("düşüş ücretten küçük")]
    public async Task Yeniden_sormada_ucretsiz_istekte_tavan_en_kucuk_devir_dususuyle_sinirlanir(string vaka)
    {
        var kit = await BankKitAsync(_factory);
        await RunnerSeed.ShippingAsync(kit, threshold: 760m, fee: 80m);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var orders = new List<Order>();
        foreach (var price in new[] { 500m, 300m, 300m }) orders.Add(await RunnerSeed.OrderAsync(kit, session, Hex(customer), price));
        var record = await RunnerSeed.RequestAsync(kit, Hex(customer), session, orders, fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        await kit.WithDbAsync(async db =>
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == record)).ShippingThresholdAtRequest = 760m);
        var steep = vaka == "düşüş ücretten büyük";
        var pr = await PaymentWithStepAsync(kit, customer, record, 300m, orders.Select(o => (o, o.Price)).ToList(), bound: true);
        var p1 = await PaymentWithStepAsync(kit, customer, record, 800m,
            [(orders[0], 500m), (orders[1], steep ? 50m : 250m), (orders[2], 300m)], bound: false);
        await RunnerSeed.CancelAsync(kit, orders[2].Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)-300m, 0m),
            "ön koşul: Pr canlı, ürünler 800, eşikte, ücret yok");
        var before = await RunnerSeed.LoadStepAsync(kit, p1.Step);

        await ReaskRevertedAsync(_factory, kit, pr.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p1.Step);
        if (steep)
        {
            (after.State, after.Reason, after.Version).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
                before.Version), "en küçük düşüş (250) ücretten büyük: ücret doğarsa etkin en çok 630, tavan etkin_B; sorulmaz");
            (await ChangesAsync(kit, p1.Step)).Should().BeEmpty();
        }
        else
        {
            (after.State, after.Reason, after.Version).Should().Be(
                (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage,
                    before.Version + 1),
                "düşüş (50) ücretten küçük: devirle etkin 830, kalan 30; sorulur");
            (await ChangesAsync(kit, p1.Step)).Should().Equal(new StepChange("bound", null, "boundneedsdecision", "shortage", Reopened));
        }
    }

    /// <summary>
    /// Tavanın düşüşü siparişin B okumasındaki sayılanından ölçülür (S3d kontrolcü kararı 13; okuyucunun kuralı, Karar 8e: canlı adımın
    /// bağ alanları dolu satırının onay fiyatı sayılana girer, <c>Excluded</c>'a bakılmaz). Önceki testin verisi, iki farkla: başka bir
    /// ödemenin <c>Bound</c> adımının B satırı <c>Excluded</c> ve bayat bağlı (onay fiyatı 260), P1'in B satırının onay fiyatı 200, P1'in
    /// tahsisi 770. B okumasında B'nin sayılanı 260 (ürünler 760, eşikte, ücret yok; etkin 760, kalan −10). Devirle B 200'e iner: ürünler
    /// 700, ücret 80 doğar, etkin 780, kalan 10: eksik ödemiş müşteri. Düşüş 260 − 200 = 60, tavan min(1100, max(760, min(760, 700) + 80))
    /// = 780, kalan 10: P1'in adımı <c>BoundNeedsDecision(Shortage)</c>, jeton + 1, <c>shortage-reopened</c>. Düşüş min(fiyat, istek
    /// fiyatı)'ndan (300) ölçülseydi 100 olur, tavan 760'ta kalır, soru kaybolurdu; aday sorgusu <c>Excluded</c> satırı görmez.
    /// </summary>
    [Fact]
    public async Task Yeniden_sormada_tavanin_dususu_siparisin_B_okumasindaki_sayilanindan_olculur()
    {
        var kit = await BankKitAsync(_factory);
        await RunnerSeed.ShippingAsync(kit, threshold: 760m, fee: 80m);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var orders = new List<Order>();
        foreach (var price in new[] { 500m, 300m, 300m }) orders.Add(await RunnerSeed.OrderAsync(kit, session, Hex(customer), price));
        var record = await RunnerSeed.RequestAsync(kit, Hex(customer), session, orders, fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        await kit.WithDbAsync(async db =>
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == record)).ShippingThresholdAtRequest = 760m);
        var staleAt = DateTimeOffset.UtcNow.AddHours(-4);
        var stale = await RunnerSeed.FileAsync(kit, Hex(customer), ShipmentStatus.Pending, staleAt);
        await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 260m), Hex(customer),
            [new RunnerSeed.Row(orders[1].Id, 260m, Excluded: true, BoundShipmentId: stale, BoundSetAt: staleAt)],
            s => s.State = PaymentShipmentStepState.Bound);
        var pr = await PaymentWithStepAsync(kit, customer, record, 300m, orders.Select(o => (o, o.Price)).ToList(), bound: true);
        var p1 = await PaymentWithStepAsync(kit, customer, record, 770m,
            [(orders[0], 500m), (orders[1], 200m), (orders[2], 300m)], bound: false);
        await RunnerSeed.CancelAsync(kit, orders[2].Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)-310m, 0m),
            "ön koşul: B'nin sayılanı Excluded bağlı satırın onay fiyatı 260; ürünler 760, eşikte, ücret yok");
        var before = await RunnerSeed.LoadStepAsync(kit, p1.Step);

        await ReaskRevertedAsync(_factory, kit, pr.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p1.Step);
        (after.State, after.Reason, after.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage,
                before.Version + 1),
            "düşüş B'deki sayılandan (260 − 200 = 60) ücretten küçük: devirle etkin 780, kalan 10; sorulur");
        (await ChangesAsync(kit, p1.Step)).Should().Equal(new StepChange("bound", null, "boundneedsdecision", "shortage", Reopened));
    }

    /// <summary>
    /// Tavanın düşüşü siparişin m_o'sundan küçük en büyük adaydan, birimin düşüşü siparişlerin en küçüğünden ölçülür (S3d kontrolcü
    /// kararı 13; bütün dal düzeltmesinin doğruluk incelemesi, bulgu 3). İki seçim de düşüşü büyütüp tavanı küçültseydi eksik ödemiş
    /// müşteri sorulmadan kalırdı. <see cref="Yeniden_sormada_ucretsiz_istekte_tavan_en_kucuk_devir_dususuyle_sinirlanir"/>'ın verisi
    /// (A 500, B 300, C 300; istenen 1100, ücretsiz istek; Pr (300) üçünü bağlamış; P1 (800) kalan ödemesiyle <c>Bound</c>, satırları
    /// bağsız; C iptal; Pr geri alınınca B okumasında kalan 0); B'nin bir adayı da tahsissiz başka bir ödemenin, P1'inkinden yeni
    /// <c>Bound</c> adımının bağsız kart satırıdır (onay fiyatı 50). Karar 14'ün hedefi en eski adayın, P1'in satırıdır. (aynı siparişe
    /// iki aday) eşik 760; P1'in satırları A 500, B 250: B'nin adayları {250, 50}, m 300, en yakın alt aday 250, düşüş 50; tavan
    /// min(1100, max(800, min(760, 750) + 80)) = 830, kalan 30: P1'in adımı <c>BoundNeedsDecision(Shortage)</c>, jeton + 1,
    /// <c>shortage-reopened</c>; devirle gerçek sonuç 750 + 80 = 830, kalan 30. En küçük aday (50) alınsaydı düşüş 250, tavan 800, kalan 0:
    /// sorulmazdı. (farklı düşüşlü iki sipariş) eşik 790; P1'in satırları A 480, B 300: A'nın düşüşü 20, B'nin (adayları {300, 50}) 250;
    /// en küçüğü 20, tavan min(1100, max(800, min(790, 780) + 80)) = 860, kalan 60: sorulur; devirle gerçek sonuç 780 + 80 = 860, kalan
    /// 60. Siparişlerin en büyük düşüşü alınsaydı tavan 800, kalan 0: sorulmazdı.
    /// </summary>
    [Theory]
    [InlineData("aynı siparişe iki aday")]
    [InlineData("farklı düşüşlü iki sipariş")]
    public async Task Yeniden_sormada_tavanin_dususu_en_yakin_alt_adaydan_ve_en_kucuk_siparisten_olculur(string vaka)
    {
        var twoCandidates = vaka == "aynı siparişe iki aday";
        var threshold = twoCandidates ? 760m : 790m;
        var kit = await BankKitAsync(_factory);
        await RunnerSeed.ShippingAsync(kit, threshold: threshold, fee: 80m);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var orders = new List<Order>();
        foreach (var price in new[] { 500m, 300m, 300m }) orders.Add(await RunnerSeed.OrderAsync(kit, session, Hex(customer), price));
        var record = await RunnerSeed.RequestAsync(kit, Hex(customer), session, orders, fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        await kit.WithDbAsync(async db =>
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == record)).ShippingThresholdAtRequest = threshold);
        var pr = await PaymentWithStepAsync(kit, customer, record, 300m, orders.Select(o => (o, o.Price)).ToList(), bound: true);
        var p1 = await PaymentWithStepAsync(kit, customer, record, 800m,
            [(orders[0], twoCandidates ? 500m : 480m), (orders[1], twoCandidates ? 250m : 300m), (orders[2], 300m)], bound: false);
        await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 50m), Hex(customer), [new RunnerSeed.Row(orders[1].Id, 50m)],
            s =>
            {
                s.State = PaymentShipmentStepState.Bound;
                s.CreatedAt = s.StateChangedAt = DateTimeOffset.UtcNow.AddHours(-1);
            });
        await RunnerSeed.CancelAsync(kit, orders[2].Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)-300m, 0m),
            $"{vaka}: ön koşul: Pr canlı, ürünler 800, eşikte, ücret yok");
        var before = await RunnerSeed.LoadStepAsync(kit, p1.Step);

        await ReaskRevertedAsync(_factory, kit, pr.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p1.Step);
        (after.State, after.Reason, after.Version).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage,
                before.Version + 1),
            twoCandidates
                ? "B'nin düşüşü en yakın alt adaydan (300 − 250 = 50) ücretten küçük: devirle etkin 830, kalan 30; sorulur"
                : "birimin düşüşü siparişlerin en küçüğü (A: 500 − 480 = 20): devirle etkin 860, kalan 60; sorulur");
        (await ChangesAsync(kit, p1.Step)).Should().Equal(new StepChange("bound", null, "boundneedsdecision", "shortage", Reopened));
    }

    /// <summary>
    /// Tavanın iç terimi eşikle sınırlanır (S3d kontrolcü kararı 13: min(eşik, sayılan_B − δ_min); bütün dal düzeltmesinin plan
    /// incelemesi, bulgu 2 a): ücret yalnız gerçek sayılan eşiğin altına inince doğar, ücretin doğduğu her sonuçta sayılan eşiğin
    /// altındadır. <see cref="Yeniden_sormada_tavanin_dususu_en_yakin_alt_adaydan_ve_en_kucuk_siparisten_olculur"/>'ın "aynı siparişe iki
    /// aday" verisi (eşik 760), üç farkla: P1'in B satırının onay fiyatı 290, kart satırınınki 100, P1'in tahsisi 840 (sınıf özeti
    /// "Bilinen boşluklar" (6)'nın örneği, ödenen 840). B'nin adayları {290, 100}, m 300, düşüş 10; sayılan_B − δ_min = 790 eşiğin
    /// üstünde: tavan min(1100, max(800, min(760, 790) + 80)) = 840, kalan 0: sorulmaz (adım <c>Bound</c>, jeton aynı, olay yok). Gerçek
    /// sonuçlar: 290'a inen devirle 790 (eşikte, ücret yok, kalan −50), 100'e inen devirle 600 + 80 = 680 (kalan −160), devirsiz 800
    /// (kalan −40). Eşik terimi olmasaydı tavan 790 + 80 = 870, kalan 30: fazla ödemiş müşteriye sahte soru (Karar 19 sınıfı).
    /// </summary>
    [Fact]
    public async Task Yeniden_sormada_tavanin_ic_terimi_esikle_sinirlanir_fazla_odemis_musteri_sorulmaz()
    {
        var kit = await BankKitAsync(_factory);
        await RunnerSeed.ShippingAsync(kit, threshold: 760m, fee: 80m);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = await CustomerAsync(kit);
        var orders = new List<Order>();
        foreach (var price in new[] { 500m, 300m, 300m }) orders.Add(await RunnerSeed.OrderAsync(kit, session, Hex(customer), price));
        var record = await RunnerSeed.RequestAsync(kit, Hex(customer), session, orders, fee: 0m, DateTimeOffset.UtcNow.AddHours(-5));
        await kit.WithDbAsync(async db =>
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == record)).ShippingThresholdAtRequest = 760m);
        var pr = await PaymentWithStepAsync(kit, customer, record, 300m, orders.Select(o => (o, o.Price)).ToList(), bound: true);
        var p1 = await PaymentWithStepAsync(kit, customer, record, 840m,
            [(orders[0], 500m), (orders[1], 290m), (orders[2], 300m)], bound: false);
        await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), Hex(customer), [new RunnerSeed.Row(orders[1].Id, 100m)],
            s =>
            {
                s.State = PaymentShipmentStepState.Bound;
                s.CreatedAt = s.StateChangedAt = DateTimeOffset.UtcNow.AddHours(-1);
            });
        await RunnerSeed.CancelAsync(kit, orders[2].Id, DateTimeOffset.UtcNow.AddMinutes(-30), stamped: true);
        (await AmountsAsync(_factory, kit, customer, record)).Should().Be(((decimal?)-340m, 0m),
            "ön koşul: Pr canlı, ürünler 800, eşikte, ücret yok");
        var before = await RunnerSeed.LoadStepAsync(kit, p1.Step);

        await ReaskRevertedAsync(_factory, kit, pr.Payment);

        var after = await RunnerSeed.LoadStepAsync(kit, p1.Step);
        (after.State, after.Reason, after.Version).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
            before.Version), "sayılan_B − δ_min (790) eşiğin üstünde: iç terim eşikte kalır, tavan 840, kalan 0; sorulmaz");
        (await ChangesAsync(kit, p1.Step)).Should().BeEmpty();
    }
}
