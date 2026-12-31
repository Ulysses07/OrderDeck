using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Shoppers;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.PaymentRequestTestKit;
using SalesKit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmeden sonra kopyaya (T) yazılmış ödeme isteği ve banka kararı asıl kişiden (R) bulunur (yazım hatası düzeltme
/// spec'i 2026-12-22 §6 "Ödeme isteği ve banka kararı"; plan Görev 3). Birleştirme <c>PaymentRequestRecords</c>,
/// <c>PaymentRequestMembers</c> ve <c>BankDecisionEvents</c>'i yeniden yazmaz; kural, her okuyucunun kopyayı (<c>MergedIntoId</c>
/// zinciri) çözmesi ya da kişiye hiç bakmamasıdır. Her test: T'ye yazılmış kayıt, <c>T.MergedIntoId = R</c>, okuma R ile.
/// <list type="bullet">
///   <item>Beklenti okuması: üye araması kopyalarla, ayrıntının üyeleri ve siparişlerin müşterisi asıl kayda çözülür.</item>
///   <item>Elle gir'in sipariş kanıtı: arama kümesi asıl kaydın kopyalarıyla.</item>
///   <item>Tahsis yazıcısının kapsam kümesi: kaydın üyesi asıl kayda, kişi kopyalarıyla.</item>
///   <item><c>begin</c>'in öncül araması ve liste ucu: üyeler kopyalarıyla.</item>
///   <item>Banka kararı: olay T'nin Id'siyle kalır, KVKK silmesinin arama kümesi R'den kopyasına ulaşır.</item>
/// </list>
/// Geri almanın yeniden sorması (<c>ShortageTracker</c>) InMemory'dedir (<c>ShortageTrackerTests.Person.cs</c>). Gerçek SQL Server:
/// okumaların SQL'e çevrilmesi ve harmanlı eşitlik burada sınanır. Kimlikler üretilir, kişisel veri yoktur.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class MergedCopyReadersRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private Factory _factory = null!;
    private Kit _kit = null!;

    public MergedCopyReadersRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _factory = new Factory(await _sql.CreateDatabaseAsync());
        _kit = await Kit.CreateAsync(_factory);
    }

    public Task DisposeAsync()
    {
        _kit.Sales.Client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Beklenti okuması (<see cref="PaymentExpectationReader.ReadAsync"/>): T'ye yazılmış kira kaydı (iki sipariş, üyesi ve sahibi T)
    /// R'nin okumasında tek satırdır. Siparişler de T'de kalır (yalnız <c>MergedIntoId</c> yazıldı): ayrıntının üyesi ve siparişlerin
    /// müşterisi R'ye çözülmeseydi kayıt iki kişiye kesişen (güvenilmez) sayılır, siparişler kişiden düşmüş görünürdü.
    /// </summary>
    [Fact]
    public async Task Beklenti_okumasi_T_ye_yazilmis_istegi_R_den_bulur()
    {
        var (wrong, real) = await PairAsync();
        var session = await _kit.SeedReleasedSessionAsync();
        var orders = new List<Order>
        {
            await _kit.SeedOrderAsync(wrong, 100m, session),
            await _kit.SeedOrderAsync(wrong, 100m, session),
        };
        var record = await RunnerSeed.RequestAsync(_kit.Sales, wrong, session, orders, 80m, DateTimeOffset.UtcNow.AddHours(-2));
        await _kit.MergeAsync(wrong, into: real);

        var read = await ReadAsync(real);

        read.Person.Members.Should().BeEquivalentTo(new[] { Guid.ParseExact(real, "N") });
        read.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { RecordId = record, Unreliable = false },
            "kayıt T'nin kopyasıyla bulunur; üyesi R'ye çözülür, iki kişiye kesişmez");
        read.Facts[record].DroppedOrders.Should().Be(0, "T'deki siparişler R'ye çözülür, kişiden çıkmış sayılmaz");
    }

    /// <summary>
    /// Elle gir'in sipariş kanıtı (<c>sales/manual-shipment-candidates</c>, satır kapsamı: arama kümesi
    /// <c>PaymentPersonResolver.WithCopiesAsync</c>): siparişi T'ye istenmiş ve ödenmiş kayıt, düzeltme siparişi R'ye taşıdıktan sonra
    /// R ile okununca kaydı bulur ve isteği ödenmiş sayar. Kayıt bulunmasaydı kanıt boş (bilinmiyor) dönerdi.
    /// </summary>
    [Fact]
    public async Task Siparis_kaniti_T_uyeli_kayitla_calisir()
    {
        var (wrong, real) = await PairAsync();
        await _kit.Sales.SeedReplicaAsync(_kit.Sales.ReplicaId, DateTimeOffset.UtcNow);
        var session = await _kit.SeedReleasedSessionAsync();
        var order = await _kit.SeedOrderAsync(wrong, 100m, session);
        var record = await RunnerSeed.RequestAsync(_kit.Sales, wrong, session, [order], 0m, DateTimeOffset.UtcNow.AddHours(-2));
        await RunnerSeed.AllocateAsync(_kit.Sales, await RunnerSeed.PaymentAsync(_kit.Sales, 100m), record, 100m,
            DateTimeOffset.UtcNow.AddHours(-1));
        await FixAsync(wrong, real);
        (await _kit.Sales.OrderAsync(order.Id)).CustomerId.Should().Be(real, "ön koşul: düzeltme siparişi R'ye taşıdı");
        (await RunnerSeed.RemainingAsync(_factory, _kit.Sales, real, record)).Should().Be(0m, "ön koşul: istek ödendi");

        var row = (await CandidatesAsync(real)).Should().ContainSingle().Subject;

        row.GetProperty("orderId").GetGuid().Should().Be(order.Id);
        row.GetProperty("paidRequest").ValueKind.Should().Be(JsonValueKind.True,
            "kanıt okuması T üyeli kaydı R'nin kopyasıyla bulur ve ödenmiş sayar");
    }

    /// <summary>
    /// Tahsis yazıcısının kapsam kümesi (<see cref="PaymentAllocationWriter.ScopeRecordsAsync"/>): aynı yayında T'ye yazılmış kayıt ile
    /// R'nin kendi kaydı tek kişi×kapsamdır. T'nin kaydından kurulan küme R'nin kaydını da (üye asıl kayda çözülür), R'nin kaydından
    /// kurulan küme T'nin kaydını da (kopyalarla arama) içerir; başka kapsamdaki kayıt ikisine de girmez.
    /// </summary>
    [Fact]
    public async Task Tahsis_yazicisinin_kapsam_kumesi_T_nin_kaydini_icerir()
    {
        var (wrong, real) = await PairAsync();
        var scope = Kit.SessionScope(await _kit.SeedReleasedSessionAsync());
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        var ofWrong = await _kit.SeedRecordAsync("c:" + wrong, [wrong], PaymentRequestKind.Lease, PaymentRequestState.Delivered,
            at, at.AddMinutes(1), netAmount: 300m, scopeKey: scope, version: 2);
        var ofReal = await _kit.SeedRecordAsync("c:" + real, [real], PaymentRequestKind.Lease, PaymentRequestState.Delivered,
            at.AddHours(1), at.AddHours(1).AddMinutes(1), netAmount: 300m, scopeKey: scope, version: 1);
        await _kit.SeedRecordAsync("c:" + real, [real], PaymentRequestKind.Lease, PaymentRequestState.Delivered,
            at.AddHours(2), at.AddHours(2).AddMinutes(1), netAmount: 300m, scopeKey: Kit.Cumulative);
        await _kit.MergeAsync(wrong, into: real);

        using var di = _factory.Services.CreateScope();
        var writer = di.ServiceProvider.GetRequiredService<PaymentAllocationWriter>();
        var both = new[] { new RecordToken(ofWrong.Id, 2), new RecordToken(ofReal.Id, 1) };

        (await writer.ScopeRecordsAsync(_kit.LicenseId, [ofWrong.Id], CancellationToken.None)).Should().Equal(both,
            "T'nin kaydının kişisi R'dir: R'nin aynı kapsamdaki kaydı da jetonudur");
        (await writer.ScopeRecordsAsync(_kit.LicenseId, [ofReal.Id], CancellationToken.None)).Should().Equal(both,
            "R'nin kişisi T'nin kaydını kopyadan bulur");
    }

    /// <summary>
    /// <c>begin</c>'in öncül araması (<c>PaymentRequestLeaseService.RelatedAsync</c>: üyeler kopyalarıyla): T'ye aynı yayında teslim
    /// edilmiş istek, R ile gelen <c>begin</c>'de 409 <c>already-requested</c>'ın tek öncülüdür. Kişi anahtarları farklıdır (<c>c:T</c>,
    /// <c>c:R</c>); kayıt yalnız kopyalı üye kesişimiyle bulunur. Ret kira yazmaz.
    /// </summary>
    [Fact]
    public async Task Begin_ayni_kapsamda_T_nin_kaydini_zaten_istendi_sayar()
    {
        var (wrong, real) = await PairAsync();
        var scope = Kit.SessionScope(await _kit.SeedReleasedSessionAsync());
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var delivered = await _kit.SeedRecordAsync("c:" + wrong, [wrong], PaymentRequestKind.Lease,
            PaymentRequestState.Delivered, at, at.AddMinutes(1), netAmount: 550m, scopeKey: scope);
        await _kit.MergeAsync(wrong, into: real);

        var resp = await _kit.BeginAsync(Kit.Body(Guid.NewGuid(), Guid.NewGuid(), real, [real], scopeKey: scope));

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        var problem = await SalesKit.ProblemAsync(resp);
        problem.GetProperty("title").GetString().Should().Be("already-requested");
        problem.GetProperty("priors").EnumerateArray().Select(p => p.GetProperty("id").GetGuid())
            .Should().Equal(delivered.Id);
        (await _kit.RecordsAsync()).Select(r => r.Id).Should().Equal(new[] { delivered.Id }, "ret kira yazmaz");
    }

    /// <summary>
    /// Liste ucu (<c>GET payment-requests</c>, <c>PaymentRequestRecordService.ListAsync</c>: üyeler asıl kayda çözülür, kopyalarıyla
    /// aranır): R üyesiyle aynı kapsamda T'ye yazılmış kayıt döner; aynı kapsamda başka kişinin kaydı dönmez.
    /// </summary>
    [Fact]
    public async Task Liste_ucu_R_uyesiyle_T_nin_kaydini_doner()
    {
        var (wrong, real) = await PairAsync();
        var other = await _kit.SeedProjectionAsync(groupId: null);
        var scope = Kit.SessionScope(await _kit.SeedReleasedSessionAsync());
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var ofWrong = await _kit.SeedRecordAsync("c:" + wrong, [wrong], PaymentRequestKind.Lease,
            PaymentRequestState.Delivered, at, at.AddMinutes(1), netAmount: 550m, scopeKey: scope);
        await _kit.SeedRecordAsync("c:" + other, [other], PaymentRequestKind.Lease, PaymentRequestState.Delivered,
            at, at.AddMinutes(1), netAmount: 550m, scopeKey: scope);
        await _kit.MergeAsync(wrong, into: real);

        var resp = await _kit.ListAsync(scope, [real]);

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await Kit.ReadListAsync(resp)).Records.Select(r => r.Id).Should().Equal(ofWrong.Id);
    }

    /// <summary>
    /// Banka kararı: T'ye yazılmış karar olayı birleştirmeden sonra T'nin Id'siyle kalır (yeniden anahtarlanmaz). R'ye bağlı shopper
    /// silinince KVKK silmesinin arama kümesi (<c>ShopperPurgeService.SearchCustomersAsync</c> →
    /// <c>BankSubjectScrub.WithMergedCopiesAsync</c>) R'den T'ye ulaşır ve olayın kişi alanını boşaltır
    /// (<c>BankSubjectScrub.DecisionEventsOf</c>); başka kişinin olayına dokunulmaz.
    /// </summary>
    [Fact]
    public async Task Banka_karari_olayi_T_Idsiyle_kalir_KVKK_kumesi_R_uzerinden_bulur()
    {
        var (wrong, real) = await PairAsync();
        var (wrongId, bystander) = (Guid.ParseExact(wrong, "N"), Guid.NewGuid());
        var ofWrong = DecisionEvent(wrongId);
        var ofBystander = DecisionEvent(bystander);
        await _kit.Sales.WithDbAsync(db =>
        {
            db.BankDecisionEvents.AddRange(ofWrong, ofBystander);
            return Task.CompletedTask;
        });
        await _kit.MergeAsync(wrong, into: real);
        (await EventCustomerAsync(ofWrong.Id)).Should().Be(wrongId, "birleştirme karar olayını yeniden anahtarlamaz");
        var shopper = await ShopperLinkedToAsync(real);

        ShopperPurgeResult? result;
        using (var di = _factory.Services.CreateScope())
            result = await di.ServiceProvider.GetRequiredService<ShopperPurgeService>().PurgeAsync(shopper, CancellationToken.None);

        result.Should().NotBeNull();
        result!.DecisionEventsCleared.Should().Be(1);
        (await EventCustomerAsync(ofWrong.Id)).Should().BeNull("arama kümesi R'den kopyası T'ye ulaşır");
        (await EventCustomerAsync(ofBystander.Id)).Should().Be(bystander, "başka kişinin olayı kümede değil");
    }

    // ── Kurulum ve okuma ─────────────────────────────────────────────────────

    /// <summary>Yazım hatalı satır T ve gerçek satır R: iki grupsuz asıl kayıt ("N" hex).</summary>
    private async Task<(string Wrong, string Real)> PairAsync() =>
        (await _kit.SeedProjectionAsync(groupId: null), await _kit.SeedProjectionAsync(groupId: null));

    /// <summary>Yazım düzeltmenin birleştirmesi (spec §7, §10 adım 6): T'nin referansları (siparişler dahil) R'ye taşınır
    /// (<see cref="CustomerIdentityMerger.RepointReferencesAsync"/>) ve T R'nin kopyası olur, tek kayıtta. Ödeme isteği kayıtlarına ve
    /// banka kararına dokunulmaz.</summary>
    private Task FixAsync(string wrong, string real) =>
        _kit.Sales.WithDbAsync(async db =>
        {
            var (wrongId, realId) = (Guid.ParseExact(wrong, "N"), Guid.ParseExact(real, "N"));
            await new CustomerIdentityMerger(db).RepointReferencesAsync(_kit.LicenseId, wrongId, realId, CancellationToken.None);
            (await db.WpfCustomerProjections.SingleAsync(p => p.LicenseId == _kit.LicenseId && p.Id == wrongId)).MergedIntoId =
                realId;
        });

    /// <summary>Kişinin beklentileri, şimdiki anla (havale 0), fabrikanın yeni bir kapsamında.</summary>
    private async Task<PersonExpectations> ReadAsync(string customer)
    {
        using var di = _factory.Services.CreateScope();
        return await di.ServiceProvider.GetRequiredService<PaymentExpectationReader>().ReadAsync(
            _kit.LicenseId, Guid.ParseExact(customer, "N"), 0m, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    /// <summary>Elle gir seçicisinin adayları (kitin kopyasıyla; istemci sürümsüz: satır kapsamı).</summary>
    private async Task<JsonElement[]> CandidatesAsync(string customer)
    {
        using var response = await _kit.Sales.Client.PostAsJsonAsync(
            $"/api/v1/licenses/{_kit.LicenseId:D}/sales/manual-shipment-candidates",
            new { customerId = customer, replicaId = _kit.Sales.ReplicaId });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("orders").EnumerateArray().ToArray();
    }

    /// <summary>Lisansın "Evet" karar olayı, kişi alanı <paramref name="customer"/>; hareket ve ödeme Id'leri üretilir.</summary>
    private BankDecisionEvent DecisionEvent(Guid customer) => new()
    {
        Id = Guid.NewGuid(), LicenseId = _kit.LicenseId, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1), TxId = Guid.NewGuid(),
        PaymentId = Guid.NewGuid(), ActorKind = BankDecisionActorKind.Owner, Surface = BankDecisionSurface.Panel,
        Action = BankDecisionActions.Confirmed, RuleVersion = 1, WpfCustomerId = customer,
    };

    private Task<Guid?> EventCustomerAsync(Guid eventId) =>
        _kit.Sales.ReadDbAsync(db => db.BankDecisionEvents.AsNoTracking()
            .Where(e => e.Id == eventId).Select(e => e.WpfCustomerId).SingleAsync());

    /// <summary>R'ye kanıtlı bağlantısı olan shopper (kişisel alanlar üretilir); Id'si.</summary>
    private async Task<Guid> ShopperLinkedToAsync(string customer)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await _kit.Sales.WithDbAsync(db =>
        {
            db.Shoppers.Add(new Shopper
            {
                Id = id, FullName = $"ad-{Guid.NewGuid():N}", Phone = TestPhone.NewE164(), CreatedAt = now, UpdatedAt = now,
            });
            db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
            {
                Id = Guid.NewGuid(), ShopperId = id, LicenseId = _kit.LicenseId, Platform = "youtube",
                Username = $"p-{Guid.NewGuid():N}", WpfCustomerId = Guid.ParseExact(customer, "N"), JoinedAt = now,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    /// <summary>Gerçek SQL Server; <c>begin</c> istemci sürümünün alt sınırını ister
    /// (<see cref="SalesSyncConfiguredApiFactory"/>).</summary>
    private sealed class Factory(string connectionString) : RelationalApiFactory(connectionString)
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };
    }
}
