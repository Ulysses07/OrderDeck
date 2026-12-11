using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Kargo adımının koşucusu ile masaüstünün kargo komutlarının (<c>attach-shipment</c>, <c>shipment-decision</c>, <c>cancel</c>) yarışları
/// gerçek SQL Server'da (banka havalesi spec'i 2026-10-10 §15 Testler "Kargo", §4.6.5, §4.6.6-2/3; S3d planı Görev 13, Karar 11, 14, 16, 17;
/// soru 8 = 2; Review Focus 1, 4) ve S1b'nin bıraktığı <c>shipment-decision</c> ∥ <c>attach-shipment</c> yarışı. Hakemler: müşteri
/// satırının <c>ship</c> kilidi (koşucu ve iki kargo komutu aynı adla alır, Karar 11; <c>cancel</c> almaz), siparişin <c>SyncVersion</c>'ı
/// ve dosyanın <c>Version</c>'ı (K7 türetmesi ve iki çekirdek artırır). Kararın geri çevrilmesinin ölçütü <c>Status</c> +
/// <c>CommandedAt</c>'tir (Karar 17 b): masaüstünün aynı türden kararı durumu değiştirmese de damgayı basar, geri çevirme ona dokunmaz.
/// Kurulum sınıfın kitinden (mod On, bankasız lisans), adımlar <see cref="RunnerSeed"/> ile tohumlanır, koşucu DI'dan. Sıra
/// <see cref="CommandHookFactory"/>'nin kancalarıyla (kayıttan ya da sorgudan hemen önce rakip); rakibin kilitte beklediği
/// <see cref="AppLockWaiterProbe"/> ile görülür, sabit süre yok; önce sonuç, en sonda bekleme iddia edilir. Kilit kancanın dönüşünde
/// değil, tutan işlemin commit'inde bırakılır: o commit'ten hemen önce rakibin hâlâ beklediği bir kez daha yoklanır ve bekleme
/// iddialarının ilki odur (kontrolcü eki d, <see cref="LockReleaseProbe"/>). Kilit bekleme sınırını aşan komut kilit bırakılmadan
/// aynı başlıklı 409 <c>stale</c> ile döner, denemeleri tükenen koşucu kilit bırakılmadan döner; yoklama bunları dışarıda bırakır.
/// İlk denemesi zaman aşımına uğrayıp sonraki denemesi bekleyen koşucunun sonucu yine kilit bırakıldıktan sonradır.
/// </summary>
public sealed partial class SalesCommandsRelationalTests
{
    /// <summary>Probun üst sınırı: tam paketin yükü altında da rakibin kilitte görülmesine yeter. Bekleme süresi iddia edilmez.</summary>
    private static readonly TimeSpan StepWaitLimit = TimeSpan.FromSeconds(30);

