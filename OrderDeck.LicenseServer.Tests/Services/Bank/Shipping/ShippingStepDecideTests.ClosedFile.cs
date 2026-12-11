using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// <see cref="ShippingStepDecideTests"/>'in kapanmış dosya ve bekleme kuralları kısmı (kontrolcü kararı 10: kontrolcü kararı 7'nin
/// uygulanışı ve <c>decide</c>'ın iki bekleme kuralı), InMemory, uç üzerinden; tohum ve okuma yardımcıları ana dosyada. Seçimsiz kararda
/// dosya kapanmışsa (kargolanmış ya da alıcı ödemeli) ve kümenin bağlanabilir ya da yayın devri bekleyen kalanı varsa karar ve eşik
/// kalanın dosyasına iner, U12 oradan yayılır; kalansız kargolanmış dosyada 200 <c>shipped</c>, kalansız alıcı ödemeli dosyada karar
/// dosyaya. Kalansız yaş bağımlılığı ve kalanın <c>decide</c>'dan önce başka bağa geçmesinin sıra bağımlılığı belgeli davranış olarak
/// sabitlenir. Devir beklemesi: kalan yok, dosya yok ya da kapanmış ve kümenin bir siparişinin bugünkü bağı geri alınan adımınsa 409
/// <c>stale</c>, yazımsız (Belirsiz'den önce); kalan varken ya da dosya açıkken beklenmez. Belirsiz'in istisnası: bağsız kart da
/// kalansızken 409 <c>sibling-pending</c> alır (saklanan karar koşucuda kaybolabilirdi), kalan varken saklar.
/// </summary>
public sealed partial class ShippingStepDecideTests
{
    /// <summary>
    /// Kalan varken eşik kalanın dosyasında sorulur (kontrolcü kararı 7, 10; §4.6.1-6): listenin dosyası A'nın alıcı ödemeli dosyası
    /// (<see cref="Secimsiz_kararda_kargolanmis_dosyada_kalan_baglanir_karar_kalanin_dosyasina"/>'nın kurulumu), B bağsız; müşterinin
    /// ayrıca 950'lik açık türetilmiş dosyası var. <c>normal</c> kararında B o dosyaya bağlanır (müşterinin en yeni türetilmiş açık
    /// dosyası; alıcı ödemeli dosya bağ almaz), karar ve eşik bağın hedefinindir: havuz 950 + 100 = 1050 ≥ 1000 ⇒
    /// <c>BoundNeedsDecision(Threshold)</c>, yanıt kalanın dosyasını taşır. Alıcı ödemeli dosya değişmez. Karar alıcı ödemeli dosyaya
    /// inseydi eşik sorulmazdı (kapalı dosyada sorulmaz): sonuç dosyanın kargolanmış mı alıcı ödemeli mi olduğuna bağlı kalırdı.
    /// </summary>
    [Fact]
    public async Task Secimsiz_normal_kararda_alici_odemeli_dosyada_kalan_varsa_esik_kalanin_dosyasinda_sorulur()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var (stepId, closed, _, b) = await ShortageOverClosedFileAsync(kit, customer, session, ShipmentStatus.RecipientPays);
        var open = await RunnerSeed.FileWithOrdersAsync(kit, session, customer, 950m);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var before = await kit.ShipmentAsync(closed);
        var listed = await ListedShipmentAsync(kit, stepId);
        listed.Should().NotBeNull();
        (listed!.Id, listed.Status).Should().Be((closed, "recipientpays"), "ön koşul: listenin dosyası A'nın alıcı ödemeli dosyası");

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("normal", step.Version, shipmentVersion: listed.Version)));

        (await kit.OrderAsync(b.Id)).ShipmentId.Should().Be(open, "kalan müşterinin en yeni türetilmiş açık dosyasına bağlanır");
        (result.State, result.Reason, result.Pool, result.ShipmentId, result.Decision).Should().Be(
            ("boundneedsdecision", "threshold", (decimal?)1050m, (Guid?)open, "normal"), "eşik kalanın dosyasında sorulur");
        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.State, after.Reason, after.Decision).Should().Be((PaymentShipmentStepState.BoundNeedsDecision,
            (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Normal));
        var closedNow = await kit.ShipmentAsync(closed);
        (closedNow.Status, closedNow.Version, closedNow.CommandedAt).Should().Be(
            (ShipmentStatus.RecipientPays, before.Version, before.CommandedAt), "alıcı ödemeli dosyaya dokunulmaz");
    }

    /// <summary>
    /// Kalan varken karar kalanın dosyasından U12 ile müşterinin açık dosyalarına yayılır (kontrolcü kararı 10; çekirdeğin U12'si yalnız
    /// açık hedeften yayılır): bir önceki testin kurulumu, müşterinin ayrıca 50'lik kabul edilmiş (türetilmemiş, bağ hedefi olmayan) açık
    /// dosyası var. <c>hold</c> ya da <c>recipient-pays</c>'te B 950'lik türetilmiş dosyaya bağlanır, o dosya da kabul edilmiş dosya da
    /// karara uyar, olayın <c>effects</c>'i ikisini taşır; A'nın alıcı ödemeli dosyası değişmez (durum, sürüm, komut damgası) ve
    /// <c>effects</c>'te yoktur. Karar alıcı ödemeli dosyaya inseydi yalnız o değişirdi (kapalı hedeften yayılmaz).
    /// </summary>
    [Theory]
    [InlineData("hold")]
    [InlineData("recipient-pays")]
    public async Task Secimsiz_kararda_alici_odemeli_dosyada_kalan_varsa_karar_kalanin_dosyasindan_U12_ile_yayilir(string decision)
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var (stepId, closed, _, b) = await ShortageOverClosedFileAsync(kit, customer, session, ShipmentStatus.RecipientPays);
        var target = await RunnerSeed.FileWithOrdersAsync(kit, session, customer, 950m);
        var accepted = (await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 50m, derived: false)).Id;
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var before = await kit.ShipmentAsync(closed);
        var listed = await ListedShipmentAsync(kit, stepId);
        listed.Should().NotBeNull();
        listed!.Id.Should().Be(closed, "ön koşul: listenin dosyası A'nın alıcı ödemeli dosyası");

        var result = await OkAsync(await DecideAsync(kit, stepId, Body(decision, step.Version, shipmentVersion: listed.Version)));

        (await kit.OrderAsync(b.Id)).ShipmentId.Should().Be(target, "kalan müşterinin en yeni türetilmiş açık dosyasına bağlanır");
        (result.State, result.ShipmentId, result.Decision).Should().Be(("bound", (Guid?)target, decision));
        var (status, code) = decision == "hold" ? (ShipmentStatus.Held, "held") : (ShipmentStatus.RecipientPays, "recipientpays");
        foreach (var file in new[] { target, accepted })
            (await kit.ShipmentAsync(file)).Status.Should().Be(status, "U12: hedef açık, müşterinin öbür açık dosyası da karara uyar");
        var closedNow = await kit.ShipmentAsync(closed);
        (closedNow.Status, closedNow.Version, closedNow.CommandedAt).Should().Be(
            (ShipmentStatus.RecipientPays, before.Version, before.CommandedAt), "alıcı ödemeli dosyaya dokunulmaz");
        EffectsOf(DetailsOf((await DecidedAsync(kit, stepId)).Single())).Select(e => (e.Id, e.BeforeStatus, e.AfterStatus))
            .Should().BeEquivalentTo(new[] { (target, "pending", code), (accepted, "pending", code) }, "kalanın dosyası ve U12 dosyası");
    }

    /// <summary>
    /// Kalansız alıcı ödemeli dosyaya karar uygulanır (kontrolcü kararı 7, 10: insan kararı; operatör dosyayı ve sürümünü listede gördü,
    /// ikinci dosya doğmaz): onaydan sonraki iptalin bağlı <c>OrdersChanged</c> kartı, adımın kendi bağı alıcı ödemeli dosyada, kümenin
    /// kalanı yok. (hold) dosya <c>Held</c>'e döner (bekletme anı dolar, komut damgası ilerler, sürüm + 1), olayın <c>effects</c>'i
    /// <c>recipientpays</c> → <c>held</c>. (recipient-pays) dosya alıcı ödemeli kalır, damga ve sürüm ilerler,
    /// <c>recipientPaysFlagBefore</c> yazılır. (normal) dosya değişmez; müşterinin 1000'lik açık dosyası havuzu eşikte tutsa da eşik
    /// sorulmaz (kararın dosyası kapalı). Üçünde de adım <c>Bound</c>, karar ve <c>LastRequestId</c> yazılır, yanıt <c>shipped</c> değil ve
    /// dosyayı taşır. Koruma: kalansız alıcı ödemeli dosya kargolanmış gibi 200 <c>shipped</c> ile kısa devre yapsaydı ya da kalana
    /// bakılmadan her kapanmış dosyada karar bağın hedefine yönelseydi (hedef yok) kırmızı.
    /// </summary>
    [Theory]
    [InlineData("hold")]
    [InlineData("recipient-pays")]
    [InlineData("normal")]
    public async Task Secimsiz_kararda_alici_odemeli_dosyada_kalan_yoksa_karar_dosyaya_uygulanir(string decision)
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var (stepId, file, _) = await BoundAskingAsync(kit, customer, PaymentShipmentStepReason.OrdersChanged,
            ShipmentStatus.RecipientPays);
        if (decision == "normal") await kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 1000m, derived: false);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var before = await kit.ShipmentAsync(file);
        var listed = await ListedShipmentAsync(kit, stepId);
        listed.Should().NotBeNull();
        (listed!.Id, listed.Status).Should().Be((file, "recipientpays"), "ön koşul: listenin dosyası adımın alıcı ödemeli dosyası");
        PaymentShipmentStepRules.TryParseDecision(decision, out var expected).Should().BeTrue();
        var requestId = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow;

        var result = await OkAsync(await DecideAsync(kit, stepId,
            Body(decision, step.Version, requestId, shipmentVersion: listed.Version)));

        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        (after.State, after.Reason, after.Decision, after.LastRequestId).Should().Be((PaymentShipmentStepState.Bound,
            (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)expected, (Guid?)requestId));
        (result.State, result.Reason, result.Shipped, result.ShipmentId, result.Decision).Should().Be(
            ("bound", (string?)null, false, (Guid?)file, decision));
        var details = DetailsOf((await DecidedAsync(kit, stepId)).Single());
        details.GetProperty("shipped").GetBoolean().Should().BeFalse("karar dosyaya uygulandı");
        var fileNow = await kit.ShipmentAsync(file);
        switch (decision)
        {
            case "hold":
                (fileNow.Status, fileNow.Version).Should().Be((ShipmentStatus.Held, before.Version + 1), "alıcı ödemeli dosya yeniden açılır");
                fileNow.HeldAt.Should().NotBeNull().And.BeOnOrAfter(started);
                fileNow.CommandedAt.Should().NotBeNull().And.BeOnOrAfter(started);
                EffectsOf(details).Should().ContainSingle().Which.Should().Be(
                    new Effect(file, "recipientpays", null, before.CommandedAt, "held", fileNow.HeldAt, fileNow.CommandedAt));
                break;
            case "recipient-pays":
                (fileNow.Status, fileNow.Version).Should().Be((ShipmentStatus.RecipientPays, before.Version + 1));
                fileNow.CommandedAt.Should().NotBeNull().And.BeOnOrAfter(started);
                details.GetProperty("recipientPaysFlagBefore").GetBoolean().Should().BeFalse("bayraksız kişi");
                break;
            default:
                (fileNow.Status, fileNow.Version, fileNow.CommandedAt).Should().Be(
                    (ShipmentStatus.RecipientPays, before.Version, before.CommandedAt), "normal çekirdeği çağırmaz");
                result.Pool.Should().Be(1000m, "ön koşul: havuz eşikte; kararın dosyası kapalı olduğu için eşik sorulmaz");
                break;
        }
    }

    /// <summary>
    /// Kalansız yaş bağımlılığı, belgeli (kontrolcü kararı 7, 10; değişmesi bilinçli olmalı): seçimsiz <c>RecipientPays</c> kartının A'sı
    /// ilk ödemenin adımıyla kargolanmış dosyada, C'si başka bir ödemenin adımıyla alıcı ödemeli dosyada; kalan yok, açık dosya yok. Liste
    /// ve <c>decide</c> en yeni dosyayı seçer (<see cref="PaymentShipmentSteps.StepFile"/>). (alici-oder-yeni) karar alıcı ödemeli dosyaya
    /// uygulanır (<c>Held</c>), kargolanmış dosyaya dokunulmaz, adım <c>Bound</c>, karar <c>hold</c>. (kargolanmis-yeni) 200
    /// <c>shipped</c>, adımın kararı yazılmaz, alıcı ödemeli dosya değişmez. Kapalı dosyalar arasına öncelik konsaydı (liste, izleyici ve
    /// iş aynı kuralı okur) kırmızı.
    /// </summary>
    [Theory]
    [InlineData("alici-oder-yeni")]
    [InlineData("kargolanmis-yeni")]
    public async Task Secimsiz_kararda_kalansiz_iki_kapali_dosyada_en_yeni_dosya_kazanir_belgeli(string vaka)
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var a = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var c = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var (older, newer) = (DateTimeOffset.UtcNow.AddHours(-4), DateTimeOffset.UtcNow.AddHours(-2));
        await RunnerSeed.BoundStepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, Guid.NewGuid(), [a],
            vaka == "kargolanmis-yeni" ? newer : older);
        var shipped = (await kit.OrderAsync(a.Id)).ShipmentId!.Value;
        await RunnerSeed.SetFileStatusAsync(kit, shipped, ShipmentStatus.Shipped);
        await RunnerSeed.BoundStepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, Guid.NewGuid(), [c],
            vaka == "kargolanmis-yeni" ? older : newer);
        var recipientPays = (await kit.OrderAsync(c.Id)).ShipmentId!.Value;
        await RunnerSeed.SetFileStatusAsync(kit, recipientPays, ShipmentStatus.RecipientPays);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
            [new(a.Id, 100m), new(c.Id, 100m)], s => RunnerSeed.Ask(s, PaymentShipmentStepReason.RecipientPays));
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var shippedBefore = await kit.ShipmentAsync(shipped);
        var recipientPaysBefore = await kit.ShipmentAsync(recipientPays);
        var listed = await ListedShipmentAsync(kit, stepId);
        listed.Should().NotBeNull();
        (listed!.Id, listed.Status).Should().Be(vaka == "alici-oder-yeni" ? (recipientPays, "recipientpays") : (shipped, "shipped"),
            "ön koşul: açık dosya yokken liste en yeni dosyayı gösterir");

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("hold", step.Version, shipmentVersion: listed.Version)));

        var after = await RunnerSeed.LoadStepAsync(kit, stepId);
        var shippedNow = await kit.ShipmentAsync(shipped);
        var recipientPaysNow = await kit.ShipmentAsync(recipientPays);
        if (vaka == "alici-oder-yeni")
        {
            (after.State, after.Decision, result.Shipped, result.ShipmentId).Should().Be((PaymentShipmentStepState.Bound,
                (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold, false, (Guid?)recipientPays));
            recipientPaysNow.Status.Should().Be(ShipmentStatus.Held, "kalansız alıcı ödemeli dosyaya karar uygulanır");
            (shippedNow.Status, shippedNow.Version).Should().Be((ShipmentStatus.Shipped, shippedBefore.Version));
        }
        else
        {
            (after.State, after.Decision, result.Shipped, result.ShipmentId, result.Decision).Should().Be(
                (PaymentShipmentStepState.Bound, (PaymentShipmentStepDecision?)null, true, (Guid?)shipped, (string?)null));
            (recipientPaysNow.Status, recipientPaysNow.Version).Should().Be((ShipmentStatus.RecipientPays, recipientPaysBefore.Version),
                "kalansız kargolanmış dosya kazanınca karar yazılmaz");
        }
    }

    /// <summary>
    /// Belirsiz'in kalansız istisnası (kontrolcü kararı 10): kardeş adımlı ödeme (IG ve TT; ücretsiz istek, TT onaydan önce 80'e inip
    /// sonra 100'e döndü; 480 + 20 ödendi), IG bağsız <c>NeedsDecision(Shortage)</c> kartı. IG'nin üç siparişi tahsissiz başka bir
    /// ödemenin canlı adımıyla bağlandığı dosyada; dosya masaüstünde "Alıcı öder" yapıldı. TT canlı yayında bağlanmayı bekliyor. Düz
    /// okumada kalan 0, öngörülü okumada 40 (Belirsiz); IG'nin bağlanabilir ya da canlı satırı yok. Saklanan karar koşucuda düşerdi
    /// (alıcı ödemeli dosyaya saklı karar yazılmaz): 409 <c>sibling-pending</c>, yazım, olay ve <c>LastRequestId</c> yok, dosya aynı.
    /// Yayın devredilip TT bağlanınca kalan 40 (Açık): aynı <c>requestId</c>'yle karar kalansız alıcı ödemeli dosyaya uygulanır
    /// (<c>Held</c>), tek <c>ShipmentDecided</c>.
    /// </summary>
    [Fact]
    public async Task Belirsizde_kalansiz_alici_odemeli_dosyada_bagsiz_kart_409_sibling_pending_kardes_baglaninca_karar_dosyaya()
    {
        var kit = await BankKitAsync();
        var s = await FreeSiblingsAsync(kit, igOrders: 4, cancelledIg: 1);
        var file = await OtherStepBindsAsync(kit, s, s.IgOrders.Skip(1).ToList(), ShipmentStatus.RecipientPays);

        await SiblingPendingUntilSiblingBindsAsync(kit, s, file, ShipmentStatus.RecipientPays);
    }

    /// <summary>
    /// Belirsiz'in kalansız istisnası açık dosyada da geçerlidir (kontrolcü kararı 10; dar koşul, yalnız kapanmış dosya, bu durumu
    /// kaçırırdı): bir önceki testin ödemesi, iptalsiz dört IG siparişiyle; A, B ve C aynı kayda bağlı başka bir ödemenin canlı adımıyla
    /// açık dosyada, D onaydan sonra iptal edildi, TT canlı yayında. Düz okumada kalan 0, öngörülü okumada 40 (Belirsiz); IG'nin
    /// bağlanabilir ya da canlı satırı yok. Saklanan karar koşucuda düşerdi (bağlanacak yok; kalan ödemesi iptal edilen D yüzünden tutmaz,
    /// adım <c>NothingToBind</c>'e düşer): 409 <c>sibling-pending</c>, yazım yok. TT bağlanınca aynı <c>requestId</c>'yle karar açık
    /// dosyaya uygulanır.
    /// </summary>
    [Fact]
    public async Task Belirsizde_acik_dosyada_kalansiz_bagsiz_kart_409_sibling_pending_kardes_baglaninca_karar_dosyaya()
    {
        var kit = await BankKitAsync();
        var s = await FreeSiblingsAsync(kit, igOrders: 4, cancelledIg: 0);
        var file = await OtherStepBindsAsync(kit, s, s.IgOrders.Take(3).ToList(), ShipmentStatus.Pending);
        await RunnerSeed.CancelAsync(kit, s.IgOrders[3].Id, DateTimeOffset.UtcNow.AddMinutes(-20), stamped: true);

        await SiblingPendingUntilSiblingBindsAsync(kit, s, file, ShipmentStatus.Pending);
    }

    /// <summary>
    /// Belirsiz'de bağsız kart kalan varken kararı saklar (kontrolcü kararı 6 inceltmesi ve 10; koruma): bir önceki ödemelerin ücretsiz
    /// biçimi (IG'nin üç siparişi, TT kardeşi), yayın devredildi; IG'nin A'sı başka bir ödemenin canlı adımıyla bağlandığı dosyada, B ve C
    /// bağlanabilir. Düz okumada kalan 0, öngörülü okumada 40 (Belirsiz). (acik) dosya açık; (alici-oder) dosya alıcı ödemeli: kalan
    /// varken karar dosyaya değil kalanın dosyasına iner, dosya bağ almaz. İkisinde de karar saklanır (200, <c>Waiting</c>, neden boş,
    /// tetik), hiçbir şey bağlanmaz, dosyaya dokunulmaz. TT bağlandıktan sonra koşucu B ve C'yi bağlar, okuma Açık (40): saklı karar
    /// kalanın dosyasına uygulanır (açık dosyada o dosya, alıcı ödemelide yeni dosya; alıcı ödemeli dosya değişmez). İstisnanın koşulu
    /// kalana bakmadan dosyaya bağlansaydı (açıkta) ya da kalan yüzünden boşaltılmadan önceki kapanmış dosyaya baksaydı (alıcı ödemelide)
    /// kırmızı.
    /// </summary>
    [Theory]
    [InlineData("acik")]
    [InlineData("alici-oder")]
    public async Task Belirsizde_bagsiz_kart_baglanabilir_kalan_varken_karari_saklar_kosucu_kalanin_dosyasina_uygular(string vaka)
    {
        var kit = await BankKitAsync();
        var s = await FreeSiblingsAsync(kit, igOrders: 4, cancelledIg: 1);
        var rest = s.IgOrders.Skip(2).ToList();
        var file = await OtherStepBindsAsync(kit, s, [s.IgOrders[1]],
            vaka == "acik" ? ShipmentStatus.Pending : ShipmentStatus.RecipientPays);
        await RunnerSeed.ReleaseAsync(kit, s.Session);
        (await RunnerSeed.RemainingAsync(_factory, kit, s.Ig, s.Record)).Should().Be(0m, "ön koşul: düz okuma, kardeş ve kalan bağsız");
        var step = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        var fileBefore = await kit.ShipmentAsync(file);
        var listed = await ListedShipmentAsync(kit, s.IgStep);
        listed.Should().NotBeNull();
        listed!.Id.Should().Be(file, "ön koşul: listenin dosyası kümenin bugünkü dosyası");

        var result = await OkAsync(await DecideAsync(kit, s.IgStep, Body("hold", step.Version, shipmentVersion: listed.Version)));

        (result.State, result.Reason, result.Stored, result.Decision, result.ShipmentId).Should().Be(
            ("waiting", (string?)null, true, "hold", (Guid?)null), "kalan varken bağsız kart Belirsiz'de kararı saklar");
        var stored = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (stored.State, stored.Reason, stored.Decision).Should().Be((PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null,
            (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold));
        foreach (var order in rest) (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull("Belirsiz'de bağlama yok");
        var fileStored = await kit.ShipmentAsync(file);
        (fileStored.Status, fileStored.Version).Should().Be((fileBefore.Status, fileBefore.Version), "dosyaya dokunulmadı");
        StepRuns([s.IgStep]).Should().ContainSingle("saklanan karar tetiğe girer");

        (await RunAsync(s.TtStep)).Should().Be(StepRunOutcome.Bound, "ön koşul: kardeş bağlandı");
        (await RunAsync(s.IgStep)).Should().Be(StepRunOutcome.Bound, "okuma Açık: saklı karar uygulanır");

        var target = (await kit.OrderAsync(rest[0].Id)).ShipmentId;
        target.Should().NotBeNull("koşucu kalanı bağlar");
        foreach (var order in rest) (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(target);
        (await kit.ShipmentAsync(target!.Value)).Status.Should().Be(ShipmentStatus.Held, "saklı karar kalanın dosyasına");
        (await RunnerSeed.LoadStepAsync(kit, s.IgStep)).Decision.Should().Be(PaymentShipmentStepDecision.Hold, "karar uygulandı");
        if (vaka == "acik")
            target.Should().Be(file, "kalan müşterinin açık türetilmiş dosyasına bağlanır");
        else
        {
            target.Should().NotBe(file, "alıcı ödemeli dosya bağ almaz");
            var fileNow = await kit.ShipmentAsync(file);
            (fileNow.Status, fileNow.Version).Should().Be((ShipmentStatus.RecipientPays, fileBefore.Version),
                "kapanmış dosyaya saklı karar yazılmaz");
        }
    }

    /// <summary>
    /// Devir beklemesi kalansız kapanmış dosyada (Karar 14; kontrolcü kararı 10): onaydan sonraki iptalin bağlı <c>OrdersChanged</c>
    /// kartı, adımın kendi bağı (A) masaüstünde "Alıcı öder" yapılmış dosyada; kümenin X'i onayı geri alınmış bir adımın (<c>Reverting</c>,
    /// koşucusu henüz koşmadı) bağıyla açık bir dosyada. Kalan yok; liste adımın kendi dosyasını gösterir. Bağ geri alınan adımın
    /// koşusunda bu karta devredilecek, kartın dosyası açık devir dosyası olacak: 409 <c>stale</c>, yazım, olay ve <c>LastRequestId</c>
    /// yok, iki dosya aynı. Geri alınan adım koşunca X'in bağı karta geçer (jeton + 1, hâl aynı); liste açık devir dosyasını gösterir,
    /// aynı kartın kararı onun sürümüyle verilir: devir dosyası <c>Held</c>, alıcı ödemeli dosya değişmez, adım <c>Bound</c>. Bekleme
    /// yalnız kalansız-ve-dosyasız yolda olsaydı karar alıcı ödemeli dosyaya inerdi (sonuç geri alınan adımın karardan önce mi sonra mı
    /// koştuğuna bağlı).
    /// </summary>
    [Fact]
    public async Task Kalansiz_alici_odemeli_dosyada_bag_geri_alinan_adiminsa_409_stale_devirden_sonra_acik_devir_dosyasina()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var a = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var x = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var ownAt = DateTimeOffset.UtcNow.AddHours(-3);
        var own = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.RecipientPays, ownAt);
        await RunnerSeed.BindAsync(kit, a.Id, own, ownAt);
        var (reverting, devir) = await RevertingBondAsync(kit, customer, x);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
            [new(a.Id, 100m, BoundShipmentId: own, BoundSetAt: ownAt), new(x.Id, 100m)], AskBound);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var ownBefore = await kit.ShipmentAsync(own);
        var devirBefore = await kit.ShipmentAsync(devir);
        var listed = await ListedShipmentAsync(kit, stepId);
        listed.Should().NotBeNull();
        (listed!.Id, listed.Status).Should().Be((own, "recipientpays"), "ön koşul: liste adımın kendi dosyasını gösterir");

        var stale = await DecideAsync(kit, stepId, Body("hold", step.Version, shipmentVersion: listed.Version));

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync());
        (await TitleAsync(stale)).Should().Be("stale");
        var unchanged = await RunnerSeed.LoadStepAsync(kit, stepId);
        (unchanged.State, unchanged.Reason, unchanged.Decision, unchanged.Version, unchanged.LastRequestId).Should().Be(
            (step.State, step.Reason, step.Decision, step.Version, step.LastRequestId), "devir bekleniyor: yazım yok");
        (await RunnerSeed.EventsAsync(kit, stepId)).Should().BeEmpty();
        foreach (var (file, before) in new[] { (own, ownBefore), (devir, devirBefore) })
        {
            var now = await kit.ShipmentAsync(file);
            (now.Status, now.Version).Should().Be((before.Status, before.Version), "karar uygulanmadı");
        }

        (await RunAsync(reverting)).Should().Be(StepRunOutcome.Closed, "ön koşul: geri alınan adım kapandı");
        var moved = await RunnerSeed.LoadStepAsync(kit, stepId);
        (moved.State, moved.Reason, moved.Version).Should().Be((step.State, step.Reason, step.Version + 1),
            "devir hedefin hâlini değiştirmez, jetonunu artırır (Karar 14)");
        moved.Orders.Single(o => o.OrderId == x.Id).BoundShipmentId.Should().Be(devir, "bağ karta devredildi");
        var listedAfter = await ListedShipmentAsync(kit, stepId);
        listedAfter.Should().NotBeNull();
        (listedAfter!.Id, listedAfter.Status).Should().Be((devir, "pending"), "ön koşul: liste kartın açık dosyasını gösterir");

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("hold", moved.Version, shipmentVersion: listedAfter.Version)));

        (result.State, result.Decision, result.ShipmentId).Should().Be(("bound", "hold", (Guid?)devir));
        (await kit.ShipmentAsync(devir)).Status.Should().Be(ShipmentStatus.Held, "karar açık devir dosyasına");
        var ownNow = await kit.ShipmentAsync(own);
        (ownNow.Status, ownNow.Version).Should().Be((ShipmentStatus.RecipientPays, ownBefore.Version), "alıcı ödemeli dosya değişmez");
        (await RunnerSeed.LoadStepAsync(kit, stepId)).State.Should().Be(PaymentShipmentStepState.Bound);
    }

    /// <summary>
    /// Devir beklemesi Belirsiz'den önce gelir (kontrolcü kararı 10): ücretsiz kardeş ödemesi, yayın devredildi, TT kardeşi bağlanmayı
    /// bekliyor; IG bağsız <c>NeedsDecision(Shortage)</c> kartının üç siparişinin hepsi düşmüş: A onayı geri alınmış bir adımın bağında,
    /// B ve C "Elle gir"le bağlı. Düz okumada kalan 0, öngörülü okumada 40 (Belirsiz). Yanıt 409 <c>stale</c>, <c>sibling-pending</c>
    /// değil; yazım ve olay yok. Geri alınan adım koşunca A'nın bağı karta geçer; kardeş hâlâ beklediği için sonraki karar 409
    /// <c>sibling-pending</c> alır (devir beklemesi bitti, Belirsiz'in kalansız istisnası sürüyor). Bekleme Belirsiz'den sonra
    /// gelseydi ilk yanıt da <c>sibling-pending</c> olurdu.
    /// </summary>
    [Fact]
    public async Task Belirsizde_kumenin_hepsi_dusmus_ve_biri_geri_alinan_adimin_baginda_409_stale_sibling_pending_degil()
    {
        var kit = await BankKitAsync();
        var s = await FreeSiblingsAsync(kit, igOrders: 4, cancelledIg: 1);
        var a = s.IgOrders[1];
        var (reverting, devir) = await RevertingBondAsync(kit, s.Ig, a);
        var manualAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        var manual = await RunnerSeed.FileAsync(kit, s.Ig, ShipmentStatus.Pending, manualAt);
        foreach (var order in s.IgOrders.Skip(2)) await RunnerSeed.BindAsync(kit, order.Id, manual, manualAt);
        await RunnerSeed.ReleaseAsync(kit, s.Session);
        (await RunnerSeed.RemainingAsync(_factory, kit, s.Ig, s.Record)).Should().Be(0m, "ön koşul: düz okuma, kardeş bağsız");
        var step = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        var listed = await ListedShipmentAsync(kit, s.IgStep);
        listed.Should().NotBeNull();

        var stale = await DecideAsync(kit, s.IgStep, Body("hold", step.Version, shipmentVersion: listed!.Version));

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync());
        (await TitleAsync(stale)).Should().Be("stale", "devir beklemesi Belirsiz'den önce gelir");
        var unchanged = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (unchanged.State, unchanged.Reason, unchanged.Decision, unchanged.Version, unchanged.LastRequestId).Should().Be(
            (step.State, step.Reason, step.Decision, step.Version, step.LastRequestId), "yazım yok");
        (await RunnerSeed.EventsAsync(kit, s.IgStep)).Should().BeEmpty();

        (await RunAsync(reverting)).Should().Be(StepRunOutcome.Closed, "ön koşul: geri alınan adım kapandı");
        var moved = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        moved.Orders.Single(o => o.OrderId == a.Id).BoundShipmentId.Should().Be(devir, "A'nın bağı karta devredildi");
        var listedAfter = await ListedShipmentAsync(kit, s.IgStep);
        listedAfter.Should().NotBeNull();
        listedAfter!.Id.Should().Be(devir, "ön koşul: listenin dosyası kartın devralınan bağının dosyası");

        await SiblingPendingAsync(await DecideAsync(kit, s.IgStep, Body("hold", moved.Version, shipmentVersion: listedAfter.Version)));
        (await RunnerSeed.LoadStepAsync(kit, s.IgStep)).Version.Should().Be(moved.Version, "yazım yok");
    }

    /// <summary>
    /// Devir beklemesinin koruması (kontrolcü kararı 10): kümenin X'i onayı geri alınmış bir adımın bağıyla açık bir dosyada, ama karar
    /// beklemeden verilir. (baglanabilir) adımın kendi bağı alıcı ödemeli dosyada, Y bağlanabilir: kalan var, Y müşterinin en yeni
    /// türetilmiş açık dosyasına (devir dosyası) bağlanır, karar oraya iner, alıcı ödemeli dosya değişmez. (acik) adımın kendi bağı açık
    /// dosyada: karar ona iner, U12 açık devir dosyasını da kapsar. İkisinde de adım <c>Bound</c>. Bekleme kalana ve dosyanın açıklığına
    /// bakmasaydı ikisi de 409 <c>stale</c> alırdı.
    /// </summary>
    [Theory]
    [InlineData("baglanabilir")]
    [InlineData("acik")]
    public async Task Kalan_varken_ya_da_dosya_acikken_geri_alinan_adimin_bagi_beklenmez_karar_uygulanir(string vaka)
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var a = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var x = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var ownAt = DateTimeOffset.UtcNow.AddHours(-3);
        var own = await RunnerSeed.FileAsync(kit, customer,
            vaka == "acik" ? ShipmentStatus.Pending : ShipmentStatus.RecipientPays, ownAt);
        await RunnerSeed.BindAsync(kit, a.Id, own, ownAt);
        var (_, devir) = await RevertingBondAsync(kit, customer, x);
        var rows = new List<RunnerSeed.Row> { new(a.Id, 100m, BoundShipmentId: own, BoundSetAt: ownAt), new(x.Id, 100m) };
        var y = vaka == "baglanabilir" ? await RunnerSeed.OrderAsync(kit, session, customer, 100m) : null;
        if (y is not null) rows.Add(new(y.Id, 100m));
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, rows.Count * 100m), customer, rows, AskBound);
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var ownBefore = await kit.ShipmentAsync(own);
        var listed = await ListedShipmentAsync(kit, stepId);
        listed.Should().NotBeNull();
        listed!.Id.Should().Be(own, "ön koşul: listenin dosyası adımın kendi dosyası");

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("hold", step.Version, shipmentVersion: listed.Version)));

        (await RunnerSeed.LoadStepAsync(kit, stepId)).State.Should().Be(PaymentShipmentStepState.Bound, "beklenmedi: karar uygulandı");
        var ownNow = await kit.ShipmentAsync(own);
        var devirNow = await kit.ShipmentAsync(devir);
        if (vaka == "baglanabilir")
        {
            (await kit.OrderAsync(y!.Id)).ShipmentId.Should().Be(devir, "kalan müşterinin en yeni türetilmiş açık dosyasına bağlanır");
            (result.ShipmentId, devirNow.Status).Should().Be(((Guid?)devir, ShipmentStatus.Held), "karar kalanın dosyasına");
            (ownNow.Status, ownNow.Version).Should().Be((ShipmentStatus.RecipientPays, ownBefore.Version),
                "kapanmış dosyaya karar yazılmaz");
        }
        else
        {
            (result.ShipmentId, ownNow.Status).Should().Be(((Guid?)own, ShipmentStatus.Held), "karar açık dosyaya");
            devirNow.Status.Should().Be(ShipmentStatus.Held, "U12: devir dosyası müşterinin açık dosyası");
        }
    }

    /// <summary>
    /// Kalanın <c>decide</c>'dan önce başka bağa geçmesinin sıra bağımlılığı, belgeli (kontrolcü kararı 10; Görev 11 M2 kabulü: operatör
    /// listede gördüğü dosyaya karar verir): onaydan sonraki iptalin bağlı <c>OrdersChanged</c> kartı, adımın kendi bağı (A) masaüstünde
    /// "Alıcı öder" yapılmış dosyada, B bağsız; liste iki sırada da adımın kendi dosyasını gösterir. (alfa) B bağlanabilirken
    /// <c>hold</c>: B yeni dosyaya bağlanır, karar oraya iner, alıcı ödemeli dosya kalır (masaüstünün kararı ezilmez). (beta) önce "Elle
    /// gir" B'yi kendi dosyasına bağlar (adımsız bağ), sonra aynı <c>hold</c>: küme kalansızdır, karar listenin dosyasına iner, alıcı
    /// ödemeli dosya <c>Held</c>'e döner, "Elle gir"in dosyası <c>Pending</c> kalır. Kalansızken kümenin açık dosyasına yönlendiren kural
    /// (reddedildi) <c>beta</c>'yı kırmızıya çevirirdi.
    /// </summary>
    [Theory]
    [InlineData("alfa")]
    [InlineData("beta")]
    public async Task Kalani_decidedan_once_Elle_gir_alirsa_karar_listenin_dosyasina_almazsa_kalanin_dosyasina_belgeli(string sira)
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var a = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var b = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var ownAt = DateTimeOffset.UtcNow.AddHours(-3);
        var own = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.RecipientPays, ownAt);
        await RunnerSeed.BindAsync(kit, a.Id, own, ownAt);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
            [new(a.Id, 100m, BoundShipmentId: own, BoundSetAt: ownAt), new(b.Id, 100m)], AskBound);
        Guid? manual = null;
        if (sira == "beta")
        {
            var manualAt = DateTimeOffset.UtcNow.AddMinutes(-10);
            manual = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Pending, manualAt);
            await RunnerSeed.BindAsync(kit, b.Id, manual.Value, manualAt);
        }

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var ownBefore = await kit.ShipmentAsync(own);
        var listed = await ListedShipmentAsync(kit, stepId);
        listed.Should().NotBeNull();
        (listed!.Id, listed.Status).Should().Be((own, "recipientpays"), "ön koşul: iki sırada da liste adımın kendi dosyasını gösterir");

        var result = await OkAsync(await DecideAsync(kit, stepId, Body("hold", step.Version, shipmentVersion: listed.Version)));

        (await RunnerSeed.LoadStepAsync(kit, stepId)).State.Should().Be(PaymentShipmentStepState.Bound);
        var ownNow = await kit.ShipmentAsync(own);
        var bFile = (await kit.OrderAsync(b.Id)).ShipmentId;
        if (sira == "alfa")
        {
            bFile.Should().NotBeNull("kalan bağlanır").And.NotBe(own, "alıcı ödemeli dosya bağ almaz");
            (result.ShipmentId, (await kit.ShipmentAsync(bFile!.Value)).Status).Should().Be((bFile, ShipmentStatus.Held),
                "karar kalanın dosyasına");
            (ownNow.Status, ownNow.Version, ownNow.CommandedAt).Should().Be(
                (ShipmentStatus.RecipientPays, ownBefore.Version, ownBefore.CommandedAt), "masaüstünün \"Alıcı öder\"i kalır");
        }
        else
        {
            bFile.Should().Be(manual, "kalanı \"Elle gir\" aldı: küme kalansız");
            (result.ShipmentId, ownNow.Status).Should().Be(((Guid?)own, ShipmentStatus.Held),
                "karar listenin dosyasına: alıcı ödemeli dosya yeniden açılır");
            (await kit.ShipmentAsync(manual!.Value)).Status.Should().Be(ShipmentStatus.Pending, "\"Elle gir\"in dosyasına dokunulmaz");
        }
    }

    // ── Yardımcılar (kapanmış dosya ve bekleme) ───────────────────────────────

    /// <summary><see cref="Secimsiz_kararda_kargolanmis_dosyada_kalan_baglanir_karar_kalanin_dosyasina"/>'nın kurulumu: A ve B
    /// (100'er, devredilmiş yayında) ve onları isteyen 80 kargolu kayıt; ilk ödeme 100 ile A'yı adımıyla yeni bir dosyaya bağladı, dosya
    /// verilen kapanmış durumda; ikinci ödeme 100'ün A + B <c>NeedsDecision(Shortage)</c> kartı (kalan 80). Adım, A'nın dosyası, A, B.</summary>
    private static async Task<(Guid Step, Guid File, Order A, Order B)> ShortageOverClosedFileAsync(Kit kit, string customer,
        Guid session, ShipmentStatus closed)
    {
        var a = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var b = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(kit, customer, session, [a, b], fee: 80m, DateTimeOffset.UtcNow.AddHours(-5));
        var firstPayment = await RunnerSeed.PaymentAsync(kit, 100m);
        await RunnerSeed.AllocateAsync(kit, firstPayment, record, 100m, DateTimeOffset.UtcNow.AddHours(-4));
        await RunnerSeed.BoundStepAsync(kit, firstPayment, customer, record, [a], DateTimeOffset.UtcNow.AddHours(-4));
        var fileA = (await kit.OrderAsync(a.Id)).ShipmentId!.Value;
        await RunnerSeed.SetFileStatusAsync(kit, fileA, closed);
        var secondPayment = await RunnerSeed.PaymentAsync(kit, 100m);
        await RunnerSeed.AllocateAsync(kit, secondPayment, record, 100m, DateTimeOffset.UtcNow.AddHours(-3));
        var stepId = await RunnerSeed.StepAsync(kit, secondPayment, customer,
            [new(a.Id, 100m, record), new(b.Id, 100m, record)], s => RunnerSeed.Ask(s, PaymentShipmentStepReason.Shortage));
        return (stepId, fileA, a, b);
    }

    /// <summary>Ücretsiz istekli kardeş ödemesi (<see cref="RunnerSeed.SiblingsAsync"/>: TT onaydan önce 80'e inip sonra 100'e döndü,
    /// 480 + 20 ödendi; yayın canlı), IG kartı <c>NeedsDecision(Shortage)</c>.</summary>
    private static async Task<RunnerSeed.Siblings> FreeSiblingsAsync(Kit kit, int igOrders, int cancelledIg)
    {
        var s = await RunnerSeed.SiblingsAsync(kit, fee: 0m, igOrders: igOrders, cancelledIg: cancelledIg, paid: 480m, more: 20m);
        await kit.WithDbAsync(async db =>
            RunnerSeed.Ask(await db.PaymentShipmentSteps.SingleAsync(x => x.Id == s.IgStep), PaymentShipmentStepReason.Shortage));
        return s;
    }

    /// <summary>IG'nin verilen siparişlerini tahsissiz başka bir ödemenin canlı <c>Bound</c> adımı (satırları aynı kayda bağlı) yeni bir
    /// dosyaya bağlamış; dosya verilen durumda. Dosya.</summary>
    private static async Task<Guid> OtherStepBindsAsync(Kit kit, RunnerSeed.Siblings s, IReadOnlyList<Order> orders,
        ShipmentStatus status)
    {
        await RunnerSeed.BoundStepAsync(kit, await RunnerSeed.PaymentAsync(kit, orders.Sum(o => o.Price)), s.Ig, s.Record, orders,
            DateTimeOffset.UtcNow.AddMinutes(-30));
        var file = (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value;
        if (status != ShipmentStatus.Pending) await RunnerSeed.SetFileStatusAsync(kit, file, status);
        return file;
    }

    /// <summary>Siparişleri yeni, açık bir dosyaya bağlamış, onayı geri alınmış adım (<c>Reverting</c>, koşucusu henüz koşmadı). Adım ve
    /// dosya.</summary>
    private static async Task<(Guid Step, Guid File)> RevertingBondAsync(Kit kit, string customer, params Order[] orders)
    {
        var stepId = await RunnerSeed.BoundStepAsync(kit, await RunnerSeed.PaymentAsync(kit, orders.Sum(o => o.Price)), customer,
            Guid.NewGuid(), orders, DateTimeOffset.UtcNow.AddHours(-2));
        await kit.WithDbAsync(async db =>
            PaymentShipmentSteps.Revert([await db.PaymentShipmentSteps.SingleAsync(x => x.Id == stepId)], DateTimeOffset.UtcNow));
        return (stepId, (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value);
    }

    /// <summary>Adım bağlıyken sorulur: <c>BoundNeedsDecision(OrdersChanged)</c> (onaydan sonraki iptalin sorusu), sıradaki deneme
    /// boş.</summary>
    private static void AskBound(PaymentShipmentStep step) =>
        (step.State, step.Reason, step.NextAttemptAt) =
        (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.OrdersChanged, null);

    /// <summary>
    /// Belirsiz'in kalansız istisnasının ortak akışı (kardeş ödemesi, IG kartının kümesi verilen dosyada başka adımın bağıyla): düz okumada
    /// kalan 0; kart 409 <c>sibling-pending</c> alır, adım, olay ve dosya aynı; yayın devredilip TT bağlanınca kalan 40 olur, aynı
    /// <c>requestId</c>'yle karar dosyaya uygulanır (<c>Held</c>, adım <c>Bound</c>, tek <c>ShipmentDecided</c>).
    /// </summary>
    private async Task SiblingPendingUntilSiblingBindsAsync(Kit kit, RunnerSeed.Siblings s, Guid file, ShipmentStatus status)
    {
        (await RunnerSeed.RemainingAsync(_factory, kit, s.Ig, s.Record)).Should().Be(0m, "ön koşul: düz okuma, TT bağsız");
        var step = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        var listed = await ListedShipmentAsync(kit, s.IgStep);
        listed.Should().NotBeNull();
        (listed!.Id, listed.Status).Should().Be((file, status.ToString().ToLowerInvariant()), "ön koşul: kümenin bugünkü dosyası");
        var fileBefore = await kit.ShipmentAsync(file);
        var body = Body("hold", step.Version, shipmentVersion: listed.Version);

        await SiblingPendingAsync(await DecideAsync(kit, s.IgStep, body));

        var unchanged = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (unchanged.State, unchanged.Reason, unchanged.Version, unchanged.LastRequestId, unchanged.Decision).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Shortage, step.Version,
                (Guid?)null, (PaymentShipmentStepDecision?)null), "yazım yok: karar saklanmadı");
        (await RunnerSeed.EventsAsync(kit, s.IgStep)).Should().BeEmpty();
        var fileNow = await kit.ShipmentAsync(file);
        (fileNow.Status, fileNow.Version).Should().Be((status, fileBefore.Version));

        await RunnerSeed.ReleaseAsync(kit, s.Session);
        (await RunAsync(s.TtStep)).Should().Be(StepRunOutcome.Bound, "ön koşul: kardeş bağlandı");
        (await RunnerSeed.RemainingAsync(_factory, kit, s.Ig, s.Record)).Should().Be(40m, "ön koşul: TT'nin onay fiyatı sayılır");

        var result = await OkAsync(await DecideAsync(kit, s.IgStep, body));

        (result.State, result.Stored, result.Decision, result.ShipmentId).Should().Be(("bound", false, "hold", (Guid?)file));
        (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Held, "kalansız kümede karar dosya yolunun dosyasına");
        var decided = await RunnerSeed.LoadStepAsync(kit, s.IgStep);
        (decided.State, decided.Decision, decided.LastRequestId).Should().Be((PaymentShipmentStepState.Bound,
            (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold, (Guid?)(Guid)body["requestId"]!));
        (await DecidedAsync(kit, s.IgStep)).Should().ContainSingle();
    }

    /// <summary>409 <c>sibling-pending</c>: başlık ve metin.</summary>
    private static async Task SiblingPendingAsync(HttpResponseMessage resp)
    {
        var text = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, text);
        using var problem = JsonDocument.Parse(text);
        (problem.RootElement.GetProperty("title").GetString(), problem.RootElement.GetProperty("detail").GetString()).Should().Be(
            ("sibling-pending", "Siparişlerin bir kısmı henüz kargo dosyasına bağlanmadı; birazdan yeniden deneyin."));
    }
}
