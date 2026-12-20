using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Returns;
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

    [Fact]
    public async Task Iade_GenisleyenKapsam_YeniUrunIcinEskiTahsisVeSonrakiHatirlatmaBirlikteOkunur()
    {
        var (license, customer, stream, file) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (original, expanded, reminder) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (first, second, rest) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var orders = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        var scope = Seed.SessionScope(stream);
        await using var db = NewSqlDb();
        Seed.Tenant(db, license, Guid.NewGuid());
        Seed.Customer(db, license, customer, null);
        Seed.Stream(db, license, stream, S0);
        foreach (var id in orders) Seed.Order(db, license, id, stream, customer, 100m);
        Seed.Lease(db, license, original, scope, T(1), orders[..3], 100m, [customer]);
        Seed.Lease(db, license, expanded, scope, T(3), orders, 100m, [customer]);
        Seed.Lease(db, license, reminder, scope, T(6), orders, 100m, [customer]);
        Seed.ApprovedPayment(db, license, first, customer, 380m, T(2));
        Seed.ApprovedPayment(db, license, second, customer, 40m, T(4));
        Seed.ApprovedPayment(db, license, rest, customer, 60m, T(7));
        Seed.Allocation(db, license, first, original, 380m, T(2));
        Seed.Allocation(db, license, second, expanded, 40m, T(4));
        Seed.Allocation(db, license, rest, reminder, 60m, T(7));
        db.Shipments.Add(new Shipment
        {
            Id = file, LicenseId = license, CustomerId = customer.ToString("N"), Status = ShipmentStatus.Shipped,
            CumulativeAmount = 400m, CreatedAt = T(5), ShippedAt = T(8), UpdatedAt = T(8),
        });
        var step = new PaymentShipmentStep
        {
            Id = Guid.NewGuid(), PaymentId = second, LicenseId = license, CustomerKey = customer.ToString("N"),
            State = PaymentShipmentStepState.Bound, CreatedAt = T(4), StateChangedAt = T(5),
        };
        foreach (var order in db.Orders.Local)
        {
            order.ShipmentId = file;
            order.ShipmentSetAt = T(5);
            step.Orders.Add(new PaymentShipmentStepOrder
            {
                OrderId = order.Id, LicenseId = license, RecordId = expanded, PriceAtApproval = 100m,
                BoundShipmentId = file, BoundSetAt = T(5),
            });
        }
        db.PaymentShipmentSteps.Add(step);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await using var transaction = await db.Database.BeginTransactionAsync();
        var last = orders[^1];
        var added = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == last);
        var evidence = new ReturnPaymentEvidence(db, new CustomerIdResolver(db));
        var paid = await evidence.ReadAsync(license, [added], default, hold: true);
        paid[last].EligibleAmount.Should().Be(100m);
    }

    /// <summary>
    /// S3d geri alınınca önceki imaj (S3a) S3d'nin kart seçimiyle yazdığı boş <c>RecordId</c>'li adım siparişini düşmeden
    /// okur: satır ham SQL'le yazılır. 200 ödenmiş istekte o1'i ödemenin adımı kart seçimiyle bağladı (decide fiyatı 50).
    /// Okuyucu bağı tahsissiz sayar (§2.1: kart seçiminin bağı tahsisten sonra kurulsa da) ve kalanı aynı etkin tutardan bulur:
    /// <c>PriceAtApproval</c> adım siparişine <c>OrderId</c> ile eşlenir, <c>RecordId</c>'den bağımsız (Karar 8e): 50 + 100 +
    /// 100 + 80 = 330, kalan 130. Aynı adımın kartta aday olup seçilmeyen o2 satırı (<c>Excluded</c> = 1, bağsız, fiyatı 50) da
    /// ham SQL'le yazılır: bağsız satır borca girmez, kalan aynı (S3d geri alınınca sütunu bilmeyen önceki imaj da onu okur).
    /// Aynı satır isteği seçmiş adımınki olunca kayıt güvenilir, kalan aynı.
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
            // Şemayı EnsureCreated kurdu: Excluded'ın DEFAULT'u yalnız göçte var, ham SQL sütunu verir.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO [PaymentShipmentStepOrders]
                    ([StepId], [OrderId], [LicenseId], [RecordId], [PriceAtApproval], [BoundShipmentId], [BoundSetAt],
                     [Excluded])
                VALUES ({step}, {orders[0]}, {license}, NULL, {50m}, {shipment}, {boundAt}, 0),
                       ({step}, {orders[1]}, {license}, NULL, {50m}, NULL, NULL, 1)
                """);
        }

        await using (var db = NewSqlDb())
            (await Reader(db).ReadAsync(license, ig, 380m, Now, CancellationToken.None)).Rows
                .Should().ContainSingle().Which.Should().BeEquivalentTo(
                    new { RecordId = request, Effective = 330m, Remaining = 130m, Unreliable = true },
                    "boş RecordId kart seçimidir: bağ tahsissiz sayılır, decide fiyatı borca girer");

        await using (var db = NewSqlDb())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE [PaymentShipmentStepOrders] SET [RecordId] = {request}
                WHERE [StepId] = {step} AND [OrderId] = {orders[0]}
                """);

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

    /// <summary>
    /// Okuyucunun S3b sorguları (tahsis görüntüsü, jetonlar, salt okunur tahsis satırları ve tahsisin ödemesinin banka kaynaklı
    /// olup olmadığının EXISTS'i; S3b planı Görev 6) ve yazıcının kapsam kümesi
    /// (<see cref="PaymentAllocationWriter.ScopeRecordsAsync"/>) gerçek SQL'de. Aynı senaryo (<see cref="AllocationScenario"/>)
    /// InMemory'de de koşar: SQL'in sonucu beklenene, InMemory'ninki SQL'inkine eşit.
    /// </summary>
    [Fact]
    public async Task Okuyucunun_yeni_sorgulari_SQLe_cevrilir()
    {
        var s = new AllocationScenario();
        await using (var seed = NewSqlDb()) await s.SeedAsync(seed);
        await using var memory = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase($"allocation-reader-sql-{Guid.NewGuid():N}").Options);
        await s.SeedAsync(memory);

        await using var sql = NewSqlDb();
        var fromSql = await s.RunAsync(sql);
        var fromMemory = await s.RunAsync(memory);

        s.AssertExpected(fromSql);
        fromMemory.Read.Allocation.Should().Equal(fromSql.Read.Allocation);
        fromMemory.Read.Tokens.Should().BeEquivalentTo(fromSql.Read.Tokens, o => o.WithStrictOrdering());
        fromMemory.Read.Closed.Should().Equal(fromSql.Read.Closed);
        fromMemory.ScopeOfA.Should().Equal(fromSql.ScopeOfA);
        fromMemory.ScopeOfGAndC2.Should().Equal(fromSql.ScopeOfGAndC2);
    }

    /// <summary>
    /// Kayıt jetonu okuyucunun gördüğü sürümle artar (S3b planı Karar 8; tasarım §5.3). Araya yazım yokken akış geçer: A 1 → 2,
    /// 200'lük tahsis yazılır. Sonra yeniden okunur (A 2), okumadan sonra ayrı bir bağlam <c>Version + 1</c> commit eder: yazıcının
    /// kaydı <see cref="DbUpdateConcurrencyException"/> ile düşer, ikinci tahsis yazılmaz. Yazıcı kaydı izleyerek yeniden okur ama
    /// jetonun özgün değerini okuyucunun sürümüne çeker: yeniden okunan sürümle artsaydı arada commit olan yazımı görmeden geçerdi
    /// (RCSI'da kilitsiz okuma onu beklemez).
    /// </summary>
    [Fact]
    public async Task Yazici_jetonu_okuyucunun_surumuyle_artirir_arada_artan_kayit_duser()
    {
        var license = Guid.NewGuid();
        var (ig, stream, request, payment) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SeedSingleLeaseAsync(license, ig, stream, request, payment);

        await using (var db = NewSqlDb())
        {
            var p = await Reader(db).ReadAsync(license, ig, 200m, Now, CancellationToken.None);
            await AllocateAsync(db, p, license, payment, request, 200m, T(3));
            await db.SaveChangesAsync();
        }

        await using (var db = NewSqlDb())
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == request)).Version.Should().Be(2,
                "jeton okuyucunun sürümünden bir artar");

        await using (var db = NewSqlDb())
        {
            var p = await Reader(db).ReadAsync(license, ig, 180m, Now, CancellationToken.None);
            await using (var other = NewSqlDb())
            {
                var record = await other.PaymentRequestRecords.SingleAsync(r => r.Id == request);
                record.Version++;
                await other.SaveChangesAsync();
            }
            await AllocateAsync(db, p, license, payment, request, 180m, T(4));
            var save = () => db.SaveChangesAsync();

            await save.Should().ThrowAsync<DbUpdateConcurrencyException>("kayıt okunduktan sonra başka bağlamda yazıldı");
        }

        await using (var db = NewSqlDb())
        {
            (await db.PaymentExpectationAllocations.Select(a => a.Amount).ToListAsync()).Should().Equal(
                new[] { 200m }, "düşen kayıt tahsis yazmaz");
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == request)).Version.Should().Be(3,
                "yalnız araya giren yazım arttırdı");
        }
    }

    /// <summary>
    /// Aynı tahsisi geri alan iki yol satırda çarpışır (S3b planı Karar 17, 20; tasarım §6, §11.2). İki bağlam tahsisi geri
    /// alınmamışken okur; biri geri alıp kaydeder (A 1 → 2), öbürü ondan sonra geri alır. İkincinin kapsam jetonu taze okunduğu
    /// için tutar, ama tahsisin <c>ReversedAt</c> jetonu (özgün değer boş) tutmaz: kayıt
    /// <see cref="DbUpdateConcurrencyException"/> ile düşer; ilk geri almanın anı ve tek jeton artışı kalır.
    /// </summary>
    [Fact]
    public async Task Ayni_tahsisin_iki_geri_almasindan_biri_jetonda_duser()
    {
        var license = Guid.NewGuid();
        var (ig, stream, request, payment) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SeedSingleLeaseAsync(license, ig, stream, request, payment);
        Guid allocation;
        await using (var db = NewSqlDb())
        {
            allocation = Seed.Allocation(db, license, payment, request, 380m, T(3));
            await db.SaveChangesAsync();
        }

        await using var first = NewSqlDb();
        await using var second = NewSqlDb();
        var mine = await first.PaymentExpectationAllocations.SingleAsync(a => a.Id == allocation);
        var theirs = await second.PaymentExpectationAllocations.SingleAsync(a => a.Id == allocation);

        await new PaymentAllocationWriter(first).ReverseAsync([mine], T(5), CancellationToken.None);
        await first.SaveChangesAsync();
        await new PaymentAllocationWriter(second).ReverseAsync([theirs], T(6), CancellationToken.None);
        var save = () => second.SaveChangesAsync();

        await save.Should().ThrowAsync<DbUpdateConcurrencyException>("tahsis okunduktan sonra geri alındı");
        await using var check = NewSqlDb();
        (await check.PaymentExpectationAllocations.SingleAsync()).ReversedAt.Should().Be(T(5));
        (await check.PaymentRequestRecords.SingleAsync(r => r.Id == request)).Version.Should().Be(2,
            "düşen geri alma jetonu artırmaz");
    }

    /// <summary>Tek kişilik (IG, grupsuz) lisans: yayın, üç sipariş (100'den), A kirası (t1; 380, sürüm 1) ve tahsislerin
    /// ödemesi olarak "Evet"le onaylanmış bir ödeme.</summary>
    private async Task SeedSingleLeaseAsync(Guid license, Guid ig, Guid stream, Guid request, Guid payment)
    {
        var orders = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        await using var db = NewSqlDb();
        Seed.Tenant(db, license, Guid.NewGuid());
        Seed.Customer(db, license, ig, group: null);
        Seed.Stream(db, license, stream, S0);
        foreach (var order in orders) Seed.Order(db, license, order, stream, ig, 100m);
        Seed.Lease(db, license, request, Seed.SessionScope(stream), T(1), orders, 100m, [ig]);
        Seed.ApprovedPayment(db, license, payment, ig, 380m, T(2), PaymentApprovalSource.BankHuman);
        await db.SaveChangesAsync();
    }

    /// <summary>"Evet"in akışı (kaydetmez): seçilen kaydın birimi, kuralın satırları ve birimin okunan jetonlarıyla yazım.</summary>
    private static async Task AllocateAsync(
        LicenseDbContext db, PersonExpectations read, Guid license, Guid payment, Guid record, decimal amount,
        DateTimeOffset at)
    {
        var units = PaymentAllocationWriter.ConfirmUnits(read, [record]);
        await new PaymentAllocationWriter(db).WriteAsync(
            license, payment, PaymentExpectationMath.AllocateConfirm(units, amount), units.SelectMany(u => read.Tokens[u.Key]),
            at, CancellationToken.None);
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

    /// <summary>
    /// Tahsis görüntüsünün senaryosu (S3b planı Görev 6). Kişi {IG, TT} (aynı üretilmiş <c>GroupId</c>) ve başka bir kişi; üç
    /// yayın:
    /// <list type="bullet">
    ///   <item>S1: A (t1, {o0, o1, o2} 380, sürüm 2); R1 (dekont, <c>ReceiptHuman</c>) 380 tahsisli (t1,5), R0'ın 50'lik
    ///   tahsisi geri alınmış. Kalan 0, bağsız siparişli: listede; R1'in tahsisi salt okunur döner. Başka kişinin H'si (t3)
    ///   okunmaz, A'nın kapsam kümesine de girmez.</item>
    ///   <item>S2: B (t3, {o3, o4, o5} 380). Vazgeçilmiş G (t2,5, üyesi yalnız TT, kapsamı büyük harfle yazılmış) R2 (dekont)
    ///   ile 80 tahsisli; K ("Evet", <c>BankHuman</c>) B'ye 300. Kalan 0: birimin tahsisi olarak R2'nin G'deki tahsisi döner,
    ///   K'ninki dönmez (banka kaynaklı); jeton yalnız B'dir (G vazgeçilmiş). G'nin kapsam kümesi B'dir.</item>
    ///   <item>S3 (Birleştir): C1 (t4, {o6, o7} 280) ve C2 (t5, {o8} 180), üyesi IG. Birim kayıttır; iki birimin jetonu C1 ve
    ///   C2, C2'nin kapsam kümesi de.</item>
    /// </list>
    /// <see cref="SeedAsync"/> her çağrıda aynı Id'lerle yeni varlıklar kurar.
    /// </summary>
    private sealed class AllocationScenario
    {
        private readonly Guid _tenant = Guid.NewGuid();
        private readonly Guid _license = Guid.NewGuid();
        private readonly Guid _ig = Guid.NewGuid();
        private readonly Guid _tt = Guid.NewGuid();
        private readonly Guid _other = Guid.NewGuid();
        private readonly Guid _s1 = Guid.NewGuid();
        private readonly Guid _s2 = Guid.NewGuid();
        private readonly Guid _s3 = Guid.NewGuid();
        private readonly Guid[] _o = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();
        private readonly Guid _a = Guid.NewGuid();
        private readonly Guid _b = Guid.NewGuid();
        private readonly Guid _g = Guid.NewGuid();
        private readonly Guid _h = Guid.NewGuid();
        private readonly Guid _c1 = Guid.NewGuid();
        private readonly Guid _c2 = Guid.NewGuid();
        private readonly Guid _r0 = Guid.NewGuid();
        private readonly Guid _r1 = Guid.NewGuid();
        private readonly Guid _r2 = Guid.NewGuid();
        private readonly Guid _k = Guid.NewGuid();
        private readonly Guid _r1Allocation = Guid.NewGuid();
        private readonly Guid _r2Allocation = Guid.NewGuid();
        private readonly string _group = $"G-{Guid.NewGuid():N}";

        public async Task<(PersonExpectations Read, IReadOnlyList<RecordToken> ScopeOfA,
            IReadOnlyList<RecordToken> ScopeOfGAndC2)> RunAsync(LicenseDbContext db)
        {
            var read = await Reader(db).ReadAsync(_license, _ig, 380m, Now, CancellationToken.None);
            var writer = new PaymentAllocationWriter(db);
            return (read,
                await writer.ScopeRecordsAsync(_license, [_a], CancellationToken.None),
                await writer.ScopeRecordsAsync(_license, [_g, _c2], CancellationToken.None));
        }

        public void AssertExpected(
            (PersonExpectations Read, IReadOnlyList<RecordToken> ScopeOfA, IReadOnlyList<RecordToken> ScopeOfGAndC2) actual)
        {
            var (s1, s2, s3) = (Seed.SessionScope(_s1), Seed.SessionScope(_s2), Seed.SessionScope(_s3));
            var p = actual.Read;
            p.Allocation.Select(r => r.RecordId).Should().Equal(_a, _b, _c1, _c2);
            p.Allocation[0].Should().Be(
                new AllocationRow(_a, s1, T(1), true, 380m, 380m, 380m, 0m, false, false, false, Listed: true));
            p.Allocation[1].Should().Be(
                new AllocationRow(_b, s2, T(3), true, 380m, 380m, 380m, 0m, false, false, false, Listed: true));
            var (c1, c2) = (p.Allocation[2], p.Allocation[3]);
            (c1 with { UnitKey = s3 }).Should().Be(
                new AllocationRow(_c1, s3, T(4), true, 280m, 280m, 0m, 280m, false, false, false, Listed: true));
            (c2 with { UnitKey = s3 }).Should().Be(
                new AllocationRow(_c2, s3, T(5), true, 180m, 180m, 0m, 180m, false, false, false, Listed: true));
            new[] { c1.UnitKey, c2.UnitKey }.Should().OnlyHaveUniqueItems().And.NotContain(new[] { s1, s2, s3 },
                "Birleştir kapsamında birim kayıttır");

            p.Tokens.Keys.Should().BeEquivalentTo(new[] { s1, s2, c1.UnitKey, c2.UnitKey });
            p.Tokens[s1].Should().Equal(new RecordToken(_a, 2));
            p.Tokens[s2].Should().Equal(new RecordToken(_b, 1));
            p.Tokens[c1.UnitKey].Should().Equal(new RecordToken(_c1, 1), new RecordToken(_c2, 1));
            p.Tokens[c2.UnitKey].Should().Equal(p.Tokens[c1.UnitKey]);

            p.Closed.Should().Equal(
                new ReversibleAllocation(_r1Allocation, _a, PaymentAllocationKind.Payment, 380m, s1, T(1)),
                new ReversibleAllocation(_r2Allocation, _g, PaymentAllocationKind.Payment, 80m,
                    $"{PaymentRequestRules.SessionScopePrefix}{_s2.ToString("N").ToUpperInvariant()}", T(2.5)));

            actual.ScopeOfA.Should().Equal(new RecordToken(_a, 2));
            actual.ScopeOfGAndC2.Should().Equal(new RecordToken(_b, 1), new RecordToken(_c1, 1), new RecordToken(_c2, 1));
        }

        public async Task SeedAsync(LicenseDbContext db)
        {
            Seed.Tenant(db, _license, _tenant);
            Seed.Customer(db, _license, _ig, _group);
            Seed.Customer(db, _license, _tt, _group);
            Seed.Customer(db, _license, _other, group: null);
            Seed.Stream(db, _license, _s1, S0);
            Seed.Stream(db, _license, _s2, T(2));
            Seed.Stream(db, _license, _s3, T(3.5));

            for (var n = 0; n < 3; n++) Seed.Order(db, _license, _o[n], _s1, _ig, 100m);
            for (var n = 3; n < 6; n++) Seed.Order(db, _license, _o[n], _s2, _tt, 100m);
            for (var n = 6; n < 9; n++) Seed.Order(db, _license, _o[n], _s3, _ig, 100m);
            Seed.Order(db, _license, _o[9], _s1, _other, 100m);

            Seed.Lease(db, _license, _a, Seed.SessionScope(_s1), T(1), _o[..3], 100m, [_ig, _tt]);
            db.PaymentRequestRecords.Local.Single(r => r.Id == _a).Version = 2;
            Seed.Lease(db, _license, _h, Seed.SessionScope(_s1), T(3), [_o[9]], 100m, [_other]);
            Seed.Lease(db, _license, _b, Seed.SessionScope(_s2), T(3), _o[3..6], 100m, [_ig, _tt]);
            Seed.Lease(db, _license, _g,
                $"{PaymentRequestRules.SessionScopePrefix}{_s2.ToString("N").ToUpperInvariant()}", T(2.5), [_o[3]], 100m,
                [_tt], state: PaymentRequestState.Abandoned);
            Seed.Lease(db, _license, _c1, Seed.SessionScope(_s3), T(4), _o[6..8], 100m, [_ig]);
            Seed.Lease(db, _license, _c2, Seed.SessionScope(_s3), T(5), [_o[8]], 100m, [_ig]);

            Seed.ApprovedPayment(db, _license, _r0, _other, 50m, T(1.2), PaymentApprovalSource.ReceiptHuman);
            Seed.Allocation(db, _license, _r0, _a, 50m, T(1.2), reversedAt: T(1.3));
            Seed.ApprovedPayment(db, _license, _r1, _ig, 380m, T(1.5), PaymentApprovalSource.ReceiptHuman);
            Seed.Allocation(db, _license, _r1, _a, 380m, T(1.5), id: _r1Allocation);
            Seed.ApprovedPayment(db, _license, _r2, _tt, 80m, T(2.6), PaymentApprovalSource.ReceiptHuman);
            Seed.Allocation(db, _license, _r2, _g, 80m, T(2.6), id: _r2Allocation);
            Seed.ApprovedPayment(db, _license, _k, _tt, 300m, T(3.5), PaymentApprovalSource.BankHuman);
            Seed.Allocation(db, _license, _k, _b, 300m, T(3.5));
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

        /// <summary>Onaylı ödeme; onay kaynağı verilmezse boş (S3b öncesi dekont).</summary>
        public static void ApprovedPayment(
            LicenseDbContext db, Guid license, Guid id, Guid customer, decimal amount, DateTimeOffset approvedAt,
            PaymentApprovalSource? source = null) =>
            db.Payments.Add(new Payment
            {
                Id = id, LicenseId = license, WpfCustomerId = customer, Amount = amount, PaidAt = approvedAt,
                ReferansNo = $"r-{id:N}", Status = PaymentStatus.Approved, ApprovalSource = source, ApprovedAt = approvedAt,
                CreatedAt = approvedAt, UpdatedAt = approvedAt,
            });

        /// <summary><c>Payment</c> tahsisi; Id'si (verilmezse üretilir) döner.</summary>
        public static Guid Allocation(
            LicenseDbContext db, Guid license, Guid payment, Guid record, decimal amount, DateTimeOffset at,
            Guid? id = null, DateTimeOffset? reversedAt = null)
        {
            var allocation = new PaymentExpectationAllocation
            {
                Id = id ?? Guid.NewGuid(), LicenseId = license, PaymentId = payment, ExpectationId = record,
                Kind = PaymentAllocationKind.Payment, Amount = amount, CreatedAt = at, ReversedAt = reversedAt,
            };
            db.PaymentExpectationAllocations.Add(allocation);
            return allocation.Id;
        }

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
