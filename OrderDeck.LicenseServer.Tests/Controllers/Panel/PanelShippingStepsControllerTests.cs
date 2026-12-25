using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Kargo adımı listesi ve sipariş seçme kartının aday ucu (<c>GET /api/panel/bank-transfers/shipping-steps?state=pending</c>,
/// <c>GET …/shipping-steps/{stepId}/candidates</c>; banka havalesi spec'i 2026-10-10 §6, §2.7, §4.6.2 "Sipariş seçimi", §4.6.3; S3d
/// planı Görev 10, Karar 10, 22, 24), InMemory. Liste bekleyen adımlardır (sayaçla tek ifade), üç hâlde de açıktır, yalnız
/// <c>payments</c> ister; aday ve karar yalnız sahibindir (Y08); öğe müşterinin kullanıcı adını taşır (silinmişte boş), ad ve
/// mesaj metni hiçbir uçta dönmez. Aday ucu yalnız seçimli nedenli <c>NeedsDecision</c> adımda açıktır: kişinin bütün asıl kayıtlarının (ve kopyalarının) bağsız, iptalsiz, yedek olmayan,
/// kaynağı ve yayını bilinen siparişleri, bütün yayınlardan; devredilmemiş yayının siparişi <c>live</c>, kayıtların işaretleri
/// (<c>inRequest</c>, <c>unallocatedRequest</c>, <c>paidRequest</c>) ve <c>blocked</c> kişinin kayıtlarından ve ödemenin öbür
/// adımlarından. Kararın ucu (<c>POST …/shipping-steps/{stepId}/decide</c>; Görev 11) burada yalnız teliyle, olayın aktörüyle, gövde
/// 400'leriyle, 409 metinleriyle ve yetkisiyle; kuralları <see cref="ShippingStepDecideTests"/>'te. "Evet" karar servisinden (uç
/// olmadan), adım ve tahsis gereken yerde doğrudan tohumlanır (<see cref="RunnerSeed"/>); lisansın bugünkü kargo ayarı eşik 1000, ücret
/// 80. SQL Server çevirisi ve kararın eşzamanlı idempotensi <see cref="PanelShippingStepsRelationalTests"/>'te. Tohumlar üretilir
/// (kimlik, kullanıcı adı, ad).
/// </summary>
public sealed class PanelShippingStepsControllerTests : IClassFixture<BankTransfersApiFactory>
{
    private const string Route = "/api/panel/bank-transfers/shipping-steps";
    private const string BankLicenseHeader = "X-OrderDeck-Bank-License";
    private const string PendingUrl = Route + "?state=pending";
    private const string Instagram = "instagram";
    private const string Tiktok = "tiktok";

    private static readonly BankActor OwnerAtPanel = new(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel);

    private static readonly string[] CardDecisions = ["normal", "hold", "recipient-pays"];

    private readonly BankTransfersApiFactory _factory;

    public PanelShippingStepsControllerTests(BankTransfersApiFactory factory) => _factory = factory;

    [Theory]
    [InlineData("application/json", HttpStatusCode.BadRequest)]
    [InlineData("text/plain", HttpStatusCode.UnsupportedMediaType)]
    public async Task Kargo_Wpf_kapsami_model_baglamasindan_once(string contentType, HttpStatusCode bindingStatus)
    {
        var kit = await BankKitAsync();
        var url = $"{Route}/{Guid.NewGuid()}/decide";
        foreach (var (header, expected) in new (Guid?, HttpStatusCode)[]
                 { (null, bindingStatus), (kit.LicenseId, bindingStatus), (Guid.NewGuid(), HttpStatusCode.NotFound) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent("{", Encoding.UTF8, contentType),
            };
            if (header is { } id) request.Headers.Add(BankLicenseHeader, id.ToString());

            using var response = await kit.Client.SendAsync(request);
            response.StatusCode.Should().Be(expected);
        }
    }

    [Fact]
    public async Task Kargo_Wpf_basligi_uyusmazsa_aday_ve_karar_404_yazim_yok()
    {
        var kit = await BankKitAsync();
        var stranger = await BankKitAsync();
        var customer = await CustomerAsync(kit, NewUsername());
        var candidate = await StepAsync(kit, customer, PaymentShipmentStepState.NeedsDecision,
            PaymentShipmentStepReason.OrderSetUnknown, DateTimeOffset.UtcNow.AddHours(-1));
        var (step, file, payment) = await DecideStepAsync(kit, customer);
        var candidateUrl = $"{Route}/{candidate}/candidates";
        kit.Client.DefaultRequestHeaders.Add(BankLicenseHeader, kit.LicenseId.ToString());
        (await kit.Client.GetAsync(candidateUrl)).StatusCode.Should().Be(HttpStatusCode.OK);
        kit.Client.DefaultRequestHeaders.Remove(BankLicenseHeader);
        kit.Client.DefaultRequestHeaders.Add(BankLicenseHeader, stranger.LicenseId.ToString());

        (await kit.Client.GetAsync(candidateUrl)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await kit.Client.GetAsync(PendingUrl)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await PostDecideAsync(kit.Client, step,
            new { decision = "hold", stepVersion = 0, shipmentVersion = 1, requestId = Guid.NewGuid() }, Kit.WpfUserAgent))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        var unchanged = await kit.ReadDbAsync(db => db.PaymentShipmentSteps.SingleAsync(s => s.Id == step));
        (unchanged.State, unchanged.Version, unchanged.Decision).Should().Be((PaymentShipmentStepState.BoundNeedsDecision, 0, null));
        var shipment = await kit.ShipmentAsync(file);
        (shipment.Status, shipment.Version).Should().Be((ShipmentStatus.Pending, 1));
        (await kit.ReadDbAsync(db => db.Orders.CountAsync(o => o.ShipmentId == file))).Should().Be(2);
        (await kit.ReadDbAsync(db => db.Payments.CountAsync(p => p.Id == payment))).Should().Be(1);
        (await kit.ReadDbAsync(db => db.BankDecisionEvents.AnyAsync(e => e.LicenseId == kit.LicenseId))).Should().BeFalse();
    }

    /// <summary>
    /// Liste (§6, §4.6.3, Karar 22): bekleyen adımlar (<c>NeedsDecision</c>, <c>BoundNeedsDecision</c>; <c>Waiting</c>/
    /// <c>Reverting</c> + <c>ModeOff</c>/<c>RetryExhausted</c>), <c>StateChangedAt</c> sırasıyla; <c>SessionLive</c>, nedensiz
    /// <c>Waiting</c>, <c>Bound</c>, <c>Closed</c> ve nedensiz <c>Reverting</c> yok, başka kiracının adımı yok. Öğe sayısı sayacın
    /// <c>shippingPending</c>'ine eşit (tek ifade). Müşteri Onaylananlar'ınki gibi: Id, kullanıcı adı, platform; silinmiş müşteride
    /// kullanıcı adı boş; ad (FullName) yanıtta hiç geçmez. Liste ve aday ucu üç hâlde de açık (§2.7: <c>enabled</c>, <c>stopped</c>,
    /// <c>off</c>); listede personel 200, <c>payments</c>'ı olmayan stok personeli 403 <c>section-forbidden</c>; aday ucu yalnız sahibe
    /// (Y08: personel de 403 <c>owner-only</c>). <c>state</c> yalnız <c>pending</c>, değilse ya da
    /// yoksa 400 <c>invalid-state</c>. Banka lisansı olmayan kiracıda liste boş, aday ucu 404.
    /// </summary>
    [Fact]
    public async Task Liste_bekleyen_tanimi_sayacla_ayni_uc_halde_acik_stok_personeli_403_kullanici_adi_var_ad_yok()
    {
        var kit = await BankKitAsync();
        var now = DateTimeOffset.UtcNow;
        var username = NewUsername();
        var fullName = $"Ad {NewLetters(8)} Soyad {NewLetters(8)}";
        var alive = await CustomerAsync(kit, username, fullName: fullName);
        var goneUsername = NewUsername();
        var gone = await CustomerAsync(kit, goneUsername);
        await kit.WithDbAsync(async db =>
            (await db.WpfCustomerProjections.SingleAsync(p => p.Id == gone)).MarkPurged(now.AddMinutes(-5)));

        var asking = await StepAsync(kit, alive, PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrdersChanged,
            now.AddHours(-4));
        var bound = await StepAsync(kit, alive, PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Shortage,
            now.AddHours(-3));
        var modeOff = await StepAsync(kit, gone, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.ModeOff, now.AddHours(-2));
        var exhausted = await StepAsync(kit, alive, PaymentShipmentStepState.Reverting, PaymentShipmentStepReason.RetryExhausted,
            now.AddHours(-1));
        foreach (var (state, reason) in new (PaymentShipmentStepState, PaymentShipmentStepReason?)[]
                 {
                     (PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.SessionLive),
                     (PaymentShipmentStepState.Waiting, null),
                     (PaymentShipmentStepState.Bound, null),
                     (PaymentShipmentStepState.Closed, PaymentShipmentStepReason.ModeOff),
                     (PaymentShipmentStepState.Reverting, null),
                 })
            await StepAsync(kit, alive, state, reason, now.AddMinutes(-30));
        var stranger = await BankKitAsync();
        await StepAsync(stranger, await CustomerAsync(stranger, NewUsername()), PaymentShipmentStepState.NeedsDecision,
            PaymentShipmentStepReason.OrdersChanged, now.AddHours(-5));
        var expected = new[] { asking, bound, modeOff, exhausted };

        var resp = await kit.Client.GetAsync(PendingUrl);
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var list = JsonSerializer.Deserialize<ShippingStepListDto>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        list.Items.Select(i => i.Id).Should().Equal(expected, "bekleyenler, StateChangedAt sırasıyla");
        (await CountAsync(kit.Client)).ShippingPending.Should().Be(list.Items.Count, "sayaçla aynı ifade");
        list.Items[0].Customer.Should().Be(new BankCustomerRef(Hex(alive), username, Instagram));
        list.Items[2].Customer.Should().Be(new BankCustomerRef(Hex(gone), null, Instagram), "silinmiş müşterinin kullanıcı adı yok");
        body.Should().NotContain(fullName, "ad hiçbir uçta dönmez").And.NotContain(goneUsername);

        var staff = await OperatorClientAsync(kit.Client, OperatorRoles.Staff);
        (await ListAsync(staff)).Items.Select(i => i.Id).Should().Equal(expected, "personel listeyi okur (§16-1)");
        var staffCandidates = await staff.GetAsync($"{Route}/{asking}/candidates");
        staffCandidates.StatusCode.Should().Be(HttpStatusCode.Forbidden, "aday yalnız sahibe (Y08)");
        (await TitleAsync(staffCandidates)).Should().Be("owner-only");
        var stock = await OperatorClientAsync(kit.Client, OperatorRoles.Stock);
        foreach (var (url, title) in new[] { (PendingUrl, "section-forbidden"), ($"{Route}/{asking}/candidates", "owner-only") })
        {
            var denied = await stock.GetAsync(url);
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden, url);
            (await TitleAsync(denied)).Should().Be(title, url);
        }

        (await kit.Client.GetAsync($"{Route}/{asking}/candidates")).StatusCode.Should().Be(HttpStatusCode.OK, "enabled");
        foreach (var hal in new[] { "stopped", "off" })
        {
            (await SetGateAsync(kit, hal)).Should().Be(hal == "stopped" ? BankQuestionState.Stopped : BankQuestionState.Off,
                "ön koşul");
            (await ListAsync(kit.Client)).Items.Select(i => i.Id).Should().Equal(expected, hal);
            (await kit.Client.GetAsync($"{Route}/{asking}/candidates")).StatusCode.Should().Be(HttpStatusCode.OK, hal);
        }

        foreach (var url in new[] { $"{Route}?state=waiting", Route, $"{Route}?state=" })
        {
            var invalid = await kit.Client.GetAsync(url);
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest, url);
            (await TitleAsync(invalid)).Should().Be("invalid-state", url);
        }
        (await ListAsync(kit.Client, "?state=PENDING")).Items.Should().HaveCount(expected.Length, "büyük-küçük harf önemsenmez");

        var (bankless, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        (await ListAsync(bankless)).Items.Should().BeEmpty("banka lisansı yok");
        (await bankless.GetAsync($"{Route}/{asking}/candidates")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Listenin müşterisi kanal kimliği yerine handle taşır (Onaylananlar'ın başvurusuyla tek kural,
    /// <c>BankTransferReader.CustomerRefsAsync</c>; ortak sözleşme 2026-12-19): YouTube kanal kimliğiyle kayıtlı müşteride
    /// <c>username</c> görünen addır ve kanal kimliği yanıtta geçmez; başka platformun müşterisi aynen; silinmiş kanal kimlikli
    /// müşteride tanıtıcı bugünkü gibi boş.
    /// </summary>
    [Fact]
    public async Task Liste_kanal_kimlikli_musteride_username_handle_tasir_kanal_kimligi_donmez()
    {
        const string youTube = "youtube";
        var kit = await BankKitAsync();
        var now = DateTimeOffset.UtcNow;
        var channelId = NewChannelId();
        var goneChannelId = NewChannelId();
        var handle = $"@{NewLetters(10)}";
        var channel = await CustomerAsync(kit, channelId, platform: youTube);
        var gone = await CustomerAsync(kit, goneChannelId, platform: youTube);
        await kit.WithDbAsync(async db =>
        {
            (await db.WpfCustomerProjections.SingleAsync(p => p.Id == channel)).DisplayName = handle;
            var purged = await db.WpfCustomerProjections.SingleAsync(p => p.Id == gone);
            purged.DisplayName = handle;
            purged.MarkPurged(now.AddMinutes(-5));
        });
        var username = NewUsername();
        var plain = await CustomerAsync(kit, username);
        await StepAsync(kit, channel, PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrdersChanged, now.AddHours(-3));
        await StepAsync(kit, plain, PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrdersChanged, now.AddHours(-2));
        await StepAsync(kit, gone, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.ModeOff, now.AddHours(-1));

        var resp = await kit.Client.GetAsync(PendingUrl);
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var list = JsonSerializer.Deserialize<ShippingStepListDto>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        list.Items.Select(i => i.Customer).Should().Equal(
            new BankCustomerRef(Hex(channel), handle, youTube),
            new BankCustomerRef(Hex(plain), username, Instagram),
            new BankCustomerRef(Hex(gone), null, youTube));
        body.Should().NotContain(channelId).And.NotContain(goneChannelId, "kanal kimliği tele çıkmaz");
    }

    /// <summary>
    /// Liste öğesinin kart girdileri (Karar 22; B-W1 çekmeceleri): <c>debt</c> seçimin okuma anındaki güncel borcu, ödemenin kendi
    /// tahsisi düşülmüş (5×100 + 80'e 500 ⇒ 80), seçimli nedende boş; aynı kapsamın daha yeni isteği onaydaki kaydı "en yeni"den
    /// düşürünce de 80 (birim okunuyor: <c>Shortage</c> izleyicisinin birim kuralı, Karar 19); <c>pool</c> koşucunun (d)'sindeki
    /// havuz (müşteri satırının açık dosyaları, adımın açık dosyası dahil); <c>live</c> devredilmemiş yayının siparişi;
    /// <c>selectable</c> seçimli neden; <c>allowedDecisions</c> nedenin kararları (eşikte <c>ship-now</c>, <c>hold</c>;
    /// <c>Waiting</c> adımda yok: <c>decide</c> 409); <c>shipment</c> adımın dosyası (Id, sürüm, durum, tutar; dosyasız adımda boş;
    /// birden çok dosyada koşucunun seçimi: açık olanların en yenisi, daha yeni kargolanmış dosya değil; açık yoksa en yenisi).
    /// Görev 9'un <c>BoundNeedsDecision(RecipientPays)</c> hâli doğumdaki <c>RecipientPays</c>'in kuralıyla (aynı kararlar ve borç).
    /// Karar teli Karar 13 ile: bağlı adımda uygulanmış karar (<c>hold</c>) olduğu gibi.
    /// </summary>
    [Fact]
    public async Task Liste_ogesi_borc_havuz_canli_secimli_gecerli_kararlar_ve_dosya_surumu()
    {
        var kit = await BankKitAsync();
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var live = await kit.SeedSessionAsync(Kit.Phase.Live);

        // Shortage: 5×100 + 80, 500 ⇒ debt 80; müşterinin açık 120'lik dosyası havuzdadır; adımın dosyası yok.
        var shortUsername = NewUsername();
        var shortCustomer = await CustomerAsync(kit, shortUsername);
        await RunnerSeed.FileWithOrdersAsync(kit, released, Hex(shortCustomer), 120m);
        var (shortOrders, shortRecord) = await SeedRequestAsync(kit, released, shortCustomer);
        var shortage = (await ConfirmAsync(kit, shortCustomer, 500m, shortRecord)).Steps.Should().ContainSingle().Subject;
        shortage.Reason.Should().Be(PaymentShipmentStepReason.Shortage, "ön koşul: 500 < 580");

        // Seçimli: istek seçilmeden ⇒ OrderSetUnknown, siparişsiz.
        var unknownCustomer = await CustomerAsync(kit, NewUsername());
        var unknown = (await ConfirmAsync(kit, unknownCustomer, 300m)).Steps.Should().ContainSingle().Subject;
        unknown.Reason.Should().Be(PaymentShipmentStepReason.OrderSetUnknown, "ön koşul");

        // Canlı yayının isteği: Shortage adımının siparişleri devir bekler.
        var liveCustomer = await CustomerAsync(kit, NewUsername());
        var (_, liveRecord) = await SeedRequestAsync(kit, live, liveCustomer);
        var liveStep = (await ConfirmAsync(kit, liveCustomer, 500m, liveRecord)).Steps.Should().ContainSingle().Subject;

        // Eşik: bağlı adım, dosyası 600, sürüm 3.
        var thresholdCustomer = await CustomerAsync(kit, NewUsername());
        var thresholdOrders = new List<Order>();
        for (var i = 0; i < 3; i++) thresholdOrders.Add(await RunnerSeed.OrderAsync(kit, released, Hex(thresholdCustomer), 200m));
        var threshold = await RunnerSeed.BoundStepAsync(kit, await RunnerSeed.PaymentAsync(kit, 600m), Hex(thresholdCustomer),
            Guid.NewGuid(), thresholdOrders, DateTimeOffset.UtcNow.AddHours(-1));
        await kit.WithDbAsync(async db =>
        {
            var step = await db.PaymentShipmentSteps.SingleAsync(s => s.Id == threshold);
            (step.State, step.Reason) = (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.Threshold);
        });
        var thresholdFile = (await kit.OrderAsync(thresholdOrders[0].Id)).ShipmentId!.Value;
        await kit.WithDbAsync(async db =>
        {
            var file = await db.Shipments.SingleAsync(s => s.Id == thresholdFile);
            (file.Version, file.CumulativeAmount) = (3, 600m);
        });

        // Alıcı ödemeli kişi, kargo istenmemiş 5×100 (istekteki eşik 500'de ücret doğmaz; bugünkü eşik 1000'in altında): 500 ⇒
        // NeedsDecision(RecipientPays), kalan 0.
        var payerCustomer = await CustomerAsync(kit, NewUsername());
        await kit.WithDbAsync(async db =>
            (await db.WpfCustomerProjections.SingleAsync(p => p.Id == payerCustomer)).RecipientPaysActive = true);
        var (_, payerRecord) = await SeedRequestAsync(kit, released, payerCustomer, fee: 0m);
        var payer = (await ConfirmAsync(kit, payerCustomer, 500m, payerRecord)).Steps.Should().ContainSingle().Subject;
        payer.Reason.Should().Be(PaymentShipmentStepReason.RecipientPays, "ön koşul");

        // Uygulanmış kararlı bağlı OrdersChanged ve mod Off'ta bekleyen Waiting.
        var heldCustomer = await CustomerAsync(kit, NewUsername());
        var held = await StepAsync(kit, heldCustomer, PaymentShipmentStepState.BoundNeedsDecision,
            PaymentShipmentStepReason.OrdersChanged, DateTimeOffset.UtcNow.AddMinutes(-10),
            s => s.Decision = PaymentShipmentStepDecision.Hold);
        var waiting = await StepAsync(kit, heldCustomer, PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.ModeOff,
            DateTimeOffset.UtcNow.AddMinutes(-5));

        // Birden çok dosya: adımın kurduğu bağlar eski açık dosyada ve daha yeni kargolanmış dosyada; ya da ikisi de kapalı.
        var openAndShipped = await TwoFileStepAsync(kit, released, ShipmentStatus.Pending, ShipmentStatus.Shipped);
        var bothClosed = await TwoFileStepAsync(kit, released, ShipmentStatus.Shipped, ShipmentStatus.RecipientPays);

        var items = (await ListAsync(kit.Client)).Items.ToDictionary(i => i.Id);
        items[shortage.Id].Should().BeEquivalentTo(new ShippingStepItemDto(shortage.Id, shortage.Version, "needsdecision", "shortage",
            Decision: null, shortage.PaymentId, 500m, new BankCustomerRef(Hex(shortCustomer), shortUsername, Instagram),
            Shipment: null, OrderCount: 5, Live: false, Selectable: false, AllowedDecisions: CardDecisions, Debt: 80m, Pool: 120m,
            shortage.StateChangedAt), "500 + 80'e 500: borç 80; havuz müşterinin açık dosyası");

        var selective = items[unknown.Id];
        (selective.Selectable, selective.Debt, selective.Pool, selective.OrderCount, selective.Live, selective.Shipment)
            .Should().Be((true, (decimal?)null, (decimal?)0m, 0, false, (ShippingStepShipmentDto?)null), "seçimli nedende borç boş");
        selective.AllowedDecisions.Should().Equal(CardDecisions, "boş seçimin tek kararı (normal) kartın seçimindedir");

        var liveItem = items[liveStep.Id];
        (liveItem.Live, liveItem.Reason, liveItem.Debt).Should().Be((true, "shortage", (decimal?)80m),
            "devredilmemiş yayının siparişi: karar saklanır");

        var thresholdItem = items[threshold];
        thresholdItem.Shipment.Should().Be(new ShippingStepShipmentDto(thresholdFile, 3, "pending", 600m));
        (thresholdItem.State, thresholdItem.Reason, thresholdItem.Pool, thresholdItem.OrderCount, thresholdItem.Selectable)
            .Should().Be(("boundneedsdecision", "threshold", (decimal?)600m, 3, false));
        thresholdItem.AllowedDecisions.Should().Equal("ship-now", "hold");

        items[openAndShipped.Step].Shipment.Should().Be(
            new ShippingStepShipmentDto(openAndShipped.Older.Id, 4, "pending", 100m),
            "birden çok dosyada koşucunun seçimi: açık olanların en yenisi, daha yeni kargolanmış dosya değil");
        items[bothClosed.Step].Shipment.Should().Be(
            new ShippingStepShipmentDto(bothClosed.Newer.Id, 7, "recipientpays", 150m), "açık dosya yoksa en yenisi");

        var birth = items[payer.Id];
        (birth.Reason, birth.Debt, birth.Selectable, birth.Shipment).Should().Be(
            ("recipientpays", (decimal?)0m, false, (ShippingStepShipmentDto?)null), "ödeme borcu kapattı");
        birth.AllowedDecisions.Should().Equal(CardDecisions);

        items[held].Decision.Should().Be("hold", "bağlı adımda uygulanmış karar olduğu gibi (Karar 13)");
        (items[held].Selectable, items[held].Debt).Should().Be((false, (decimal?)null),
            "onaydan sonraki iptalin sorusu seçimsiz; Confirmed olayı yok: seçim bilinmiyor");
        items[held].AllowedDecisions.Should().Equal(CardDecisions);
        items[waiting].AllowedDecisions.Should().BeEmpty("Waiting adımda decide 409 stale");
        (items[waiting].State, items[waiting].Reason).Should().Be(("waiting", "modeoff"));

        // Görev 9'un hâli: aynı adım bağlanıp alıcı-öder sorusu bağlı adımda (dosyası açık) yeniden doğarsa doğumdaki kural.
        var payerFile = await BindStepAsync(kit, payer.Id, Hex(payerCustomer), 500m);
        await kit.WithDbAsync(async db =>
            (await db.PaymentShipmentSteps.SingleAsync(s => s.Id == payer.Id)).State = PaymentShipmentStepState.BoundNeedsDecision);
        var boundPayer = (await ListAsync(kit.Client)).Items.Single(i => i.Id == payer.Id);
        (boundPayer.State, boundPayer.Reason, boundPayer.Debt, boundPayer.Selectable, boundPayer.Pool).Should().Be(
            ("boundneedsdecision", "recipientpays", birth.Debt, false, (decimal?)500m));
        boundPayer.AllowedDecisions.Should().Equal(birth.AllowedDecisions);
        boundPayer.Shipment.Should().Be(new ShippingStepShipmentDto(payerFile, 1, "pending", 500m));

        // Operatör aynı yayından yeniden ödeme ister: aynı kapsamın daha yeni Delivered isteği onaydaki kaydı "en yeni"den düşürür,
        // birim (kişi×kapsam) okunmaya devam eder. Borç Shortage izleyicisinin birim kuralıyla kapsamın en yeni satırından: 580 − 500.
        var again = await RunnerSeed.RequestAsync(kit, Hex(shortCustomer), released, shortOrders, fee: 80m, DateTimeOffset.UtcNow);
        PersonExpectations reread;
        using (var scope = _factory.Services.CreateScope())
            reread = await scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>().ReadAsync(kit.LicenseId, shortCustomer,
                0m, DateTimeOffset.UtcNow, CancellationToken.None);
        var newest = reread.Allocation.Should().ContainSingle("ön koşul: onaydaki kayıt okumada yok, kapsamın en yenisi yeni istek")
            .Subject;
        (newest.RecordId, newest.Remaining).Should().Be((again, (decimal?)80m), "ön koşul: ödemenin tahsisi kapsamdan düşülür");
        var displaced = (await ListAsync(kit.Client)).Items.Single(i => i.Id == shortage.Id);
        (displaced.State, displaced.Reason, displaced.Debt).Should().Be(("needsdecision", "shortage", (decimal?)80m),
            "birim okunuyor: Karar 19'un okunmayan birimi değil, izleyicinin açık tuttuğu kalan");
    }

    /// <summary>
    /// Aday (§4.6.2 "Aday (H3)", Karar 10): kişinin bütün asıl kayıtlarının (IG ve TT satırı, grup) ve kopyalarının bağsız, iptalsiz,
    /// geçici yedek olmayan, kaynağı (<c>OriginReplicaId</c>) ve yayını bilinen siparişleri, bütün yayınlardan; ücret satırı da.
    /// Kopya Id'li sipariş asıl kaydın satırıyla gelir. Devredilmemiş yayının (canlı ya da devrediliyor) siparişi ve yayını
    /// <c>live</c>. Yedek, kaynaksız, yayınsız, iptal edilmiş, bağlı ve başka müşterinin siparişi yok. Yayın toplamı ücret satırını
    /// saymaz. Siparişin kullanıcı adı, görünen adı ve mesaj metni dönmez; adaylar iki satırdan geldiği için her aday kendi satırının
    /// tanıtıcısını taşır (<c>handle</c>; birleşik müşteri spec'i 2026-12-21 §9.2).
    /// </summary>
    [Fact]
    public async Task Aday_kisi_duzeyinde_butun_yayinlardan_canli_isaretli_yedek_kaynaksiz_iptal_bagli_yok()
    {
        var kit = await BankKitAsync();
        var group = $"g-{Guid.NewGuid():N}";
        var (igName, ttName) = (NewUsername(), NewUsername());
        var ig = await CustomerAsync(kit, igName, groupId: group);
        var tt = await CustomerAsync(kit, ttName, platform: Tiktok, groupId: group);
        var copy = await CustomerAsync(kit, NewUsername(), mergedInto: ig);
        var other = await CustomerAsync(kit, NewUsername());
        var released = await kit.SeedSessionAsync(Kit.Phase.Released);
        var liveSession = await kit.SeedSessionAsync(Kit.Phase.Live);
        var handover = await kit.SeedSessionAsync(Kit.Phase.HandingOver);
        await StartAsync(kit, liveSession, Kit.StartedAt.AddDays(1));
        await StartAsync(kit, handover, Kit.StartedAt.AddDays(2));

        var a = await RunnerSeed.OrderAsync(kit, released, Hex(ig), 100m, o => o.Platform = Instagram);
        var fromCopy = await RunnerSeed.OrderAsync(kit, released, Hex(copy), 100m, o => o.Platform = Instagram);
        var fee = await RunnerSeed.OrderAsync(kit, released, Hex(ig), 80m, o =>
        {
            o.Platform = Instagram;
            o.IsShippingFee = true;
        });
        var b = await RunnerSeed.OrderAsync(kit, liveSession, Hex(tt), 100m, o => o.Platform = Tiktok);
        var handed = await RunnerSeed.OrderAsync(kit, handover, Hex(ig), 100m, o => o.Platform = Instagram);
        var file = await kit.SeedShipmentAsync(Hex(ig), ShipmentStatus.Pending, 0m, derived: true);
        var dropped = new List<Order>
        {
            await RunnerSeed.OrderAsync(kit, released, Hex(ig), 100m, o => o.IsTentativeBackup = true),
            await RunnerSeed.OrderAsync(kit, released, Hex(ig), 100m, o => o.OriginReplicaId = null),
            await RunnerSeed.OrderAsync(kit, released, Hex(ig), 100m, o =>
            {
                o.CancelledAt = DateTimeOffset.UtcNow.AddHours(-1);
                o.CancelSetAt = o.CancelledAt;
            }),
            await RunnerSeed.OrderAsync(kit, released, Hex(ig), 100m, o =>
            {
                o.ShipmentId = file.Id;
                o.ShipmentSetAt = DateTimeOffset.UtcNow.AddHours(-1);
            }),
            await RunnerSeed.OrderAsync(kit, null, Hex(ig), 100m),
            await RunnerSeed.OrderAsync(kit, released, Hex(other), 100m),
        };
        var step = (await ConfirmAsync(kit, ig, 300m)).Steps.Should().ContainSingle().Subject;
        step.Reason.Should().Be(PaymentShipmentStepReason.OrderSetUnknown, "ön koşul");

        var resp = await kit.Client.GetAsync($"{Route}/{step.Id}/candidates");
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var candidates = JsonSerializer.Deserialize<ShippingCandidatesDto>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        ShippingCandidateDto Expected(Order o, Guid row, string platform, bool live) =>
            new(o.Id, o.SyncVersion, Hex(row), platform, o.Code, o.Price, o.SessionId!.Value, o.IsShippingFee, InRequest: false,
                UnallocatedRequest: false, PaidRequest: false, Blocked: false, Live: live, Handle: row == ig ? igName : ttName);
        candidates.Orders.Should().BeEquivalentTo(new[]
        {
            Expected(a, ig, Instagram, live: false),
            Expected(fromCopy, ig, Instagram, live: false),
            Expected(fee, ig, Instagram, live: false),
            Expected(b, tt, Tiktok, live: true),
            Expected(handed, ig, Instagram, live: true),
        }, "kişi düzeyinde, bütün yayınlardan; kopya Id'li sipariş asıl kaydın satırıyla");
        candidates.Orders.Select(o => o.Id).Should().NotIntersectWith(dropped.Select(o => o.Id));
        candidates.Streams.Should().BeEquivalentTo(new[]
        {
            new ShippingStreamDto(handover, Kit.StartedAt.AddDays(2), Live: true, OrderCount: 1, Total: 100m),
            new ShippingStreamDto(liveSession, Kit.StartedAt.AddDays(1), Live: true, OrderCount: 1, Total: 100m),
            new ShippingStreamDto(released, Kit.StartedAt, Live: false, OrderCount: 2, Total: 200m),
        }, o => o.WithStrictOrdering(), "en yeni yayın önce; toplam ücret satırını saymaz");
        (candidates.StepVersion, candidates.Reason, candidates.Payment).Should().Be((step.Version, "ordersetunknown", 300m));
        candidates.Shipping.Should().Be(new ShippingRulesDto(1000m, 80m, RecipientPays: false));
        (candidates.PreMarked, candidates.ShortBy, candidates.OldestPrefix).Should().Be(
            ((ShippingPreMarkDto?)null, (decimal?)null, (ShippingPrefixDto?)null), "istek yok, üç yayın; tam karşılayan önek yok");
        candidates.LastStream.Should().Be(new ShippingLastStreamDto(handover, 100m, 80m, 120m));

        foreach (var order in new[] { a, fromCopy, fee, b, handed })
            body.Should().NotContain(order.Username).And.NotContain(order.DisplayName!).And.NotContain(order.MessageText);
    }

    /// <summary>
    /// <c>paidRequest</c> ve <c>inRequest</c> kişinin kayıtlarından (§4.6.2 "Ödenmiş istekteki sipariş", Karar 1, 24): onayda seçilen
    /// kayıtlarda olmayan ve onu içeren en yeni kaydı kapanmış sipariş (net 0, bakiyeden ödenmiş istek; başka ödemenin tahsisiyle
    /// kapanmış istek) <c>paidRequest</c>, işaretsiz, toplamsız; (b)'yi bozmaz: kalan bağsızlar tek yayında işaretlenir. Onayda
    /// seçilen kaydın (bu ödemenin tahsisiyle kapanmış olsa da) siparişi <c>paidRequest</c> değil, <c>inRequest</c>: seçim
    /// <c>Confirmed</c> olayından; (a) kümesi işaretli, istek bu ödemenin tahsisini aldığı için <c>unallocatedRequest</c> değil.
    /// </summary>
    [Fact]
    public async Task Aday_paidRequest_ve_inRequest_kayitlardan()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit, NewUsername());
        var balanceSession = await kit.SeedSessionAsync(Kit.Phase.Released);
        var otherSession = await kit.SeedSessionAsync(Kit.Phase.Released);
        var freeSession = await kit.SeedSessionAsync(Kit.Phase.Released);
        await StartAsync(kit, otherSession, Kit.StartedAt.AddDays(1));
        await StartAsync(kit, freeSession, Kit.StartedAt.AddDays(2));

        var (balanceOrders, balanceRecord) = await SeedRequestAsync(kit, balanceSession, customer, count: 1, fee: 0m);
        await kit.WithDbAsync(async db =>
        {
            var record = await db.PaymentRequestRecords.SingleAsync(r => r.Id == balanceRecord);
            (record.AppliedAmount, record.NetAmount, record.FullyFromBalance) = (100m, 0m, true);
        });
        var (otherOrders, otherRecord) = await SeedRequestAsync(kit, otherSession, customer, count: 1, fee: 0m);
        await RunnerSeed.AllocateAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), otherRecord, 100m,
            DateTimeOffset.UtcNow.AddHours(-2));
        var f1 = await RunnerSeed.OrderAsync(kit, freeSession, Hex(customer), 100m);
        var f2 = await RunnerSeed.OrderAsync(kit, freeSession, Hex(customer), 100m);
        var step = (await ConfirmAsync(kit, customer, 280m)).Steps.Single();
        step.Reason.Should().Be(PaymentShipmentStepReason.OrderSetUnknown, "ön koşul");

        var candidates = await CandidatesAsync(kit.Client, step.Id);
        var byId = candidates.Orders.ToDictionary(o => o.Id);
        foreach (var paid in new[] { balanceOrders[0], otherOrders[0] })
            (byId[paid.Id].PaidRequest, byId[paid.Id].InRequest, byId[paid.Id].UnallocatedRequest).Should().Be((true, false, false),
                "en yeni kaydı kapanmış ve seçimde değil");
        foreach (var free in new[] { f1, f2 })
            (byId[free.Id].PaidRequest, byId[free.Id].InRequest, byId[free.Id].UnallocatedRequest).Should().Be((false, false, false));
        candidates.PreMarked.Should().BeEquivalentTo(
            new ShippingPreMarkDto("single-stream", new[] { f1.Id, f2.Id }.Order().ToList()), o => o.WithStrictOrdering(),
            "paidRequest işaretsiz ve (b)'yi bozmaz: kalan bağsızlar tek yayında, 200 + 80 = 280");
        candidates.Streams.Single(s => s.Id == balanceSession).Should().Be(
            new ShippingStreamDto(balanceSession, Kit.StartedAt, false, OrderCount: 0, Total: 0m), "paidRequest toplamsız");

        // Seçilen kayıt: q2'nin fiyatı istekten sonra arttı ⇒ OrdersChanged (seçimli); 280 kaydı bu ödemenin tahsisiyle kapatır.
        var chosen = await CustomerAsync(kit, NewUsername());
        var requestSession = await kit.SeedSessionAsync(Kit.Phase.Released);
        var (requested, record) = await SeedRequestAsync(kit, requestSession, chosen, count: 2);
        await RunnerSeed.SetPriceAsync(kit, requested[1].Id, 120m);
        var changed = (await ConfirmAsync(kit, chosen, 280m, record)).Steps.Single();
        changed.Reason.Should().Be(PaymentShipmentStepReason.OrdersChanged, "ön koşul");
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(chosen), record)).Should().Be(0m, "ön koşul: bu ödeme kapattı");

        var picked = await CandidatesAsync(kit.Client, changed.Id);
        picked.Orders.Select(o => (o.Id, o.InRequest, o.PaidRequest, o.UnallocatedRequest)).Should().BeEquivalentTo(
            requested.Select(o => (o.Id, true, false, false)), "seçilen kaydın siparişi: inRequest, paidRequest değil");
        picked.PreMarked.Should().BeEquivalentTo(
            new ShippingPreMarkDto("request", requested.Select(o => o.Id).Order().ToList()), o => o.WithStrictOrdering());
    }

    /// <summary>
    /// <c>blocked</c> (§4.6.2 "Başka satırın adımı", "Satır başına kilit"): kişinin başka müşteri satırında bu ödemeye ait açık
    /// adım varsa o satırın siparişleri <c>blocked</c> gelir ve işaret almaz (tek yayında yalnız kartın satırınınki işaretlenir).
    /// Başka ödemenin açık adımı engellemez; satırın adımı kapanınca (<c>Closed</c>) engel kalkar.
    /// </summary>
    [Fact]
    public async Task Baska_satirin_acik_adiminin_siparisi_blocked()
    {
        var kit = await BankKitAsync();
        var group = $"g-{Guid.NewGuid():N}";
        var ig = await CustomerAsync(kit, NewUsername(), groupId: group);
        var tt = await CustomerAsync(kit, NewUsername(), platform: Tiktok, groupId: group);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var a1 = await RunnerSeed.OrderAsync(kit, session, Hex(ig), 100m);
        var b1 = await RunnerSeed.OrderAsync(kit, session, Hex(tt), 100m);
        var payment = await RunnerSeed.PaymentAsync(kit, 300m);
        var card = await RunnerSeed.StepAsync(kit, payment, Hex(ig), [], s =>
        {
            (s.State, s.Reason, s.NextAttemptAt) = (PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrderSetUnknown, null);
        });
        var ttStep = await RunnerSeed.StepAsync(kit, payment, Hex(tt), [new RunnerSeed.Row(b1.Id, 100m)]);
        await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), Hex(tt), [new RunnerSeed.Row(b1.Id, 100m)]);

        var blocked = await CandidatesAsync(kit.Client, card);
        blocked.Orders.Single(o => o.Id == a1.Id).Blocked.Should().BeFalse("kartın kendi satırı");
        blocked.Orders.Single(o => o.Id == b1.Id).Blocked.Should().BeTrue("TT satırının bu ödemeye açık adımı var");
        blocked.PreMarked.Should().BeEquivalentTo(new ShippingPreMarkDto("single-stream", [a1.Id]), o => o.WithStrictOrdering(),
            "blocked işaret almaz");

        await RunnerSeed.SetStateAsync(kit, ttStep, PaymentShipmentStepState.Closed);
        var free = await CandidatesAsync(kit.Client, card);
        free.Orders.Single(o => o.Id == b1.Id).Blocked.Should().BeFalse("satırın adımı kapandı; başka ödemenin adımı engellemez");
        free.PreMarked!.OrderIds.Should().BeEquivalentTo(new[] { a1.Id, b1.Id });
    }

    /// <summary>
    /// <c>unallocatedRequest</c> (§4.6.2 "Tahsis ile kargo bağı ayrışabilir", §8; Karar 24): siparişi içeren en yeni kayıt açık ve
    /// bu ödeme onun birimine tahsis yazmamışsa (istek seçilmemiş ya da başka ödemeyle kısmen tahsisli) işaretli; seçilip bu ödemenin
    /// tahsisini almış (kalanı açık kalsa da) istekteki ve hiçbir istekte olmayan sipariş işaretsiz.
    /// </summary>
    [Fact]
    public async Task Tahsis_yazmayan_istege_giren_siparis_isaretli()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit, NewUsername());
        var sessions = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            var session = await kit.SeedSessionAsync(Kit.Phase.Released);
            await StartAsync(kit, session, Kit.StartedAt.AddDays(i));
            sessions.Add(session);
        }

        var (unselected, _) = await SeedRequestAsync(kit, sessions[0], customer, count: 1, fee: 0m);
        var (partial, partialRecord) = await SeedRequestAsync(kit, sessions[1], customer, count: 1, fee: 0m);
        await RunnerSeed.AllocateAsync(kit, await RunnerSeed.PaymentAsync(kit, 50m), partialRecord, 50m,
            DateTimeOffset.UtcNow.AddHours(-2));
        var (selected, selectedRecord) = await SeedRequestAsync(kit, sessions[2], customer, count: 2);
        await RunnerSeed.SetPriceAsync(kit, selected[1].Id, 120m);
        var loose = await RunnerSeed.OrderAsync(kit, sessions[3], Hex(customer), 100m);
        var step = (await ConfirmAsync(kit, customer, 100m, selectedRecord)).Steps.Single();
        step.Reason.Should().Be(PaymentShipmentStepReason.OrdersChanged, "ön koşul");
        (await RunnerSeed.RemainingAsync(_factory, kit, Hex(customer), selectedRecord)).Should().Be(180m,
            "ön koşul: bu ödemenin tahsisi aldı, kalan açık");

        var byId = (await CandidatesAsync(kit.Client, step.Id)).Orders.ToDictionary(o => o.Id);
        byId[unselected[0].Id].UnallocatedRequest.Should().BeTrue("seçilmemiş açık istek");
        byId[partial[0].Id].UnallocatedRequest.Should().BeTrue("başka ödemeyle kısmen tahsisli");
        foreach (var order in selected)
            (byId[order.Id].UnallocatedRequest, byId[order.Id].InRequest).Should().Be((false, true), "bu ödemenin tahsisi var");
        byId[loose.Id].UnallocatedRequest.Should().BeFalse("istekte değil");
        byId.Values.Should().AllSatisfy(o => o.PaidRequest.Should().BeFalse());
    }

    /// <summary>
    /// Aday ucunun retleri (§6; Karar 22): seçimsiz neden (<c>Shortage</c>), <c>BoundNeedsDecision</c> ve <c>Waiting</c> hâli 409
    /// <c>stale</c>; satış senkronu kapalı 409 <c>mode-off</c>; aday sayısı <see cref="SalesCommandService.MaxSetOrders"/>'ı aşıyorsa
    /// 409 <c>too-many-candidates</c>; başka kiracının adımı 404.
    /// </summary>
    [Theory]
    [InlineData("secimsiz")]
    [InlineData("bound")]
    [InlineData("waiting")]
    [InlineData("mode-off")]
    [InlineData("tavan")]
    [InlineData("baska-kiraci")]
    public async Task Candidates_red(string vaka)
    {
        var kit = await BankKitAsync();
        var owner = vaka == "baska-kiraci" ? await BankKitAsync() : kit;
        var customer = await CustomerAsync(owner, NewUsername());
        var (state, reason) = vaka switch
        {
            "secimsiz" => (PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.Shortage),
            "bound" => (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.OrdersChanged),
            "waiting" => (PaymentShipmentStepState.Waiting, PaymentShipmentStepReason.ModeOff),
            _ => (PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrderSetUnknown),
        };
        var step = await StepAsync(owner, customer, state, reason, DateTimeOffset.UtcNow.AddHours(-1));
        if (vaka == "mode-off") await RunnerSeed.SetModeAsync(kit, SalesSyncMode.Off);
        if (vaka == "tavan")
            await kit.SeedOrdersAsync(await kit.SeedSessionAsync(Kit.Phase.Released), SalesCommandService.MaxSetOrders + 1,
                o => o.CustomerId = Hex(customer));

        var resp = await kit.Client.GetAsync($"{Route}/{step}/candidates");

        var (status, title) = vaka switch
        {
            "mode-off" => (HttpStatusCode.Conflict, "mode-off"),
            "tavan" => (HttpStatusCode.Conflict, "too-many-candidates"),
            "baska-kiraci" => (HttpStatusCode.NotFound, (string?)null),
            _ => (HttpStatusCode.Conflict, "stale"),
        };
        resp.StatusCode.Should().Be(status, vaka);
        if (title is not null) (await TitleAsync(resp)).Should().Be(title, vaka);
    }

    /// <summary>
    /// Y08: <c>payments</c> kargo adımları listesini açar, aday ve kararı açmaz. Yalnız ödemeli eleman da dokuz bölümü açık eleman
    /// da listeyi okur; geçerli adımın adayı ve kararı 403 <c>owner-only</c> alır. Adım, kargo dosyası ve karar olayı değişmez;
    /// sahip aynı adayları okur ve karar verir.
    /// </summary>
    [Fact]
    public async Task YalnizOdeme_KargoListesiVar_KararYok()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit, NewUsername());
        var candidate = await StepAsync(kit, customer, PaymentShipmentStepState.NeedsDecision,
            PaymentShipmentStepReason.OrderSetUnknown, DateTimeOffset.UtcNow.AddHours(-2));
        var (step, file, _) = await DecideStepAsync(kit, customer);
        var payments = await OperatorClientAsync(kit.Client, permissions: ["payments"]);
        var full = await OperatorClientAsync(kit.Client, permissions: PanelSections.Keys(PanelSection.All));
        var shipmentVersion = await kit.ReadDbAsync(db => db.Shipments.Where(s => s.Id == file).Select(s => s.Version).SingleAsync());

        foreach (var (who, client) in new[] { ("payments", payments), ("511", full) })
        {
            (await ListAsync(client)).Items.Select(i => i.Id).Should().Contain([candidate, step], who);
            var candidates = await client.GetAsync($"{Route}/{candidate}/candidates");
            candidates.StatusCode.Should().Be(HttpStatusCode.Forbidden, who);
            (await TitleAsync(candidates)).Should().Be("owner-only", who);
            var decided = await PostDecideAsync(client, step,
                new { decision = "hold", stepVersion = 0, shipmentVersion, requestId = Guid.NewGuid() }, userAgent: null);
            decided.StatusCode.Should().Be(HttpStatusCode.Forbidden, who);
            (await TitleAsync(decided)).Should().Be("owner-only", who);
        }

        var unchanged = await kit.ReadDbAsync(db => db.PaymentShipmentSteps.SingleAsync(s => s.Id == step));
        (unchanged.State, unchanged.Version, unchanged.Decision).Should().Be((PaymentShipmentStepState.BoundNeedsDecision, 0, null));
        (await kit.ReadDbAsync(db => db.Shipments.Where(s => s.Id == file).Select(s => s.Version).SingleAsync()))
            .Should().Be(shipmentVersion, "kargo sürümü değişmez");
        (await kit.ReadDbAsync(db => db.BankDecisionEvents.AnyAsync(e => e.StepId == step))).Should().BeFalse("karar olayı yok");

        (await kit.Client.GetAsync($"{Route}/{candidate}/candidates")).StatusCode.Should().Be(HttpStatusCode.OK, "sahip okur");
        (await PostDecideAsync(kit.Client, step,
                new { decision = "hold", stepVersion = 0, shipmentVersion, requestId = Guid.NewGuid() }, userAgent: null))
            .StatusCode.Should().Be(HttpStatusCode.OK, "sahip karar verir");
    }

    /// <summary>
    /// <c>decide</c>'ın teli ve yetkisi (§6, §4.6.2; S3d planı Görev 11, Karar 22, 27): yanıt alanları camelCase ve sırasıyla
    /// (<c>state</c>, <c>reason</c>, <c>stepVersion</c>, <c>stored</c>, <c>shipped</c>, <c>shipmentId</c>, <c>shipmentVersion</c>,
    /// <c>pool</c>, <c>customerKey</c>, <c>decision</c>, <c>difference</c>); hâl küçük harf, karar kebab, müşteri satırı adım anahtarı
    /// biçiminde. Olay <c>ShipmentDecided</c>: aktör uçtan (<see cref="BankActor.From"/>: WPF User-Agent'lı sahip <c>Wpf</c>), yanıtlanan neden <c>ReasonCode</c>'da enum adıyla; adım, ödeme ve istek kimliği dolu, hareket ve müşteri
    /// boş. Gövdenin 400'leri adımdan önce (eksik <c>requestId</c>, bilinmeyen karar, sürümsüz sipariş); 409 metinleri (<c>stale</c>,
    /// <c>mode-off</c>). Karar yalnız sahibe (Y08): personel ve stok personeli 403 <c>owner-only</c>, olay yazılmaz; banka lisansı olmayan kiracıda,
    /// başka kiracının adımında ve bilinmeyen adımda 404.
    /// </summary>
    [Fact]
    public async Task Decide_teli_olay_aktoru_govde_400leri_409_metinleri_ve_yetki()
    {
        var kit = await BankKitAsync();
        var customer = await CustomerAsync(kit, NewUsername());
        var (owned, file, payment) = await DecideStepAsync(kit, customer);
        var requestId = Guid.NewGuid();

        var resp = await PostDecideAsync(kit.Client, owned,
            new { decision = "hold", stepVersion = 0, shipmentVersion = 1, requestId }, Kit.WpfUserAgent);

        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        using (var doc = JsonDocument.Parse(raw))
        {
            var root = doc.RootElement;
            root.EnumerateObject().Select(p => p.Name).Should().Equal("state", "reason", "stepVersion", "stored", "shipped",
                "shipmentId", "shipmentVersion", "pool", "customerKey", "decision", "difference");
            (root.GetProperty("state").GetString(), root.GetProperty("reason").ValueKind, root.GetProperty("stepVersion").GetInt32(),
                    root.GetProperty("stored").GetBoolean(), root.GetProperty("shipped").GetBoolean(),
                    root.GetProperty("shipmentId").GetGuid(), root.GetProperty("shipmentVersion").GetInt32(),
                    root.GetProperty("pool").GetDecimal(), root.GetProperty("customerKey").GetString(),
                    root.GetProperty("decision").GetString(), root.GetProperty("difference").ValueKind)
                .Should().Be(("bound", JsonValueKind.Null, 1, false, false, file,
                    await kit.ReadDbAsync(db => db.Shipments.Where(s => s.Id == file).Select(s => s.Version).SingleAsync()), 200m,
                    Hex(customer), "hold", JsonValueKind.Null));
        }
        var decided = await kit.ReadDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .SingleAsync(e => e.StepId == owned && e.Action == BankDecisionActions.ShipmentDecided));
        (decided.ActorKind, decided.Surface, decided.OperatorId, decided.ReasonCode, decided.RequestId, decided.PaymentId,
                decided.TxId, decided.WpfCustomerId)
            .Should().Be((BankDecisionActorKind.Owner, BankDecisionSurface.Wpf, (Guid?)null, "OrdersChanged", (Guid?)requestId,
                (Guid?)payment, (Guid?)null, (Guid?)null));

        var staff = await OperatorClientAsync(kit.Client, OperatorRoles.Staff);
        var (staffStep, _, _) = await DecideStepAsync(kit, customer);
        var byStaff = await PostDecideAsync(staff, staffStep,
            new { decision = "normal", stepVersion = 0, shipmentVersion = 1, requestId = Guid.NewGuid() }, userAgent: null);
        byStaff.StatusCode.Should().Be(HttpStatusCode.Forbidden, "karar yalnız sahibe (Y08)");
        (await TitleAsync(byStaff)).Should().Be("owner-only");
        (await kit.ReadDbAsync(db => db.BankDecisionEvents.AnyAsync(e => e.StepId == staffStep))).Should().BeFalse();
        var stock = await OperatorClientAsync(kit.Client, OperatorRoles.Stock);
        var denied = await PostDecideAsync(stock, staffStep, new { decision = "normal", stepVersion = 1, requestId = Guid.NewGuid() },
            userAgent: null);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await TitleAsync(denied)).Should().Be("owner-only");

        foreach (var (body, title) in new (object Body, string Title)[]
                 {
                     (new { decision = "hold", stepVersion = 0 }, "invalid-request"),
                     (new { decision = "later", stepVersion = 0, requestId = Guid.NewGuid() }, "invalid-decision"),
                     (new { decision = "normal", stepVersion = 0, requestId = Guid.NewGuid(), orderIds = new[] { new { id = Guid.NewGuid() } } },
                         "invalid-request"),
                 })
        {
            var invalid = await PostDecideAsync(kit.Client, Guid.NewGuid(), body, Kit.WpfUserAgent);
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest, title);
            (await TitleAsync(invalid)).Should().Be(title, "gövde adımdan önce sınanır");
        }

        var stale = await PostDecideAsync(kit.Client, owned,
            new { decision = "hold", stepVersion = 0, shipmentVersion = 1, requestId = Guid.NewGuid() }, Kit.WpfUserAgent);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemAsync(stale)).Should().Be(("stale", "Bilgi değişti; listeyi yenileyin."));
        var (offStep, _, _) = await DecideStepAsync(kit, customer);
        await RunnerSeed.SetModeAsync(kit, SalesSyncMode.Off);
        var modeOff = await PostDecideAsync(kit.Client, offStep,
            new { decision = "hold", stepVersion = 0, shipmentVersion = 1, requestId = Guid.NewGuid() }, Kit.WpfUserAgent);
        modeOff.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemAsync(modeOff)).Should().Be(("mode-off", "Satış senkronu kapalı; 'Elle gir' kullanın."));

        var stranger = await BankKitAsync();
        var (foreign, _, _) = await DecideStepAsync(stranger, await CustomerAsync(stranger, NewUsername()));
        var (bankless, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        foreach (var (client, stepId, why) in new[]
                 {
                     (bankless, owned, "banka lisansı yok"), (kit.Client, foreign, "başka kiracının adımı"),
                     (kit.Client, Guid.NewGuid(), "bilinmeyen adım"),
                 })
            (await PostDecideAsync(client, stepId,
                    new { decision = "hold", stepVersion = 0, shipmentVersion = 1, requestId = Guid.NewGuid() }, Kit.WpfUserAgent))
                .StatusCode.Should().Be(HttpStatusCode.NotFound, why);
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>"Evet"in sonucu: hareket, ödeme ve doğan adımlar (müşteri satırına göre).</summary>
    private sealed record Confirmed(Guid TxId, Guid PaymentId, IReadOnlyList<PaymentShipmentStep> Steps);

    /// <summary>Kitin lisansı <c>enabled</c> (soru bayrağı, <c>Since</c> üç gün önce, eşleştirmeye açık bağlantı; panel lisansı);
    /// bugünkü kargo ayarı eşik 1000, ücret 80; satış senkronu mod On. Kapının gerçek hâli iddia edilir.</summary>
    private async Task<Kit> BankKitAsync()
    {
        var kit = await Kit.CreateAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        await kit.WithDbAsync(async db =>
        {
            var license = await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId);
            license.BankQuestionsEnabled = true;
            license.BankQuestionsSince = now.AddDays(-3);
            db.ObifinConnections.Add(new ObifinConnection
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, BaseUrl = "https://obifin.invalid", UserCode = $"u-{Guid.NewGuid():N}",
                Status = ObifinConnectionStatus.Verified, CreatedAt = now, UpdatedAt = now,
            });
        });
        (await GateAsync(kit.LicenseId)).Should().Be(BankQuestionState.Enabled, "ön koşul");
        await RunnerSeed.ShippingAsync(kit, threshold: 1000m, fee: 80m);
        return kit;
    }

    /// <summary>Lisansın gerçek soru hâli, fabrikanın banka ayarıyla.</summary>
    private async Task<BankQuestionState> GateAsync(Guid license)
    {
        using var scope = _factory.Services.CreateScope();
        var bank = scope.ServiceProvider.GetRequiredService<IOptions<BankOptions>>().Value;
        return (await BankQuestionGate.ReadAsync(scope.ServiceProvider.GetRequiredService<OrderDeck.LicenseServer.Data.LicenseDbContext>(),
            license, bank, CancellationToken.None)).State;
    }

    /// <summary>Lisansı verilen hâle getirir: <c>stopped</c> bağlantıyı durdurur, <c>off</c> bayrağı da kapatır; gerçek hâli döner.</summary>
    private async Task<BankQuestionState> SetGateAsync(Kit kit, string hal)
    {
        await kit.WithDbAsync(async db =>
        {
            (await db.ObifinConnections.SingleAsync(c => c.LicenseId == kit.LicenseId)).Status = ObifinConnectionStatus.Disabled;
            if (hal == "off") (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).BankQuestionsEnabled = false;
        });
        return await GateAsync(kit.LicenseId);
    }

    /// <summary>Müşteri projeksiyonu (kaydeder); Id'si. <paramref name="mergedInto"/> doluysa kopya.</summary>
    private static async Task<Guid> CustomerAsync(Kit kit, string username, string platform = Instagram, string? groupId = null,
        string? fullName = null, Guid? mergedInto = null)
    {
        var id = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = kit.LicenseId, Platform = platform, Username = username, FullName = fullName, GroupId = groupId,
                MergedIntoId = mergedInto, UpdatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    /// <summary>Kendi ödemesiyle siparişsiz adım (<see cref="RunnerSeed.StepAsync"/>): hâl, neden ve hâl anı verilen.</summary>
    private static async Task<Guid> StepAsync(Kit kit, Guid customer, PaymentShipmentStepState state, PaymentShipmentStepReason? reason,
        DateTimeOffset stateChangedAt, Action<PaymentShipmentStep>? shape = null) =>
        await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 100m), Hex(customer), [], s =>
        {
            (s.State, s.Reason, s.StateChangedAt) = (state, reason, stateChangedAt);
            shape?.Invoke(s);
        });

    /// <summary>Yayının başlangıcı (kitin yayınları aynı anla başlar).</summary>
    private static Task StartAsync(Kit kit, Guid session, DateTimeOffset startedAt) =>
        kit.WithDbAsync(async db => (await db.StreamSessions.SingleAsync(s => s.Id == session)).StartedAt = startedAt);

    /// <summary>Müşterinin yayında 100'lük siparişleri ve onları isteyen kira kaydı (<see cref="RunnerSeed.RequestAsync"/>: istenen kargo
    /// <paramref name="fee"/>; varsayılan beş sipariş, beş saat önce).</summary>
    private static async Task<(List<Order> Orders, Guid Record)> SeedRequestAsync(Kit kit, Guid session, Guid customer, int count = 5,
        decimal fee = 80m)
    {
        var orders = new List<Order>();
        for (var i = 0; i < count; i++) orders.Add(await RunnerSeed.OrderAsync(kit, session, Hex(customer), 100m));
        return (orders, await RunnerSeed.RequestAsync(kit, Hex(customer), session, orders, fee, DateTimeOffset.UtcNow.AddHours(-5)));
    }

    /// <summary>Adımın bütün satırlarını yeni bir açık dosyaya bağlar (adımın kurduğu bağ: satır ve sipariş aynı dosya ve damga);
    /// dosyanın Id'si.</summary>
    private static async Task<Guid> BindStepAsync(Kit kit, Guid stepId, string customer, decimal amount)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-20);
        var file = await RunnerSeed.FileAsync(kit, customer, ShipmentStatus.Pending, at);
        await kit.WithDbAsync(async db =>
        {
            (await db.Shipments.SingleAsync(s => s.Id == file)).CumulativeAmount = amount;
            foreach (var row in await db.PaymentShipmentStepOrders.Where(o => o.StepId == stepId).ToListAsync())
            {
                (row.BoundShipmentId, row.BoundSetAt) = (file, at);
                var order = await db.Orders.SingleAsync(o => o.Id == row.OrderId);
                (order.ShipmentId, order.ShipmentSetAt) = (file, at);
            }
        });
        return file;
    }

    /// <summary>Kendi müşterisi ve ödemesiyle seçimsiz bağlı adım (<c>BoundNeedsDecision(OrdersChanged)</c>): iki siparişinin her biri
    /// adımın kurduğu bağla (satır ve sipariş aynı dosya ve damga) ayrı bir dosyada; eski dosya altı saat önce açıldı (sürüm 4, 100),
    /// yeni dosya iki saat önce (sürüm 7, 150). Adım ve dosyalar.</summary>
    private static async Task<(Guid Step, Shipment Older, Shipment Newer)> TwoFileStepAsync(Kit kit, Guid session,
        ShipmentStatus olderStatus, ShipmentStatus newerStatus)
    {
        var customer = Hex(await CustomerAsync(kit, NewUsername()));
        var now = DateTimeOffset.UtcNow;
        var older = await kit.SeedShipmentAsync(customer, olderStatus, 100m, derived: true, version: 4, createdAt: now.AddHours(-6));
        var newer = await kit.SeedShipmentAsync(customer, newerStatus, 150m, derived: true, version: 7, createdAt: now.AddHours(-2));
        var rows = new List<RunnerSeed.Row>();
        foreach (var file in new[] { older, newer })
        {
            var order = await RunnerSeed.OrderAsync(kit, session, customer, file.CumulativeAmount,
                o => (o.ShipmentId, o.ShipmentSetAt) = (file.Id, file.CreatedAt));
            rows.Add(new RunnerSeed.Row(order.Id, order.Price, BoundShipmentId: file.Id, BoundSetAt: file.CreatedAt));
        }

        var step = await RunnerSeed.StepAsync(kit, await RunnerSeed.PaymentAsync(kit, 250m), customer, rows, s =>
            (s.State, s.Reason, s.NextAttemptAt) =
            (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.OrdersChanged, null));
        return (step, older, newer);
    }

    /// <summary>"Evet" karar servisinden (sahip, panel; uç yok): havale ve <c>Awaiting</c> satırı yazılır, kayıtlar bugünkü
    /// sürümleriyle seçilir; yanıt <c>Ok</c>.</summary>
    private async Task<Confirmed> ConfirmAsync(Kit kit, Guid customer, decimal amount, params Guid[] records)
    {
        var tx = await TransferAsync(kit, amount);
        var versions = await kit.ReadDbAsync(db => db.PaymentRequestRecords.AsNoTracking()
            .Where(r => records.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Version));
        BankDecisionReply reply;
        using (var scope = _factory.Services.CreateScope())
            reply = await scope.ServiceProvider.GetRequiredService<BankPaymentDecisionService>().ConfirmAsync(kit.LicenseId, tx,
                new BankConfirmInput(customer, 1, Guid.NewGuid(), null, null,
                    records.Select(r => new RecordToken(r, versions[r])).ToList()),
                OwnerAtPanel, kit.CustomerId, DataDestruction.AdminActor, CancellationToken.None);
        reply.Kind.Should().Be(BankDecisionReplyKind.Ok, "ön koşul: Evet");
        var payment = await kit.ReadDbAsync(db => db.Payments.AsNoTracking()
            .Where(p => p.BankTransactionId == tx).Select(p => p.Id).SingleAsync());
        var steps = await kit.ReadDbAsync(db => db.PaymentShipmentSteps.AsNoTracking().Include(s => s.Orders)
            .Where(s => s.PaymentId == payment).OrderBy(s => s.CustomerKey).ToListAsync());
        return new Confirmed(tx, payment, steps);
    }

    /// <summary>Gelen havale ve <c>Awaiting</c> eşleşme satırı (revizyon 1, öneri yok); hareketin Id'si.</summary>
    private static async Task<Guid> TransferAsync(Kit kit, decimal amount)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var tx = new BankTransaction
        {
            Id = Guid.NewGuid(), LicenseId = kit.LicenseId, ObifinId = Random.Shared.NextInt64(1, 1_000_000_000), ObifinAccountId = 1,
            BankaKodu = "qnb", Direction = BankTransactionDirection.Incoming, Amount = amount, Currency = "TL", OccurredAt = at,
            Description = $"EFT {Guid.NewGuid():N}", TransactionCode = "FT", FetchedAt = at,
        };
        await kit.WithDbAsync(db =>
        {
            db.BankTransactions.Add(tx);
            db.PaymentMatches.Add(new PaymentMatch
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, BankTransactionId = tx.Id, Status = PaymentMatchStatus.NoProposal,
                Layer = PaymentMatchLayer.None, Decision = PaymentMatchDecision.Awaiting, DecisionRevision = 1,
                DecidedVia = BankDecisionSurface.Sink, MatcherVersion = PaymentMatcher.PersonLevelVersion, CreatedAt = at, UpdatedAt = at,
            });
            return Task.CompletedTask;
        });
        return tx.Id;
    }

    /// <summary>Kiracının verilen roldeki operatörünü açar; jetonunu taşıyan istemci. Giriş bilgisi üretilir. Eleman göçteki gibi
    /// rolünün eski bölümleriyle açık seçimle davet edilir; istemci güncel paneldir.</summary>
    private Task<HttpClient> OperatorClientAsync(HttpClient owner, string role) =>
        OperatorClientAsync(owner, OperatorPanelTestKit.MigratedPermissions(role), role);

    private async Task<HttpClient> OperatorClientAsync(HttpClient owner, string[] permissions, string role = OperatorRoles.Staff)
    {
        var email = $"op-{Guid.NewGuid():N}@example.com";
        var credential = $"pw-{Guid.NewGuid():N}";
        (await owner.PostAsJsonAsync("/api/panel/operators",
                new { email, name = "Operatör", password = credential, role, permissions }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var client = _factory.CreateClient().WithCurrentPanel();
        var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = credential });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", doc.RootElement.GetProperty("token").GetString());
        return client;
    }

    /// <summary>Kendi ödemesiyle seçimsiz bağlı adım (<c>BoundNeedsDecision(OrdersChanged)</c>, jeton 0): devredilmiş yayında iki 100'lük
    /// sipariş adımın kurduğu bağla yeni bir dosyada (sürüm 1, <c>Pending</c>, 200); adım, dosya ve ödeme.</summary>
    private static async Task<(Guid Step, Guid File, Guid Payment)> DecideStepAsync(Kit kit, Guid customer)
    {
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var orders = new List<Order>();
        for (var i = 0; i < 2; i++) orders.Add(await RunnerSeed.OrderAsync(kit, session, Hex(customer), 100m));
        var payment = await RunnerSeed.PaymentAsync(kit, 200m);
        var step = await RunnerSeed.BoundStepAsync(kit, payment, Hex(customer), Guid.NewGuid(), orders, DateTimeOffset.UtcNow.AddHours(-1));
        var file = (await kit.OrderAsync(orders[0].Id)).ShipmentId!.Value;
        await kit.WithDbAsync(async db =>
        {
            var tracked = await db.PaymentShipmentSteps.SingleAsync(s => s.Id == step);
            (tracked.State, tracked.Reason, tracked.NextAttemptAt) =
                (PaymentShipmentStepState.BoundNeedsDecision, PaymentShipmentStepReason.OrdersChanged, null);
            (await db.Shipments.SingleAsync(s => s.Id == file)).CumulativeAmount = 200m;
        });
        return (step, file, payment);
    }

    /// <summary><c>decide</c> ucuna gövdeyi gönderir; User-Agent verilirse onunla (WPF sürümü sahibin yüzeyini <c>Wpf</c> yapar).</summary>
    private static async Task<HttpResponseMessage> PostDecideAsync(HttpClient client, Guid stepId, object body, string? userAgent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Route}/{stepId}/decide")
        {
            Content = JsonContent.Create(body, body.GetType()),
        };
        if (userAgent is not null) request.Headers.UserAgent.ParseAdd(userAgent);
        return await client.SendAsync(request);
    }

    private static async Task<(string? Title, string? Detail)> ProblemAsync(HttpResponseMessage resp)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("title").GetString(), doc.RootElement.GetProperty("detail").GetString());
    }

    private static async Task<ShippingStepListDto> ListAsync(HttpClient client, string query = "?state=pending")
    {
        var resp = await client.GetAsync(Route + query);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<ShippingStepListDto>())!;
    }

    private static async Task<ShippingCandidatesDto> CandidatesAsync(HttpClient client, Guid stepId)
    {
        var resp = await client.GetAsync($"{Route}/{stepId}/candidates");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<ShippingCandidatesDto>())!;
    }

    private static async Task<BankCountDto> CountAsync(HttpClient client)
    {
        var resp = await client.GetAsync("/api/panel/bank-transfers/count");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<BankCountDto>())!;
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage resp)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("title").GetString();
    }

    private static string Hex(Guid customer) => customer.ToString("N");

    /// <summary>Üretilmiş YouTube kanal kimliği: <c>UC</c> + 22 karakter.</summary>
    private static string NewChannelId() => "UC" + $"{Guid.NewGuid():N}"[..22];

    private static string NewLetters(int length) =>
        new(Enumerable.Range(0, length).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());

    /// <summary>Üretilmiş kullanıcı adı.</summary>
    private static string NewUsername() => $"alici_{NewLetters(10)}";
}
