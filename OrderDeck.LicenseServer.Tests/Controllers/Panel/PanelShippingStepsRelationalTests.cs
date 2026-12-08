using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Kargo adımı listesinin ve aday ucunun sorguları GERÇEK SQL Server'da (S3d planı Görev 10, Karar 10, 22): InMemory sorguyu C#'ta
/// koşar; bekleyen adımın ifadesi (<c>PaymentShipmentStepRules.Pending</c>), ödemeyle birleşim, adımın dosyası, havuz, beklenti okuması,
/// borcun birim haritası, kişinin aday siparişleri, onayın seçimi (<c>inRequest</c>, ön işaretin (a)'sı) ve kayıtların işaretleri
/// (okunmayan kaydın tahsis birimi dahil) SQL'e çevrilemezse ancak burada düşer. Aynı senaryo (Id'ler ve anlar bir kez
/// üretilir) iki sağlayıcıya yazılır; SQL'in sonucu beklenene, InMemory'ninki SQL'inkine eşit. Siparişin müşterisi SQL'de adımın
/// müşteri satırıyla karşılaştırılmaz (<c>CustomerKey</c> BIN2, <c>Orders.CustomerId</c> varsayılan harman: doğrudan karşılaştırma 468;
/// S2a devri): kişinin Id'leri sorguya parametreyle girer, eşitlik bellekte; komut metni bunu gösterir. Sayaç aynı ifadeyi okur
/// (<c>shippingPending</c> = liste). Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelShippingStepsRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    public PanelShippingStepsRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        await using var db = NewSqlDb();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    /// Liste, aday ucu ve sayaç iki sağlayıcıda aynı sonucu verir ve SQL'e çevrilir; aday siparişlerin sorgusu kişinin Id'lerini
    /// parametreyle alır, hiçbir sipariş sorgusu adımın <c>CustomerKey</c>'ine dokunmaz.
    /// </summary>
    [Fact]
    public async Task Liste_ve_aday_sorgulari_SQLe_cevrilir_musteri_parametreyle()
    {
        var s = new Scenario();
        await using (var seed = NewSqlDb()) await s.SeedAsync(seed);
        await using var memory = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"shipping-steps-sql-{Guid.NewGuid():N}").Options);
        await s.SeedAsync(memory);

        var probe = new CommandProbe();
        Results fromSql;
        await using (var sql = NewSqlDb(probe)) fromSql = await s.RunAsync(sql);
        var fromMemory = await s.RunAsync(memory);

        s.AssertExpected(fromSql);
        fromMemory.Should().BeEquivalentTo(fromSql, o => o.WithStrictOrdering(), "iki sağlayıcıda aynı sonuç");

        var orderQueries = probe.Commands.Where(c => c.Contains("[Orders]")).ToList();
        orderQueries.Should().NotBeEmpty().And.AllSatisfy(c => c.Should().NotContain("[CustomerKey]",
            "siparişin müşterisi SQL'de adımın müşteri satırıyla karşılaştırılmaz"));
        var candidateQuery = probe.Commands.Should().ContainSingle(c => c.Contains("[OriginReplicaId] IS NOT NULL"),
            "aday siparişlerin süzgeci tek sorgu").Subject;
        candidateQuery.Should().MatchRegex(@"\[CustomerId\] IN \((@|SELECT)", "kişinin Id'leri parametreyle")
            .And.Contain("@");
    }

    private LicenseDbContext NewSqlDb(IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr);
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new LicenseDbContext(options.Options);
    }

    /// <summary>Bağlamın okuma komutlarının metni (EF'in ürettiği SQL).</summary>
    private sealed class CommandProbe : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _commands = new();

        public IReadOnlyList<string> Commands => _commands.ToArray();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Okumaların sonucu: liste, seçimli adımın adayları, sayacın <c>shippingPending</c>'i ve A'nın okumasının tahsis
    /// görüntüsü (kayıt, kalan; aday ucunun ön koşulu).</summary>
    private sealed record Results(ShippingStepListDto List, ShippingCandidatesResult Candidates, int ShippingPending,
        IReadOnlyList<(Guid Record, decimal? Remaining)> CardRead);

    /// <summary>
    /// Banka lisansı (mod On, kargo ayarı 1000/80). Kişi A (IG) + B (TT, aynı grup) + A'ya birleşmiş kopya; devredilmiş yayında
    /// A'nın 100'lüğü, kopyanın 100'lüğü, ücret satırı, iptal edilmiş ve A'nın açık 100'lük dosyasına bağlı sipariş; canlı yayında
    /// B'nin 100'lüğü. A'nın <c>NeedsDecision(OrdersChanged)</c> adımı (aday ucu): A'nın 100'lüğü ve sonradan iptal edilen siparişin
    /// isteği (2×100 + 80) iptalle 180'e küçüldü, 300'lük ödeme seçti (donmuş satır A'nın 100'lüğü), tahsis 180 ve <c>Confirmed</c>
    /// olayı; aynı kapsamdan bir saat önce A'nın ve kopyanın 100'lüğü yeniden istendi (2×100 + 80): onaydaki kayıt okumada yok,
    /// birimin kalanı 280 − 180, tahsisin birimi okunmayan kaydın kapsamından. D'nin 5×100 + 80 isteği, 500'lük
    /// ödemesi, tahsisi ve <c>Confirmed</c> olayı, <c>NeedsDecision(Shortage)</c> adımı; aynı kapsamdan bir saat önce yeniden istendi:
    /// onaydaki kayıt "en yeni"den düşer, borç birim haritasıyla kapsamın en yeni satırından (80). E'nin 600'lük açık dosyasına bağlı
    /// üç 200'lük siparişi ve <c>BoundNeedsDecision(Threshold)</c> adımı. Bekleyen sayılmayan <c>Waiting/SessionLive</c> ve
    /// <c>Closed</c> adım. <see cref="SeedAsync"/> her çağrıda yeni varlıklar kurar.
    /// </summary>
    private sealed class Scenario
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
        private readonly Guid _tenant = Guid.NewGuid();
        private readonly Guid _license = Guid.NewGuid();
        private readonly Guid _a = Guid.NewGuid();
        private readonly Guid _b = Guid.NewGuid();
        private readonly Guid _copy = Guid.NewGuid();
        private readonly Guid _d = Guid.NewGuid();
        private readonly Guid _e = Guid.NewGuid();
        private readonly string _group = $"g-{Guid.NewGuid():N}";
        private readonly string _usernameA = $"alici_{Guid.NewGuid():N}";
        private readonly string _usernameB = $"alici_{Guid.NewGuid():N}";
        private readonly string _usernameCopy = $"alici_{Guid.NewGuid():N}";
        private readonly string _usernameD = $"alici_{Guid.NewGuid():N}";
        private readonly string _usernameE = $"alici_{Guid.NewGuid():N}";
        private readonly Guid _released = Guid.NewGuid();
        private readonly Guid _live = Guid.NewGuid();
        private readonly Guid _orderA = Guid.NewGuid();
        private readonly Guid _orderCopy = Guid.NewGuid();
        private readonly Guid _orderB = Guid.NewGuid();
        private readonly Guid _fee = Guid.NewGuid();
        private readonly Guid _cancelled = Guid.NewGuid();
        private readonly Guid _boundA = Guid.NewGuid();
        private readonly Guid _fileA = Guid.NewGuid();
        private readonly Guid _fileE = Guid.NewGuid();
        private readonly Guid _requestA = Guid.NewGuid();
        private readonly Guid _againA = Guid.NewGuid();
        private readonly Guid _recordD = Guid.NewGuid();
        private readonly Guid _againD = Guid.NewGuid();
        private readonly List<Guid> _ordersD = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
        private readonly List<Guid> _ordersE = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToList();
        private readonly Guid _cardPayment = Guid.NewGuid();
        private readonly Guid _shortPayment = Guid.NewGuid();
        private readonly Guid _thresholdPayment = Guid.NewGuid();
        private readonly Guid _card = Guid.NewGuid();
        private readonly Guid _shortage = Guid.NewGuid();
        private readonly Guid _threshold = Guid.NewGuid();

        private DateTimeOffset ReleasedStart => _now.AddDays(-2);
        private DateTimeOffset LiveStart => _now.AddHours(-1);
        private DateTimeOffset BoundAt => _now.AddHours(-6);

        public async Task SeedAsync(LicenseDbContext db)
        {
            db.Customers.Add(new Customer { Id = _tenant, Email = $"t-{_tenant:N}@example.invalid", CreatedAt = _now });
            db.Licenses.Add(new License
            {
                Id = _license, CustomerId = _tenant, LicenseKey = $"ss-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = _now.AddDays(-100), ExpiresAt = _now.AddDays(30), BankQuestionsEnabled = true,
                BankQuestionsSince = _now.AddDays(-3), SalesSyncMode = SalesSyncMode.On, SalesSyncModeChangedAt = _now.AddDays(-10),
            });
            db.LicenseShippingSettings.Add(new LicenseShippingSettings
            {
                LicenseId = _license, FreeShippingThreshold = 1000m, ShippingFee = 80m, Version = 1, UpdatedAt = _now.AddDays(-5),
                UpdatedBy = LicenseShippingSettings.UpdatedByCli,
            });
            AddCustomer(db, _a, _usernameA, "instagram", _group);
            AddCustomer(db, _b, _usernameB, "tiktok", _group);
            AddCustomer(db, _copy, _usernameCopy, "instagram", null, mergedInto: _a);
            AddCustomer(db, _d, _usernameD, "instagram", null);
            AddCustomer(db, _e, _usernameE, "instagram", null);
            db.StreamSessions.Add(new StreamSession
            {
                Id = _released, LicenseId = _license, StartedAt = ReleasedStart, EndedAt = ReleasedStart.AddHours(2),
                ReleasedAt = ReleasedStart.AddHours(2), Platforms = "instagram", UpdatedAt = ReleasedStart.AddHours(2),
            });
            db.StreamSessions.Add(new StreamSession
            {
                Id = _live, LicenseId = _license, StartedAt = LiveStart, Platforms = "tiktok", UpdatedAt = LiveStart,
            });

            // A'nın kişisi: adaylar (A, kopya, ücret satırı, B canlı) ve düşenler (iptal, bağlı).
            AddOrder(db, _orderA, _released, Hex(_a), 100m);
            AddOrder(db, _orderCopy, _released, Hex(_copy), 100m);
            AddOrder(db, _fee, _released, Hex(_a), 80m, o => o.IsShippingFee = true);
            AddOrder(db, _cancelled, _released, Hex(_a), 100m, o => o.CancelledAt = o.CancelSetAt = _now.AddHours(-4));
            AddOrder(db, _boundA, _released, Hex(_a), 100m, o => (o.ShipmentId, o.ShipmentSetAt) = (_fileA, BoundAt));
            AddOrder(db, _orderB, _live, Hex(_b), 100m);
            AddFile(db, _fileA, Hex(_a), 100m, version: 1);

            // A'nın onayı: 2×100 + 80, iptalle 180'e küçüldü, 300 ⇒ OrdersChanged; aynı kapsamdan yeniden istendi, kalan 100.
            AddRecord(db, _requestA, Hex(_a), [_orderA, _cancelled], productTotal: 200m, fee: 80m);
            AddPayment(db, _cardPayment, _a, 300m);
            AddConfirmation(db, _cardPayment, _requestA, 180m, _now.AddHours(-3));
            AddStep(db, _card, _cardPayment, Hex(_a), PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.OrdersChanged,
                _now.AddHours(-3), [(_orderA, (Guid?)_requestA, 100m, (Guid?)null, (DateTimeOffset?)null)]);
            AddRecord(db, _againA, Hex(_a), [_orderA, _orderCopy], productTotal: 200m, fee: 80m, requestedAt: _now.AddHours(-1));

            // D: 5×100 + 80, 500 ⇒ Shortage, kalan 80.
            foreach (var order in _ordersD) AddOrder(db, order, _released, Hex(_d), 100m);
            AddRecord(db, _recordD, Hex(_d), _ordersD, productTotal: 500m, fee: 80m);
            AddPayment(db, _shortPayment, _d, 500m);
            AddConfirmation(db, _shortPayment, _recordD, 500m, _now.AddHours(-2));
            AddStep(db, _shortage, _shortPayment, Hex(_d), PaymentShipmentStepState.NeedsDecision, PaymentShipmentStepReason.Shortage,
                _now.AddHours(-2), _ordersD.Select(o => (o, (Guid?)_recordD, 100m, (Guid?)null, (DateTimeOffset?)null)).ToList());
            AddRecord(db, _againD, Hex(_d), _ordersD, productTotal: 500m, fee: 80m, requestedAt: _now.AddHours(-1));

            // E: 600'lük açık dosyaya bağlı üç 200'lük ⇒ eşik.
            foreach (var order in _ordersE)
                AddOrder(db, order, _released, Hex(_e), 200m, o => (o.ShipmentId, o.ShipmentSetAt) = (_fileE, BoundAt));
            AddFile(db, _fileE, Hex(_e), 600m, version: 2);
            AddPayment(db, _thresholdPayment, _e, 600m);
            AddStep(db, _threshold, _thresholdPayment, Hex(_e), PaymentShipmentStepState.BoundNeedsDecision,
                PaymentShipmentStepReason.Threshold, _now.AddHours(-1),
                _ordersE.Select(o => (o, (Guid?)null, 200m, (Guid?)_fileE, (DateTimeOffset?)BoundAt)).ToList());

            // Bekleyen sayılmayanlar.
            AddStep(db, Guid.NewGuid(), _thresholdPayment, Hex(_d), PaymentShipmentStepState.Waiting,
                PaymentShipmentStepReason.SessionLive, _now.AddHours(-4), []);
            AddStep(db, Guid.NewGuid(), _cardPayment, Hex(_e), PaymentShipmentStepState.Closed, PaymentShipmentStepReason.ModeOff,
                _now.AddHours(-5), []);
            await db.SaveChangesAsync();
        }

        public async Task<Results> RunAsync(LicenseDbContext db)
        {
            var ct = CancellationToken.None;
            var bank = Options.Create(new BankOptions { HashKey = $"k-{Guid.NewGuid():N}{Guid.NewGuid():N}" });
            var ids = new CustomerIdResolver(db);
            var people = new PaymentPersonResolver(db, ids);
            var traces = new BankPaymentTraces(db);
            var expectations = new PaymentExpectationReader(db, people, ids, traces, bank);
            var list = await new ShippingStepReader(db, ids, expectations).ListAsync(_license, _now, ct);
            var candidates = await new ShippingStepCandidates(db, new ShipmentAmountDeriver(db), new SessionReleaser(db), ids, people,
                expectations).ReadAsync(_license, _card, ct);
            var count = await new BankTransferReader(db, new PaymentMatcher(db, bank, NullLogger<PaymentMatcher>.Instance), traces,
                expectations, bank).CountAsync(_license, staff: false, _now, ct);
            var cardRead = (await expectations.ReadAsync(_license, _a, 0m, _now, ct)).Allocation
                .Select(a => (a.RecordId, a.Remaining))
                .ToList();
            return new Results(list, candidates, count.ShippingPending, cardRead);
        }

        public void AssertExpected(Results r)
        {
            r.List.Items.Select(i => i.Id).Should().Equal(_card, _shortage, _threshold);
            r.ShippingPending.Should().Be(3, "sayaç listenin ifadesiyle");

            var items = r.List.Items.ToDictionary(i => i.Id);
            items[_card].Should().BeEquivalentTo(new
            {
                State = "needsdecision", Reason = (string?)"orderschanged", Amount = 300m,
                Customer = new BankCustomerRef(Hex(_a), _usernameA, "instagram"), Shipment = (ShippingStepShipmentDto?)null,
                OrderCount = 1, Live = false, Selectable = true, Debt = (decimal?)null, Pool = (decimal?)100m,
            });
            items[_shortage].Should().BeEquivalentTo(new
            {
                State = "needsdecision", Reason = (string?)"shortage", Amount = 500m,
                Customer = new BankCustomerRef(Hex(_d), _usernameD, "instagram"), Shipment = (ShippingStepShipmentDto?)null,
                OrderCount = 5, Live = false, Selectable = false, Debt = (decimal?)80m, Pool = (decimal?)0m,
            });
            items[_shortage].AllowedDecisions.Should().Equal("normal", "hold", "recipient-pays");
            items[_threshold].Should().BeEquivalentTo(new
            {
                State = "boundneedsdecision", Reason = (string?)"threshold", Amount = 600m,
                Customer = new BankCustomerRef(Hex(_e), _usernameE, "instagram"),
                Shipment = new ShippingStepShipmentDto(_fileE, 2, "pending", 600m), OrderCount = 3, Live = false, Selectable = false,
                Pool = (decimal?)600m,
            });
            items[_threshold].AllowedDecisions.Should().Equal("ship-now", "hold");

            r.CardRead.Should().Equal(new[] { (_againA, (decimal?)100m) },
                "ön koşul: onaydaki kayıt okumada yok (aynı kapsamın daha yeni isteği), birimin kalanı 280 − 180");
            r.Candidates.Kind.Should().Be(ShippingCandidatesKind.Ok);
            var c = r.Candidates.Candidates!;
            c.Orders.Select(o => o.Id).Should().BeEquivalentTo(new[] { _orderA, _orderCopy, _fee, _orderB });
            var byId = c.Orders.ToDictionary(o => o.Id);
            (byId[_orderB].Live, byId[_orderB].CustomerId).Should().Be((true, Hex(_b)));
            (byId[_orderCopy].Live, byId[_orderCopy].CustomerId).Should().Be((false, Hex(_a)), "kopya Id'li sipariş asıl kaydın satırıyla");
            byId[_fee].IsShippingFee.Should().BeTrue();
            c.Orders.Select(o => (o.Id, o.InRequest, o.UnallocatedRequest, o.PaidRequest)).Should().BeEquivalentTo(new[]
            {
                (_orderA, true, false, false), (_orderCopy, false, false, false), (_fee, false, false, false),
                (_orderB, false, false, false),
            }, "seçim Confirmed olayından; açık birimin tahsisi okunmayan kayıttan (aynı kapsamın yeniden isteği)");
            c.PreMarked.Should().BeEquivalentTo(new ShippingPreMarkDto(ShippingPreMark.RequestKind, new[] { _orderA }),
                o => o.WithStrictOrdering(), "(a): seçilen kaydın aday siparişi, kapsamı session:");
            c.ShortBy.Should().BeNull("session: seçimde (a) koşulsuz");
            c.Streams.Should().BeEquivalentTo(new[]
            {
                new ShippingStreamDto(_live, LiveStart, Live: true, OrderCount: 1, Total: 100m),
                new ShippingStreamDto(_released, ReleasedStart, Live: false, OrderCount: 2, Total: 200m),
            }, o => o.WithStrictOrdering());
            (c.Reason, c.Payment, c.Shipping).Should().Be(("orderschanged", 300m, new ShippingRulesDto(1000m, 80m, false)));
        }

        private static string Hex(Guid id) => id.ToString("N");

        private void AddCustomer(LicenseDbContext db, Guid id, string username, string platform, string? group, Guid? mergedInto = null) =>
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = _license, Platform = platform, Username = username, GroupId = group, MergedIntoId = mergedInto,
                UpdatedAt = _now,
            });

        private void AddOrder(LicenseDbContext db, Guid id, Guid session, string customer, decimal price, Action<Order>? shape = null)
        {
            var at = session == _live ? LiveStart.AddMinutes(10) : ReleasedStart.AddMinutes(10);
            var order = new Order
            {
                Id = id, LicenseId = _license, SessionId = session, CustomerId = customer, Platform = "instagram",
                Username = $"u-{id:N}", MessageText = $"m-{id:N}", Code = "A1", Price = price, AddedAt = at, PrintedAt = at,
                UpdatedAt = at, SyncVersion = 1, OriginReplicaId = _tenant,
                SessionReleasedAt = session == _live ? null : ReleasedStart.AddHours(2),
            };
            shape?.Invoke(order);
            db.Orders.Add(order);
        }

        private void AddFile(LicenseDbContext db, Guid id, string customer, decimal amount, int version) =>
            db.Shipments.Add(new Shipment
            {
                Id = id, LicenseId = _license, CustomerId = customer, Status = ShipmentStatus.Pending, CumulativeAmount = amount,
                CreatedAt = BoundAt, UpdatedAt = BoundAt, Version = version, AmountDerivedAt = BoundAt, CommandedAt = BoundAt,
                OriginReplicaId = _tenant,
            });

        private void AddPayment(LicenseDbContext db, Guid id, Guid customer, decimal amount) =>
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = _license, WpfCustomerId = customer, PayerName = "", Amount = amount, PaidAt = _now.AddHours(-3),
                ReferansNo = $"r-{id:N}", Status = PaymentStatus.Approved, ApprovedAt = _now.AddHours(-3), CreatedAt = _now.AddHours(-3),
                UpdatedAt = _now.AddHours(-3),
            });

        /// <summary>"Evet"in izi, aynı anla: ödemenin kayda tahsisi ve seçimi taşıyan <c>Confirmed</c> olayı (Karar 1).</summary>
        private void AddConfirmation(LicenseDbContext db, Guid payment, Guid record, decimal allocated, DateTimeOffset at)
        {
            db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
            {
                Id = Guid.NewGuid(), LicenseId = _license, PaymentId = payment, ExpectationId = record,
                Kind = PaymentAllocationKind.Payment, Amount = allocated, CreatedAt = at,
            });
            db.BankDecisionEvents.Add(new BankDecisionEvent
            {
                Id = Guid.NewGuid(), LicenseId = _license, CreatedAt = at, PaymentId = payment, ActorKind = BankDecisionActorKind.Owner,
                Surface = BankDecisionSurface.Panel, Action = BankDecisionActions.Confirmed, RuleVersion = BankAutoApproveRule.Version,
                DetailsJson = JsonSerializer.Serialize(new { expectations = new[] { new { id = record, version = 1, allocated } } },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            });
        }

        /// <summary>Teslim edilmiş kira kaydı (<c>session:</c>, devredilmiş yayın), istekteki fiyatlar 100'lük; istek anı verilmezse beş
        /// saat önce.</summary>
        private void AddRecord(LicenseDbContext db, Guid id, string customer, IReadOnlyList<Guid> orders, decimal productTotal,
            decimal fee, DateTimeOffset? requestedAt = null)
        {
            var at = requestedAt ?? _now.AddHours(-5);
            var scope = $"{PaymentRequestRules.SessionScopePrefix}{_released:N}";
            var personKey = PaymentPersonKey.ForCanonical(Guid.ParseExact(customer, "N"), null);
            db.PaymentRequestRecords.Add(new PaymentRequestRecord
            {
                Id = id, LicenseId = _license, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey), ScopeKey = scope,
                OwnerWpfCustomerId = customer, ReplicaId = Guid.NewGuid(), Kind = PaymentRequestKind.Lease,
                State = PaymentRequestState.Delivered, RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1,
                ProductTotal = productTotal, TotalBeforeBalance = productTotal + fee, NetAmount = productTotal + fee, AppliedAmount = 0m,
                FullyFromBalance = false, ShippingThresholdAtRequest = 1000m, ShippingFeeAtRequest = 80m, RecipientPaysAtRequest = false,
                LeaseUntil = at + PaymentRequestLeaseService.LeaseDuration, FinishedAt = at.AddMinutes(1),
                Members = [new PaymentRequestMember { LicenseId = _license, WpfCustomerId = customer, ScopeKey = scope }],
                RecordOrders = orders
                    .Select(o => new PaymentRequestRecordOrder { LicenseId = _license, OrderId = o, PriceAtRequest = 100m })
                    .ToList(),
            });
        }

        private void AddStep(LicenseDbContext db, Guid id, Guid payment, string customer, PaymentShipmentStepState state,
            PaymentShipmentStepReason? reason, DateTimeOffset stateChangedAt,
            IReadOnlyList<(Guid Order, Guid? Record, decimal Price, Guid? Bound, DateTimeOffset? BoundAt)> rows)
        {
            var step = new PaymentShipmentStep
            {
                Id = id, PaymentId = payment, LicenseId = _license, CustomerKey = customer, State = state, Reason = reason,
                Version = 2, CreatedAt = stateChangedAt.AddMinutes(-5), StateChangedAt = stateChangedAt,
            };
            foreach (var row in rows)
                step.Orders.Add(new PaymentShipmentStepOrder
                {
                    StepId = id, OrderId = row.Order, LicenseId = _license, RecordId = row.Record, PriceAtApproval = row.Price,
                    BoundShipmentId = row.Bound, BoundSetAt = row.BoundAt,
                });
            db.PaymentShipmentSteps.Add(step);
        }
    }
}
