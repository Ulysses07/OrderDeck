using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// Kargo adımının koşucusu, bağlama kolu (banka havalesi spec'i 2026-10-10 §4.6.1-4/5/6/7, §4.6.4; S3d planı Görev 6, Karar 7-12, 15,
/// 17 a, 21 b), InMemory: koşucu DI'dan çözülür ve adım doğrudan çağrılır (<c>Testing</c>'de Hangfire sunucusu yok). Adım, ödeme, istek
/// kaydı ve tahsis doğrudan tohumlanır ("Evet"in doğumu <see cref="ShippingStepBirthTests"/>'te); lisans, yayın, sipariş ve dosya
/// <see cref="SalesCommandTestKit"/>'le. Koşucu bayrağa, banka anahtarına ve bağlantıya bakmaz: lisanslar banka kapısı kapalı
/// (<c>off</c>) açılır. İşlem, kilit ve gerçek yarış SQL Server'da (<see cref="PaymentShipmentStepRunnerRelationalTests"/>).
/// Tohumlar üretilir (kimlik, kullanıcı adı, telefon).
/// </summary>
public sealed class PaymentShipmentStepRunnerTests : IClassFixture<SalesSyncConfiguredApiFactory>
{
    private readonly SalesSyncConfiguredApiFactory _factory;

    public PaymentShipmentStepRunnerTests(SalesSyncConfiguredApiFactory factory) => _factory = factory;