    // ── Kargo ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Koşucu ∥ "Elle gir"in işaretsiz <c>attach-shipment</c>'ı aynı kümede, iki sırada; ikisi aynı <c>ship</c> kilidini alır, önce giren
    /// kilidi tutarken öbürü bekler. <c>koşucu önce</c>: koşucu kümeyi bağlar; attach'ın güncel kümesi boş: 409 <c>stale</c>.
    /// <c>attach önce</c>: attach kümeyi kendi dosyasına bağlar; koşucu siparişleri başka bağla bağlı bulur ("Elle gir" adım değildir:
    /// kalan ödemesi yok): <c>NeedsDecision(NothingToBind)</c>, düşen <c>boundelsewhere</c>. Sipariş iki dosyaya bağlanmaz.
    /// </summary>
    [Theory]
    [InlineData("koşucu önce")]
    [InlineData("attach önce")]
    public async Task Kosucu_ile_attach_iki_sira(string sira)
    {
        var customer = RunnerSeed.NewCustomer();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var orders = new[]
        {
            await RunnerSeed.OrderAsync(_kit, session, customer, 100m), await RunnerSeed.OrderAsync(_kit, session, customer, 100m),
        };
        var step = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 200m), customer,
            orders.Select(o => new RunnerSeed.Row(o.Id, 100m)));
        var proposed = Guid.NewGuid();
        var attachBody = _kit.AttachShipment(Guid.NewGuid(), customer, proposed, orders);
        var (waited, doneWhileHeld) = (false, true);

        if (sira == "koşucu önce")
        {
            Task<HttpResponseMessage>? attach = null;
            _factory.Hook.When = db => StepWrites(db, step);
            _factory.Hook.Before = async () =>
            {
                attach = Task.Run(() => _kit.SendAsync(attachBody));
                (waited, doneWhileHeld) = await LockWaitAsync(attach);
                ProbeBeforeRelease();
            };

            (await RunStepAsync(step)).Should().Be(StepRunOutcome.Bound);

            attach.Should().NotBeNull("kanca attach'ı koşucunun kaydından önce başlatmalı");
            var rejected = await attach!;
            rejected.StatusCode.Should().Be(HttpStatusCode.Conflict, await rejected.Content.ReadAsStringAsync());
            var problem = await Kit.ProblemAsync(rejected);
            problem.GetProperty("title").GetString().Should().Be("stale");
            problem.GetProperty("candidates").GetArrayLength().Should().Be(0, "kilit kümeyi koşucunun yazımından sonra okutur");
            var file = (await _kit.OrderAsync(orders[0].Id)).ShipmentId;
            file.Should().NotBe(proposed);
            foreach (var order in orders) (await _kit.OrderAsync(order.Id)).ShipmentId.Should().Be(file);
        }
        else
        {
            Task<StepRunOutcome>? runner = null;
            _factory.Hook.When = CommandLogs;
            _factory.Hook.Before = async () =>
            {
                runner = Task.Run(() => RunStepAsync(step));
                (waited, doneWhileHeld) = await LockWaitAsync(runner);
                ProbeBeforeRelease();
            };

            await SendOkAsync(attachBody);

            runner.Should().NotBeNull("kanca koşucuyu attach'ın kaydından önce başlatmalı");
            (await runner!).Should().Be(StepRunOutcome.NeedsDecision);
            var lost = await RunnerSeed.LoadStepAsync(_kit, step);
            (lost.State, lost.Reason).Should().Be(
                (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.NothingToBind));
            RunnerSeed.BoundOf((await RunnerSeed.EventsAsync(_kit, step)).Should()
                    .ContainSingle(e => e.Action == BankDecisionActions.ShipmentBound).Subject)
                .Should().BeEquivalentTo(new RunnerSeed.BoundDetails(null, 0, 0, new Dictionary<string, int> { ["boundelsewhere"] = 2 }));
            foreach (var order in orders) (await _kit.OrderAsync(order.Id)).ShipmentId.Should().Be(proposed);
        }

        (await _kit.ShipmentsOfAsync(customer)).Should().ContainSingle($"{sira}: sipariş iki dosyaya bağlanmaz");
        _factory.Release.StillWaiting.Should().BeTrue(
            $"{sira}: kaybeden kilit bırakılmadan hemen önce hâlâ bekler (zaman aşımıyla dönmez)");
        doneWhileHeld.Should().BeFalse($"{sira}: kaybeden önce girenin kilidi bırakılmadan bitmez");
        waited.Should().BeTrue($"{sira}: koşucu ve attach aynı ship kilidini ister");
    }

    /// <summary>
    /// Koşucu ∥ iptal ve kargoya verme. (1) <c>ship-now önce</c>: koşucunun ilk denemesinin kilitli mod okumasından hemen önce masaüstü
    /// müşterinin açık dosyasını kargolar; koşucu kilidi sonra alır, açık dosya bulamaz, kümeyi yeni bir dosyaya bağlar (kargolanmış dosya
    /// donmuş tutarıyla kalır). (2) <c>SyncVersion</c> jetonu: koşucunun kaydından hemen önce bir siparişin <c>cancel</c>'ı commit eder
    /// (müşteri kilidini almaz); kayıt siparişin jetonunda düşer, yeniden deneme iptali görür: iptal edilen düşer, kalan bağlanır, onaydan
    /// sonraki iptalin kart satırı soruyu doğurur (<c>BoundNeedsDecision(OrdersChanged)</c>; Karar 21 b).
    /// </summary>
    [Fact]
    public async Task Kosucu_ile_cancel_ve_ship_now()
    {
        var customer = RunnerSeed.NewCustomer();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var open = await RunnerSeed.FileWithOrdersAsync(_kit, session, customer, 100m);
        var openVersion = (await _kit.ShipmentAsync(open)).Version;
        var cancelled = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var kept = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var step = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 200m), customer,
            [new(cancelled.Id, 100m), new(kept.Id, 100m)]);
        HttpResponseMessage? shipNow = null, cancel = null;
        _factory.Queries.Arm(
            after: sql => sql.Contains("FROM [PaymentShipmentSteps]", StringComparison.Ordinal),
            when: sql => sql.Contains("READCOMMITTEDLOCK", StringComparison.Ordinal),
            before: async () => shipNow = await _kit.SendAsync(_kit.ShipmentDecision(Guid.NewGuid(), open, "ship-now", openVersion)));
        _factory.Hook.When = db => StepWrites(db, step);
        _factory.Hook.Before = async () => cancel = await _kit.SendAsync(_kit.Cancel(Guid.NewGuid(), "customer", cancelled));

        (await RunStepAsync(step)).Should().Be(StepRunOutcome.NeedsDecision);

        shipNow.Should().NotBeNull("kanca kargoya vermeyi koşucunun mod okumasından önce koşturmalı");
        shipNow!.StatusCode.Should().Be(HttpStatusCode.OK, await shipNow.Content.ReadAsStringAsync());
        cancel.Should().NotBeNull("kanca iptali koşucunun kaydından önce koşturmalı");
        cancel!.StatusCode.Should().Be(HttpStatusCode.OK, await cancel.Content.ReadAsStringAsync());
        (await _kit.ShipmentAsync(open)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Shipped, CumulativeAmount = 100m },
            "kargolanmış dosya donmuş tutarıyla kalır");
        var file = (await _kit.OrderAsync(kept.Id)).ShipmentId;
        file.Should().NotBeNull().And.NotBe(open, "ship-now önce: koşucu yeni dosya açar");
        (await _kit.ShipmentAsync(file!.Value)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Pending, CumulativeAmount = 100m });
        (await _kit.OrderAsync(cancelled.Id)).Should().BeEquivalentTo(new { ShipmentId = (Guid?)null, SyncVersion = 2 },
            "iptal kazandı: koşucunun ilk denemesi siparişin jetonunda düştü");
        (await _kit.OrderAsync(cancelled.Id)).CancelledAt.Should().NotBeNull();
        var asked = await RunnerSeed.LoadStepAsync(_kit, step);
        (asked.State, asked.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged),
            "onaydan sonra iptal edilen kart satırı soruyu doğurur");
        RunnerSeed.BoundOf((await RunnerSeed.EventsAsync(_kit, step)).Should()
                .ContainSingle(e => e.Action == BankDecisionActions.ShipmentBound).Subject)
            .Should().BeEquivalentTo(new RunnerSeed.BoundDetails(file, 1, 0, new Dictionary<string, int> { ["cancelled"] = 1 }));
    }

    /// <summary>
    /// Banka adımlarını bilmeyen (bugünkü) WPF koşucunun bağını akıştan alır (§4.6.6-4, §4.4): koşucu <c>WpfReplicas</c> ve
    /// <c>SalesCommandLogs</c> satırı yazmaz ama siparişleri ve dosyayı kapsamın kuralıyla değişmiş bildirir; <c>sales/changes</c>'ın
    /// bir sonraki sayfasında bağlanan siparişler (dosyasıyla, damgasıyla, yeni sürümüyle) ve açılan dosya iner.
    /// </summary>
    [Fact]
    public async Task Eski_WPF_kosucunun_bagini_akistan_alir()
    {
        var customer = RunnerSeed.NewCustomer();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var orders = new[]
        {
            await RunnerSeed.OrderAsync(_kit, session, customer, 100m), await RunnerSeed.OrderAsync(_kit, session, customer, 150m),
        };
        var step = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 250m), customer,
            orders.Select(o => new RunnerSeed.Row(o.Id, o.Price)));
        var cursor = (await ChangesAsync(afterSeq: 0)).NextAfterSeq;

        (await RunStepAsync(step)).Should().Be(StepRunOutcome.Bound);

        var file = (await _kit.OrderAsync(orders[0].Id)).ShipmentId!.Value;
        var page = await ChangesAsync(cursor);
        var downloaded = page.Items.Where(i => i.Kind == SalesChangeItem.KindOrder).Select(i => i.Order!).ToList();
        downloaded.Select(o => o.Id).Should().BeEquivalentTo(orders.Select(o => o.Id), "bağlanan siparişler iner");
        foreach (var order in downloaded)
        {
            var saved = await _kit.OrderAsync(order.Id);
            order.Should().BeEquivalentTo(new { ShipmentId = (Guid?)file, saved.ShipmentSetAt, Version = 2 },
                "WPF siparişin bağını, damgasını ve sürümünü akıştan alır");
        }
        page.Items.Where(i => i.Kind == SalesChangeItem.KindShipment).Select(i => i.Shipment!).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Id = file, CustomerId = customer, Status = "pending", CumulativeAmount = 250m },
                "açılan dosya iner");
        (await _kit.LogsAsync()).Should().BeEmpty("koşucu komut günlüğü yazmaz");
    }

    // ── S1b'nin bıraktığı shipment-decision yarışı ───────────────────────────

    /// <summary>
    /// Masaüstünün <c>shipment-decision</c>'ı ∥ koşucu, müşterinin açık dosyasında (Karar 11; §7.2). <c>ship-now önce</c>: komut kilidi
    /// tutarken koşucu bekler; komut dosyayı kargolar, koşucu kümeyi yeni bir dosyaya bağlar, kargolanmış dosya donmuş tutarıyla kalır.
    /// <c>koşucu önce</c>: koşucu kilidi tutarken komut bekler; koşucu kümeyi açık dosyaya bağlar (sürüm + 1), komut ekranın sürümüyle
    /// 409 <c>stale</c> alır; güncel sürümle yeniden gönderilen kargoya verme yeni bağı da kapsar.
    /// </summary>
    [Fact]
    public async Task Shipment_decision_ile_kosucu()
    {
        // ship-now önce
        var first = RunnerSeed.NewCustomer();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var firstOpen = await RunnerSeed.FileWithOrdersAsync(_kit, session, first, 100m);
        var firstOrder = await RunnerSeed.OrderAsync(_kit, session, first, 100m);
        var firstStep = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 100m), first, [new(firstOrder.Id, 100m)]);
        Task<StepRunOutcome>? runner = null;
        var (waited, doneWhileHeld) = (false, true);
        _factory.Hook.When = CommandLogs;
        _factory.Hook.Before = async () =>
        {
            runner = Task.Run(() => RunStepAsync(firstStep));
            (waited, doneWhileHeld) = await LockWaitAsync(runner);
            ProbeBeforeRelease();
        };

        await SendOkAsync(_kit.ShipmentDecision(Guid.NewGuid(), firstOpen, "ship-now", (await _kit.ShipmentAsync(firstOpen)).Version));

        runner.Should().NotBeNull();
        (await runner!).Should().Be(StepRunOutcome.Bound);
        var opened = (await _kit.OrderAsync(firstOrder.Id)).ShipmentId;
        opened.Should().NotBeNull().And.NotBe(firstOpen, "ship-now önce: koşucu yeni dosya açar");
        (await _kit.ShipmentAsync(firstOpen)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Shipped, CumulativeAmount = 100m });
        _factory.Release.StillWaiting.Should().BeTrue(
            "ship-now önce: koşucu komutun kilidi bırakılmadan hemen önce hâlâ bekler (zaman aşımıyla dönmez)");
        doneWhileHeld.Should().BeFalse("ship-now önce: koşucu komutun kilidi bırakılmadan bitmez");
        waited.Should().BeTrue("ship-now önce: koşucu ve shipment-decision aynı ship kilidini ister");

        // koşucu önce
        var second = RunnerSeed.NewCustomer();
        var secondOpen = await RunnerSeed.FileWithOrdersAsync(_kit, session, second, 100m);
        var screenVersion = (await _kit.ShipmentAsync(secondOpen)).Version;
        var secondOrder = await RunnerSeed.OrderAsync(_kit, session, second, 100m);
        var secondStep = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 100m), second, [new(secondOrder.Id, 100m)]);
        Task<HttpResponseMessage>? command = null;
        (waited, doneWhileHeld) = (false, true);
        _factory.Hook.When = db => StepWrites(db, secondStep);
        _factory.Hook.Before = async () =>
        {
            command = Task.Run(() => _kit.SendAsync(_kit.ShipmentDecision(Guid.NewGuid(), secondOpen, "ship-now", screenVersion)));
            (waited, doneWhileHeld) = await LockWaitAsync(command);
            ProbeBeforeRelease();
        };

        (await RunStepAsync(secondStep)).Should().Be(StepRunOutcome.Bound);

        command.Should().NotBeNull();
        var stale = await command!;
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync());
        (await Kit.ProblemAsync(stale)).GetProperty("title").GetString().Should().Be("stale", "koşucunun bağı dosyanın sürümünü ilerletti");
        (await _kit.OrderAsync(secondOrder.Id)).ShipmentId.Should().Be(secondOpen, "koşucu açık dosyaya bağladı");
        await SendOkAsync(_kit.ShipmentDecision(Guid.NewGuid(), secondOpen, "ship-now", (await _kit.ShipmentAsync(secondOpen)).Version));
        (await _kit.ShipmentAsync(secondOpen)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Shipped, CumulativeAmount = 200m },
            "kargoya verme koşucunun yeni bağını da kapsar");
        (await _kit.OrderAsync(secondOrder.Id)).ShipmentId.Should().Be(secondOpen);
        _factory.Release.StillWaiting.Should().BeTrue(
            "koşucu önce: komut koşucunun kilidi bırakılmadan hemen önce hâlâ bekler: 409 zaman aşımından değil");
        doneWhileHeld.Should().BeFalse("koşucu önce: komut koşucunun kilidi bırakılmadan bitmez");
        waited.Should().BeTrue("koşucu önce: komut ve koşucu aynı ship kilidini ister");
    }

    /// <summary>
    /// Masaüstünün <c>shipment-decision</c>'ı ∥ "Elle gir"in <c>attach-shipment</c>'ı (S1b'nin bıraktığı yarış; §10.1-6/7, §7.2), iki
    /// sırada; ikisi aynı <c>ship</c> kilidini alır. <c>attach önce</c>: attach yeni siparişi açık dosyaya bağlar (sürüm + 1), kargoya verme
    /// ekranın sürümüyle 409 <c>stale</c>. <c>ship-now önce</c>: dosya kargolanır, attach açık dosya bulamaz ve siparişi yeni dosyaya bağlar.
    /// Sipariş iki dosyaya bağlanmaz. İki komutun <c>ship</c> kilidi kalkarsa iki sıra da kırmızıdır: rakip beklemeden yazıp commit eder,
    /// önce gelen komut kaydında dosyanın sürüm jetonuna çarpar ve 409 <c>stale</c> alır.
    /// </summary>
    [Theory]
    [InlineData("attach önce")]
    [InlineData("ship-now önce")]
    public async Task Shipment_decision_ile_attach_iki_sira(string sira)
    {
        var customer = RunnerSeed.NewCustomer();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var open = await RunnerSeed.FileWithOrdersAsync(_kit, session, customer, 100m);
        var screenVersion = (await _kit.ShipmentAsync(open)).Version;
        var order = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var proposed = Guid.NewGuid();
        var attachBody = _kit.AttachShipment(Guid.NewGuid(), customer, proposed, [order]);
        var shipNowBody = _kit.ShipmentDecision(Guid.NewGuid(), open, "ship-now", screenVersion);
        Task<HttpResponseMessage>? rival = null;
        var (waited, doneWhileHeld) = (false, true);
        _factory.Hook.When = CommandLogs;
        _factory.Hook.Before = async () =>
        {
            rival = Task.Run(() => _kit.SendAsync(sira == "attach önce" ? shipNowBody : attachBody));
            (waited, doneWhileHeld) = await LockWaitAsync(rival);
            ProbeBeforeRelease();
        };

        await SendOkAsync(sira == "attach önce" ? attachBody : shipNowBody);

        rival.Should().NotBeNull();
        var second = await rival!;
        if (sira == "attach önce")
        {
            second.StatusCode.Should().Be(HttpStatusCode.Conflict, await second.Content.ReadAsStringAsync());
            (await Kit.ProblemAsync(second)).GetProperty("title").GetString().Should().Be("stale", "attach dosyanın sürümünü ilerletti");
            (await _kit.OrderAsync(order.Id)).ShipmentId.Should().Be(open);
            (await _kit.ShipmentAsync(open)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Pending, CumulativeAmount = 200m });
            (await _kit.ShipmentsOfAsync(customer)).Should().ContainSingle();
        }
        else
        {
            second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
            (await Kit.ReadAsync(second)).Result.GetProperty("shipmentId").GetGuid().Should().Be(proposed, "açık dosya yok: yeni dosya");
            (await _kit.OrderAsync(order.Id)).ShipmentId.Should().Be(proposed);
            (await _kit.ShipmentAsync(open)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Shipped, CumulativeAmount = 100m },
                "kargolanmış dosya yeni siparişi almaz");
            (await _kit.ShipmentsOfAsync(customer)).Should().HaveCount(2);
        }
        _factory.Release.StillWaiting.Should().BeTrue(
            $"{sira}: ikinci komut ilkinin kilidi bırakılmadan hemen önce hâlâ bekler (zaman aşımıyla dönmez)");
        doneWhileHeld.Should().BeFalse($"{sira}: ikinci komut ilkinin kilidi bırakılmadan bitmez");
        waited.Should().BeTrue($"{sira}: iki kargo komutu aynı ship kilidini ister");
    }

    // ── Kararın geri çevrilmesi (soru 8 = 2, Karar 17) ───────────────────────

    /// <summary>
    /// Geri alınan adımın kararının geri çevrilmesi ∥ masaüstünün aynı dosyadaki <c>shipment-decision</c>'ı, iki sırada (Karar 17 b, c;
    /// soru 8 = 2). Adım saklı "Beklet"i bağladığı dosyaya uyguladı (<c>ShipmentDecisionApplied</c>, dosya <c>Held</c>), onay geri alındı.
    /// <c>karar önce</c>: masaüstünün aynı türden "Beklet"i <c>ship</c> kilidini tutarken koşucunun <c>Reverting</c> koşusu bekler; komut
    /// durumu değiştirmez ama damgayı basar; koşucu dosyaya dokunmaz (<c>Held</c>, komutun damgası), olay <c>kept</c>. <c>geri alma
    /// önce</c>: koşucu kilidi tutarken komut bekler; dosya <c>Pending</c>'e döner (<c>restored</c>), komut ekranın sürümüyle 409
    /// <c>stale</c> alır. İnsan kararı hiç sessizce ezilmez. Ölçütten <c>CommandedAt</c> kalkarsa <c>karar önce</c> kolu kırmızıdır:
    /// durum aynı kaldığı için dosya döner, masaüstünün yeni kararı ezilir.
    /// </summary>
    [Theory]
    [InlineData("karar önce")]
    [InlineData("geri alma önce")]
    public async Task Geri_almanin_karar_donusu_ile_shipment_decision_ayni_dosya_iki_sira(string sira)
    {
        var customer = RunnerSeed.NewCustomer();
        var held = await HeldByStepAsync(customer);
        await RevertStepAsync(held.Step);
        var screen = await _kit.ShipmentAsync(held.File);
        var holdBody = _kit.ShipmentDecision(Guid.NewGuid(), held.File, "hold", screen.Version);
        var (waited, doneWhileHeld) = (false, true);

        if (sira == "karar önce")
        {
            Task<StepRunOutcome>? runner = null;
            _factory.Hook.When = CommandLogs;
            _factory.Hook.Before = async () =>
            {
                runner = Task.Run(() => RunStepAsync(held.Step));
                (waited, doneWhileHeld) = await LockWaitAsync(runner);
                ProbeBeforeRelease();
            };

            var command = await SendOkAsync(holdBody);

            runner.Should().NotBeNull();
            (await runner!).Should().Be(StepRunOutcome.Closed);
            var stamped = (await Kit.ReadAsync(command)).Shipments.Should().ContainSingle(s => s.Id == held.File).Subject.CommandedAt;
            stamped.Should().NotBe(screen.CommandedAt, "ön koşul: aynı türden karar damgayı bastı");
            (await _kit.ShipmentAsync(held.File)).Should().BeEquivalentTo(new { Status = ShipmentStatus.Held, CommandedAt = stamped },
                "koşucu insan kararının dosyasına dokunmaz");
            RevertedFilesOf(await SingleEventAsync(held.Step, BankDecisionActions.ShipmentDecisionReverted))
                .Should().Equal([(held.File, "kept", "held")]);
        }
        else
        {
            Task<HttpResponseMessage>? command = null;
            _factory.Hook.When = db => StepWrites(db, held.Step);
            _factory.Hook.Before = async () =>
            {
                command = Task.Run(() => _kit.SendAsync(holdBody));
                (waited, doneWhileHeld) = await LockWaitAsync(command);
                ProbeBeforeRelease();
            };

            (await RunStepAsync(held.Step)).Should().Be(StepRunOutcome.Closed);

            command.Should().NotBeNull();
            var stale = await command!;
            stale.StatusCode.Should().Be(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync());
            (await Kit.ProblemAsync(stale)).GetProperty("title").GetString().Should().Be("stale",
                "geri çevirme dosyanın sürümünü ilerletti: ekran yenilenir, karar sessizce ezilmez");
            (await _kit.ShipmentAsync(held.File)).Status.Should().Be(ShipmentStatus.Pending, "karar geri çevrildi");
            RevertedFilesOf(await SingleEventAsync(held.Step, BankDecisionActions.ShipmentDecisionReverted))
                .Should().Equal([(held.File, "restored", "pending")]);
        }

        (await _kit.OrderAsync(held.Order)).ShipmentId.Should().BeNull($"{sira}: adımın kurduğu bağ çözüldü");
        (await RunnerSeed.LoadStepAsync(_kit, held.Step)).State.Should().Be(PaymentShipmentStepState.Closed);
        _factory.Release.StillWaiting.Should().BeTrue(
            $"{sira}: ikinci gelen ilkinin kilidi bırakılmadan hemen önce hâlâ bekler (zaman aşımıyla dönmez)");
        doneWhileHeld.Should().BeFalse($"{sira}: ikinci gelen ilkinin kilidi bırakılmadan bitmez");
        waited.Should().BeTrue($"{sira}: koşucu ve shipment-decision aynı ship kilidini ister");
    }

    /// <summary>
    /// Geri almanın koşucusu türetme jetonunda yeniden dener ve kararı yine geri çevirir (Karar 9, 17 b). Adımın kararının dosyasına
    /// adımsız bir bağ da vardır (mod Off'un yerel yolu: komut damgası basmaz). Koşucu dosyayı ve siparişleri yükledikten sonra,
    /// kaydından hemen önce o bağlı siparişin iptali commit eder; K7 türetmesi dosyanın tutarını ve sürümünü değiştirir, durumuna ve
    /// <c>CommandedAt</c>'ine dokunmaz. İlk deneme dosya jetonunda düşer; ikinci deneme izleyiciyi temizleyip taze dosyayı okur: karar yine
    /// dokunulmamış görünür, dosya <c>Pending</c>'e döner (<c>restored</c>), tek <c>ShipmentDecisionReverted</c>.
    /// </summary>
    [Fact]
    public async Task Geri_alma_kosucusu_turetme_jetonunda_yeniden_dener_karari_yine_geri_alir()
    {
        var customer = RunnerSeed.NewCustomer();
        var held = await HeldByStepAsync(customer);
        var other = await RunnerSeed.OrderAsync(_kit, held.Session, customer, 50m, o =>
        {
            o.ShipmentId = held.File;
            o.ShipmentSetAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        });
        await _kit.WithDbAsync(async db => (await db.Shipments.SingleAsync(s => s.Id == held.File)).CumulativeAmount = 150m);
        await RevertStepAsync(held.Step);
        var before = await _kit.ShipmentAsync(held.File);
        HttpResponseMessage? cancel = null;
        _factory.Hook.When = db => StepWrites(db, held.Step);
        _factory.Hook.Before = async () => cancel = await _kit.SendAsync(_kit.Cancel(Guid.NewGuid(), "customer", other));

        (await RunStepAsync(held.Step)).Should().Be(StepRunOutcome.Closed, "ikinci deneme kararı geri çevirir");

        cancel.Should().NotBeNull("kanca iptali koşucunun kaydından önce koşturmalı");
        cancel!.StatusCode.Should().Be(HttpStatusCode.OK, await cancel.Content.ReadAsStringAsync());
        var after = await _kit.ShipmentAsync(held.File);
        after.Status.Should().Be(ShipmentStatus.Pending, "türetme durumu ve damgayı değiştirmez: karar yine geri çevrilir");
        after.Version.Should().BeGreaterThanOrEqualTo(before.Version + 2, "iptalin türetmesi ve geri çevirme ayrı ayrı yazdı");
        after.CumulativeAmount.Should().Be(0m, "iptal edilen ve çözülen sipariş tutardan çıktı");
        RevertedFilesOf(await SingleEventAsync(held.Step, BankDecisionActions.ShipmentDecisionReverted))
            .Should().Equal([(held.File, "restored", "pending")]);
        (await _kit.OrderAsync(held.Order)).ShipmentId.Should().BeNull("adımın bağı çözüldü");
        (await _kit.OrderAsync(other.Id)).Should().BeEquivalentTo(new { ShipmentId = (Guid?)held.File },
            "adımsız bağa dokunulmaz (iptal bağı korur)");
    }

    // ── Yardımcılar (kargo adımı) ─────────────────────────────────────────────

    /// <summary>Adımın saklı "Beklet"i uygulanmış bağı: devredilmiş yayında 100'lük sipariş, nedensiz <c>Waiting</c> adım (saklı
    /// <c>hold</c>); koşucu bağlar ve kararı dosyaya uygular (<c>ShipmentDecisionApplied</c>, dosya <c>Held</c>).</summary>
    private async Task<(Guid Step, Guid File, Guid Order, Guid Session)> HeldByStepAsync(string customer)
    {
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
        var step = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 100m), customer, [new(order.Id, 100m)],
            s => s.Decision = PaymentShipmentStepDecision.Hold);
        (await RunStepAsync(step)).Should().Be(StepRunOutcome.Bound, "ön koşul: koşucu bağladı");
        var file = (await _kit.OrderAsync(order.Id)).ShipmentId!.Value;
        (await _kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Held, "ön koşul: saklı hold uygulandı");
        (await RunnerSeed.EventsAsync(_kit, step)).Should().Contain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied,
            "ön koşul: kararın kaydı olayda");
        return (step, file, order.Id, session);
    }

    /// <summary>Onayın geri alınmasının adım kısmı (karar servisinin <c>RevertPaymentAsync</c>'ı gibi): adım izlenerek okunur,
    /// <see cref="PaymentShipmentSteps.Revert"/>, kayıt.</summary>
    private Task RevertStepAsync(Guid stepId) =>
        _kit.WithDbAsync(async db =>
            PaymentShipmentSteps.Revert(await db.PaymentShipmentSteps.Where(s => s.Id == stepId).ToListAsync(), DateTimeOffset.UtcNow));

    /// <summary>Koşucuyu DI'ın yeni bir kapsamından çözüp adımı koşturur (işin ve tetiğin yaptığı gibi).</summary>
    private async Task<StepRunOutcome> RunStepAsync(Guid stepId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepRunner>().RunAsync(stepId, CancellationToken.None);
    }

    /// <summary>Rakip kilitte bekliyor mu (<see cref="AppLockWaiterProbe"/>) ve görüldüğü anda bitmiş mi.</summary>
    private async Task<(bool Waited, bool DoneWhileHeld)> LockWaitAsync(Task rival)
    {
        var waited = await AppLockWaiterProbe.WaitForWaiterAsync(_connectionString, StepWaitLimit, CancellationToken.None);
        return (waited, rival.IsCompleted);
    }

    /// <summary>Kanca gövdesinden (kontrolcü eki d): kilit kancanın dönüşünde değil, tutan işlemin commit'inde bırakılır; o commit'ten
    /// hemen önce rakibin hâlâ kilitte beklediği yoklanır (<see cref="LockReleaseProbe"/>, sonuç <c>_factory.Release.StillWaiting</c>).
    /// Tutan işlemin bağlamı kancayı tetikleyen kaydınkidir (<c>PredicateSaveHook.Saving</c>).</summary>
    private void ProbeBeforeRelease() =>
        _factory.Release.Arm(_factory.Hook.Saving ?? throw new InvalidOperationException("Yalnız kanca gövdesinden çağrılır."),
            _connectionString, StepWaitLimit);

    /// <summary>Kaydedilmekte olan bağlam verilen adımı yazıyor mu (koşucunun kaydı).</summary>
    private static bool StepWrites(DbContext saving, Guid stepId) =>
        saving.ChangeTracker.Entries<PaymentShipmentStep>().Any(e => e.Entity.Id == stepId && e.State == EntityState.Modified);

    /// <summary>Kaydedilmekte olan bağlam satış komutunun günlük satırını ekliyor mu (komutun asıl kaydı; kalp atışı değil).</summary>
    private static bool CommandLogs(DbContext saving) =>
        saving.ChangeTracker.Entries<SalesCommandLog>().Any(e => e.State == EntityState.Added);

    /// <summary>Adımın verilen adlı tek olayı.</summary>
    private async Task<BankDecisionEvent> SingleEventAsync(Guid stepId, string action) =>
        (await RunnerSeed.EventsAsync(_kit, stepId)).Should().ContainSingle(e => e.Action == action).Subject;

    /// <summary><c>ShipmentDecisionReverted</c> olayının dosyaları (<c>{files:[{id, outcome, status}]}</c>), yazılış sırasıyla.</summary>
    private static IReadOnlyList<(Guid Id, string Outcome, string? Status)> RevertedFilesOf(BankDecisionEvent e)
    {
        using var document = JsonDocument.Parse(e.DetailsJson!);
        return document.RootElement.GetProperty("files").EnumerateArray()
            .Select(f => (f.GetProperty("id").GetGuid(), f.GetProperty("outcome").GetString()!, f.GetProperty("status").GetString()))
            .ToList();
    }
}
