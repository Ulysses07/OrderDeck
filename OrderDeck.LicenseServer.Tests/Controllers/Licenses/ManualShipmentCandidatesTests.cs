using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

public sealed class ManualShipmentCandidatesTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Aday_ucu_yalniz_kendi_canli_ve_devredilmis_siparisleri_surumleriyle_okur()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        var seenAt = DateTimeOffset.UtcNow.AddHours(-1);
        await kit.SeedReplicaAsync(kit.ReplicaId, seenAt);
        var customerId = Guid.NewGuid();
        var customer = customerId.ToString("N");
        var own = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Live, owner: kit.ReplicaId);
        var other = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Live);
        var released = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        var live = await RunnerSeed.OrderAsync(kit, own, customer, 100m, o => o.SyncVersion = 7);
        var handedOver = await RunnerSeed.OrderAsync(kit, released, customer, 200m, o => o.IsShippingFee = true);
        await RunnerSeed.OrderAsync(kit, other, customer, 300m);
        await RunnerSeed.OrderAsync(kit, released, customer, 400m, o => o.OriginReplicaId = null);
        await RunnerSeed.OrderAsync(kit, null, customer, 500m);
        await RunnerSeed.OrderAsync(kit, own, customer, 600m, o => o.CancelledAt = seenAt);
        await RunnerSeed.OrderAsync(kit, own, customer, 700m, o => o.IsTentativeBackup = true);
        await RunnerSeed.OrderAsync(kit, own, customer, 800m, o => o.ShipmentId = Guid.NewGuid());
        await RunnerSeed.OrderAsync(kit, own, RunnerSeed.NewCustomer(), 900m);

        using var response = await PostAsync(kit.Client, kit.LicenseId, customer, kit.ReplicaId);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        json.EnumerateObject().Select(p => p.Name).Should().Equal("orders", "canSuggestSelection");
        var orders = json.GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("orderId").GetGuid());
        orders.Keys.Should().BeEquivalentTo([live.Id, handedOver.Id]);
        orders[live.Id].GetProperty("version").GetInt32().Should().Be(7);
        orders[live.Id].GetProperty("sessionId").GetGuid().Should().Be(own);
        orders[handedOver.Id].GetProperty("sessionId").GetGuid().Should().Be(released);
        orders[live.Id].EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo(["orderId", "version", "sessionId", "paidRequest"]);
        orders.Values.Should().OnlyContain(o => o.GetProperty("paidRequest").ValueKind == JsonValueKind.False,
            "bu müşterinin ilk isteğinden önceki siparişler ön işarete uygun");
        (await kit.ReadDbAsync(db => db.WpfReplicas.Where(r => r.LicenseId == kit.LicenseId).Select(r => r.LastSeenAt)
            .SingleAsync())).Should().Be(seenAt);
        (await kit.ReadDbAsync(db => db.SalesCommandLogs.CountAsync(r => r.LicenseId == kit.LicenseId))).Should().Be(0);
        (await kit.OrderAsync(live.Id)).ShipmentId.Should().BeNull();
    }

    [Fact]
    public async Task Eski_ham_musteri_anahtari_baglanabilir_adaylari_odeme_kaniti_olmadan_dondurur()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        await kit.SeedReplicaAsync(kit.ReplicaId, DateTimeOffset.UtcNow);
        var customer = $"Yerel/Alıcı+{Guid.NewGuid():N}";
        var session = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Live, owner: kit.ReplicaId);
        var eligible = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        await RunnerSeed.OrderAsync(kit, session, customer, 200m, o => o.OriginReplicaId = null);

        var json = await ReadAsync(kit, customer);
        var orders = json.GetProperty("orders").EnumerateArray();
        var row = orders.Should().ContainSingle().Subject;
        row.GetProperty("orderId").GetGuid().Should().Be(eligible.Id);
        row.GetProperty("version").GetInt32().Should().Be(eligible.SyncVersion);
        row.GetProperty("sessionId").GetGuid().Should().Be(session);
        row.GetProperty("paidRequest").ValueKind.Should().Be(JsonValueKind.Null);
        json.GetProperty("canSuggestSelection").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Oneri_icin_kisinin_asillari_ve_kopyalarindaki_butun_bagsizlar_aday_olmali()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        var now = DateTimeOffset.UtcNow;
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        var canonical = Guid.NewGuid();
        var member = Guid.NewGuid();
        var alias = Guid.NewGuid();
        await kit.SeedProjectionAsync(canonical);
        await kit.SeedProjectionAsync(member);
        await kit.SeedProjectionAsync(alias, mergedInto: member);
        await kit.WithDbAsync(async db =>
        {
            var group = Guid.NewGuid().ToString("N");
            var primary = await db.WpfCustomerProjections.SingleAsync(p => p.Id == canonical);
            var linked = await db.WpfCustomerProjections.SingleAsync(p => p.Id == member);
            primary.GroupId = linked.GroupId = group;
            linked.Platform = "tiktok";
        });
        var customer = canonical.ToString("N");
        var live = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Live, owner: kit.ReplicaId);
        await RunnerSeed.OrderAsync(kit, live, customer, 100m);
        await SuggestionAsync(true, "kişinin bütün bağsızları aday");

        var legacy = await RunnerSeed.OrderAsync(kit, live, customer, 100m, o => o.OriginReplicaId = null);
        await SuggestionAsync(false, "aynı satırda kaynağı bilinmeyen bağsız sipariş var");
        await CancelAsync(legacy.Id);

        var handingOver = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.HandingOver);
        await RunnerSeed.OrderAsync(kit, handingOver, customer, 100m);
        await SuggestionAsync(false, "başka kopyanın yayını henüz devredilmedi");
        await kit.WithDbAsync(async db => (await db.StreamSessions.SingleAsync(s => s.Id == handingOver)).ReleasedAt = now);
        await SuggestionAsync(true, "devirden sonra ikinci sipariş de aday");

        // Kişi kapsamı (spec 2026-12-21 §6): öbür üyenin ve kopyasının bağsız siparişi artık adaydır, öneriyi kapatmaz.
        var otherPlatform = await RunnerSeed.OrderAsync(kit, live, member.ToString("N"), 100m, o => o.Platform = "tiktok");
        await SuggestionAsync(true, "öbür platformun asıl müşteri satırındaki bağsız sipariş de aday");
        var memberLegacy = await RunnerSeed.OrderAsync(kit, live, member.ToString("N"), 100m, o => o.OriginReplicaId = null);
        await SuggestionAsync(false, "öbür üyede kaynağı bilinmeyen bağsız sipariş var");
        await CancelAsync(memberLegacy.Id);
        await CancelAsync(otherPlatform.Id);

        var aliasOrder = await RunnerSeed.OrderAsync(kit, live, alias.ToString("N"), 100m);
        await SuggestionAsync(true, "öbür asıl kaydın kopyasındaki bağsız sipariş de aday");
        var aliasLegacy = await RunnerSeed.OrderAsync(kit, live, alias.ToString("N"), 100m, o => o.OriginReplicaId = null);
        await SuggestionAsync(false, "öbür asıl kaydın kopyasında kaynağı bilinmeyen bağsız sipariş var");
        await CancelAsync(aliasLegacy.Id);
        await CancelAsync(aliasOrder.Id);
        await SuggestionAsync(true, "iptal edilen siparişler öneriyi engellemez");

        async Task SuggestionAsync(bool expected, string because)
        {
            var json = await ReadAsync(kit, customer, PersonUa);
            json.GetProperty("canSuggestSelection").GetBoolean().Should().Be(expected, because);
        }

        Task CancelAsync(Guid id) => kit.WithDbAsync(async db => (await db.Orders.SingleAsync(o => o.Id == id)).CancelledAt = now);
    }

    [Fact]
    public async Task Tahsis_ve_tam_bakiye_kapanisi_siparise_islenir_geri_alma_kalani_acar()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        var now = DateTimeOffset.UtcNow;
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        var canonical = Guid.NewGuid();
        var copy = Guid.NewGuid();
        await kit.SeedProjectionAsync(canonical);
        await kit.SeedProjectionAsync(copy, mergedInto: canonical);
        var customer = canonical.ToString("N");
        var released = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        var balanceSession = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        var allocated = await RunnerSeed.OrderAsync(kit, released, customer, 100m);
        var balancePaid = await RunnerSeed.OrderAsync(kit, balanceSession, customer, 100m);
        var neverRequested = await RunnerSeed.OrderAsync(kit, balanceSession, customer, 200m);
        var allocationRecord = await RunnerSeed.RequestAsync(kit, customer, released, [allocated], 0m, now.AddHours(-5));
        var balanceRecord = await RunnerSeed.RequestAsync(kit, customer, balanceSession, [balancePaid], 0m, now.AddHours(-5));
        await kit.WithDbAsync(async db =>
        {
            var record = await db.PaymentRequestRecords.SingleAsync(r => r.Id == balanceRecord);
            (record.AppliedAmount, record.NetAmount, record.FullyFromBalance) = (100m, 0m, true);
        });
        var payment = await RunnerSeed.PaymentAsync(kit, 100m);
        await RunnerSeed.AllocateAsync(kit, payment, allocationRecord, 100m, now.AddHours(-3));

        var first = await ReadAsync(kit, copy.ToString("N"));
        Mark(first, allocated.Id).GetBoolean().Should().BeTrue();
        Mark(first, balancePaid.Id).GetBoolean().Should().BeTrue();
        Mark(first, neverRequested.Id).GetBoolean().Should().BeFalse();

        await kit.WithDbAsync(async db =>
            (await db.PaymentExpectationAllocations.SingleAsync(a => a.ExpectationId == allocationRecord)).ReversedAt = now);

        var second = await ReadAsync(kit, copy.ToString("N"));
        Mark(second, allocated.Id).GetBoolean().Should().BeFalse();
        Mark(second, balancePaid.Id).GetBoolean().Should().BeTrue();
        (await kit.OrderAsync(allocated.Id)).SyncVersion.Should().Be(allocated.SyncVersion);
    }

    [Fact]
    public async Task Kanit_ayni_kapsamin_tahsisli_vazgecilen_kaydini_sayar_bilinmeyen_kalani_bos_birakir()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        var now = DateTimeOffset.UtcNow;
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        var customer = RunnerSeed.NewCustomer();
        var copy = Guid.NewGuid();
        await kit.SeedProjectionAsync(Guid.Parse(customer));
        await kit.SeedProjectionAsync(copy, mergedInto: Guid.Parse(customer));
        var session = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var original = await RunnerSeed.RequestAsync(kit, copy.ToString("N"), session, [], 0m, now.AddHours(-6));
        var payment = await RunnerSeed.PaymentAsync(kit, 100m);
        await RunnerSeed.AllocateAsync(kit, payment, original, 100m, now.AddHours(-5));
        await RunnerSeed.RequestAsync(kit, customer, session, [order], 0m, now.AddHours(-4));
        var other = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var unknown = await RunnerSeed.RequestAsync(kit, customer, Guid.NewGuid(), [other], 0m, now.AddHours(-2));
        await kit.WithDbAsync(async db =>
        {
            var abandoned = await db.PaymentRequestRecords.SingleAsync(r => r.Id == original);
            abandoned.State = PaymentRequestState.Abandoned;
            abandoned.ScopeKey = "session:" + session.ToString("N").ToUpperInvariant();
            var record = await db.PaymentRequestRecords.SingleAsync(r => r.Id == unknown);
            record.TotalBeforeBalance = record.NetAmount = null;
        });

        var json = await ReadAsync(kit, customer);
        Mark(json, order.Id).GetBoolean().Should().BeTrue();
        Mark(json, other.Id).ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Okuma_tavani_disindaki_gecmis_istek_bos_kanit_yeni_siparis_false_doner()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        var now = DateTimeOffset.UtcNow;
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        var customerId = Guid.NewGuid();
        var customer = customerId.ToString("N");
        var session = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        var old = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var neverRequested = await RunnerSeed.OrderAsync(kit, session, customer, 200m);
        await RunnerSeed.RequestAsync(kit, customer, session, [old], 0m, now.AddYears(-1));
        var payment = await RunnerSeed.PaymentAsync(kit, 200m);
        await RunnerSeed.StepAsync(kit, payment, customer, [new RunnerSeed.Row(neverRequested.Id, 200m)]);

        var first = await ReadAsync(kit, customer);
        Mark(first, old.Id).GetBoolean().Should().BeFalse("eski kayıt okuma kapsamındayken kalan biliniyor");

        for (var i = 0; i < PaymentExpectationReader.MaxScopes; i++)
        {
            var newerSession = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
            await RunnerSeed.RequestAsync(kit, customer, newerSession, [], 0m, now.AddMinutes(-60 - i));
        }

        var capped = await ReadAsync(kit, customer);
        Mark(capped, old.Id).ValueKind.Should().Be(JsonValueKind.Null, "kayıt var fakat süresi dolmuş kapsam okuma tavanının dışında");
        Mark(capped, neverRequested.Id).GetBoolean().Should().BeFalse("bekleyen kargo adımı bir ödeme isteği kaydı değildir");
    }

    [Fact]
    public async Task Lisans_ve_kopya_yalitimi_bos_yanit_ve_state_yetenegi()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        var other = await SalesCommandTestKit.CreateAsync(factory);
        var off = await kit.SecondLicenseAsync(SalesSyncMode.Off);
        var now = DateTimeOffset.UtcNow;
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        await other.SeedReplicaAsync(other.ReplicaId, now);
        await off.SeedReplicaAsync(off.ReplicaId, now);
        var customer = Guid.NewGuid().ToString("N");
        var otherSession = await other.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        await RunnerSeed.OrderAsync(other, otherSession, customer, 100m);

        using var get = await kit.Client.GetAsync(Url(kit.LicenseId));
        get.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        var empty = await ReadAsync(kit, customer);
        empty.GetProperty("orders").GetArrayLength().Should().Be(0);
        await RejectAsync(PostAsync(kit.Client, other.LicenseId, customer, other.ReplicaId), HttpStatusCode.NotFound);
        await RejectAsync(PostAsync(kit.Client, kit.LicenseId, customer, other.ReplicaId), HttpStatusCode.NotFound);
        await RejectAsync(PostAsync(kit.Client, kit.LicenseId, customer, Guid.NewGuid()), HttpStatusCode.NotFound);
        await RejectAsync(PostAsync(kit.Client, kit.LicenseId, " ", kit.ReplicaId), HttpStatusCode.BadRequest, "invalid-request");
        await RejectAsync(PostAsync(kit.Client, kit.LicenseId, new string('x', AttachShipmentCommandHandler.MaxCustomerIdLength + 1), kit.ReplicaId),
            HttpStatusCode.BadRequest, "invalid-request");
        await RejectAsync(PostAsync(kit.Client, kit.LicenseId, customer, Guid.Empty), HttpStatusCode.BadRequest, "invalid-request");
        await RejectAsync(PostAsync(kit.Client, off.LicenseId, customer, off.ReplicaId), HttpStatusCode.Conflict, "mode-off");

        var state = await kit.Client.GetFromJsonAsync<JsonElement>($"/api/v1/licenses/{kit.LicenseId:D}/sales/state");
        state.GetProperty("supportsShipmentSubset").GetBoolean().Should().BeTrue();
        state.GetProperty("supportsManualShipmentCandidateProof").GetBoolean().Should().BeTrue();
        await RejectAsync(kit.Client.GetAsync($"/api/v1/licenses/{other.LicenseId:D}/sales/state"), HttpStatusCode.NotFound);
        (await kit.ReadDbAsync(db => db.WpfReplicas.CountAsync(r => r.LicenseId == kit.LicenseId))).Should().Be(1);

        static async Task RejectAsync(Task<HttpResponseMessage> pending, HttpStatusCode status, string? title = null)
        {
            using var response = await pending;
            response.StatusCode.Should().Be(status);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            json.TryGetProperty("orders", out _).Should().BeFalse();
            json.TryGetProperty("supportsManualShipmentCandidateProof", out _).Should().BeFalse();
            if (title is not null) json.GetProperty("title").GetString().Should().Be(title);
        }
    }

    [Fact]
    public async Task Tavan_asildiginda_kismi_aday_listesi_donmez()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        await kit.SeedReplicaAsync(kit.ReplicaId, DateTimeOffset.UtcNow);
        var customer = Guid.NewGuid();
        var released = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        await kit.SeedOrdersAsync(released, SalesCommandService.MaxSetOrders + 1, o => o.CustomerId = customer.ToString("N"));

        using var response = await PostAsync(kit.Client, kit.LicenseId, customer.ToString("N"), kit.ReplicaId);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        json.GetProperty("title").GetString().Should().Be("too-many-candidates");
        json.TryGetProperty("orders", out _).Should().BeFalse();
    }

    // ── Kişi kapsamı (spec 2026-12-21 §6, §8; plan Görev 2) ───────────────────

    private const string PersonUa = "OrderDeck-WPF/0.9.16";
    private const string RowUa = "OrderDeck-WPF/0.9.15";

    private static async Task<Guid> SeedMemberAsync(SalesCommandTestKit kit, string? groupId, string? phone = null, bool purged = false)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await kit.WithDbAsync(db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = kit.LicenseId, Platform = "instagram", Username = $"p{Guid.NewGuid():N}",
                GroupId = groupId, Phone = phone, UpdatedAt = now, PurgedAt = purged ? now.AddMinutes(-30) : null,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private static List<Guid> CandidateIds(JsonElement json) =>
        json.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("orderId").GetGuid()).ToList();

    [Fact]
    public async Task Kisi_kumesi_aday_doner()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        await kit.SeedReplicaAsync(kit.ReplicaId, DateTimeOffset.UtcNow);
        var g = $"g-{Guid.NewGuid():N}";
        var a = await SeedMemberAsync(kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(kit, g);
        var released = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        var ofA = await RunnerSeed.OrderAsync(kit, released, a.ToString("N"), 100m);
        var ofB = await RunnerSeed.OrderAsync(kit, released, b.ToString("N"), 200m);
        await RunnerSeed.OrderAsync(kit, released, RunnerSeed.NewCustomer(), 300m);

        var json = await ReadAsync(kit, a.ToString("N"), PersonUa);

        CandidateIds(json).Should().BeEquivalentTo([ofA.Id, ofB.Id], "A'dan açılan kişinin adayları B'ninkileri de içerir");
        json.GetProperty("canSuggestSelection").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Guid_olmayan_anahtar_tek_satirdir()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        await kit.SeedReplicaAsync(kit.ReplicaId, DateTimeOffset.UtcNow);
        var customer = $"yerel-{Guid.NewGuid():N}";
        var released = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        var own = await RunnerSeed.OrderAsync(kit, released, customer, 100m);
        await RunnerSeed.OrderAsync(kit, released, $"yerel-{Guid.NewGuid():N}", 100m);

        var json = await ReadAsync(kit, customer, PersonUa);

        CandidateIds(json).Should().Equal(own.Id);
        json.GetProperty("canSuggestSelection").GetBoolean().Should().BeFalse("GUID'siz anahtarda ödeme kanıtı okunmaz");
    }

    [Fact]
    public async Task Silinmis_uyenin_acik_siparisi_aday_ve_on_isareti_kapatmaz()
    {
        // A3: gruplu kişide silinmiş B'nin bağsız siparişi adaydır (bağlanır); adaylar tam olduğu için ön işaret açık.
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        await kit.SeedReplicaAsync(kit.ReplicaId, DateTimeOffset.UtcNow);
        var g = $"g-{Guid.NewGuid():N}";
        var a = await SeedMemberAsync(kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(kit, g, purged: true);
        var released = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        var ofA = await RunnerSeed.OrderAsync(kit, released, a.ToString("N"), 100m);
        var ofB = await RunnerSeed.OrderAsync(kit, released, b.ToString("N"), 200m);

        var json = await ReadAsync(kit, a.ToString("N"), PersonUa);

        CandidateIds(json).Should().BeEquivalentTo([ofA.Id, ofB.Id]);
        json.GetProperty("canSuggestSelection").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Surum_0915_satir_adaylari_alir()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        await kit.SeedReplicaAsync(kit.ReplicaId, DateTimeOffset.UtcNow);
        var g = $"g-{Guid.NewGuid():N}";
        var a = await SeedMemberAsync(kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(kit, g);
        var released = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        var ofA = await RunnerSeed.OrderAsync(kit, released, a.ToString("N"), 100m);
        await RunnerSeed.OrderAsync(kit, released, b.ToString("N"), 200m);
        var copy = Guid.NewGuid();
        await kit.SeedProjectionAsync(copy, mergedInto: a);
        var ofCopy = await RunnerSeed.OrderAsync(kit, released, copy.ToString("N"), 50m);

        CandidateIds(await ReadAsync(kit, a.ToString("N"), RowUa)).Should().Equal([ofA.Id],
            "bugünkü bağlama satır kapsamı yalnız asıl kaydın anahtarıdır; kopya anahtarlı sipariş aday değil");
        CandidateIds(await ReadAsync(kit, a.ToString("N"))).Should().Equal([ofA.Id], "sürümü bilinmeyen istemci de satır kapsamı");
        CandidateIds(await ReadAsync(kit, a.ToString("N"), PersonUa)).Should().Contain(ofCopy.Id,
            "kişi kapsamında kopya anahtarlı sipariş adaydır");
    }

    [Fact]
    public async Task Satir_kapsaminda_on_isaret_bugunku_gibi_grubun_butun_bagsizlarina_bakar()
    {
        // Spec §12: 0.9.15 ve sürümü bilinmeyen istemci bugünkü davranışta kalır. Adaylar tek satırdır, fakat ön işaret
        // bugünkü gibi ödeme kişisinin (grubun bütün üyeleri ve kopyaları) bağsızlarına bakar.
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        var now = DateTimeOffset.UtcNow;
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        var g = $"g-{Guid.NewGuid():N}";
        var a = await SeedMemberAsync(kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(kit, g);
        var bCopy = Guid.NewGuid();
        await kit.SeedProjectionAsync(bCopy, mergedInto: b);
        var customer = a.ToString("N");
        var live = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Live, owner: kit.ReplicaId);
        await RunnerSeed.OrderAsync(kit, live, customer, 100m);
        await SuggestionAsync(true, "satırın bütün bağsızları aday");

        var ofB = await RunnerSeed.OrderAsync(kit, live, b.ToString("N"), 100m);
        await SuggestionAsync(false, "öbür üyenin bağsız siparişi satır kapsamında aday değil");
        await CancelAsync(ofB.Id);

        var ofCopy = await RunnerSeed.OrderAsync(kit, live, bCopy.ToString("N"), 100m);
        await SuggestionAsync(false, "öbür üyenin kopyasındaki bağsız sipariş de kapsama girer");
        await CancelAsync(ofCopy.Id);
        await SuggestionAsync(true, "iptal edilen siparişler öneriyi engellemez");

        async Task SuggestionAsync(bool expected, string because)
        {
            foreach (var ua in new string?[] { null, RowUa })
            {
                var json = await ReadAsync(kit, customer, ua);
                json.GetProperty("canSuggestSelection").GetBoolean().Should().Be(expected, $"{because} (UA {ua ?? "yok"})");
            }
        }

        Task CancelAsync(Guid id) => kit.WithDbAsync(async db => (await db.Orders.SingleAsync(o => o.Id == id)).CancelledAt = now);
    }

    [Fact]
    public async Task Gruplu_kisi_isteginin_kaniti_satir_ve_kisi_kapsaminda_ayni()
    {
        var kit = await SalesCommandTestKit.CreateAsync(factory);
        var now = DateTimeOffset.UtcNow;
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        var g = $"g-{Guid.NewGuid():N}";
        var a = await SeedMemberAsync(kit, g, TestPhone.NewE164());
        var b = await SeedMemberAsync(kit, g);
        var customer = a.ToString("N");
        var released = await kit.SeedSessionAsync(SalesCommandTestKit.Phase.Released);
        var ofA = await RunnerSeed.OrderAsync(kit, released, customer, 100m);
        var ofB = await RunnerSeed.OrderAsync(kit, released, b.ToString("N"), 200m);
        // Kişinin isteği B'nin kartından gönderildi: kaydın tek üyesi B, siparişleri A'nınkini de içerir.
        var record = await RunnerSeed.RequestAsync(kit, b.ToString("N"), released, [ofA, ofB], 0m, now.AddHours(-5));
        await kit.WithDbAsync(async db =>
        {
            var row = await db.PaymentRequestRecords.SingleAsync(r => r.Id == record);
            row.PersonKey = PaymentPersonKey.ForCanonical(b, g);
            row.PersonKeyHash = PaymentPersonKey.Hash(row.PersonKey);
        });
        var payment = await RunnerSeed.PaymentAsync(kit, 300m);
        await RunnerSeed.AllocateAsync(kit, payment, record, 300m, now.AddHours(-3));

        var person = await ReadAsync(kit, customer, PersonUa);
        Mark(person, ofA.Id).ValueKind.Should().Be(JsonValueKind.True, "kişinin isteği tam ödendi");
        foreach (var ua in new string?[] { null, RowUa })
            Mark(await ReadAsync(kit, customer, ua), ofA.Id).ValueKind.Should().Be(JsonValueKind.True,
                $"satır kapsamında da ödeme kişisi bugünkü gibi bütün grup (UA {ua ?? "yok"})");
    }

    private static JsonElement Mark(JsonElement response, Guid orderId) => response.GetProperty("orders").EnumerateArray()
        .Single(o => o.GetProperty("orderId").GetGuid() == orderId).GetProperty("paidRequest");

    private static string Url(Guid licenseId) => $"/api/v1/licenses/{licenseId:D}/sales/manual-shipment-candidates";

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Guid licenseId, string customerId, Guid replicaId) =>
        client.PostAsJsonAsync(Url(licenseId), new { customerId, replicaId });

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, Guid licenseId, string customerId, Guid replicaId, string userAgent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url(licenseId))
        {
            Content = JsonContent.Create(new { customerId, replicaId }),
        };
        request.Headers.UserAgent.ParseAdd(userAgent);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadAsync(SalesCommandTestKit kit, string customerId, string? userAgent = null)
    {
        using var response = userAgent is null
            ? await PostAsync(kit.Client, kit.LicenseId, customerId, kit.ReplicaId)
            : await PostAsync(kit.Client, kit.LicenseId, customerId, kit.ReplicaId, userAgent);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