    /// <summary>
    /// Nedensiz <c>Waiting</c> adım donmuş kümesini bağlar (§4.6.1-4, §4.6.4): açık dosya yoksa yeni dosya açılır, siparişlere
    /// <c>ShipmentId</c>, sunucu saatiyle <c>ShipmentSetAt</c> ve <c>SyncVersion</c> + 1 (kargo ücreti satırı dahil); adımın satırı
    /// siparişin bağını aynen taşır (<c>BoundShipmentId</c>/<c>BoundSetAt</c>), adım <c>Bound</c>, jeton + 1, deneme 0. İstekten sonra
    /// basılan aynı müşterinin etiketi kümede olmadığı için bağsız kalır. Olay <c>ShipmentBound</c>: koşucunun aktörü, ödeme ve adım
    /// dolu, hareket ve müşteri boş, ayrıntıda yalnız Id ve sayı. <c>WpfReplicas</c> ve <c>SalesCommandLogs</c> satırı yazılmaz
    /// (§4.6.6-4).
    /// </summary>
    [Fact]
    public async Task Nedensiz_adim_bagi_kurar_satir_bagi_siparisinkiyle_ayni_olay_ShipmentBound()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var product = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var fee = await RunnerSeed.OrderAsync(kit, session, customer, 80m, o =>
        {
            o.IsShippingFee = true;
            o.PrintedAt = null;
        });
        var late = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var payment = await RunnerSeed.PaymentAsync(kit, 180m);
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [new(product.Id, 100m), new(fee.Id, 80m)]);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var file = step.ProposedShipmentId;
        file.Should().NotBeNull("açık dosya yoktu: önerilen Id'yle dosya açıldı");
        var boundProduct = await kit.OrderAsync(product.Id);
        var boundFee = await kit.OrderAsync(fee.Id);
        foreach (var order in new[] { boundProduct, boundFee })
        {
            order.Should().BeEquivalentTo(new { ShipmentId = file, SyncVersion = 2 }, "bağ alanları komutla aynı (§4.6.4)");
            var row = step.Orders.Single(o => o.OrderId == order.Id);
            (row.BoundShipmentId, row.BoundSetAt).Should().Be((order.ShipmentId, order.ShipmentSetAt),
                "satırın bağı siparişinkiyle aynı: geri alma yalnız adımın kurduğu bağı bulur (§4.6.5)");
        }
        var boundAt = boundProduct.ShipmentSetAt!.Value;
        (step.State, step.Reason, step.Version, step.Attempts, step.NextAttemptAt, step.StateChangedAt).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, 1, 0, (DateTimeOffset?)null, boundAt));
        (await kit.OrderAsync(late.Id)).Should().BeEquivalentTo(new { ShipmentId = (Guid?)null, SyncVersion = 1 },
            "istekten sonra basılan etiket kümede değil, bağsız kalır");

        var bound = (await RunnerSeed.EventsAsync(kit, stepId)).Should().ContainSingle().Subject;
        (bound.Action, bound.PaymentId, bound.TxId, bound.WpfCustomerId, bound.ActorKind, bound.Surface, bound.CreatedAt)
            .Should().Be((BankDecisionActions.ShipmentBound, (Guid?)payment, (Guid?)null, (Guid?)null, BankDecisionActorKind.System,
                BankDecisionSurface.Runner, boundAt));
        var details = RunnerSeed.BoundOf(bound);
        (details.ShipmentId, details.Bound, details.Live).Should().Be((file, 2, 0));
        details.Dropped.Should().BeEmpty();
        bound.DetailsJson.Should().NotContain(customer, "olay müşteri anahtarı taşımaz (Karar 27)");
        (await kit.LogsAsync()).Should().BeEmpty("koşucu SalesCommandLogs satırı yazmaz (§4.6.6-4)");
        (await kit.ReadDbAsync(db => db.WpfReplicas.CountAsync(r => r.LicenseId == kit.LicenseId)))
            .Should().Be(0, "koşucu WpfReplicas satırı yazmaz (§4.6.6-4)");
    }

    /// <summary>
    /// Açılan dosya (§4.6.4): <c>Pending</c>, türetilmiş (<c>AmountDerivedAt</c>) ve komut damgalı (<c>CommandedAt</c>), tutarı bağlı
    /// siparişlerden, kaynağı <c>SalesModeDisable</c> kuralıyla: yayının sahibi B, siparişin kaynağı A ⇒ B; B'nin geri yükleme zinciri
    /// en yeni halkaya (B'nin ardılı) çözülür.
    /// </summary>
    [Fact]
    public async Task Yeni_dosya_Pending_turetilmis_komut_damgali_koken_SalesModeDisable_kuraliyla()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var owner = Guid.NewGuid();
        var restored = Guid.NewGuid();
        var source = Guid.NewGuid();
        await RunnerSeed.ReplicaAsync(kit, owner, previous: null, DateTimeOffset.UtcNow.AddDays(-2));
        await RunnerSeed.ReplicaAsync(kit, restored, previous: owner, DateTimeOffset.UtcNow.AddHours(-1));
        var session = await kit.SeedSessionAsync(Kit.Phase.Released, owner: owner);
        var first = await RunnerSeed.OrderAsync(kit, session, customer, 120m, o => o.OriginReplicaId = source);
        var second = await RunnerSeed.OrderAsync(kit, session, customer, 30m, o => o.OriginReplicaId = source);
        var payment = await RunnerSeed.PaymentAsync(kit, 150m);
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [new(first.Id, 120m), new(second.Id, 30m)]);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var boundAt = (await kit.OrderAsync(first.Id)).ShipmentSetAt;
        var file = await kit.ShipmentAsync(step.ProposedShipmentId!.Value);
        file.Should().BeEquivalentTo(new
        {
            Status = ShipmentStatus.Pending,
            CustomerId = customer,
            CumulativeAmount = 150m,
            AmountDerivedAt = boundAt,
            CommandedAt = boundAt,
            CreatedAt = boundAt!.Value,
            OriginReplicaId = (Guid?)restored,
        }, "yayının sahibi B, siparişin kaynağı A: B; B'nin zinciri en yeni halkaya");
    }

    /// <summary>
    /// Fiyatı onaydan sonra düzeltilmiş sipariş bağlanınca ödendiği fiyat yazılır (§4.6.4, Karar 15): onay 100, güncel 120 ve
    /// <c>PaidPrice</c> boş ⇒ <c>PaidPrice</c> 100, <c>PriceSetAt</c> bağ anı (sürüm yine bir kez artar). <c>PaidPrice</c> doluysa
    /// dokunulmaz; fiyatı onay fiyatına eşit siparişe yazılmaz.
    /// </summary>
    [Fact]
    public async Task Fiyati_duzeltilmis_siparis_PaidPrice_onay_fiyati_PriceSetAt_bag_ani()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var stamp = Kit.StartedAt.AddHours(5);
        var corrected = await RunnerSeed.OrderAsync(kit, session, customer, 120m);
        var paid = await RunnerSeed.OrderAsync(kit, session, customer, 120m, o =>
        {
            o.PaidPrice = 90m;
            o.PriceSetAt = stamp;
        });
        var same = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var payment = await RunnerSeed.PaymentAsync(kit, 300m);
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer,
            [new(corrected.Id, 100m), new(paid.Id, 100m), new(same.Id, 100m)]);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound);

        var correctedNow = await kit.OrderAsync(corrected.Id);
        correctedNow.Should().BeEquivalentTo(
            new { PaidPrice = (decimal?)100m, PriceSetAt = correctedNow.ShipmentSetAt, Price = 120m, SyncVersion = 2 },
            "onay fiyatı ödendiği fiyattır; damga bağ anı (MarkChanged(Shipment, Price): tek sürüm artışı)");
        (await kit.OrderAsync(paid.Id)).Should().BeEquivalentTo(
            new { PaidPrice = (decimal?)90m, PriceSetAt = (DateTimeOffset?)stamp, SyncVersion = 2 }, "dolu PaidPrice'a dokunulmaz");
        (await kit.OrderAsync(same.Id)).Should().BeEquivalentTo(
            new { PaidPrice = (decimal?)null, PriceSetAt = (DateTimeOffset?)null, SyncVersion = 2 }, "fiyat onaydakiyle aynı");
    }

    /// <summary>
    /// Fiyatı onaydan önce düşüp ödenen sipariş (§4.6.1-2 etkin tutar): 3×100 + 80'lik istekte bir siparişin fiyatı 50'ye indi, etkin
    /// 330, 330 ödendi (adımın satırında onay fiyatı 50). Bağsızken fiyatın 100'e dönmesi kalanı 50 açardı (ön koşul); koşucu bağlayınca
    /// onay fiyatı bağlı canlı adımda sayılır, fiyat 100'e dönse de kalan 0 kalır.
    /// </summary>
    [Fact]
    public async Task Fiyati_dusup_odenen_siparis_kosucu_baglayinca_fiyat_donusu_kalani_acmaz()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;
        var cut = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var second = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var third = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(kit, customer, session, [cut, second, third], fee: 80m, now.AddHours(-5));
        await RunnerSeed.SetPriceAsync(kit, cut.Id, 50m);
        var payment = await RunnerSeed.PaymentAsync(kit, 330m);
        await RunnerSeed.AllocateAsync(kit, payment, record, 330m, now.AddHours(-3));
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer,
            [new(cut.Id, 50m, record), new(second.Id, 100m, record), new(third.Id, 100m, record)]);
        (await RemainingAsync(kit, customer, record)).Should().Be(0m, "ön koşul: etkin 330, ödendi");
        await RunnerSeed.SetPriceAsync(kit, cut.Id, 100m);
        (await RemainingAsync(kit, customer, record)).Should().Be(50m,
            "ön koşul: bağsız adımın onay fiyatı sayılmaz, fiyat dönüşü kalanı açar");
        await RunnerSeed.SetPriceAsync(kit, cut.Id, 50m);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound);
        await RunnerSeed.SetPriceAsync(kit, cut.Id, 100m);

        (await RemainingAsync(kit, customer, record)).Should().Be(0m, "bağlı canlı adımın onay fiyatı (50) borcu açmaz");
    }

    /// <summary>
    /// Devredilmemiş yayın bekler (§4.6.1-5, Karar 8): devredilen kısım bağlanır, canlı yayının siparişi bağsız kalır; adım
    /// <c>Waiting</c>/<c>SessionLive</c>, sıradaki deneme koşunun anından 4 dk sonra (bekleyen sayılmaz). Devirden sonraki koşu kalanı
    /// aynı dosyaya bağlar, adım <c>Bound</c>.
    /// </summary>
    [Fact]
    public async Task Canli_yayin_bekler_kismen_devredilen_baglanir_SessionLive_dort_dakika()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        var handed = await RunnerSeed.OrderAsync(kit, released, customer, 100m);
        var waiting = await RunnerSeed.OrderAsync(kit, live, customer, 100m);
        var payment = await RunnerSeed.PaymentAsync(kit, 200m);
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [new(handed.Id, 100m), new(waiting.Id, 100m)]);
        var seeded = await RunnerSeed.LoadStepAsync(kit, stepId);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Waiting);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var first = await kit.OrderAsync(handed.Id);
        first.ShipmentId.Should().Be(step.ProposedShipmentId, "devredilen kısım bağlanır");
        (await kit.OrderAsync(waiting.Id)).ShipmentId.Should().BeNull("canlı yayının siparişi devri bekler");
        (step.State, step.Reason, step.NextAttemptAt, step.Version, step.Attempts, step.StateChangedAt).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)PaymentShipmentStepReason.SessionLive,
                (DateTimeOffset?)(first.ShipmentSetAt!.Value + PaymentShipmentStepRunner.LiveDelay), 1, 0, seeded.StateChangedAt),
            "SessionLive: her geçişte +4 dk (Karar 8); hâl değişmedi");
        PaymentShipmentStepRules.IsPending(step).Should().BeFalse("SessionLive bekleyen sayılmaz (§4.6.3)");
        step.Orders.Single(o => o.OrderId == waiting.Id).BoundShipmentId.Should().BeNull();
        var partial = RunnerSeed.BoundOf((await RunnerSeed.EventsAsync(kit, stepId)).Should().ContainSingle().Subject);
        (partial.Bound, partial.Live).Should().Be((1, 1));

        await RunnerSeed.ReleaseAsync(kit, live);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound);

        step = await RunnerSeed.LoadStepAsync(kit, stepId);
        (await kit.OrderAsync(waiting.Id)).ShipmentId.Should().Be(first.ShipmentId, "devirde kalan aynı açık dosyaya bağlanır");
        (step.State, step.Reason, step.NextAttemptAt, step.Version).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, (DateTimeOffset?)null, 2));
    }

    /// <summary>
    /// Tek kullanımlık dosya Id'si (Karar 9): <c>SessionLive</c> koşusunun devredilen kısmı P'yi açar; P masaüstünün kararıyla
    /// (<c>ship-now</c> ya da <c>recipient-pays</c>) kapanır. Devirden sonra kalan yeni Id'li dosyaya bağlanır: koşucu her denemede yeni
    /// Guid önerir, saklı Id'yle <c>ShipmentContentConflict</c> almaz, ilk denemede biter (deneme 0).
    /// </summary>
    [Theory]
    [InlineData("ship-now")]
    [InlineData("recipient-pays")]
    public async Task Kismen_baglanan_adimin_dosyasi_kapaninca_kalan_yeni_dosyaya_baglanir(string vaka)
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        var handed = await RunnerSeed.OrderAsync(kit, released, customer, 100m);
        var waiting = await RunnerSeed.OrderAsync(kit, live, customer, 100m);
        var payment = await RunnerSeed.PaymentAsync(kit, 200m);
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [new(handed.Id, 100m), new(waiting.Id, 100m)]);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Waiting);
        var opened = (await RunnerSeed.LoadStepAsync(kit, stepId)).ProposedShipmentId!.Value;
        var file = await kit.ShipmentAsync(opened);
        (await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), opened, vaka, file.Version)))
            .StatusCode.Should().Be(System.Net.HttpStatusCode.OK, "ön koşul: masaüstü P'yi kapatır");

        await RunnerSeed.ReleaseAsync(kit, live);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound, vaka);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var next = (await kit.OrderAsync(waiting.Id)).ShipmentId;
        next.Should().NotBeNull().And.NotBe(opened, "kapanan dosyaya bağ kurulmaz, yeni dosya açılır");
        (step.ProposedShipmentId, step.Attempts, step.State).Should().Be(
            (next, 0, PaymentShipmentStepState.Bound), "yeni Id önerildi, ilk denemede bitti (ShipmentContentConflict yok)");
        (await kit.ShipmentAsync(next!.Value)).Status.Should().Be(ShipmentStatus.Pending);
        (await kit.ShipmentAsync(opened)).Status.Should().Be(
            vaka == "ship-now" ? ShipmentStatus.Shipped : ShipmentStatus.RecipientPays, "kapanan dosyaya dokunulmaz");
    }

    /// <summary>
    /// Süzgeçten düşen sipariş bağlanmaz, sayısı nedenine göre olaya yazılır (§4.6.1-5, Karar 10): iptal (onaydan önce), başka dosyada,
    /// kaynaksız (<c>OriginReplicaId</c> boş), geçici yedek, silinmiş (bulunmayan) ve başka müşterinin. Kalan bağlanır, adım
    /// <c>Bound</c>; düşen siparişe ve satırına dokunulmaz.
    /// </summary>
    [Theory]
    [InlineData("iptal")]
    [InlineData("başka dosyada")]
    [InlineData("kaynaksız")]
    [InlineData("yedek")]
    [InlineData("silinmiş")]
    [InlineData("başka müşteri")]
    public async Task Dusen_siparis_baglanmaz_sayisi_olaya(string neden)
    {
        var kod = neden switch
        {
            "iptal" => "cancelled",
            "başka dosyada" => "boundelsewhere",
            "kaynaksız" => "unknownorigin",
            "yedek" => "backup",
            "silinmiş" => "missing",
            "başka müşteri" => "othercustomer",
            _ => throw new ArgumentOutOfRangeException(nameof(neden), neden, null),
        };
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var kept = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var before = DateTimeOffset.UtcNow.AddHours(-3);
        var shipped = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Shipped, Kit.StartedAt.AddHours(3));
        Order? fallen = neden switch
        {
            "iptal" => await RunnerSeed.OrderAsync(kit, session, customer, 100m, o =>
            {
                o.CancelledAt = before;
                o.CancelSetAt = before;
            }),
            "başka dosyada" => await RunnerSeed.OrderAsync(kit, session, customer, 100m, o =>
            {
                o.ShipmentId = shipped;
                o.ShipmentSetAt = Kit.StartedAt.AddHours(3);
            }),
            "kaynaksız" => await RunnerSeed.OrderAsync(kit, session, customer, 100m, o => o.OriginReplicaId = null),
            "yedek" => await RunnerSeed.OrderAsync(kit, session, customer, 100m, o => o.IsTentativeBackup = true),
            "silinmiş" => null,
            "başka müşteri" => await RunnerSeed.OrderAsync(kit, session, RunnerSeed.NewCustomer(), 100m),
            _ => throw new ArgumentOutOfRangeException(nameof(neden), neden, null),
        };
        var fallenId = fallen?.Id ?? Guid.NewGuid();
        var payment = await RunnerSeed.PaymentAsync(kit, 200m);
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [new(kept.Id, 100m), new(fallenId, 100m)]);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound, neden);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        (await kit.OrderAsync(kept.Id)).ShipmentId.Should().Be(step.ProposedShipmentId, neden);
        if (fallen is not null)
            (await kit.OrderAsync(fallen.Id)).Should().BeEquivalentTo(new { fallen.ShipmentId, SyncVersion = 1 },
                $"{neden}: düşen siparişe dokunulmaz");
        (step.Orders.Single(o => o.OrderId == fallenId).BoundShipmentId, step.State)
            .Should().Be(((Guid?)null, PaymentShipmentStepState.Bound), neden);
        var details = RunnerSeed.BoundOf((await RunnerSeed.EventsAsync(kit, stepId)).Should().ContainSingle().Subject);
        details.Bound.Should().Be(1, neden);
        details.Dropped.Should().Equal(new Dictionary<string, int> { [kod] = 1 }, neden);
    }

    /// <summary>
    /// Kopya Id'siyle saklanmış donmuş sipariş asıl kayda çözülerek bağlanır (Karar 10; §4.6.1-4): adımın müşteri satırı asıl kayıt,
    /// sipariş birleştirilmiş kopyanın Id'sini taşır; süzgeç müşteriyi asıl kayda çözer, sipariş düşmez, dosya asıl kaydındır.
    /// </summary>
    [Fact]
    public async Task Kopya_Idli_donmus_siparis_asil_kayda_cozulerek_baglanir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var canonical = Guid.NewGuid();
        var copy = Guid.NewGuid();
        await kit.SeedProjectionAsync(canonical);
        await kit.SeedProjectionAsync(copy, mergedInto: canonical);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, copy.ToString("N"), 100m);
        var payment = await RunnerSeed.PaymentAsync(kit, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, payment, canonical.ToString("N"), [new(order.Id, 100m)]);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound);

        var file = (await kit.OrderAsync(order.Id)).ShipmentId;
        file.Should().NotBeNull("kopya Id'li sipariş asıl kayda çözülür, düşmez");
        (await kit.ShipmentAsync(file!.Value)).CustomerId.Should().Be(canonical.ToString("N"), "dosya asıl kaydın");
    }

    /// <summary>
    /// Birleştirmeden sonra iki adım aynı asıl kayda çözülür (§4.6.1-4): biri asıl kaydın, öbürü sonradan birleşen kopyanın müşteri
    /// satırında doğmuş. İkisi de asıl kaydın dosyalarına bakar: ilk koşunun açtığı dosyaya ikincisi de bağlar, tek dosya.
    /// </summary>
    [Fact]
    public async Task Birlestirmeden_sonra_iki_adim_ayni_asil_kayda_cozulur_tek_dosya()
    {
        var kit = await Kit.CreateAsync(_factory);
        var canonical = Guid.NewGuid();
        var copy = Guid.NewGuid();
        await kit.SeedProjectionAsync(canonical);
        await kit.SeedProjectionAsync(copy, mergedInto: canonical);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var ofCanonical = await RunnerSeed.OrderAsync(kit, session, canonical.ToString("N"), 100m);
        var ofCopy = await RunnerSeed.OrderAsync(kit, session, copy.ToString("N"), 60m);
        var firstStep = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), canonical.ToString("N"),
            [new(ofCanonical.Id, 100m)]);
        var secondStep = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 60m), copy.ToString("N"),
            [new(ofCopy.Id, 60m)]);

        (await RunAsync(firstStep)).Should().Be(StepRunOutcome.Bound);
        (await RunAsync(secondStep)).Should().Be(StepRunOutcome.Bound);

        var file = (await kit.OrderAsync(ofCanonical.Id)).ShipmentId;
        (await kit.OrderAsync(ofCopy.Id)).ShipmentId.Should().Be(file, "iki adım aynı asıl kaydın dosyasına bağlar");
        (await kit.ShipmentsOfAsync(canonical.ToString("N"))).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Id = file!.Value, CumulativeAmount = 160m });
        (await kit.ShipmentsOfAsync(copy.ToString("N"))).Should().BeEmpty("kopyaya dosya açılmaz");
    }

    /// <summary>
    /// Onaydan sonraki iptal (§4.6.1-5; Karar 21 b): 3×100 + 80'lik istekte bir sipariş adımın doğuşundan sonra iptal edildi (etkin
    /// 280). Düşen iptal adımı yalnız satırının biriminin kalanı 0'ın altındayken sordurur: 280 ödenmiş (kalan 0) ⇒ sorulmaz,
    /// <c>Bound</c>; tam ödenmiş (kalan −100, ödenmiş ürün iptal edildi) ⇒ <c>BoundNeedsDecision(OrdersChanged)</c>. Kart satırında
    /// (<c>RecordId</c> boş) kalan 0 olsa da sorulur. "Sonra" adımın son kart kararından (<c>ShipmentDecided</c>) sonradır: kart
    /// kararından önce iptal edilmiş dokunulmamış satır kalan −100 olsa da sormaz; damgasız iptal sonra sayılır, sorulur.
    /// </summary>
    [Theory]
    [InlineData("kalan 0")]
    [InlineData("kalan eksi")]
    [InlineData("kart satırı")]
    [InlineData("kart kararından önce")]
    [InlineData("damgasız")]
    public async Task Onaydan_sonra_iptal(string vaka)
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;
        var first = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var second = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var cancelled = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(kit, customer, session, [first, second, cancelled], fee: 80m, now.AddHours(-5));
        var paid = vaka is "kalan 0" or "kart satırı" ? 280m : 380m;
        var payment = await RunnerSeed.PaymentAsync(kit, paid);
        await RunnerSeed.AllocateAsync(kit, payment, record, paid, now.AddHours(-3));
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer,
            [new(first.Id, 100m, record), new(second.Id, 100m, record),
                new(cancelled.Id, 100m, vaka == "kart satırı" ? null : record)],
            s => s.CreatedAt = s.StateChangedAt = now.AddHours(-2));
        await RunnerSeed.CancelAsync(kit, cancelled.Id, now.AddHours(-1), stamped: vaka != "damgasız");
        if (vaka is "kart kararından önce" or "damgasız")
            await RunnerSeed.CardDecisionAsync(kit, stepId, payment, now.AddMinutes(-30));
        (await RemainingAsync(kit, customer, record)).Should().Be(280m - paid, "ön koşul: bir iptal, etkin 280");

        var outcome = await RunAsync(stepId);

        var asks = vaka is "kalan eksi" or "kart satırı" or "damgasız";
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        (step.State, step.Reason).Should().Be(asks
            ? (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.OrdersChanged)
            : (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null), vaka);
        outcome.Should().Be(asks ? StepRunOutcome.NeedsDecision : StepRunOutcome.Bound, vaka);
        (await kit.OrderAsync(first.Id)).ShipmentId.Should().Be(step.ProposedShipmentId, $"{vaka}: kalan bağlanır");
        (await kit.OrderAsync(second.Id)).ShipmentId.Should().Be(step.ProposedShipmentId, vaka);
        (await kit.OrderAsync(cancelled.Id)).ShipmentId.Should().BeNull(vaka);
        var bound = (await RunnerSeed.EventsAsync(kit, stepId)).Single(e => e.Action == BankDecisionActions.ShipmentBound);
        RunnerSeed.BoundOf(bound).Dropped.Should().Equal(new Dictionary<string, int> { ["cancelled"] = 1 }, vaka);
    }

    /// <summary>
    /// Onaydan sonraki iptalin kalanı satırın biriminindir, kaydının kendi tahsis satırının değil (Karar 21 b; izleyicinin birim
    /// kuralı, <c>ShortageTracker.UnitMapAsync</c>): R1 (A 300 + B 200, istenen 500) tam ödendi, adım canlı yayında A ve B'yi
    /// R1'le dondurdu (<c>Waiting</c>/<c>SessionLive</c>). Aynı yayından daha yeni R2 (A, B, C; <c>Delivered</c>) R1'i okuyucunun
    /// değerlendirmesinden düşürür (R1'in siparişleri R2'de: Birleştir/Ayır yok); B adımın doğuşundan sonra iptal edilir, yayın
    /// devredilir. R1 tahsis görüntüsünde yoktur; birim kuralı onu kapsamın birimine bağlar, birimin kalanı R2'nin satırındandır.
    /// C 300 ⇒ sayılan 600, kalan 100 ≥ 0 ⇒ sorulmaz, <c>Bound</c>. C 100 ⇒ sayılan 400 eşiğin (500) altında, ücret 80, etkin 480,
    /// kalan −20 (ödenmiş ürün iptal edildi) ⇒ <c>BoundNeedsDecision(OrdersChanged)</c>.
    /// </summary>
    [Theory]
    [InlineData("kalan 100")]
    [InlineData("kalan eksi")]
    public async Task Onaydan_sonra_iptal_okumadan_dusen_kayitta_birimin_kalanina_bakar(string vaka)
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Live);
        var now = DateTimeOffset.UtcNow;
        var a = await RunnerSeed.OrderAsync(kit, session, customer, 300m);
        var b = await RunnerSeed.OrderAsync(kit, session, customer, 200m);
        var first = await RunnerSeed.RequestAsync(kit, customer, session, [a, b], fee: 0m, now.AddHours(-5));
        var payment = await RunnerSeed.PaymentAsync(kit, 500m);
        await RunnerSeed.AllocateAsync(kit, payment, first, 500m, now.AddHours(-4));
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer, [new(a.Id, 300m, first), new(b.Id, 200m, first)], s =>
        {
            s.Reason = PaymentShipmentStepReason.SessionLive;
            s.CreatedAt = s.StateChangedAt = now.AddHours(-4);
        });
        var c = await RunnerSeed.OrderAsync(kit, session, customer, vaka == "kalan 100" ? 300m : 100m);
        var second = await RunnerSeed.RequestAsync(kit, customer, session, [a, b, c], fee: 0m, now.AddHours(-3));
        await RunnerSeed.CancelAsync(kit, b.Id, now.AddHours(-1), stamped: true);
        await RunnerSeed.ReleaseAsync(kit, session);
        using (var scope = _factory.Services.CreateScope())
        {
            var read = await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>().ReadAsync(
                kit.LicenseId, Guid.ParseExact(customer, "N"), 0m, DateTimeOffset.UtcNow, CancellationToken.None);
            read.Allocation.Should().ContainSingle(vaka).Which.Should().BeEquivalentTo(
                new { RecordId = second, Remaining = (decimal?)(vaka == "kalan 100" ? 100m : -20m) },
                $"{vaka}: ön koşul: R2 R1'i değerlendirmeden düşürür, birimin kalanı R2'nin satırında");
        }

        var outcome = await RunAsync(stepId);

        var asks = vaka == "kalan eksi";
        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        (step.State, step.Reason).Should().Be(asks
            ? (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.OrdersChanged)
            : (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null), vaka);
        outcome.Should().Be(asks ? StepRunOutcome.NeedsDecision : StepRunOutcome.Bound, vaka);
        (await kit.OrderAsync(a.Id)).ShipmentId.Should().Be(step.ProposedShipmentId, $"{vaka}: kalan bağlanır");
        (await kit.OrderAsync(b.Id)).ShipmentId.Should().BeNull(vaka);
        var bound = (await RunnerSeed.EventsAsync(kit, stepId)).Single(e => e.Action == BankDecisionActions.ShipmentBound);
        RunnerSeed.BoundOf(bound).Dropped.Should().Equal(new Dictionary<string, int> { ["cancelled"] = 1 }, vaka);
    }

    /// <summary>
    /// Onaydan sonraki iptalin satırının kaydı birime bağlanamıyorsa kalan bilinmez, sorulur (Karar 21 b'nin temkinli dalı; bütün dal
    /// düzeltmesinin doğruluk incelemesi, bulgu 4): <see cref="Onaydan_sonra_iptal"/>'in "kalan 0" verisi (3×100 + 80, 280 ödendi,
    /// adımın doğuşundan sonra bir iptal; kaydın kalanı okunabilseydi 0, sorulmazdı). (okunmayan kayıt) kayıt 30 gün önce, kişinin
    /// <see cref="PaymentExpectationReader.MaxScopes"/> yeni kapsamı onu okuyucunun sınırı dışına iter: kayıt da kapsamı da okumada yok,
    /// birim kuralı (<c>ShortageTracker.UnitMapAsync</c>) onu eşleyemez. (session: olmayan kayıt) kapsam <c>cumulative</c>: kayıt okumada
    /// kendi birimiyle, kalanı 0, ama "Evet"in birim kuralı (<c>PaymentAllocationWriter.ConfirmUnits</c>) yalnız <c>session:</c> birimi
    /// verir; eski kural (kaydın kendi tahsis satırı) sormazdı, birim kuralı bilinçli olarak sorar. İkisinde de
    /// <c>BoundNeedsDecision(OrdersChanged)</c>, kalan bağlanır.
    /// </summary>
    [Theory]
    [InlineData("okunmayan kayıt")]
    [InlineData("session: olmayan kayıt")]
    public async Task Onaydan_sonra_iptal_kaydi_birime_baglanamayan_satirda_sorar(string vaka)
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;
        var unread = vaka == "okunmayan kayıt";
        var first = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var second = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var cancelled = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(kit, customer, session, [first, second, cancelled], fee: 80m,
            unread ? now.AddDays(-30) : now.AddHours(-5));
        if (!unread)
            await kit.WithDbAsync(async db =>
            {
                var row = await db.PaymentRequestRecords.Include(r => r.Members).SingleAsync(r => r.Id == record);
                row.ScopeKey = PaymentRequestRules.CumulativeScope;
                foreach (var member in row.Members) member.ScopeKey = PaymentRequestRules.CumulativeScope;
            });
        var payment = await RunnerSeed.PaymentAsync(kit, 280m);
        await RunnerSeed.AllocateAsync(kit, payment, record, 280m, unread ? now.AddDays(-29) : now.AddHours(-3));
        var stepId = await RunnerSeed.StepAsync(kit, payment, customer,
            [new(first.Id, 100m, record), new(second.Id, 100m, record), new(cancelled.Id, 100m, record)],
            s => s.CreatedAt = s.StateChangedAt = now.AddHours(-2));
        await RunnerSeed.CancelAsync(kit, cancelled.Id, now.AddHours(-1), stamped: true);
        if (unread)
            for (var i = 0; i < PaymentExpectationReader.MaxScopes; i++)
                await RunnerSeed.RequestAsync(kit, customer, Guid.NewGuid(), [], fee: 0m, now.AddHours(-1));
        using (var scope = _factory.Services.CreateScope())
        {
            var read = await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>().ReadAsync(
                kit.LicenseId, Guid.ParseExact(customer, "N"), 0m, DateTimeOffset.UtcNow, CancellationToken.None);
            if (unread)
                read.Allocation.Should().NotContain(r => r.RecordId == record, "ön koşul: kayıt okuyucunun sınırı dışında");
            else
                read.Allocation.Should().ContainSingle(r => r.RecordId == record).Which.Should().BeEquivalentTo(
                    new { Session = false, Remaining = (decimal?)0m },
                    "ön koşul: session: olmayan kayıt okumada, kendi kalanı 0 (eski kural sormazdı)");
        }

        var outcome = await RunAsync(stepId);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        (step.State, step.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged),
            $"{vaka}: kayıt birime bağlanamaz, kalan bilinmez: sorulur");
        outcome.Should().Be(StepRunOutcome.NeedsDecision, vaka);
        (await kit.OrderAsync(first.Id)).ShipmentId.Should().Be(step.ProposedShipmentId, $"{vaka}: kalan bağlanır");
        (await kit.OrderAsync(second.Id)).ShipmentId.Should().Be(step.ProposedShipmentId, vaka);
        (await kit.OrderAsync(cancelled.Id)).ShipmentId.Should().BeNull(vaka);
        var bound = (await RunnerSeed.EventsAsync(kit, stepId)).Single(e => e.Action == BankDecisionActions.ShipmentBound);
        RunnerSeed.BoundOf(bound).Dropped.Should().Equal(new Dictionary<string, int> { ["cancelled"] = 1 }, vaka);
    }

    /// <summary>
    /// Kümenin hepsi düşerse adım sessizce <c>Bound</c> olmaz (§4.6.1-5, §4.6.6-6): "Elle gir"in bağladığı küme ⇒
    /// <c>NeedsDecision(NothingToBind)</c>, bekleyen, sıradaki deneme yok. Tek istisna kalan ödemesi: siparişler aynı kişi×kapsamın başka
    /// canlı adımının kurduğu bağla bağlı ve bu ödemenin o kapsamın bir kaydına geri alınmamış tahsisi var ⇒ <c>Bound</c>. Tahsis geri
    /// alınmışsa istisna tutmaz. Kalan ödemesiyle <c>Bound</c> sonucunda da onaydan sonraki iptal sorulur (Karar 21 b; kontrolcü
    /// kararı, Görev 6 karşı denetiminin minor'u): öbür adımın bağı yerindeyken adımın doğuşundan sonra iptal edilen sipariş (kalan
    /// −100: ödenmiş ürün iptal edildi) ⇒ <c>BoundNeedsDecision(OrdersChanged)</c>.
    /// </summary>
    [Fact]
    public async Task Hepsi_dusen_kume_NothingToBind_kalan_odemesinde_Bound()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;

        var manual = RunnerSeed.NewCustomer();
        var manualFile = await RunnerSeed.FileAsync(kit, manual, ShipmentStatus.Pending, Kit.StartedAt.AddHours(3));
        var byHand = new List<Order>();
        for (var i = 0; i < 2; i++)
            byHand.Add(await RunnerSeed.OrderAsync(kit, session, manual, 100m, o =>
            {
                o.ShipmentId = manualFile;
                o.ShipmentSetAt = now.AddHours(-4);
            }));
        var manualStep = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), manual,
            byHand.Select(o => new RunnerSeed.Row(o.Id, 100m)));

        (await RunAsync(manualStep)).Should().Be(StepRunOutcome.NeedsDecision);

        var nothing = await RunnerSeed.LoadStepAsync(kit, manualStep);
        (nothing.State, nothing.Reason, nothing.NextAttemptAt, nothing.Decision).Should().Be((PaymentShipmentStepState.NeedsDecision,
            (PaymentShipmentStepReason?)PaymentShipmentStepReason.NothingToBind, (DateTimeOffset?)null,
            (PaymentShipmentStepDecision?)null));
        PaymentShipmentStepRules.IsPending(nothing).Should().BeTrue("listede görünür (§4.6.6-6)");
        RunnerSeed.BoundOf((await RunnerSeed.EventsAsync(kit, manualStep)).Should().ContainSingle().Subject).Dropped
            .Should().Equal(new Dictionary<string, int> { ["boundelsewhere"] = 2 });

        foreach (var vaka in new[] { "kalan ödemesi", "tahsis geri alınmış", "onaydan sonra iptal" })
        {
            var reversed = vaka == "tahsis geri alınmış";
            var customer = RunnerSeed.NewCustomer();
            var first = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
            var second = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
            var record = await RunnerSeed.RequestAsync(kit, customer, session, [first, second], fee: 80m, now.AddHours(-6));
            var earlier = await RunnerSeed.PaymentAsync(kit, 200m);
            await RunnerSeed.AllocateAsync(kit, earlier, record, 200m, now.AddHours(-5));
            await RunnerSeed.BoundStepAsync(kit, earlier, customer, record, [first, second], now.AddHours(-4));
            var rest = await RunnerSeed.PaymentAsync(kit, 80m);
            await RunnerSeed.AllocateAsync(kit, rest, record, 80m, now.AddHours(-3), reversedAt: reversed ? now.AddHours(-2) : null);
            var stepId = await RunnerSeed.StepAsync(kit, rest, customer,
                [new(first.Id, 100m, record), new(second.Id, 100m, record)]);
            if (vaka == "onaydan sonra iptal")
            {
                // Adımın doğuşundan (iki saat önce) sonra, damgalı; öbür adımın bağı yerinde kalır (iptal bağı çözmez).
                await RunnerSeed.CancelAsync(kit, second.Id, now.AddHours(-1), stamped: true);
                (await RemainingAsync(kit, customer, record)).Should().Be(-100m, "ön koşul: etkin 180, ödenen 280");
            }

            var expected = vaka switch
            {
                "kalan ödemesi" => (StepRunOutcome.Bound, PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
                    "kalan ödemesi: öbür adımın bağı yeter"),
                "tahsis geri alınmış" => (StepRunOutcome.NeedsDecision, PaymentShipmentStepState.NeedsDecision,
                    PaymentShipmentStepReason.NothingToBind, "tahsisi geri alınmış ödeme kalan ödemesi değildir"),
                _ => (StepRunOutcome.NeedsDecision, PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.OrdersChanged,
                    "kalan ödemesiyle Bound sonucunda da onaydan sonraki iptal sorulur (Karar 21 b; kontrolcü kararı)"),
            };
            (await RunAsync(stepId)).Should().Be(expected.Item1, vaka);

            var step = await RunnerSeed.LoadStepAsync(kit, stepId);
            (step.State, step.Reason).Should().Be((expected.Item2, expected.Item3), expected.Item4);
            if (vaka == "onaydan sonra iptal")
            {
                step.Orders.Should().OnlyContain(o => o.BoundShipmentId == null, "bağlama yapılmaz: kalan ödemesi");
                (await RunnerSeed.EventsAsync(kit, stepId)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied);
            }
        }
    }

    /// <summary>
    /// Hepsi düşen kümede saklı karar (§4.6.1-5, §4.6.2; Karar 23): adımın bu koşuda bağı da kurduğu bağ da yok. Kalan ödemesinde
    /// bağlama yapılmaz, karar kümenin bağlı olduğu dosyaya uygulanır (§4.6.2): öbür adımın <c>Pending</c> dosyası <c>Held</c> (bekletme
    /// anı ve komut damgası koşunun anı), adım <c>Bound</c>, <c>Decision</c> uygulanmış karar olarak durur (Karar 13),
    /// <c>ShipmentDecisionApplied</c> etkiyi taşır; siparişlerin bağına dokunulmaz. Kümenin dosyası kapanmışsa (alıcı ödemeli) karar
    /// uygulanmaz, düşer: kapanmış dosya saklı kararla yeniden açılmaz. Tahsis geri alınmışsa adım <c>NeedsDecision(NothingToBind)</c>:
    /// dosya yok, karar düşer, operatör seçimli kartla yeniden karar verir.
    /// </summary>
    [Theory]
    [InlineData("kalan ödemesi")]
    [InlineData("dosya kapalı")]
    [InlineData("tahsis geri alınmış")]
    public async Task Hepsi_dusen_kumede_saklanan_karar_kalan_odemesinde_kumenin_acik_dosyasina_uygulanir_yoksa_duser(string vaka)
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;
        var reversed = vaka == "tahsis geri alınmış";

        var customer = RunnerSeed.NewCustomer();
        var first = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var second = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(kit, customer, session, [first, second], fee: 80m, now.AddHours(-6));
        var earlier = await RunnerSeed.PaymentAsync(kit, 200m);
        await RunnerSeed.AllocateAsync(kit, earlier, record, 200m, now.AddHours(-5));
        await RunnerSeed.BoundStepAsync(kit, earlier, customer, record, [first, second], now.AddHours(-4));
        var file = (await kit.OrderAsync(first.Id)).ShipmentId!.Value;
        if (vaka == "dosya kapalı") await RunnerSeed.SetFileStatusAsync(kit, file, ShipmentStatus.RecipientPays);
        var rest = await RunnerSeed.PaymentAsync(kit, 80m);
        await RunnerSeed.AllocateAsync(kit, rest, record, 80m, now.AddHours(-3), reversedAt: reversed ? now.AddHours(-2) : null);
        var stepId = await RunnerSeed.StepAsync(kit, rest, customer,
            [new(first.Id, 100m, record), new(second.Id, 100m, record)], s => s.Decision = PaymentShipmentStepDecision.Hold);

        (await RunAsync(stepId)).Should().Be(reversed ? StepRunOutcome.NeedsDecision : StepRunOutcome.Bound, vaka);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var events = await RunnerSeed.EventsAsync(kit, stepId);
        foreach (var order in new[] { first, second })
            (await kit.OrderAsync(order.Id)).Should().BeEquivalentTo(new { ShipmentId = (Guid?)file, SyncVersion = 1 },
                $"{vaka}: bağlama yapılmaz, siparişin bağına dokunulmaz");
        if (vaka == "kalan ödemesi")
        {
            (step.State, step.Reason, step.Decision).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
                (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold), "karar uygulandı, adımda uygulanmış karar olarak durur");
            var applied = events.Should().ContainSingle(e => e.Action == BankDecisionActions.ShipmentDecisionApplied).Subject;
            var at = applied.CreatedAt;
            (await kit.ShipmentAsync(file)).Should().BeEquivalentTo(
                new { Status = ShipmentStatus.Held, HeldAt = (DateTimeOffset?)at, CommandedAt = (DateTimeOffset?)at },
                "karar kümenin bağlı olduğu dosyaya uygulanır");
            ShipmentDecisionEffects.TryRead(applied.DetailsJson, out var effects).Should().BeTrue("olay kayıtlıdır");
            effects.Should().BeEquivalentTo(new[]
            {
                new ShipmentEffect(file, new ShipmentFileState(ShipmentStatus.Pending, null, null),
                    new ShipmentFileState(ShipmentStatus.Held, at, at)),
            });
            return;
        }

        (step.State, step.Reason, step.Decision).Should().Be(reversed
                ? (PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.NothingToBind, (PaymentShipmentStepDecision?)null)
                : (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, (PaymentShipmentStepDecision?)null),
            $"{vaka}: kararın açık dosyası yok, saklı karar uygulanmadan düşer");
        (await kit.ShipmentAsync(file)).Should().BeEquivalentTo(
            new
            {
                Status = reversed ? ShipmentStatus.Pending : ShipmentStatus.RecipientPays,
                HeldAt = (DateTimeOffset?)null,
                CommandedAt = (DateTimeOffset?)null,
            },
            $"{vaka}: dosyaya dokunulmaz");
        events.Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied, vaka);
    }

    /// <summary>
    /// İki ödemenin saklı kararı aynı kümede (§4.6.2 "Yayın henüz devredilmediyse", Karar 23): 3×100 + 80'lik istekte 200 ve 100
    /// ödendi (ikisi de eksik), kararlar canlı yayında verildi: birincisine <c>normal</c>, ikincisine <c>hold</c> saklandı. Devirde
    /// hangi adım önce koşarsa koşsun dosya aynı hâli bırakır: önce koşan kümeyi bağlar, öbürü kalan ödemesiyle <c>Bound</c> olur ve
    /// kararı kümenin bağlı olduğu dosyaya uygulanır; <c>hold</c> bir kez uygulanır, dosya <c>Held</c>, iki adımda da karar durur. Karar
    /// devirden sonra verilseydi <c>decide</c> da onu aynı dosyaya uygulardı (Karar 23'ün seçimsiz kuralı).
    /// </summary>
    [Theory]
    [InlineData("hold önce")]
    [InlineData("normal önce")]
    public async Task Iki_adimin_saklanan_karari_ayni_kumede_isleme_sirasindan_bagimsiz(string sira)
    {
        var kit = await Kit.CreateAsync(_factory);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        var now = DateTimeOffset.UtcNow;
        var customer = RunnerSeed.NewCustomer();
        var orders = new List<Order>();
        for (var i = 0; i < 3; i++) orders.Add(await RunnerSeed.OrderAsync(kit, live, customer, 100m));
        var record = await RunnerSeed.RequestAsync(kit, customer, live, orders, fee: 80m, now.AddHours(-5));
        var rows = orders.Select(o => new RunnerSeed.Row(o.Id, 100m, record)).ToList();
        var normalPayment = await RunnerSeed.PaymentAsync(kit, 200m);
        await RunnerSeed.AllocateAsync(kit, normalPayment, record, 200m, now.AddHours(-4));
        var normalStep = await RunnerSeed.StepAsync(kit, normalPayment, customer, rows, s =>
        {
            s.Decision = PaymentShipmentStepDecision.Normal;
            s.Reason = PaymentShipmentStepReason.SessionLive;
        });
        var holdPayment = await RunnerSeed.PaymentAsync(kit, 100m);
        await RunnerSeed.AllocateAsync(kit, holdPayment, record, 100m, now.AddHours(-3));
        var holdStep = await RunnerSeed.StepAsync(kit, holdPayment, customer, rows, s =>
        {
            s.Decision = PaymentShipmentStepDecision.Hold;
            s.Reason = PaymentShipmentStepReason.SessionLive;
        });
        await RunnerSeed.ReleaseAsync(kit, live);

        var (firstRun, secondRun) = sira == "hold önce" ? (holdStep, normalStep) : (normalStep, holdStep);
        (await RunAsync(firstRun)).Should().Be(StepRunOutcome.Bound, sira);
        (await RunAsync(secondRun)).Should().Be(StepRunOutcome.Bound, $"{sira}: kalan ödemesi");

        var file = (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value;
        foreach (var order in orders)
            (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(file, $"{sira}: küme tek dosyaya bağlanır");
        var applied = (await RunnerSeed.EventsAsync(kit, holdStep)).Should()
            .ContainSingle(e => e.Action == BankDecisionActions.ShipmentDecisionApplied, sira).Subject;
        (await RunnerSeed.EventsAsync(kit, normalStep)).Should().NotContain(
            e => e.Action == BankDecisionActions.ShipmentDecisionApplied, $"{sira}: normal'de çekirdek koşmaz");
        (await kit.ShipmentAsync(file)).Should().BeEquivalentTo(
            new
            {
                Status = ShipmentStatus.Held,
                HeldAt = (DateTimeOffset?)applied.CreatedAt,
                CommandedAt = (DateTimeOffset?)applied.CreatedAt,
            },
            $"{sira}: hold kümenin dosyasına bir kez uygulanır");
        var held = await RunnerSeed.LoadStepAsync(kit, holdStep);
        var normal = await RunnerSeed.LoadStepAsync(kit, normalStep);
        (held.State, held.Decision, normal.State, normal.Decision).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold,
                PaymentShipmentStepState.Bound, (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Normal),
            $"{sira}: iki adımda da karar uygulanmış olarak durur");
    }

    /// <summary>
    /// Kalan ödemesi yalnız aynı kapsamın canlı adımının bağıyla tutar (§4.6.1-5; Görev 6 "Kalan ödemesi"): öbür adımın satırı başka
    /// kapsamdaki bir kayıttan geliyorsa ya da öbür adım kapanmışsa (<c>Closed</c>) istisna tutmaz; bu ödemenin kendi kapsamına geri
    /// alınmamış tahsisi olsa da adım <c>NeedsDecision(NothingToBind)</c>. Öbür adım geri alınıyorsa (<c>Reverting</c>) koşucu onu bu
    /// adımdan önce işler (§4.6.1-4 "aynı müşteride önce <c>Reverting</c>"; Görev 8): bağ kapsayan bu adıma geçer, adım kalan
    /// ödemesiyle değil kendi (devredilen) bağıyla <c>Bound</c>, satırları bağlı; Görev 6'da bu vaka <c>NothingToBind</c>'di (plan
    /// gereği değişen).
    /// </summary>
    [Theory]
    [InlineData("başka kapsam")]
    [InlineData("Reverting")]
    [InlineData("Closed")]
    public async Task Kalan_odemesi_yalniz_ayni_kapsamin_canli_adiminin_bagiyla_tutar(string vaka)
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;
        var customer = RunnerSeed.NewCustomer();
        var first = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var second = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var record = await RunnerSeed.RequestAsync(kit, customer, session, [first, second], fee: 80m, now.AddHours(-6));
        var otherRecord = vaka == "başka kapsam"
            ? await RunnerSeed.RequestAsync(kit, customer, Guid.NewGuid(), [first, second], fee: 80m, now.AddHours(-7))
            : record;
        var earlier = await RunnerSeed.PaymentAsync(kit, 200m);
        await RunnerSeed.AllocateAsync(kit, earlier, otherRecord, 200m, now.AddHours(-5));
        var other = await RunnerSeed.BoundStepAsync(kit, earlier, customer, otherRecord, [first, second], now.AddHours(-4));
        if (vaka is "Reverting" or "Closed")
            await RunnerSeed.SetStateAsync(kit, other,
                vaka == "Reverting" ? PaymentShipmentStepState.Reverting : PaymentShipmentStepState.Closed);
        var rest = await RunnerSeed.PaymentAsync(kit, 80m);
        await RunnerSeed.AllocateAsync(kit, rest, record, 80m, now.AddHours(-3));
        var stepId = await RunnerSeed.StepAsync(kit, rest, customer,
            [new(first.Id, 100m, record), new(second.Id, 100m, record)]);

        if (vaka == "Reverting")
        {
            (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound, "önce geri alınan adım işlendi, bağ bu adıma geçti");
            (await RunnerSeed.LoadStepAsync(kit, other)).State.Should().Be(PaymentShipmentStepState.Closed);
            var moved = await RunnerSeed.LoadStepAsync(kit, stepId);
            (moved.State, moved.Reason).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null));
            moved.Orders.Should().OnlyContain(o => o.BoundShipmentId != null,
                "kalan ödemesi değil: adım devredilen bağı kendi satırlarında taşır");
            return;
        }

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.NeedsDecision, vaka);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        (step.State, step.Reason).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.NothingToBind),
            $"{vaka}: kalan ödemesi değil");
    }

    /// <summary>
    /// Önceki koşunun kurduğu bağ adımın bağıdır; bu koşuda bağ yoksa saklı kararın dosyası onun açık dosyasıdır (sınıf özeti, "Yeni
    /// hâl" c): <c>SessionLive</c> koşusu A'yı P'ye bağlar, saklı <c>hold</c> bekler. Devirden önce B başka yoldan bağlanır (sonra
    /// kargolanır) ya da onaydan önceki iptali sonradan gelir. İkinci koşuda bağlanacak sipariş kalmaz: A'nın satırı adımın bağıdır
    /// (siparişin bağı satırınkine eşit), düşen sayılmaz; adım <c>NothingToBind</c> olmaz, <c>Bound</c>, <c>hold</c> P'ye bir kez
    /// uygulanır. P bu arada masaüstünde kapandıysa (<c>recipient-pays</c> ya da <c>ship-now</c>) karar uygulanmaz, düşer ("Yeni hâl"
    /// a'nın kuralı): kapanmış dosya saklı kararla yeniden açılmaz, masaüstünün sonraki kararı ezilmez; B bağlanabilir kalsaydı da karar
    /// P'ye inmezdi, bağla birlikte yeni dosyaya giderdi
    /// (<see cref="Kismen_baglanan_adimin_dosyasi_kapaninca_kalan_yeni_dosyaya_baglanir"/>).
    /// </summary>
    [Theory]
    [InlineData("başka yoldan bağlandı")]
    [InlineData("onaydan önce iptal")]
    [InlineData("recipient-pays")]
    [InlineData("ship-now")]
    public async Task Bu_kosuda_bag_yoksa_saklanan_karar_adimin_onceki_baginin_acik_dosyasina_uygulanir_yoksa_duser(string vaka)
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        var handed = await RunnerSeed.OrderAsync(kit, released, customer, 100m);
        var waiting = await RunnerSeed.OrderAsync(kit, live, customer, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
            [new(handed.Id, 100m), new(waiting.Id, 100m)], s =>
            {
                s.Decision = PaymentShipmentStepDecision.Hold;
                s.Reason = PaymentShipmentStepReason.SessionLive;
            });
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Waiting, "ön koşul: A P'ye bağlandı, B devri bekliyor");
        var file = (await kit.OrderAsync(handed.Id)).ShipmentId!.Value;
        var closed = vaka is "recipient-pays" or "ship-now";
        if (closed)
            (await kit.SendAsync(kit.ShipmentDecision(Guid.NewGuid(), file, vaka, (await kit.ShipmentAsync(file)).Version)))
                .StatusCode.Should().Be(System.Net.HttpStatusCode.OK, "ön koşul: masaüstü P'yi kart kararından sonra kapatır");
        if (vaka == "başka yoldan bağlandı")
        {
            var shipped = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Shipped, Kit.StartedAt.AddHours(1));
            await RunnerSeed.BindAsync(kit, waiting.Id, shipped, DateTimeOffset.UtcNow);
        }
        else
        {
            var created = (await RunnerSeed.LoadStepAsync(kit, stepId)).CreatedAt;
            await RunnerSeed.CancelAsync(kit, waiting.Id, created.AddMinutes(-30), stamped: true);
        }
        var before = await kit.ShipmentAsync(file);
        if (closed)
            before.Status.Should().Be(vaka == "ship-now" ? ShipmentStatus.Shipped : ShipmentStatus.RecipientPays, "ön koşul");
        await RunnerSeed.ReleaseAsync(kit, live);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound, vaka);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        var events = await RunnerSeed.EventsAsync(kit, stepId);
        var second = RunnerSeed.BoundOf(events.Where(e => e.Action == BankDecisionActions.ShipmentBound).MaxBy(e => e.CreatedAt)!);
        (second.ShipmentId, second.Bound, second.Live).Should().Be(((Guid?)null, 0, 0), vaka);
        second.Dropped.Should().Equal(
            new Dictionary<string, int> { [vaka == "başka yoldan bağlandı" ? "boundelsewhere" : "cancelled"] = 1 },
            $"{vaka}: A adımın bağıdır, düşen sayılmaz");
        if (closed)
        {
            (await kit.ShipmentAsync(file)).Should().BeEquivalentTo(new { before.Status, before.HeldAt, before.CommandedAt },
                $"{vaka}: masaüstünün kapattığı dosyaya dokunulmaz, saklı kararla yeniden açılmaz");
            events.Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied, vaka);
            (step.State, step.Reason, step.Decision).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
                (PaymentShipmentStepDecision?)null), $"{vaka}: adımın açık dosyası kalmadı, saklı karar uygulanmadan düşer");
            return;
        }

        (step.State, step.Reason, step.Decision).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
            (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold), $"{vaka}: A'nın satırı adımın bağı, NothingToBind değil");
        var applied = events.Should().ContainSingle(e => e.Action == BankDecisionActions.ShipmentDecisionApplied, vaka).Subject;
        (await kit.ShipmentAsync(file)).Should().BeEquivalentTo(
            new
            {
                Status = ShipmentStatus.Held,
                HeldAt = (DateTimeOffset?)applied.CreatedAt,
                CommandedAt = (DateTimeOffset?)applied.CreatedAt,
            },
            $"{vaka}: hold adımın önceki bağının dosyasına uygulanır");
    }

    /// <summary>
    /// Onaydan sonraki iptalin kalanı bu koşunun bağlarıyla okunur (Karar 21 b; §4.6.1-5 "adım bağlandıktan sonra"): istek X 100 +
    /// Y 100 + Z 50 + 80; X onaydan önce 20'ye indi (etkin 250, 250 ödendi, adımın satırında onay fiyatı 20); adımın doğuşundan sonra
    /// Z iptal edildi, X 100'e döndü. Bağsızken kalan +30 görünür (bağsız satırın onay fiyatı sayılmaz); koşucu X'i bağlayınca onay
    /// fiyatı sayılır, kalan −50 (ödenmiş ürün iptal edildi) ⇒ <c>BoundNeedsDecision(OrdersChanged)</c>. Kalan bağlar kaydedilmeden
    /// okunsaydı soru kaçardı.
    /// </summary>
    [Fact]
    public async Task Onaydan_sonraki_iptalin_kalani_bu_kosunun_baglariyla_okunur()
    {
        var kit = await Kit.CreateAsync(_factory);
        var seeded = await RunnerSeed.RepricedThenCancelledAsync(kit);
        (await RemainingAsync(kit, seeded.Customer, seeded.Record)).Should().Be(30m,
            "ön koşul: bağsız satırın onay fiyatı (20) sayılmaz");

        (await RunAsync(seeded.Step)).Should().Be(StepRunOutcome.NeedsDecision);

        var step = await RunnerSeed.LoadStepAsync(kit, seeded.Step);
        (step.State, step.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged),
            "bağdan sonra kalan −50: ödenmiş ürün onaydan sonra iptal edildi");
        (await kit.OrderAsync(seeded.Repriced)).ShipmentId.Should().Be(step.ProposedShipmentId, "X bu koşuda bağlandı");
        (await RemainingAsync(kit, seeded.Customer, seeded.Record)).Should().Be(-50m, "bağlı canlı adımın onay fiyatı (20) sayılır");
    }

    /// <summary>
    /// "Elle gir"le önce bağlanmış ödemeye "Evet" (§4.6.7) ve mod On'a dönüş (§4.6.1-7): küme bağlanmış bulunur, <c>NothingToBind</c>
    /// bir kez sorulur; adım karar beklerken koşucu onu yeniden işlemez (ikinci koşu <c>Skipped</c>, yeni olay yok).
    /// </summary>
    [Fact]
    public async Task Elle_girle_baglanmis_odemeye_Evet_ve_mod_Ona_donuste_NothingToBind_bir_kez()
    {
        var kit = await Kit.CreateAsync(_factory);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);

        var customer = RunnerSeed.NewCustomer();
        var first = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var second = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        (await kit.SendAsync(kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), [first, second])))
            .StatusCode.Should().Be(System.Net.HttpStatusCode.OK, "ön koşul: Elle gir kümeyi bağladı");
        var afterManual = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
            [new(first.Id, 100m), new(second.Id, 100m)]);

        (await RunAsync(afterManual)).Should().Be(StepRunOutcome.NeedsDecision);
        (await RunAsync(afterManual)).Should().Be(StepRunOutcome.Skipped, "karar bekleyen adım yeniden işlenmez");

        (await RunnerSeed.LoadStepAsync(kit, afterManual)).Reason.Should().Be(PaymentShipmentStepReason.NothingToBind);
        (await RunnerSeed.EventsAsync(kit, afterManual)).Should().ContainSingle("bir kez sorulur");

        var offCustomer = RunnerSeed.NewCustomer();
        var third = await RunnerSeed.OrderAsync(kit, session, offCustomer, 100m);
        var offStep = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), offCustomer, [new(third.Id, 100m)]);
        await RunnerSeed.SetModeAsync(kit, SalesSyncMode.Off);
        (await RunAsync(offStep)).Should().Be(StepRunOutcome.ModeOff);
        var localFile = await RunnerSeed.FileAsync(kit, offCustomer, ShipmentStatus.Pending, Kit.StartedAt.AddHours(4));
        await RunnerSeed.BindAsync(kit, third.Id, localFile, DateTimeOffset.UtcNow);
        await RunnerSeed.SetModeAsync(kit, SalesSyncMode.On);

        (await RunAsync(offStep)).Should().Be(StepRunOutcome.NeedsDecision, "mod Off'ta bağlanmış küme mod On'da sorulur");
        (await RunAsync(offStep)).Should().Be(StepRunOutcome.Skipped);

        var asked = await RunnerSeed.LoadStepAsync(kit, offStep);
        (asked.State, asked.Reason).Should().Be(
            (PaymentShipmentStepState.NeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.NothingToBind));
        (await RunnerSeed.EventsAsync(kit, offStep)).Should().ContainSingle("bir kez sorulur");
    }

    /// <summary>
    /// Eşik bağlamadan sonra ve devir bekleyen kalmayınca sorulur (§4.6.1-6): kısmen bağlanan adımda havuz eşiğe ulaşsa da adım
    /// <c>SessionLive</c> kalır; devirde kalan bağlanınca havuz eşikteyse <c>BoundNeedsDecision(Threshold)</c>. Bekleyen başka neden
    /// önce sorulur: onaydan sonraki iptal (kart satırı) varken havuz eşikte olsa da <c>OrdersChanged</c>.
    /// </summary>
    [Fact]
    public async Task Esik_devir_bekleyen_kalmayinca_havuz_esige_ulastiysa_Threshold_bekleyen_iptal_once_sorulur()
    {
        var kit = await Kit.CreateAsync(_factory);
        await RunnerSeed.ShippingAsync(kit, threshold: 300m, fee: 50m);
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);
        var now = DateTimeOffset.UtcNow;

        var customer = RunnerSeed.NewCustomer();
        await RunnerSeed.FileWithOrdersAsync(kit, released, customer, 150m, 100m);
        var handed = await RunnerSeed.OrderAsync(kit, released, customer, 100m);
        var waiting = await RunnerSeed.OrderAsync(kit, live, customer, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
            [new(handed.Id, 100m), new(waiting.Id, 100m)]);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Waiting, "havuz 350 eşikte ama devir bekleyen var");
        (await RunnerSeed.LoadStepAsync(kit, stepId)).Reason.Should().Be(PaymentShipmentStepReason.SessionLive);
        await RunnerSeed.ReleaseAsync(kit, live);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.NeedsDecision);

        var asked = await RunnerSeed.LoadStepAsync(kit, stepId);
        (asked.State, asked.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold));

        var other = RunnerSeed.NewCustomer();
        await RunnerSeed.FileWithOrdersAsync(kit, released, other, 250m);
        var bindable = await RunnerSeed.OrderAsync(kit, released, other, 100m);
        var cancelled = await RunnerSeed.OrderAsync(kit, released, other, 100m);
        var cardStep = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), other,
            [new(bindable.Id, 100m), new(cancelled.Id, 100m)], s => s.CreatedAt = s.StateChangedAt = now.AddHours(-2));
        await RunnerSeed.CancelAsync(kit, cancelled.Id, now.AddHours(-1), stamped: true);

        (await RunAsync(cardStep)).Should().Be(StepRunOutcome.NeedsDecision);

        var first = await RunnerSeed.LoadStepAsync(kit, cardStep);
        (first.State, first.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.OrdersChanged),
            "havuz 350 eşikte; bekleyen iptal önce sorulur");
    }

    /// <summary>
    /// Saklanan karar devirde bir kez uygulanır (§4.6.2 "Yayın henüz devredilmediyse", Karar 13): devir bekleyen kalmışken karar
    /// uygulanmaz, dosya <c>Pending</c> kalır; kalan bağlanınca <c>hold</c> dosyaya uygulanır, adım <c>Bound</c> (kararın nedeni yeniden
    /// sorulmaz), olay bir kez. Eşik yalnız <c>normal</c> (ya da kararsız) bağlamadan sonra sorulur: havuz eşikteyken <c>hold</c>
    /// saklanmış adım <c>Bound</c>, <c>normal</c> saklanmış adım <c>BoundNeedsDecision(Threshold)</c> ve olaysız.
    /// </summary>
    [Fact]
    public async Task Saklanan_karar_devirde_bir_kez_uygulanir_nedeni_sormaz_esik_yalniz_normalde()
    {
        var kit = await Kit.CreateAsync(_factory);
        await RunnerSeed.ShippingAsync(kit, threshold: 150m, fee: 50m);
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);

        var customer = RunnerSeed.NewCustomer();
        var handed = await RunnerSeed.OrderAsync(kit, released, customer, 100m);
        var waiting = await RunnerSeed.OrderAsync(kit, live, customer, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), customer,
            [new(handed.Id, 100m), new(waiting.Id, 100m)], s =>
            {
                s.Decision = PaymentShipmentStepDecision.Hold;
                s.Reason = PaymentShipmentStepReason.SessionLive;
            });

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Waiting);

        var file = (await kit.OrderAsync(handed.Id)).ShipmentId!.Value;
        (await kit.ShipmentAsync(file)).Status.Should().Be(ShipmentStatus.Pending, "devir bekleyen varken karar uygulanmaz");
        (await RunnerSeed.EventsAsync(kit, stepId)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied);

        await RunnerSeed.ReleaseAsync(kit, live);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Skipped);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        (step.State, step.Reason, step.Decision).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null,
            (PaymentShipmentStepDecision?)PaymentShipmentStepDecision.Hold), "karar uygulandı; nedeni ve eşik sorulmaz");
        var held = await kit.ShipmentAsync(file);
        var lastBoundAt = (await kit.OrderAsync(waiting.Id)).ShipmentSetAt;
        held.Should().BeEquivalentTo(new { Status = ShipmentStatus.Held, HeldAt = lastBoundAt, CommandedAt = lastBoundAt },
            "kalan aynı dosyaya bağlandı, hold uygulandı");
        (await RunnerSeed.EventsAsync(kit, stepId)).Count(e => e.Action == BankDecisionActions.ShipmentDecisionApplied)
            .Should().Be(1, "bir kez uygulanır");

        var normal = RunnerSeed.NewCustomer();
        var c1 = await RunnerSeed.OrderAsync(kit, released, normal, 100m);
        var c2 = await RunnerSeed.OrderAsync(kit, released, normal, 100m);
        var normalStep = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 200m), normal,
            [new(c1.Id, 100m), new(c2.Id, 100m)], s => s.Decision = PaymentShipmentStepDecision.Normal);

        (await RunAsync(normalStep)).Should().Be(StepRunOutcome.NeedsDecision);

        var threshold = await RunnerSeed.LoadStepAsync(kit, normalStep);
        (threshold.State, threshold.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold),
            "normal bağlamadan sonra havuz 200 eşikte");
        (await kit.ShipmentAsync((await kit.OrderAsync(c1.Id)).ShipmentId!.Value)).Status.Should().Be(ShipmentStatus.Pending);
        (await RunnerSeed.EventsAsync(kit, normalStep)).Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied,
            "normal kararda çekirdek koşmaz");
    }

    /// <summary>
    /// Saklanan kararın etkileri olaya yazılır (Karar 17 a): devirde uygulanan saklı <c>recipient-pays</c>'in
    /// <c>ShipmentDecisionApplied {decision, effects}</c>'i kapsamın üç alanını değiştirdiği her dosyayı taşır. Var olan <c>Pending</c>
    /// hedef <c>Pending → RecipientPays</c> (sonraki komut damgası koşunun anı); müşterinin öbür <c>Held</c> dosyası (U12)
    /// <c>Held → RecipientPays</c>, <c>HeldAt</c> aynı. Hedefi bu koşunun bağı açtıysa öncesi <c>pending</c>/boş/boş. Saklı
    /// <c>normal</c>'de olay yok. Koşucu <c>ShipmentDecided</c> yazmaz; ayrıntıda müşteri anahtarı yok.
    /// </summary>
    [Theory]
    [InlineData("var olan hedef")]
    [InlineData("açılan hedef")]
    [InlineData("normal")]
    public async Task Saklanan_karar_uygulaninca_etkileri_ShipmentDecisionApplied_olayina_yazilir(string vaka)
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var heldAt = Kit.StartedAt.AddHours(4);
        Guid? target = null;
        Guid? held = null;
        if (vaka == "var olan hedef")
        {
            target = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Pending, Kit.StartedAt.AddHours(5));
            held = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Held, Kit.StartedAt.AddHours(3), heldAt);
        }
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, [new(order.Id, 100m)],
            s => s.Decision = vaka == "normal" ? PaymentShipmentStepDecision.Normal : PaymentShipmentStepDecision.RecipientPays);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound, vaka);

        var bound = await kit.OrderAsync(order.Id);
        var at = bound.ShipmentSetAt!.Value;
        var events = await RunnerSeed.EventsAsync(kit, stepId);
        events.Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecided, "koşucu kart kararı yazmaz");
        events.Should().OnlyContain(e => !e.DetailsJson!.Contains(customer), "olay müşteri anahtarı taşımaz");
        if (vaka == "normal")
        {
            events.Should().NotContain(e => e.Action == BankDecisionActions.ShipmentDecisionApplied, "normal'de çekirdek koşmaz");
            return;
        }

        var applied = events.Should().ContainSingle(e => e.Action == BankDecisionActions.ShipmentDecisionApplied).Subject;
        using (var document = JsonDocument.Parse(applied.DetailsJson!))
            document.RootElement.GetProperty("decision").GetString().Should().Be("recipient-pays");
        ShipmentDecisionEffects.TryRead(applied.DetailsJson, out var effects).Should().BeTrue("olay kayıtlıdır");
        var after = new ShipmentFileState(ShipmentStatus.RecipientPays, null, at);
        var expected = vaka == "var olan hedef"
            ? new[]
            {
                new ShipmentEffect(target!.Value, new ShipmentFileState(ShipmentStatus.Pending, null, null), after),
                new ShipmentEffect(held!.Value, new ShipmentFileState(ShipmentStatus.Held, heldAt, null), after with { HeldAt = heldAt }),
            }
            : [new ShipmentEffect(bound.ShipmentId!.Value, new ShipmentFileState(ShipmentStatus.Pending, null, null), after)];
        effects.Should().BeEquivalentTo(expected, vaka);
        if (vaka == "var olan hedef")
        {
            bound.ShipmentId.Should().Be(target, "en yeni türetilmiş açık dosya hedeftir");
            (await kit.ShipmentAsync(held!.Value)).Should().BeEquivalentTo(
                new { Status = ShipmentStatus.RecipientPays, HeldAt = (DateTimeOffset?)heldAt }, "U12: öbür açık dosya da karara uyar");
        }
    }

    /// <summary>
    /// Mod Off (§4.6.1-7): koşucu bağlamaz, adım <c>Waiting</c>/<c>ModeOff</c> ile bekler (bekleyen sayılır), sıradaki deneme 4 dk
    /// sonra, jeton + 1. Mod On'a dönünce koşucu bağlar, neden kalkar.
    /// </summary>
    [Fact]
    public async Task Mod_Offta_ModeOff_bekler_bekleyen_sayilir_Ona_donunce_baglar()
    {
        var kit = await Kit.CreateAsync(_factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, [new(order.Id, 100m)]);
        await RunnerSeed.SetModeAsync(kit, SalesSyncMode.Off);

        var before = DateTimeOffset.UtcNow;
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.ModeOff);
        var after = DateTimeOffset.UtcNow;

        var waiting = await RunnerSeed.LoadStepAsync(kit, stepId);
        (waiting.State, waiting.Reason, waiting.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)PaymentShipmentStepReason.ModeOff, 1));
        waiting.NextAttemptAt.Should().BeOnOrAfter(before + PaymentShipmentStepRunner.RetryDelay)
            .And.BeOnOrBefore(after + PaymentShipmentStepRunner.RetryDelay);
        PaymentShipmentStepRules.IsPending(waiting).Should().BeTrue("ModeOff bekleyen sayılır (§4.6.3)");
        (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull("mod Off'ta bağlanmaz");

        await RunnerSeed.SetModeAsync(kit, SalesSyncMode.On);
        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound);

        var bound = await RunnerSeed.LoadStepAsync(kit, stepId);
        (bound.State, bound.Reason, bound.NextAttemptAt).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, (DateTimeOffset?)null));
        (await kit.OrderAsync(order.Id)).ShipmentId.Should().Be(bound.ProposedShipmentId);
    }

    /// <summary>
    /// Deneme sınırı (Karar 9): koşu başına üç deneme; üçü de eşzamanlı yazıma çarparsa (yarış kancası her bağ kaydını jeton
    /// çakışmasıyla düşürür) ayrı küçük yazımda deneme sayısı + 1, sıradaki deneme 4 dk sonra, düşen denemelerin yazımı kalmaz.
    /// On ikinci düşüşte neden <c>RetryExhausted</c> (bekleyen sayılır), sıradaki deneme 1 sa sonra. Başarıda deneme 0, neden yeni
    /// hâlden.
    /// </summary>
    [Fact]
    public async Task Uc_denemede_dusen_adim_dort_dakika_ileri_on_ikide_RetryExhausted_saatte_bir_basarida_sifir()
    {
        using var factory = new RaceApiFactory();
        var kit = await Kit.CreateAsync(factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, [new(order.Id, 100m)]);
        var conflicts = 0;
        void Arm() => factory.Hook.Once(context =>
        {
            Arm();
            if (!context.ChangeTracker.Entries<BankDecisionEvent>().Any(e => e.State == EntityState.Added))
                return Task.CompletedTask;
            conflicts++;
            throw new DbUpdateConcurrencyException("Eşzamanlı yazım (test kancası).");
        });
        Arm();

        var before = DateTimeOffset.UtcNow;
        (await RunAsync(factory, stepId)).Should().Be(StepRunOutcome.Retried);
        var after = DateTimeOffset.UtcNow;

        conflicts.Should().Be(PaymentShipmentStepRunner.AttemptsPerRun, "koşu başına üç deneme");
        var failed = await RunnerSeed.LoadStepAsync(kit, stepId);
        (failed.State, failed.Reason, failed.Attempts, failed.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null, 1, 1), "deneme sayısı adım jetonuyla yazılır");
        failed.NextAttemptAt.Should().BeOnOrAfter(before + PaymentShipmentStepRunner.RetryDelay)
            .And.BeOnOrBefore(after + PaymentShipmentStepRunner.RetryDelay);
        (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull("düşen denemelerin yazımı kalmaz");
        (await kit.ShipmentsOfAsync(customer)).Should().BeEmpty();

        await RunnerSeed.SetAttemptsAsync(kit, stepId, PaymentShipmentStepRunner.ExhaustAfter - 1);
        before = DateTimeOffset.UtcNow;
        (await RunAsync(factory, stepId)).Should().Be(StepRunOutcome.Exhausted);
        after = DateTimeOffset.UtcNow;

        var exhausted = await RunnerSeed.LoadStepAsync(kit, stepId);
        (exhausted.State, exhausted.Reason, exhausted.Attempts).Should().Be((PaymentShipmentStepState.Waiting,
            (PaymentShipmentStepReason?)PaymentShipmentStepReason.RetryExhausted, PaymentShipmentStepRunner.ExhaustAfter));
        exhausted.NextAttemptAt.Should().BeOnOrAfter(before + PaymentShipmentStepRunner.ExhaustedDelay)
            .And.BeOnOrBefore(after + PaymentShipmentStepRunner.ExhaustedDelay);
        PaymentShipmentStepRules.IsPending(exhausted).Should().BeTrue("RetryExhausted bekleyen sayılır (§4.6.3)");

        factory.Hook.Disarm();
        (await RunAsync(factory, stepId)).Should().Be(StepRunOutcome.Bound);

        var bound = await RunnerSeed.LoadStepAsync(kit, stepId);
        (bound.State, bound.Reason, bound.Attempts).Should().Be(
            (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, 0), "başarıda deneme 0, neden yeni hâlden");
    }

    /// <summary>
    /// Kalıcı hata da koşuyu sayar (kontrolcü kararı, Karar 9'a ek; Görev 7 spec incelemesinin 4. bulgusu): yeniden denenemeyen
    /// istisna (yarış kancası bağ kaydını <see cref="InvalidOperationException"/> ile düşürür; deneme sayısının küçük kaydı geçer)
    /// koşuyu tek denemede bitirir, deneme sayısı adım jetonuyla + 1, sıradaki deneme 4 dk sonra, neden değişmez; özgün istisna
    /// aynen yeniden fırlar (işin adım yalıtımı onu Error loglar, Hangfire koşuyu <c>Failed</c> gösterir). On ikinci düşüşte neden
    /// <c>RetryExhausted</c> (bekleyen sayılır: listede ve günlük uyarıda görünür), sıradaki deneme 1 sa sonra. Düşen denemenin
    /// yazımı kalmaz.
    /// </summary>
    [Fact]
    public async Task Kalici_hata_kosuyu_sayar_istisna_yine_firlar_12de_RetryExhausted()
    {
        using var factory = new RaceApiFactory();
        var kit = await Kit.CreateAsync(factory);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, [new(order.Id, 100m)]);
        var failures = 0;
        void Arm() => factory.Hook.Once(context =>
        {
            Arm();
            if (!context.ChangeTracker.Entries<BankDecisionEvent>().Any(e => e.State == EntityState.Added))
                return Task.CompletedTask;
            failures++;
            throw new InvalidOperationException("Kalıcı hata (test kancası).");
        });
        Arm();

        var before = DateTimeOffset.UtcNow;
        var first = () => RunAsync(factory, stepId);
        (await first.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("Kalıcı hata (test kancası).",
            "özgün istisna aynen fırlar");
        var after = DateTimeOffset.UtcNow;

        failures.Should().Be(1, "kalıcı hata yeniden denenmez");
        var counted = await RunnerSeed.LoadStepAsync(kit, stepId);
        (counted.State, counted.Reason, counted.Attempts, counted.Version).Should().Be(
            (PaymentShipmentStepState.Waiting, (PaymentShipmentStepReason?)null, 1, 1), "koşu sayıldı, neden değişmedi");
        counted.NextAttemptAt.Should().BeOnOrAfter(before + PaymentShipmentStepRunner.RetryDelay)
            .And.BeOnOrBefore(after + PaymentShipmentStepRunner.RetryDelay);
        PaymentShipmentStepRules.IsPending(counted).Should().BeFalse("ön koşul: nedensiz Waiting bekleyen değil");
        (await kit.OrderAsync(order.Id)).ShipmentId.Should().BeNull("düşen denemenin yazımı kalmaz");

        await RunnerSeed.SetAttemptsAsync(kit, stepId, PaymentShipmentStepRunner.ExhaustAfter - 1);
        before = DateTimeOffset.UtcNow;
        var twelfth = () => RunAsync(factory, stepId);
        await twelfth.Should().ThrowAsync<InvalidOperationException>();
        after = DateTimeOffset.UtcNow;
        factory.Hook.Disarm();

        var exhausted = await RunnerSeed.LoadStepAsync(kit, stepId);
        (exhausted.State, exhausted.Reason, exhausted.Attempts).Should().Be((PaymentShipmentStepState.Waiting,
            (PaymentShipmentStepReason?)PaymentShipmentStepReason.RetryExhausted, PaymentShipmentStepRunner.ExhaustAfter));
        exhausted.NextAttemptAt.Should().BeOnOrAfter(before + PaymentShipmentStepRunner.ExhaustedDelay)
            .And.BeOnOrBefore(after + PaymentShipmentStepRunner.ExhaustedDelay);
        PaymentShipmentStepRules.IsPending(exhausted).Should().BeTrue("RetryExhausted bekleyen sayılır (§4.6.3, Karar 25)");
    }

    /// <summary>
    /// Koşucu soruların bayrağına, banka anahtarına ve bağlantı durumuna bakmaz (§4.6.1-4): banka anahtarı olmayan sunucuda (banka
    /// modülü kapalı), soru bayrağı kapalı ve bağlantısı olmayan lisansın onaylanmış ödemesinin adımı yine bağlanır.
    /// </summary>
    [Fact]
    public async Task Kosucu_bayrak_anahtar_ve_baglantiya_bakmaz()
    {
        using var factory = new KeylessApiFactory();
        var kit = await Kit.CreateAsync(factory);
        using (var scope = factory.Services.CreateScope())
        {
            var resolveHasher = () => scope.ServiceProvider.GetRequiredService<BankHasher>();
            resolveHasher.Should().Throw<InvalidOperationException>().WithMessage(BankHasher.DisabledMessage, "ön koşul: anahtarsız");
            var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
            (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<LicenseDbContext>(), kit.LicenseId, bank,
                CancellationToken.None)).State.Should().Be(BankQuestionState.Off, "ön koşul: soru bayrağı kapalı");
        }
        (await kit.ReadDbAsync(db => db.ObifinConnections.CountAsync(c => c.LicenseId == kit.LicenseId)))
            .Should().Be(0, "ön koşul: bağlantı yok");
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, [new(order.Id, 100m)]);

        (await RunAsync(factory, stepId)).Should().Be(StepRunOutcome.Bound);

        (await kit.OrderAsync(order.Id)).ShipmentId.Should().NotBeNull("onaylanmış ödemenin adımı her durumda biter");
    }

    /// <summary>
    /// Durum değişince commit'ten sonra <c>ShipmentStatusChanged</c> etiket kuralı uygulanır (§4.6.2, komut hattıyla eşlik): saklı
    /// <c>hold</c>'u uygulayan koşu dosyayı <c>Pending → Held</c> yapar, müşterinin sohbetine kuralın etiketi yazılır. Durumu
    /// değiştirmeyen bağlama (kararsız adım) etiket yazmaz.
    /// </summary>
    [Fact]
    public async Task Durum_degisince_commit_sonrasi_ShipmentStatusChanged_etiketi()
    {
        var kit = await Kit.CreateAsync(_factory);
        var (customer, conversation) = await RunnerSeed.LabelRuleAsync(kit);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var plain = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var plainStep = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, [new(plain.Id, 100m)]);

        (await RunAsync(plainStep)).Should().Be(StepRunOutcome.Bound);
        (await LabelCountAsync(kit, conversation)).Should().Be(0, "bağlama dosyanın durumunu değiştirmez");

        var decided = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var holdStep = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), customer, [new(decided.Id, 100m)],
            s => s.Decision = PaymentShipmentStepDecision.Hold);

        (await RunAsync(holdStep)).Should().Be(StepRunOutcome.Bound);

        (await kit.ShipmentAsync((await kit.OrderAsync(decided.Id)).ShipmentId!.Value)).Status.Should().Be(ShipmentStatus.Held);
        (await LabelCountAsync(kit, conversation)).Should().Be(1, "Pending → Held: durum değişti, etiket commit'ten sonra");
    }

    // ── Birleşik müşteri (spec 2026-12-21 §7.1; plan Görev 3): eşik sorusu kişi havuzundan, karar satırda ─────────────────────

    /// <summary>
    /// Banka adımının eşik sorusu kişi havuzundan okunur: adımın satırı A'nın yeni dosyası (100) eşiğin (300) altında, aynı kişinin B
    /// üyesinin açık dosyasıyla (250) üstünde ⇒ <c>BoundNeedsDecision(Threshold)</c>. B'nin dosyası satırda kalır, dokunulmaz.
    /// </summary>
    [Fact]
    public async Task Banka_esik_sorusu_kisi_havuzundan()
    {
        var (kit, stepId, fileB) = await PersonThresholdCaseAsync(_factory, purgedB: false);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.NeedsDecision);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        (step.State, step.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold),
            "A'nın satırı 100, kişi havuzu 350: eşik kişinindir");
        (await kit.ShipmentAsync(fileB)).Status.Should().Be(ShipmentStatus.Pending, "eşik sorusu salt okumadır");
    }

    /// <summary>A3: gruplu kişide silinmiş üyenin açık dosyası da eşik havuzuna girer (masaüstüyle aynı küme).</summary>
    [Fact]
    public async Task Banka_esik_sorusu_silinmis_uyenin_dosyasini_sayar()
    {
        var (kit, stepId, _) = await PersonThresholdCaseAsync(_factory, purgedB: true);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.NeedsDecision);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        (step.State, step.Reason).Should().Be(
            (PaymentShipmentStepState.BoundNeedsDecision, (PaymentShipmentStepReason?)PaymentShipmentStepReason.Threshold));
    }

    /// <summary>Kişi kapsamı kapalıyken (<c>CustomerPersonScope:Enabled=false</c>) eşik bugünkü gibi satır havuzundan: 100 &lt; 300.</summary>
    [Fact]
    public async Task Anahtar_kapaliyken_banka_esigi_satir_havuzundan()
    {
        using var off = new ScopeOffApiFactory();
        var (kit, stepId, _) = await PersonThresholdCaseAsync(off, purgedB: false);

        (await RunAsync(off, stepId)).Should().Be(StepRunOutcome.Bound);

        var step = await RunnerSeed.LoadStepAsync(kit, stepId);
        (step.State, step.Reason).Should().Be((PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null));
    }

    /// <summary>
    /// Banka adımının kararı satır kapsamında kalır (spec 2026-12-21 §7.1; <see cref="PoolScope.Rows"/>): gruplu kişide saklı
    /// <c>hold</c> yalnız adımın satırının dosyasına uygulanır, B üyesinin açık dosyası <c>Pending</c> kalır (B'nin kardeş adımı kendi
    /// kararını verir).
    /// </summary>
    [Fact]
    public async Task Banka_adimi_karari_satir_kapsaminda_kalir()
    {
        var kit = await Kit.CreateAsync(_factory);
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var group = $"g-{Guid.NewGuid():N}";
        var a = await RunnerSeed.MemberAsync(kit, group, TestPhone.NewE164());
        var b = await RunnerSeed.MemberAsync(kit, group);
        var fileB = await RunnerSeed.FileWithOrdersAsync(kit, released, b, 250m);
        var order = await RunnerSeed.OrderAsync(kit, released, a, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), a, [new(order.Id, 100m)],
            s => s.Decision = PaymentShipmentStepDecision.Hold);

        (await RunAsync(stepId)).Should().Be(StepRunOutcome.Bound);

        var fileA = (await kit.OrderAsync(order.Id)).ShipmentId!.Value;
        (await kit.ShipmentAsync(fileA)).Status.Should().Be(ShipmentStatus.Held, "saklı karar adımın dosyasına uygulandı");
        (await kit.ShipmentAsync(fileB)).Status.Should().Be(ShipmentStatus.Pending, "banka kararı satırda kalır");
    }

    /// <summary>Eşik vakası: eşik 300; A (telefonlu) ve B aynı grupta; B'nin açık dosyası 250; A'nın 100'lük siparişini bağlayacak
    /// kararsız adım.</summary>
    private static async Task<(Kit Kit, Guid StepId, Guid FileB)> PersonThresholdCaseAsync(ApiFactory factory, bool purgedB)
    {
        var kit = await Kit.CreateAsync(factory);
        await RunnerSeed.ShippingAsync(kit, threshold: 300m, fee: 50m);
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var group = $"g-{Guid.NewGuid():N}";
        var a = await RunnerSeed.MemberAsync(kit, group, TestPhone.NewE164());
        var b = await RunnerSeed.MemberAsync(kit, group, purged: purgedB);
        var fileB = await RunnerSeed.FileWithOrdersAsync(kit, released, b, 250m);
        var order = await RunnerSeed.OrderAsync(kit, released, a, 100m);
        var stepId = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), a, [new(order.Id, 100m)]);
        return (kit, stepId, fileB);
    }

    private Task<StepRunOutcome> RunAsync(Guid stepId) => RunAsync(_factory, stepId);

    /// <summary>Koşucuyu DI'ın yeni bir kapsamından çözüp adımı koşturur (işin yaptığı gibi).</summary>
    private static async Task<StepRunOutcome> RunAsync(ApiFactory factory, Guid stepId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentShipmentStepRunner>().RunAsync(stepId, CancellationToken.None);
    }

    private Task<decimal?> RemainingAsync(Kit kit, string customer, Guid record) =>
        RunnerSeed.RemainingAsync(_factory, kit, customer, record);

    private static Task<int> LabelCountAsync(Kit kit, Guid conversation) =>
        kit.ReadDbAsync(db => db.WaConversationLabels.CountAsync(x => x.ConversationId == conversation));

    /// <summary>Satış senkronu ayarlı fabrika + paylaşılan yarış kancası (kayıttan hemen önce koşar).</summary>
    private sealed class RaceApiFactory : ApiFactory
    {
        public RaceSaveHook Hook { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);
    }

    /// <summary>Kişi kapsamı kapalı (<c>CustomerPersonScope:Enabled=false</c>) satış senkronu ayarlı fabrika.</summary>
    private sealed class ScopeOffApiFactory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            ["CustomerPersonScope:Enabled"] = "false",
        };
    }

    /// <summary>Banka anahtarı olmayan sunucu: banka modülü kapalı açılır (<see cref="BankHasher"/> çözülmez).</summary>
    private sealed class KeylessApiFactory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["OrderDeck:Bank:HashKey"] = "",
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };
    }
}

