using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Expectations;

/// <summary>
/// <see cref="PaymentExpectationReader"/> GERÇEK SQL Server'da (S3a planı Görev 6): InMemory sorguyu C#'ta koşar; listede
/// arama, gezinme özelliğiyle birleştirme ve boş değerli karşılaştırma SQL'e çevrilemezse ancak burada düşer. S3d'nin boş
/// <c>RecordId</c>'li adım siparişi ham SQL'le yazılır (§15 göç testleri: S3d geri alınınca S3a imajı onu düşmeden okur).
/// Testcontainers kullanır; CI ubuntu işinde koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PaymentExpectationReaderRelationalTests : IAsyncLifetime
{
    private static readonly DateTimeOffset S0 = new(2026, 11, 2, 20, 0, 0, TimeSpan.FromHours(3));
    private static readonly DateTimeOffset Now = S0.AddDays(1);

    private readonly SqlServerContainerFixture _sql;
    private string _connStr = null!;

    public PaymentExpectationReaderRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _connStr = await _sql.CreateDatabaseAsync();
        await using var db = NewSqlDb();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static DateTimeOffset T(double hours) => S0.AddHours(hours);

    /// <summary>
    /// S3d geri alınınca önceki imaj (S3a) S3d'nin kart seçimiyle yazdığı boş <c>RecordId</c>'li adım siparişini düşmeden
    /// okur: satır ham SQL'le yazılır. 200 ödenmiş istekte o1'i ödemenin adımı kart seçimiyle bağladı (decide fiyatı 50).
    /// Okuyucu bağı tahsissiz sayar (§2.1: kart seçiminin bağı tahsisten sonra kurulsa da) ve kalanı aynı etkin tutardan bulur:
    /// <c>PriceAtApproval</c> adım siparişine <c>OrderId</c> ile eşlenir, <c>RecordId</c>'den bağımsız (Karar 8e): 50 + 100 +
    /// 100 + 80 = 330, kalan 130. Aynı satır isteği seçmiş adımınki olunca kayıt güvenilir, kalan aynı.
    /// </summary>
    [Fact]
    public async Task Bos_RecordIdli_adim_siparisi_ham_SQLle_yazilir_okuyucu_tahsissiz_bagli_sayar_kalan_ayni()
    {
        var license = Guid.NewGuid();
        var group = $"G-{Guid.NewGuid():N}";
        var (ig, tt, stream) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var orders = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var (request, payment, step, shipment) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var boundAt = T(3);
        await using (var db = NewSqlDb())
        {
            Seed.Tenant(db, license, Guid.NewGuid());
            Seed.Customer(db, license, ig, group);
            Seed.Customer(db, license, tt, group);
            Seed.Stream(db, license, stream, S0);
            foreach (var order in orders) Seed.Order(db, license, order, stream, ig, 100m);
            var bound = db.Orders.Local.Single(o => o.Id == orders[0]);
            bound.ShipmentId = shipment;
            bound.ShipmentSetAt = boundAt;
            Seed.Lease(db, license, request, Seed.SessionScope(stream), T(1), orders, 100m, [ig, tt]);
            Seed.ApprovedPayment(db, license, payment, ig, 200m, T(2));
            Seed.Allocation(db, license, payment, request, 200m, T(2));
            db.PaymentShipmentSteps.Add(new PaymentShipmentStep
            {
                Id = step, PaymentId = payment, LicenseId = license, CustomerKey = ig.ToString("N"),
                State = PaymentShipmentStepState.Bound, CreatedAt = boundAt, StateChangedAt = boundAt,
            });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO [PaymentShipmentStepOrders]
                    ([StepId], [OrderId], [LicenseId], [RecordId], [PriceAtApproval], [BoundShipmentId], [BoundSetAt])
                VALUES ({step}, {orders[0]}, {license}, NULL, {50m}, {shipment}, {boundAt})
                """);
        }

        await using (var db = NewSqlDb())
            (await Reader(db).ReadAsync(license, ig, 380m, Now, CancellationToken.None)).Rows
                .Should().ContainSingle().Which.Should().BeEquivalentTo(
                    new { RecordId = request, Effective = 330m, Remaining = 130m, Unreliable = true },
                    "boş RecordId kart seçimidir: bağ tahsissiz sayılır, decide fiyatı borca girer");

        await using (var db = NewSqlDb())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE [PaymentShipmentStepOrders] SET [RecordId] = {request} WHERE [StepId] = {step}");

        await using (var db = NewSqlDb())
            (await Reader(db).ReadAsync(license, ig, 380m, Now, CancellationToken.None)).Rows
                .Should().ContainSingle().Which.Should().BeEquivalentTo(
                    new { RecordId = request, Effective = 330m, Remaining = 130m, Unreliable = false },
                    "isteği seçmiş adımın bağı gerçek Eksik'tir; kalan aynı etkin tutardan");
    }

    /// <summary>
    /// Okuyucunun bütün sorguları gerçek SQL'de; aynı senaryo (Id'ler ve anlar bir kez üretilir) InMemory'de de koşar: SQL'in
    /// sonucu beklenene, InMemory'ninki SQL'inkine eşit. Kapsam <c>SessionOf</c> Guid'iyle gruplanır: aynı yayının harfle
    /// ayrılan iki yazımı (A büyük harf, B küçük harf hex) tek kapsamdır, A'nın tahsisi B'nin kalanından düşer ve A listelenmez.
    /// Senaryo kopyadan bulunan kaydı ve kopyanın Id'siyle saklanmış siparişi, adım ve tahsis okumalarını, başka kişinin ve
    /// başka lisansın kaydını, tahsisli vazgeçilmiş kaydı ve canlı kirayı, <c>cumulative</c> ve <c>legacy</c> kapsamları ve
    /// §5-6(c) izini birlikte taşır.
    /// </summary>
    [Fact]
    public async Task Okuyucu_sorgulari_SQLe_cevrilir_harfle_ayrilan_session_kapsami_ayni_yayindir()
    {
        var s = new Scenario();
        await using (var seed = NewSqlDb()) await s.SeedAsync(seed);
        await using var memory = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"expectation-reader-sql-{Guid.NewGuid():N}").Options);
        await s.SeedAsync(memory);

        await using var sql = NewSqlDb();
        var fromSql = await s.RunAsync(sql);
        var fromMemory = await s.RunAsync(memory);

        s.AssertExpected(fromSql);
        AssertSame(fromMemory, fromSql);
    }

    private LicenseDbContext NewSqlDb() =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_connStr).Options);

    /// <summary>İki sağlayıcının sonucu alan alan aynı; kişinin üyeleri küme olarak (sıra sorgu sırasına bağlı).</summary>
    private static void AssertSame(PersonExpectations actual, PersonExpectations expected)
    {
        actual.Person.PersonKey.Should().Be(expected.Person.PersonKey);
        actual.Person.Members.Should().BeEquivalentTo(expected.Person.Members);
        actual.Rows.Should().Equal(expected.Rows);
        actual.Chosen.Should().Equal(expected.Chosen);
        actual.RulePick.Should().Equal(expected.RulePick);
        (actual.LiveLease, actual.AnyOpenUnreliable, actual.RequestedAgainAfterPayment, actual.UnallocatedSinceStream,
                actual.Amount, actual.SingleRemaining, actual.CurrentDebt, actual.OrderSetReliable)
            .Should().Be((expected.LiveLease, expected.AnyOpenUnreliable, expected.RequestedAgainAfterPayment,
                expected.UnallocatedSinceStream, expected.Amount, expected.SingleRemaining, expected.CurrentDebt,
                expected.OrderSetReliable));
    }

    private static PaymentExpectationReader Reader(LicenseDbContext db) => new(
        db,
        new PaymentPersonResolver(db, new CustomerIdResolver(db)),
        new CustomerIdResolver(db),
        new BankPaymentTraces(db),
        Options.Create(new BankOptions()));

    /// <summary>
    /// Kişi {IG, TT} (aynı üretilmiş <c>GroupId</c>), IG'nin geçici olmayan kopyası ve başka bir kişi. Üç yayın: S1 (s0), S2
    /// (s0 + 5 sa), S3 (canlı kira). Kayıtlar:
    /// <list type="bullet">
    ///   <item>A: S1 büyük harfle, t1, {o1, o2, o3} 380, üyesi yalnız IG'nin kopyası (birleştirmeden önce yazılmış); P1 ile 380
    ///   tahsisli (t1,5).</item>
    ///   <item>B: S1 küçük harfle, t2, {o1, o2, o3, o4} 480 (o4 kopyanın Id'siyle saklanmış); o1'i B'yi seçmiş adım bağladı.
    ///   Kalan 100, güvenilir; ödemeden sonra yinelenmiş istek; P2 (TT'ye s0 + 30 dk onaylanmış, tahsissiz) yüzünden işaretli.</item>
    ///   <item>C: S2, t5, süresi dolmuş <c>Sending</c>, net tutarı boş: <c>Unconfirmed</c>, istenen TBB 280; G'nin tahsisi
    ///   düşülür, kalan 180.</item>
    ///   <item>D: <c>cumulative</c>, t4, {o1, o5} 280: güvenilmez.</item>
    ///   <item>E: <c>legacy</c> kirasız, siparişsiz, Net 150, iki gün önce istendi.</item>
    ///   <item>F: S3'te canlı kira (listelenmez, <c>LiveLease</c>); G: S2'de vazgeçilmiş, kirası dolmuşken P3 ile 100 tahsis
    ///   almış (t6,5; P3 TT'ye onaylı, tahsisli olduğu için §5-6(c) izi değil): listelenmez, tahsisi kapsamın toplamındadır
    ///   (vazgeçilmiş kayıt yalnız geri alınmamış tahsisi varsa okunur; SQL'deki EXISTS süzgeci).</item>
    ///   <item>H: S1'de başka kişinin (t3); I: başka lisansta IG'nin Id'siyle (t3). İkisi de okunmaz: okunsalardı S1'in
    ///   beklentisi değişirdi.</item>
    /// </list>
    /// <see cref="SeedAsync"/> her çağrıda aynı Id'lerle yeni varlıklar kurar.
    /// </summary>
    private sealed class Scenario
    {
        private readonly Guid _tenant = Guid.NewGuid();
        private readonly Guid _license = Guid.NewGuid();
        private readonly Guid _otherLicense = Guid.NewGuid();
        private readonly Guid _ig = Guid.NewGuid();
        private readonly Guid _tt = Guid.NewGuid();
        private readonly Guid _copyOfIg = Guid.NewGuid();
        private readonly Guid _other = Guid.NewGuid();
        private readonly Guid _s1 = Guid.NewGuid();
        private readonly Guid _s2 = Guid.NewGuid();
        private readonly Guid _s3 = Guid.NewGuid();
        private readonly Guid[] _o = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
        private readonly Guid _a = Guid.NewGuid();
        private readonly Guid _b = Guid.NewGuid();
        private readonly Guid _c = Guid.NewGuid();
        private readonly Guid _d = Guid.NewGuid();
        private readonly Guid _e = Guid.NewGuid();
        private readonly Guid _f = Guid.NewGuid();
        private readonly Guid _g = Guid.NewGuid();
        private readonly Guid _h = Guid.NewGuid();
        private readonly Guid _i = Guid.NewGuid();
        private readonly Guid _p1 = Guid.NewGuid();
        private readonly Guid _p2 = Guid.NewGuid();
        private readonly Guid _p3 = Guid.NewGuid();
        private readonly Guid _step = Guid.NewGuid();
        private readonly Guid _shipment = Guid.NewGuid();
        private readonly string _group = $"G-{Guid.NewGuid():N}";

        private string UpperS1 => $"{PaymentRequestRules.SessionScopePrefix}{_s1.ToString("N").ToUpperInvariant()}";

        public Task<PersonExpectations> RunAsync(LicenseDbContext db) =>
            Reader(db).ReadAsync(_license, _ig, 380m, Now, CancellationToken.None);

        /// <summary>Görev 6'nın alanları; seçim ve tutar kuralı (Görev 7) bu testte karşılaştırılmaz.</summary>
        public void AssertExpected(PersonExpectations actual)
        {
            actual.Person.PersonKey.Should().Be(PaymentPersonKey.ForCanonical(_ig, _group));
            actual.Person.Members.Should().BeEquivalentTo(new[] { _ig, _tt });
            actual.Rows.Select(r => r with { Selected = false }).Should().Equal(
                Row(_e, PaymentRequestRules.LegacyScope, PaymentRequestState.Delivered, 150m, 150m, 150m,
                    S0.AddDays(-2), S0.AddDays(-1), unreliable: true, paidLooking: false),
                Row(_b, Seed.SessionScope(_s1), PaymentRequestState.Delivered, 480m, 480m, 100m,
                    T(2), T(2).AddMinutes(1), unreliable: false, paidLooking: true),
                Row(_d, PaymentRequestRules.CumulativeScope, PaymentRequestState.Delivered, 280m, 280m, 280m,
                    T(4), T(4).AddMinutes(1), unreliable: true, paidLooking: false),
                Row(_c, Seed.SessionScope(_s2), PaymentRequestState.Unconfirmed, 280m, 280m, 180m,
                    T(5), T(5).AddMinutes(2), unreliable: true, paidLooking: false));
            (actual.LiveLease, actual.AnyOpenUnreliable, actual.RequestedAgainAfterPayment, actual.UnallocatedSinceStream)
                .Should().Be((true, true, true, true));
        }

        private static ExpectationRow Row(
            Guid id, string scope, PaymentRequestState state, decimal requested, decimal effective, decimal remaining,
            DateTimeOffset requestedAt, DateTimeOffset finishedAt, bool unreliable, bool paidLooking) =>
            new(id, 1, scope, state, requested, effective, remaining, requestedAt, finishedAt, unreliable, Expired: false,
                paidLooking, OverpaidLooking: false, Selected: false);

        public async Task SeedAsync(LicenseDbContext db)
        {
            Seed.Tenant(db, _license, _tenant);
            Seed.License(db, _otherLicense, _tenant);
            Seed.Customer(db, _license, _ig, _group);
            Seed.Customer(db, _license, _tt, _group);
            Seed.Customer(db, _license, _copyOfIg, group: null, mergedInto: _ig);
            Seed.Customer(db, _license, _other, group: null);
            Seed.Stream(db, _license, _s1, S0);
            Seed.Stream(db, _license, _s2, T(5));
            Seed.Stream(db, _license, _s3, Now.AddMinutes(-10));

            for (var n = 0; n < 3; n++) Seed.Order(db, _license, _o[n], _s1, _ig, 100m);
            Seed.Order(db, _license, _o[3], _s1, _copyOfIg, 100m);
            Seed.Order(db, _license, _o[4], _s2, _tt, 100m);
            Seed.Order(db, _license, _o[5], _s2, _tt, 100m);
            Seed.Order(db, _license, _o[6], _s3, _ig, 100m);
            Seed.Order(db, _license, _o[7], _s1, _other, 100m);
            var bound = db.Orders.Local.Single(o => o.Id == _o[0]);
            bound.ShipmentId = _shipment;
            bound.ShipmentSetAt = T(3);

            Seed.Lease(db, _license, _a, UpperS1, T(1), _o[..3], 100m, [_copyOfIg]);
            Seed.Lease(db, _license, _b, Seed.SessionScope(_s1), T(2), _o[..4], 100m, [_ig, _tt]);
            Seed.Lease(db, _license, _c, Seed.SessionScope(_s2), T(5), _o[4..6], 100m, [_ig, _tt],
                state: PaymentRequestState.Sending, leaseUntil: T(5).AddMinutes(2));
            Seed.Lease(db, _license, _d, PaymentRequestRules.CumulativeScope, T(4), [_o[0], _o[4]], 100m, [_ig, _tt]);
            Seed.Backfill(db, _license, _e, PaymentRequestRules.LegacyScope, S0.AddDays(-2), S0.AddDays(-1), 150m, [_tt]);
            Seed.Lease(db, _license, _f, Seed.SessionScope(_s3), Now.AddMinutes(-1), [_o[6]], 100m, [_ig, _tt],
                state: PaymentRequestState.Sending, leaseUntil: Now.AddMinutes(1));
            Seed.Lease(db, _license, _g, Seed.SessionScope(_s2), T(6), [_o[4]], 100m, [_ig],
                state: PaymentRequestState.Abandoned);
            Seed.Lease(db, _license, _h, Seed.SessionScope(_s1), T(3), [_o[7]], 100m, [_other]);
            Seed.Backfill(db, _otherLicense, _i, Seed.SessionScope(_s1), T(3), T(3), 50m, [_ig]);

            Seed.ApprovedPayment(db, _license, _p1, _ig, 380m, T(1.5));
            Seed.Allocation(db, _license, _p1, _a, 380m, T(1.5));
            Seed.ApprovedPayment(db, _license, _p2, _tt, 999m, T(0.5));
            Seed.ApprovedPayment(db, _license, _p3, _tt, 100m, T(6.5));
            Seed.Allocation(db, _license, _p3, _g, 100m, T(6.5));
            db.PaymentShipmentSteps.Add(new PaymentShipmentStep
            {
                Id = _step, PaymentId = _p1, LicenseId = _license, CustomerKey = _ig.ToString("N"),
                State = PaymentShipmentStepState.Bound, CreatedAt = T(3), StateChangedAt = T(3),
                Orders =
                [
                    new PaymentShipmentStepOrder
                    {
                        OrderId = _o[0], LicenseId = _license, RecordId = _b, PriceAtApproval = 100m,
                        BoundShipmentId = _shipment, BoundSetAt = T(3),
                    },
                ],
            });
            await db.SaveChangesAsync();
        }
    }

    /// <summary>Tohum yazıcıları (kaydetmez). Kimlik alanları üretilir, kişisel veri yok.</summary>
    private static class Seed
    {
        public static string SessionScope(Guid stream) => $"{PaymentRequestRules.SessionScopePrefix}{stream:N}";

        /// <summary>Kiracı ve lisansı.</summary>
        public static void Tenant(LicenseDbContext db, Guid license, Guid tenant)
        {
            db.Customers.Add(new Customer { Id = tenant, Email = $"t-{tenant:N}@example.invalid", CreatedAt = S0 });
            License(db, license, tenant);
        }

        public static void License(LicenseDbContext db, Guid license, Guid tenant) =>
            db.Licenses.Add(new License
            {
                Id = license, CustomerId = tenant, LicenseKey = $"er-{Guid.NewGuid():N}", SkuCode = "STD",
                ActivationSlots = 1, IssuedAt = S0.AddDays(-60), ExpiresAt = S0.AddDays(300),
            });

        public static void Customer(LicenseDbContext db, Guid license, Guid id, string? group, Guid? mergedInto = null) =>
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = license, Platform = "instagram", Username = $"u_{id:N}", GroupId = group,
                MergedIntoId = mergedInto, UpdatedAt = S0,
            });

        public static void Stream(LicenseDbContext db, Guid license, Guid id, DateTimeOffset startedAt) =>
            db.StreamSessions.Add(new StreamSession { Id = id, LicenseId = license, StartedAt = startedAt, UpdatedAt = startedAt });

        /// <summary>Basılmış, iptal edilmemiş sipariş.</summary>
        public static void Order(LicenseDbContext db, Guid license, Guid id, Guid stream, Guid customer, decimal price) =>
            db.Orders.Add(new Order
            {
                Id = id, LicenseId = license, SessionId = stream, CustomerId = customer.ToString("N"), Platform = "instagram",
                Username = $"u_{id:N}", Price = price, AddedAt = S0, PrintedAt = S0, UpdatedAt = S0,
            });

        /// <summary>Kira: siparişlerin istekteki fiyatı <paramref name="price"/>, istekte eşik 500, ücret 80, alıcı-öder false;
        /// TBB = PT + ücret. <c>Sending</c> kirada Net ve kapanış anı boştur; öbür hâlde Net = TBB, kapanış istekten 1 dk
        /// sonra.</summary>
        public static void Lease(
            LicenseDbContext db, Guid license, Guid id, string scope, DateTimeOffset at, IReadOnlyList<Guid> orders,
            decimal price, IReadOnlyList<Guid> members, PaymentRequestState state = PaymentRequestState.Delivered,
            DateTimeOffset? leaseUntil = null)
        {
            var productTotal = price * orders.Count;
            var beforeBalance = productTotal + (productTotal < 500m ? 80m : 0m);
            var sending = state == PaymentRequestState.Sending;
            var record = NewRecord(license, id, scope, PaymentRequestKind.Lease, state, at, members);
            record.ProductTotal = productTotal;
            record.TotalBeforeBalance = beforeBalance;
            record.NetAmount = sending ? null : beforeBalance;
            record.AppliedAmount = sending ? null : 0m;
            record.FullyFromBalance = sending ? null : false;
            record.ShippingThresholdAtRequest = 500m;
            record.ShippingFeeAtRequest = 80m;
            record.RecipientPaysAtRequest = false;
            record.LeaseUntil = leaseUntil ?? at + PaymentRequestLeaseService.LeaseDuration;
            record.FinishedAt = sending ? null : at.AddMinutes(1);
            record.RecordOrders = orders
                .Select(o => new PaymentRequestRecordOrder { LicenseId = license, OrderId = o, PriceAtRequest = price })
                .ToList();
            db.PaymentRequestRecords.Add(record);
        }

        /// <summary>Kirasız, siparişsiz kayıt (geri doldurma).</summary>
        public static void Backfill(
            LicenseDbContext db, Guid license, Guid id, string scope, DateTimeOffset at, DateTimeOffset receivedAt,
            decimal net, IReadOnlyList<Guid> members)
        {
            var record = NewRecord(license, id, scope, PaymentRequestKind.Record, PaymentRequestState.Delivered, at, members);
            record.NetAmount = net;
            record.AppliedAmount = 0m;
            record.FullyFromBalance = false;
            record.FinishedAt = receivedAt;
            db.PaymentRequestRecords.Add(record);
        }

        public static void ApprovedPayment(
            LicenseDbContext db, Guid license, Guid id, Guid customer, decimal amount, DateTimeOffset approvedAt) =>
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = license, WpfCustomerId = customer, Amount = amount, PaidAt = approvedAt,
                ReferansNo = $"r-{id:N}", Status = PaymentStatus.Approved, ApprovedAt = approvedAt, CreatedAt = approvedAt,
                UpdatedAt = approvedAt,
            });

        public static void Allocation(
            LicenseDbContext db, Guid license, Guid payment, Guid record, decimal amount, DateTimeOffset at) =>
            db.PaymentExpectationAllocations.Add(new PaymentExpectationAllocation
            {
                Id = Guid.NewGuid(), LicenseId = license, PaymentId = payment, ExpectationId = record,
                Kind = PaymentAllocationKind.Payment, Amount = amount, CreatedAt = at,
            });

        private static PaymentRequestRecord NewRecord(
            Guid license, Guid id, string scope, PaymentRequestKind kind, PaymentRequestState state, DateTimeOffset at,
            IReadOnlyList<Guid> members)
        {
            var hexes = members.Select(m => m.ToString("N")).ToList();
            var personKey = PaymentPersonKey.ForCanonical(members[0], null);
            return new PaymentRequestRecord
            {
                Id = id, LicenseId = license, PersonKey = personKey, PersonKeyHash = PaymentPersonKey.Hash(personKey),
                ScopeKey = scope, OwnerWpfCustomerId = hexes[0], ReplicaId = Guid.NewGuid(), Kind = kind, State = state,
                RequestHash = SHA256.HashData(id.ToByteArray()), StartedAt = at, Version = 1,
                Members = hexes
                    .Select(h => new PaymentRequestMember { LicenseId = license, WpfCustomerId = h, ScopeKey = scope })
                    .ToList(),
            };
        }
    }
}