/// <summary>
/// Koşucu testlerinin tohumları (InMemory ve SQL Server; <see cref="PaymentShipmentStepRunnerRelationalTests"/> da kullanır): ödeme,
/// adım, istek kaydı, tahsis, dosya, kart kararı olayı, aynı ödemenin kardeş adımları ve okuma yardımcıları. Lisans, yayın ve sipariş
/// <see cref="SalesCommandTestKit"/>'ten; her yazım kaydeder. Kimlikler üretilir (repo herkese açık).
/// </summary>
internal static class RunnerSeed
{
    /// <summary>Olayların <c>DetailsJson</c>'ı (karar servisinin biçimi).</summary>
    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Adımın donmuş satırı: sipariş, onay fiyatı, kayıt (boş: kart satırı), <c>Excluded</c> ve bağ alanları.</summary>
    public sealed record Row(
        Guid OrderId, decimal PriceAtApproval, Guid? RecordId = null, bool Excluded = false, Guid? BoundShipmentId = null,
        DateTimeOffset? BoundSetAt = null);

    /// <summary>Aynı ödemenin kardeş adımları (<see cref="SiblingsAsync"/>): kişinin iki asıl kaydı ("N"), yayın, kira kaydı, IG ve TT
    /// siparişleri (IG'nin iptal edilenleri başta), adımların ödemesi ve iki adım.</summary>
    public sealed record Siblings(
        string Ig, string Tt, Guid Session, Guid Record, Guid Payment, IReadOnlyList<Order> IgOrders, IReadOnlyList<Order> TtOrders,
        Guid IgStep, Guid TtStep);

    /// <summary><c>ShipmentBound</c> olayının ayrıntısı: dosya, bağlanan, devir bekleyen ve düşen sayıları (düşme nedeninin küçük harf
    /// kodu → sayı).</summary>
    public sealed record BoundDetails(Guid? ShipmentId, int Bound, int Live, IReadOnlyDictionary<string, int> Dropped);

    /// <summary>GUID'li müşteri Id'si, "N" biçimi (masaüstünün gönderdiği küçük harf).</summary>
    public static string NewCustomer() => Guid.NewGuid().ToString("N");

    /// <summary>Müşteri projeksiyonu (grup üyesi; kişisel alanlar üretilir); anahtarı "N" hex.</summary>
    public static async Task<string> MemberAsync(Kit kit, string? group, string? phone = null, bool purged = false)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await kit.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = kit.LicenseId, Platform = "instagram", Username = $"p{Guid.NewGuid():N}", GroupId = group,
                Phone = phone, UpdatedAt = now, PurgedAt = purged ? now.AddMinutes(-30) : null,
            });
            return Task.CompletedTask;
        });
        return id.ToString("N");
    }

    /// <summary>Basılmış sipariş (kitin varsayılanlarıyla; kaynağı yayının sahibi PC-A), verilen müşteri ve fiyatla.</summary>
    public static Task<Order> OrderAsync(Kit kit, Guid? session, string customer, decimal price, Action<Order>? shape = null) =>
        kit.SeedOrderAsync(session, o =>
        {
            o.CustomerId = customer;
            o.Price = price;
            shape?.Invoke(o);
        });

    /// <summary>Onaylanmış ödeme (dekont biçiminde; kaynağı koşucu için önemsiz).</summary>
    public static async Task<Guid> PaymentAsync(Kit kit, decimal amount)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        await kit.WithDbAsync(db =>
        {
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = kit.LicenseId, Amount = amount, PaidAt = at, ReferansNo = $"r-{Guid.NewGuid():N}",
                Status = PaymentStatus.Approved, ApprovedAt = at, CreatedAt = at, UpdatedAt = at,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    /// <summary>Nedensiz <c>Waiting</c> adım (doğuşu iki saat önce, sıradaki deneme o an), satırlarıyla.</summary>
    public static async Task<Guid> StepAsync(
        Kit kit, Guid payment, string customer, IEnumerable<Row> rows, Action<PaymentShipmentStep>? shape = null)
    {
        var created = DateTimeOffset.UtcNow.AddHours(-2);
        var step = new PaymentShipmentStep
        {
            Id = Guid.NewGuid(), PaymentId = payment, LicenseId = kit.LicenseId, CustomerKey = customer,
            State = PaymentShipmentStepState.Waiting, NextAttemptAt = created, CreatedAt = created, StateChangedAt = created,
        };
        foreach (var row in rows)
            step.Orders.Add(new PaymentShipmentStepOrder
            {
                StepId = step.Id, OrderId = row.OrderId, LicenseId = kit.LicenseId, RecordId = row.RecordId,
                PriceAtApproval = row.PriceAtApproval, Excluded = row.Excluded, BoundShipmentId = row.BoundShipmentId,
                BoundSetAt = row.BoundSetAt,
            });
        shape?.Invoke(step);
        await kit.WithDbAsync(db =>
        {
            db.PaymentShipmentSteps.Add(step);
            return Task.CompletedTask;
        });
        return step.Id;
    }

    /// <summary>Siparişleri bağlamış canlı (<c>Bound</c>) adım: siparişler yeni bir dosyaya bağlanır, satırlar aynı dosya ve damgayı
    /// taşır.</summary>
    public static async Task<Guid> BoundStepAsync(
        Kit kit, Guid payment, string customer, Guid record, IReadOnlyList<Order> orders, DateTimeOffset boundAt)
    {
        var file = await FileAsync(kit, customer, ShipmentStatus.Pending, boundAt);
        foreach (var order in orders) await BindAsync(kit, order.Id, file, boundAt);
        return await StepAsync(kit, payment, customer,
            orders.Select(o => new Row(o.Id, o.Price, record, BoundShipmentId: file, BoundSetAt: boundAt)),
            s => s.State = PaymentShipmentStepState.Bound);
    }

    /// <summary>
    /// Siparişleri başka bir ödemenin adımı bağlamış (<see cref="BoundStepAsync"/>: yeni açık dosya, onay fiyatı siparişin bugünkü
    /// fiyatı, satırların kaydı üretilir, bağ iki saat önce); <paramref name="revert"/> ise o ödemenin onayı geri alınmış (üretimin
    /// <see cref="PaymentShipmentSteps.Revert"/>'iyle <c>Reverting</c>, koşucusu henüz koşmadı). S3d kontrolcü kararı 11'in devir bekleyen
    /// bağı. Adım ve dosya.
    /// </summary>
    public static async Task<(Guid Step, Guid File)> OtherPaymentBondAsync(Kit kit, string customer, IReadOnlyList<Order> orders,
        bool revert)
    {
        var stepId = await BoundStepAsync(kit, await PaymentAsync(kit, orders.Sum(o => o.Price)), customer, Guid.NewGuid(), orders,
            DateTimeOffset.UtcNow.AddHours(-2));
        if (revert) await RevertStepAsync(kit, stepId);
        return (stepId, (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value);
    }

    /// <summary>Adımın onayı geri alınır (üretimin <see cref="PaymentShipmentSteps.Revert"/>'i: <c>Reverting</c>, sıradaki deneme ve hâl
    /// anı şimdi, jeton + 1; kaydeder).</summary>
    public static Task RevertStepAsync(Kit kit, Guid stepId) =>
        kit.WithDbAsync(async db =>
            PaymentShipmentSteps.Revert([await db.PaymentShipmentSteps.SingleAsync(s => s.Id == stepId)], DateTimeOffset.UtcNow));

    /// <summary>Adımsız bağ ("Elle gir" ya da mod Off'taki yerel yol).</summary>
    public static Task BindAsync(Kit kit, Guid order, Guid shipment, DateTimeOffset at) =>
        kit.WithDbAsync(async db =>
        {
            var row = await db.Orders.SingleAsync(o => o.Id == order);
            row.ShipmentId = shipment;
            row.ShipmentSetAt = at;
        });

    /// <summary>Müşterinin dosyası (türetilmiş, tutarsız; bağlı siparişleri ayrıca yazılır).</summary>
    public static async Task<Guid> FileAsync(
        Kit kit, string customer, ShipmentStatus status, DateTimeOffset createdAt, DateTimeOffset? heldAt = null)
    {
        var id = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            db.Shipments.Add(new Shipment
            {
                Id = id, LicenseId = kit.LicenseId, CustomerId = customer, Status = status, CreatedAt = createdAt,
                UpdatedAt = createdAt, HeldAt = heldAt, ShippedAt = status == ShipmentStatus.Shipped ? createdAt : null,
                AmountDerivedAt = createdAt, OriginReplicaId = kit.OwnerReplicaId, Version = 1,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    /// <summary>Türetilmiş açık dosya ve ona bağlı siparişler (verilen fiyatlarla; tutar onların toplamı).</summary>
    public static async Task<Guid> FileWithOrdersAsync(Kit kit, Guid session, string customer, params decimal[] prices)
    {
        var file = await FileAsync(kit, customer, ShipmentStatus.Pending, Kit.StartedAt.AddHours(3));
        foreach (var price in prices)
            await OrderAsync(kit, session, customer, price, o =>
            {
                o.ShipmentId = file;
                o.ShipmentSetAt = Kit.StartedAt.AddHours(3);
            });
        await kit.WithDbAsync(async db => (await db.Shipments.SingleAsync(s => s.Id == file)).CumulativeAmount = prices.Sum());
        return file;
    }

    /// <summary>Kira kaydı (<c>session:</c>, <c>Delivered</c>, sürüm 1): istekteki fiyatlar siparişlerin bugünkü fiyatları, ürün
    /// toplamı onların toplamı, <paramref name="fee"/> istenen kargo (TBB = PT + ücret, net = TBB); istekteki ayar 500/80. Üye
    /// müşterinin kendisi. Kişi anahtarı <c>c:</c> müşteri; <paramref name="groupId"/> verilirse üretimdeki gibi <c>g:</c>
    /// grup.</summary>
    public static async Task<Guid> RequestAsync(
        Kit kit, string customer, Guid session, IReadOnlyList<Order> orders, decimal fee, DateTimeOffset at,
        string? groupId = null)
    {
        var id = Guid.NewGuid();
        var personKey = PaymentPersonKey.ForCanonical(Guid.ParseExact(customer, "N"), groupId);
        var scope = $"{PaymentRequestRules.SessionScopePrefix}{session:N}";
        var productTotal = orders.Sum(o => o.Price);
        await kit.WithDbAsync(db =>
        {
            db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = id, LicenseId = kit.LicenseId, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = customer, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
                State = PaymentRequestState.Delivered, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1,
                ProductTotal = productTotal, TotalBeforeBalance = productTotal + fee, NetAmount = productTotal + fee,
                AppliedAmount = 0m, FullyFromBalance = false, ShippingThresholdAtRequest = 500m, ShippingFeeAtRequest = 80m,
                RecipientPaysAtRequest = false, LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration,
                FinishedAt = at.AddMinutes(1),
                Members = [new PaymentRequestMember { LicenseId = kit.LicenseId, WpfCustomerId = customer, ScopeKey = scope }],
                RecordOrders = orders
                    .Select(o => new PaymentRequestRecordOrder { LicenseId = kit.LicenseId, OrderId = o.Id, PriceAtRequest = o.Price })
                    .ToList(),
            });
            return Task.CompletedTask;
        });
        return id;
    }

    /// <summary>Ödemenin kayda tahsisi (<c>Payment</c>); geri alma anı verilirse geri alınmış.</summary>
    public static Task AllocateAsync(
        Kit kit, Guid payment, Guid record, decimal amount, DateTimeOffset at, DateTimeOffset? reversedAt = null) =>
        kit.WithDbAsync(db =>
        {
            db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, PaymentId = payment, ExpectationId = record,
                Kind = PaymentAllocationKind.Payment, Amount = amount, CreatedAt = at, ReversedAt = reversedAt,
            });
            return Task.CompletedTask;
        });

    /// <summary>Adımın kart kararı olayı (<c>ShipmentDecided</c>), verilen anla: koşucunun "onaydan sonra" sınırı.</summary>
    public static Task CardDecisionAsync(Kit kit, Guid stepId, Guid payment, DateTimeOffset at) =>
        kit.WithDbAsync(db =>
        {
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, CreatedAt = at, PaymentId = payment, StepId = stepId,
                ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Wpf,
                Action = BankDecisionActions.ShipmentDecided, RequestId = Guid.NewGuid(), RuleVersion = BankAutoApproveRule.Version,
            });
            return Task.CompletedTask;
        });

    /// <summary>Kart kararının olayı (<c>ShipmentDecided</c>; <c>decide</c> Görev 11'de gelir), verilen anla: yanıtlanan neden
    /// <c>ReasonCode</c>'da (enum adı), karar kebab, etki boş (saklanan karar dosyaya uygulanmadı).</summary>
    public static Task DecidedAsync(Kit kit, Guid stepId, Guid payment, PaymentShipmentStepReason answered,
        PaymentShipmentStepDecision decision, DateTimeOffset at) =>
        kit.WithDbAsync(db =>
        {
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, CreatedAt = at, PaymentId = payment, StepId = stepId,
                ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Wpf, Action = BankDecisionActions.ShipmentDecided,
                RequestId = Guid.NewGuid(), RuleVersion = BankAutoApproveRule.Version, ReasonCode = answered.ToString(),
                DetailsJson = JsonSerializer.Serialize(new
                {
                    decision = PaymentShipmentStepRules.Wire(decision),
                    effects = Array.Empty<object>(),
                    recipientPaysFlagBefore = decision == PaymentShipmentStepDecision.RecipientPays ? (bool?)false : null,
                }, DetailsJsonOptions),
            });
            return Task.CompletedTask;
        });

    /// <summary>
    /// Aynı ödemenin kardeş adımları (kontrolcü kararı 6; Örnek 1 ve 2'nin iskeleti). Aynı kişinin iki asıl kaydı (aynı grup: IG ve TT,
    /// projeksiyonlarıyla), canlı yayında <paramref name="igOrders"/> IG ve iki TT siparişi (her biri 100) ve hepsini isteyen kira kaydı
    /// (beş saat önce; <see cref="RequestAsync"/>: istekteki ayar 500/80, istenen kargo <paramref name="fee"/>, üye IG). İlk
    /// <paramref name="cancelledIg"/> IG siparişi onaydan önce iptal edildi (damgalı; adıma girmez). TT siparişleri onaydan önce 80'e
    /// indi; adımların ödemesi (<paramref name="paid"/>) kayda tahsis edildi ve ödemenin iki adımı doğdu (müşteri satırı başına: IG
    /// onay fiyatı 100, TT 80; <paramref name="shape"/> ikisine de uygulanır); TT siparişleri yeniden 100 oldu; ikinci ödeme
    /// (<paramref name="more"/>, adımsız; 0 ise yok) tahsis edildi. Yayın canlı kalır: devri çağıranındır.
    /// </summary>
    public static async Task<Siblings> SiblingsAsync(Kit kit, decimal fee, int igOrders, int cancelledIg, decimal paid, decimal more,
        Action<PaymentShipmentStep>? shape = null)
    {
        var now = DateTimeOffset.UtcNow;
        var group = $"G-{Guid.NewGuid():N}";
        var (ig, tt) = (Guid.NewGuid(), Guid.NewGuid());
        await kit.WithDbAsync(db =>
        {
            foreach (var (id, platform) in new[] { (ig, "instagram"), (tt, "tiktok") })
                db.WpfCustomerProjections.Add(new WpfCustomerProjection
                {
                    Id = id, LicenseId = kit.LicenseId, Platform = platform, Username = $"p-{Guid.NewGuid():N}", GroupId = group,
                    UpdatedAt = now,
                });
            return Task.CompletedTask;
        });
        var (igHex, ttHex) = (ig.ToString("N"), tt.ToString("N"));
        var session = await kit.SeedSessionAsync(Kit.Phase.Live);
        var igList = new List<Order>();
        for (var i = 0; i < igOrders; i++) igList.Add(await OrderAsync(kit, session, igHex, 100m));
        var ttList = new List<Order> { await OrderAsync(kit, session, ttHex, 100m), await OrderAsync(kit, session, ttHex, 100m) };
        var record = await RequestAsync(kit, igHex, session, [.. igList, .. ttList], fee, now.AddHours(-5));
        foreach (var order in igList.Take(cancelledIg)) await CancelAsync(kit, order.Id, now.AddHours(-4), stamped: true);
        foreach (var order in ttList) await SetPriceAsync(kit, order.Id, 80m);
        var payment = await PaymentAsync(kit, paid);
        await AllocateAsync(kit, payment, record, paid, now.AddHours(-3));
        var igStep = await StepAsync(kit, payment, igHex, igList.Skip(cancelledIg).Select(o => new Row(o.Id, 100m, record)), shape);
        var ttStep = await StepAsync(kit, payment, ttHex, ttList.Select(o => new Row(o.Id, 80m, record)), shape);
        foreach (var order in ttList) await SetPriceAsync(kit, order.Id, 100m);
        if (more > 0m) await AllocateAsync(kit, await PaymentAsync(kit, more), record, more, now.AddHours(-2));
        return new Siblings(igHex, ttHex, session, record, payment, igList, ttList, igStep, ttStep);
    }

    /// <summary><see cref="SiblingsAsync"/>; iki karta oturum canlıyken "Alıcı öder" saklandı (<c>Waiting</c>/<c>SessionLive</c>, kart
    /// kararının olayı bir saat önce, yanıtlanan neden <c>Shortage</c>), sonra yayın devredildi.</summary>
    public static async Task<Siblings> StoredSiblingsAsync(Kit kit, decimal fee, int igOrders, int cancelledIg, decimal paid,
        decimal more)
    {
        var siblings = await SiblingsAsync(kit, fee, igOrders, cancelledIg, paid, more, s =>
        {
            s.Reason = PaymentShipmentStepReason.SessionLive;
            s.Decision = PaymentShipmentStepDecision.RecipientPays;
        });
        foreach (var step in new[] { siblings.IgStep, siblings.TtStep })
            await DecidedAsync(kit, step, siblings.Payment, PaymentShipmentStepReason.Shortage, PaymentShipmentStepDecision.RecipientPays,
                DateTimeOffset.UtcNow.AddHours(-1));
        await ReleaseAsync(kit, siblings.Session);
        return siblings;
    }

    /// <summary>Kardeş adımların son hâli (kontrolcü kararı 6'nın testleri): ikisi de <c>Bound</c>, neden boş, karar
    /// <paramref name="decision"/> (uygulandıysa adım başına bir <c>ShipmentDecisionApplied</c>, düştüyse hiç); adımın bağlarının dosyası
    /// tek ve durumu <paramref name="status"/>.</summary>
    public static async Task SiblingsSettledAsync(Kit kit, Siblings s, PaymentShipmentStepDecision? decision, ShipmentStatus status,
        string because)
    {
        foreach (var stepId in new[] { s.IgStep, s.TtStep })
        {
            var step = await LoadStepAsync(kit, stepId);
            (step.State, step.Reason, step.Decision).Should().Be(
                (PaymentShipmentStepState.Bound, (PaymentShipmentStepReason?)null, decision), because);
            var file = step.Orders.Select(o => o.BoundShipmentId).Distinct().Should().ContainSingle(because).Subject;
            file.Should().NotBeNull(because);
            (await kit.ShipmentAsync(file!.Value)).Status.Should().Be(status, because);
            (await EventsAsync(kit, stepId)).Count(e => e.Action == BankDecisionActions.ShipmentDecisionApplied)
                .Should().Be(decision is null ? 0 : 1, because);
        }
    }

    /// <summary>Adım karar bekler (bağlanmamış; sıradaki deneme boş).</summary>
    public static void Ask(PaymentShipmentStep step, PaymentShipmentStepReason reason)
    {
        step.State = PaymentShipmentStepState.NeedsDecision;
        step.Reason = reason;
        step.NextAttemptAt = null;
    }

    /// <summary>Karar bekleyen adımı bağlıyken sorulmuş biçime getirir (kaydeder; geri almayla yeniden sorulan
    /// <c>BoundNeedsDecision(Shortage)</c>): donmuş siparişler yeni, türetilmiş <c>Pending</c> bir dosyaya adımın bağıyla bağlanır
    /// (tutar siparişlerin toplamı); jeton değişmez.</summary>
    public static async Task BindWhileAskingAsync(Kit kit, Guid stepId)
    {
        var step = await LoadStepAsync(kit, stepId);
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        var file = await FileAsync(kit, step.CustomerKey, ShipmentStatus.Pending, at);
        foreach (var row in step.Orders) await BindAsync(kit, row.OrderId, file, at);
        await kit.WithDbAsync(async db =>
        {
            var tracked = await db.PaymentShipmentSteps.Include(s => s.Orders).SingleAsync(s => s.Id == stepId);
            foreach (var row in tracked.Orders)
            {
                row.BoundShipmentId = file;
                row.BoundSetAt = at;
            }
            tracked.State = PaymentShipmentStepState.BoundNeedsDecision;
            (await db.Shipments.SingleAsync(s => s.Id == file)).CumulativeAmount = tracked.Orders.Sum(o => o.PriceAtApproval);
        });
    }

    public static Task SetPriceAsync(Kit kit, Guid order, decimal price) =>
        kit.WithDbAsync(async db => (await db.Orders.SingleAsync(o => o.Id == order)).Price = price);

    /// <summary>İptal; damgasız iptal (<paramref name="stamped"/> false) mod Off'un ya da eski istemcinin yazımıdır.</summary>
    public static Task CancelAsync(Kit kit, Guid order, DateTimeOffset at, bool stamped) =>
        kit.WithDbAsync(async db =>
        {
            var row = await db.Orders.SingleAsync(o => o.Id == order);
            row.CancelledAt = at;
            row.CancelReason = "customer";
            row.CancelSetAt = stamped ? at : null;
        });

    /// <summary>Yayının bitişi ve devri (sunucu saatiyle).</summary>
    public static Task ReleaseAsync(Kit kit, Guid session) =>
        kit.WithDbAsync(async db =>
        {
            var row = await db.StreamSessions.SingleAsync(s => s.Id == session);
            var at = DateTimeOffset.UtcNow;
            row.EndedAt = at;
            row.ReleasedAt = at;
        });

    public static Task SetModeAsync(Kit kit, SalesSyncMode mode) =>
        kit.WithDbAsync(async db =>
        {
            var license = await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId);
            license.SalesSyncMode = mode;
            license.SalesSyncModeChangedAt = DateTimeOffset.UtcNow;
        });

    public static Task SetAttemptsAsync(Kit kit, Guid stepId, int attempts) =>
        kit.WithDbAsync(async db => (await db.PaymentShipmentSteps.SingleAsync(s => s.Id == stepId)).Attempts = attempts);

    /// <summary>Adımın hâli (yalnız <c>State</c>; bağ alanları ve satırlar olduğu gibi).</summary>
    public static Task SetStateAsync(Kit kit, Guid stepId, PaymentShipmentStepState state) =>
        kit.WithDbAsync(async db => (await db.PaymentShipmentSteps.SingleAsync(s => s.Id == stepId)).State = state);

    /// <summary>Dosyanın durumu (masaüstünün kararı; komut damgası ve sürüm olduğu gibi).</summary>
    public static Task SetFileStatusAsync(Kit kit, Guid shipment, ShipmentStatus status) =>
        kit.WithDbAsync(async db => (await db.Shipments.SingleAsync(s => s.Id == shipment)).Status = status);

    /// <summary>
    /// Onaydan önce fiyatı düşüp ödenen, onaydan sonra kardeşi iptal edilen ve fiyatı geri dönen küme (Karar 21 b'nin kalanı): istek
    /// X 100 + Y 100 + Z 50 + 80; X onaydan önce 20'ye indi, etkin 250 ödendi (adımın satırında X'in onay fiyatı 20, doğuşu iki saat
    /// önce); bir saat önce Z iptal edildi (damgalı), X 100'e döndü. Bağsız kalan +30, X bağlanınca −50.
    /// </summary>
    /// <returns>Müşteri, kayıt, nedensiz <c>Waiting</c> adım ve fiyatı dönen X.</returns>
    public static async Task<(string Customer, Guid Record, Guid Step, Guid Repriced)> RepricedThenCancelledAsync(Kit kit)
    {
        var customer = NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var now = DateTimeOffset.UtcNow;
        var repriced = await OrderAsync(kit, session, customer, 100m);
        var kept = await OrderAsync(kit, session, customer, 100m);
        var cancelled = await OrderAsync(kit, session, customer, 50m);
        var record = await RequestAsync(kit, customer, session, [repriced, kept, cancelled], fee: 80m, now.AddHours(-5));
        await SetPriceAsync(kit, repriced.Id, 20m);
        var payment = await PaymentAsync(kit, 250m);
        await AllocateAsync(kit, payment, record, 250m, now.AddHours(-3));
        var stepId = await StepAsync(kit, payment, customer,
            [new(repriced.Id, 20m, record), new(kept.Id, 100m, record), new(cancelled.Id, 50m, record)],
            s => s.CreatedAt = s.StateChangedAt = now.AddHours(-2));
        await CancelAsync(kit, cancelled.Id, now.AddHours(-1), stamped: true);
        await SetPriceAsync(kit, repriced.Id, 100m);
        return (customer, record, stepId, repriced.Id);
    }

    /// <summary>
    /// Onayın geri alınmasının yeniden sorması, izleyiciden doğrudan, karar servisinin sırasıyla
    /// (<c>BankPaymentDecisionService.RevertPaymentAsync</c>; S3d kontrolcü kararı 11), fabrikanın yeni bir kapsamında: ödemenin açık adımları
    /// önce okunur, geri alınmamış tahsisleri izlenerek <c>ReversedAt</c> alır (kaydedilmeden: okuyucu "önce"yi görür), açık adımlar geri
    /// alınacak adımlar olarak verilir, yeniden sormadan sonra <c>Reverting</c> yazılır; tek kayıt.
    /// </summary>
    public static async Task ReaskRevertedAsync(ApiFactory factory, Kit kit, Guid payment)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var steps = await db.PaymentShipmentSteps
            .Where(s => s.LicenseId == kit.LicenseId && s.PaymentId == payment
                        && s.State != PaymentShipmentStepState.Reverting && s.State != PaymentShipmentStepState.Closed)
            .ToListAsync();
        var reversed = await db.PaymentExpectationAllocations
            .Where(a => a.LicenseId == kit.LicenseId && a.PaymentId == payment && a.ReversedAt == null)
            .ToListAsync();
        foreach (var allocation in reversed) allocation.ReversedAt = now;
        await scope.ServiceProvider.GetRequiredService<ShortageTracker>().ReaskOnReversalAsync(kit.LicenseId, reversed, payment,
            steps.Select(s => s.Id).ToList(), now, CancellationToken.None);
        PaymentShipmentSteps.Revert(steps, now);
        await db.SaveChangesAsync();
    }

    /// <summary>Kaydın biriminin kalanı, okuyucudan (tahsis görüntüsü), fabrikanın yeni bir kapsamında.</summary>
    public static async Task<decimal?> RemainingAsync(ApiFactory factory, Kit kit, string customer, Guid record)
    {
        using var scope = factory.Services.CreateScope();
        var read = await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>().ReadAsync(
            kit.LicenseId, Guid.ParseExact(customer, "N"), 0m, DateTimeOffset.UtcNow, CancellationToken.None);
        return read.Allocation.Single(r => r.RecordId == record).Remaining;
    }

    /// <summary>Lisansın bugünkü kargo ayarı (satır yoksa sürüm 1).</summary>
    public static Task ShippingAsync(Kit kit, decimal threshold, decimal fee) =>
        kit.WithDbAsync(async db =>
        {
            var current = await LicenseShippingSettingsStore.ReadAsync(db, kit.LicenseId, CancellationToken.None);
            (await LicenseShippingSettingsStore.WriteAsync(db, kit.LicenseId, current.Version, threshold, fee,
                    LicenseShippingSettings.UpdatedByCli, DateTimeOffset.UtcNow, CancellationToken.None))
                .Should().BeOfType<LicenseShippingSettingsStore.Written>("ön koşul: kargo ayarı yazıldı");
        });

    /// <summary>Kopya satırı; <paramref name="previous"/> geri yüklemenin önceki halkası.</summary>
    public static Task ReplicaAsync(Kit kit, Guid replica, Guid? previous, DateTimeOffset lastSeenAt) =>
        kit.WithDbAsync(db =>
        {
            db.WpfReplicas.Add(new WpfReplica
            {
                LicenseId = kit.LicenseId, ReplicaId = replica, PreviousReplicaId = previous, Protocol = 2, FeatureLevel = 3,
                FirstSeenAt = lastSeenAt.AddDays(-3), LastSeenAt = lastSeenAt,
            });
            return Task.CompletedTask;
        });

    /// <summary><c>ShipmentStatusChanged</c> kuralı ve müşterinin WhatsApp sohbeti (telefon projeksiyonda): müşterinin "N" Id'si
    /// ve sohbet.</summary>
    public static async Task<(string Customer, Guid Conversation)> LabelRuleAsync(Kit kit)
    {
        var customer = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            var now = DateTimeOffset.UtcNow;
            var phone = TestPhone.NewE164();
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = customer, LicenseId = kit.LicenseId, Platform = "youtube", Username = $"u-{Guid.NewGuid():N}", Phone = phone,
                UpdatedAt = now,
            });
            db.WaConversations.Add(new WaConversation
            {
                Id = conversation, LicenseId = kit.LicenseId, CustomerPhone = phone[1..], PhoneNumberId = "PNID_1", Status = "open",
                CreatedAt = now,
            });
            var label = new WaLabel { Id = Guid.NewGuid(), LicenseId = kit.LicenseId, Name = "Kargo", Color = "#eab308", CreatedAt = now };
            db.WaLabels.Add(label);
            db.WaLabelRules.Add(new WaLabelRule
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, EventKey = WaLabelEvent.ShipmentStatusChanged, WaLabelId = label.Id,
                CreatedAt = now,
            });
            return Task.CompletedTask;
        });
        return (customer.ToString("N"), conversation);
    }

    /// <summary>Adım, satırlarıyla, izlemesiz.</summary>
    public static Task<PaymentShipmentStep> LoadStepAsync(Kit kit, Guid stepId) =>
        kit.ReadDbAsync(db => db.PaymentShipmentSteps.AsNoTracking().Include(s => s.Orders).SingleAsync(s => s.Id == stepId));

    /// <summary>Adımın olayları, yazılış sırasıyla.</summary>
    public static Task<List<BankDecisionEvent>> EventsAsync(Kit kit, Guid stepId) =>
        kit.ReadDbAsync(db => db.BankDecisionEvents.AsNoTracking().Where(e => e.StepId == stepId).OrderBy(e => e.CreatedAt)
            .ToListAsync());

    /// <summary><c>ShipmentBound</c> olayının ayrıntısı; anahtarlar telin sırasıyla sabit.</summary>
    public static BoundDetails BoundOf(BankDecisionEvent e)
    {
        e.Action.Should().Be(BankDecisionActions.ShipmentBound);
        using var document = JsonDocument.Parse(e.DetailsJson!);
        var root = document.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal("shipmentId", "bound", "live", "dropped");
        var shipment = root.GetProperty("shipmentId");
        return new BoundDetails(
            shipment.ValueKind == JsonValueKind.Null ? null : shipment.GetGuid(),
            root.GetProperty("bound").GetInt32(),
            root.GetProperty("live").GetInt32(),
            root.GetProperty("dropped").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32()));
    }
}
