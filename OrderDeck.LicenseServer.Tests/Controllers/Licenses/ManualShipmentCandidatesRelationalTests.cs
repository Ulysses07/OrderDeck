using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ManualShipmentCandidatesRelationalTests(SqlServerContainerFixture sql)
{
    [Fact]
    public async Task ElleGir_TekAday_Isteksiz_SqlOkumasiSinirli()
    {
        using var factory = new RelationalApiFactory(await sql.CreateDatabaseAsync());
        var kit = await Kit.CreateAsync(factory);
        var customer = RunnerSeed.NewCustomer();
        await kit.SeedReplicaAsync(kit.ReplicaId, DateTimeOffset.UtcNow);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);

        var other = await kit.SecondLicenseAsync();
        var request = await RunnerSeed.RequestAsync(other, customer, session, [order], 0m, DateTimeOffset.UtcNow);
        // Başka lisansta aynı sipariş Id'si de var. Küçük tabloda en ucuz plan tarama olabilir.
        await other.WithDbAsync(async db =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH d(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS v(n))
                INSERT INTO PaymentRequestRecordOrders (LicenseId, RecordId, OrderId, PriceAtRequest)
                SELECT TOP (20000) {other.LicenseId}, {request}, NEWID(), 1
                FROM d a CROSS JOIN d b CROSS JOIN d c CROSS JOIN d e CROSS JOIN d f;
                UPDATE STATISTICS PaymentRequestRecordOrders WITH FULLSCAN;
                """);
        });

        var before = await UsageAsync();
        var row = (await ReadAsync(kit, customer)).Single();
        row.GetProperty("orderId").GetGuid().Should().Be(order.Id);
        row.GetProperty("paidRequest").GetBoolean().Should().BeFalse();
        var after = await UsageAsync();
        after.Seeks.Should().BeGreaterThan(before.Seeks);
        after.Scans.Should().Be(before.Scans);

        // Yalnız bu testin veritabanında, gerçek uç çağrısının iki yanında sayaç farkını ölç.
        Task<(long Seeks, long Scans)> UsageAsync() => kit.ReadDbAsync(async db =>
        {
            var usage = await db.Database.SqlQueryRaw<IndexUsage>("""
                SELECT COALESCE(SUM(CASE WHEN i.name = 'IX_PaymentRequestRecordOrders_LicenseId_OrderId'
                                         THEN u.user_seeks ELSE 0 END), 0) AS Seeks,
                       COALESCE(SUM(u.user_scans), 0) AS Scans
                FROM sys.indexes i
                LEFT JOIN sys.dm_db_index_usage_stats u ON u.database_id = DB_ID()
                     AND i.object_id = u.object_id AND i.index_id = u.index_id
                WHERE i.object_id = OBJECT_ID('PaymentRequestRecordOrders')
                """).SingleAsync();
            return (usage.Seeks, usage.Scans);
        });
    }

    private sealed class IndexUsage
    {
        public long Seeks { get; set; }
        public long Scans { get; set; }
    }

    [Fact]
    public async Task ElleGir_HamAnahtarlar_SecimliBaglamaIleAyniAdaylariVeTavaniKullanir()
    {
        using var factory = new AttachFactory(await sql.CreateDatabaseAsync());
        var kit = await Kit.CreateAsync(factory);
        await kit.SeedReplicaAsync(kit.ReplicaId, DateTimeOffset.UtcNow);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var raw = $"yerel-{Guid.NewGuid():N}";
        var keys = new[] { raw, raw.ToUpperInvariant(), raw + " " };
        var orders = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var key in keys)
            orders[key] = (await RunnerSeed.OrderAsync(kit, session, key, 100m)).Id;

        foreach (var key in keys)
        {
            var rows = await ReadAsync(kit, key);
            rows.Should().OnlyContain(row => row.GetProperty("paidRequest").ValueKind == JsonValueKind.Null);
            // Bayat sürümle komutun gördüğü gerçek kümeyi al. Ham anahtar eşitliğini testte yeniden kurma.
            using var stale = await AttachAsync(key, orders[key], 2);
            stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var problem = await Kit.ProblemAsync(stale);
            problem.GetProperty("title").GetString().Should().Be("stale");
            var candidates = problem.GetProperty("candidates").EnumerateArray().Select(Token).ToArray();
            candidates.Should().Contain((orders[key], 1));
            rows.Select(Token).Should().BeEquivalentTo(candidates);
        }

        var guid = RunnerSeed.NewCustomer();
        var order = await RunnerSeed.OrderAsync(kit, session, guid, 100m);
        (await ReadAsync(kit, guid.ToUpperInvariant())).Single().GetProperty("orderId").GetGuid().Should().Be(order.Id);

        var otherFile = await kit.SeedShipmentAsync(keys[1], ShipmentStatus.Held, 0m, derived: true,
            createdAt: Kit.StartedAt.AddHours(1));
        var ownFile = await kit.SeedShipmentAsync(raw, ShipmentStatus.Pending, 0m, derived: true,
            createdAt: Kit.StartedAt.AddHours(2));
        var selected = (await ReadAsync(kit, raw)).Select(Token).Single(row => row.Id == orders[raw]);
        using var applied = await AttachAsync(raw, selected.Id, selected.Version);
        applied.StatusCode.Should().Be(HttpStatusCode.OK);
        (await kit.OrderAsync(selected.Id)).ShipmentId.Should().Be(ownFile.Id);
        (await kit.ShipmentAsync(ownFile.Id)).CumulativeAmount.Should().Be(100m);
        (await kit.ShipmentAsync(otherFile.Id)).Version.Should().Be(otherFile.Version);
        (await kit.OrderAsync(orders[keys[1]])).ShipmentId.Should().BeNull();
        (await kit.OrderAsync(orders[keys[2]])).ShipmentId.Should().BeNull();

        // SQL'in eşit saydığı anahtarla birlikte tavan aşılırsa okuma ve komut birlikte durur.
        var next = await RunnerSeed.OrderAsync(kit, session, raw, 100m);
        await kit.WithDbAsync(async db =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH d(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS v(n))
                INSERT INTO Orders (Id, LicenseId, SessionId, CustomerId, Platform, Username, MessageText, Price,
                                    AddedAt, UpdatedAt, IsShippingFee, IsBackupPromoted, IsTentativeBackup, SyncVersion, OriginReplicaId)
                SELECT TOP ({SalesCommandService.MaxSetOrders}) NEWID(), LicenseId, SessionId, CustomerId, Platform, Username,
                       MessageText, Price, AddedAt, UpdatedAt, 0, 0, 0, SyncVersion, OriginReplicaId
                FROM Orders CROSS JOIN d a CROSS JOIN d b CROSS JOIN d c CROSS JOIN d e WHERE Id = {orders[keys[1]]};
                """);
        });
        using var read = await PostCandidatesAsync(kit, raw);
        using var attach = await AttachAsync(raw, next.Id, next.SyncVersion);
        foreach (var response in new[] { read, attach })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await Kit.ProblemAsync(response)).GetProperty("title").GetString().Should().Be("too-many-candidates");
        }
        (await kit.OrderAsync(next.Id)).ShipmentId.Should().BeNull();
        (await kit.ShipmentAsync(ownFile.Id)).CumulativeAmount.Should().Be(100m);
        (await kit.ShipmentAsync(otherFile.Id)).Version.Should().Be(otherFile.Version);

        static (Guid Id, int Version) Token(JsonElement row) =>
            (row.GetProperty("orderId").GetGuid(), row.GetProperty("version").GetInt32());

        Task<HttpResponseMessage> AttachAsync(string customerId, Guid id, int version) =>
            kit.SendAsync(kit.Body(Guid.NewGuid(), "attach-shipment",
                new { customerId, proposedShipmentId = Guid.NewGuid(), subset = true }, [(id, version)]));
    }

    [Fact]
    public async Task Bosluklu_yayin_GUID_ile_bakiyeden_kapanan_son_istek_genis_okuyucuyla_ayni_kaniti_verir()
    {
        using var factory = new RelationalApiFactory(await sql.CreateDatabaseAsync());
        var kit = await Kit.CreateAsync(factory);
        var now = DateTimeOffset.UtcNow;
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        var customer = RunnerSeed.NewCustomer();
        var paid = new Dictionary<Guid, Guid>();
        foreach (var padding in new[] { " ", "\t\u00a0" })
        {
            var session = await kit.SeedSessionAsync(Kit.Phase.Released);
            var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
            await RunnerSeed.RequestAsync(kit, customer, session, [order], 0m, now.AddHours(-3));
            var last = await RunnerSeed.RequestAsync(kit, customer, session, [order], 0m, now.AddHours(-2));
            await SetScopeAsync(kit, last, $"session:{padding}{session.ToString("N").ToUpperInvariant()}{padding}");
            await kit.WithDbAsync(async db =>
            {
                var record = await db.PaymentRequestRecords.SingleAsync(r => r.Id == last);
                (record.AppliedAmount, record.NetAmount, record.FullyFromBalance) = (100m, 0m, true);
            });
            paid[order.Id] = last;
        }

        using var scope = factory.Services.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>();
        var full = await reader.ReadAsync(kit.LicenseId, Guid.Parse(customer), 0m, now, CancellationToken.None);
        var rows = (await ReadAsync(kit, customer)).ToDictionary(row => row.GetProperty("orderId").GetGuid());
        foreach (var (orderId, last) in paid)
        {
            var remaining = full.Allocation.Single(r => r.RecordId == last).Remaining;
            remaining.Should().Be(0m);
            rows[orderId].GetProperty("paidRequest").GetBoolean().Should().Be(remaining <= 0m);
        }
    }

    [Fact]
    public async Task Kapsam_sinirinda_yayin_yazimlari_bir_legacy_anahtarlari_ayri_sayilir()
    {
        using var factory = new RelationalApiFactory(await sql.CreateDatabaseAsync());
        var kit = await Kit.CreateAsync(factory);
        var now = DateTimeOffset.UtcNow;
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var old = await RunnerSeed.RequestAsync(kit, customer, session, [order], 0m, now.AddYears(-1));
        for (var i = 0; i < PaymentExpectationReader.MaxScopes - 4; i++)
            await RunnerSeed.RequestAsync(kit, customer, Guid.NewGuid(), [], 0m, now.AddHours(-24 - i));

        var recent = Guid.NewGuid();
        await RunnerSeed.RequestAsync(kit, customer, recent, [], 0m, now.AddHours(-6));
        var reminder = await RunnerSeed.RequestAsync(kit, customer, recent, [], 0m, now.AddHours(-5));
        await SetScopeAsync(kit, reminder, $"session: \t{recent:N} ");
        var key = $"kapsam-{Guid.NewGuid():N}";
        await AddLegacyAsync(key);
        await AddLegacyAsync(key.ToUpperInvariant());
        await CompareAsync(included: true);
        await AddLegacyAsync(key + " ");
        await CompareAsync(included: false);

        async Task AddLegacyAsync(string suffix)
        {
            var id = await RunnerSeed.RequestAsync(kit, customer, Guid.NewGuid(), [], 0m, now.AddHours(-2));
            await SetScopeAsync(kit, id, $"legacy:{suffix}");
        }

        async Task CompareAsync(bool included)
        {
            using var scope = factory.Services.CreateScope();
            var reader = scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>();
            var full = await reader.ReadAsync(kit.LicenseId, Guid.Parse(customer), 0m, now, CancellationToken.None);
            full.Allocation.Any(r => r.RecordId == old).Should().Be(included);
            var proof = (await ReadAsync(kit, customer)).Single().GetProperty("paidRequest");
            proof.ValueKind.Should().Be(included ? JsonValueKind.False : JsonValueKind.Null);
        }
    }

    private static Task SetScopeAsync(Kit kit, Guid id, string key)
    {
        PaymentRequestRules.IsRecordScope(key).Should().BeTrue();
        return kit.WithDbAsync(async db =>
        {
            var record = await db.PaymentRequestRecords.Include(r => r.Members).SingleAsync(r => r.Id == id);
            record.ScopeKey = key;
            if (PaymentRequestRules.SessionOf(key) is null) record.Kind = PaymentRequestKind.Record;
            foreach (var member in record.Members) member.ScopeKey = key;
        });
    }

    [Fact]
    public async Task Son_istekten_okuma_sirasinda_vazgecilirse_sinir_disindaki_eski_kayit_odeme_kaniti_olmaz()
    {
        using var factory = new ProbeFactory(await sql.CreateDatabaseAsync());
        var kit = await Kit.CreateAsync(factory);
        var now = DateTimeOffset.UtcNow;
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        var customer = RunnerSeed.NewCustomer();
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var old = await RunnerSeed.RequestAsync(kit, customer, session, [order], 0m, now.AddYears(-1));
        for (var i = 0; i < PaymentExpectationReader.MaxScopes; i++)
            await RunnerSeed.RequestAsync(kit, customer, Guid.NewGuid(), [], 0m, now.AddHours(-2 - i));

        var proof = (await ReadAsync(kit, customer)).Single().GetProperty("paidRequest");
        proof.ValueKind.Should().Be(JsonValueKind.Null);

        // Eski istek bakiyeyle kapanmış, aynı siparişin daha yeni isteğinde ise kalan var.
        var latest = await RunnerSeed.RequestAsync(kit, customer, session, [order], 0m, now.AddHours(-1));
        await kit.WithDbAsync(async db =>
        {
            var record = await db.PaymentRequestRecords.SingleAsync(r => r.Id == old);
            (record.AppliedAmount, record.NetAmount, record.FullyFromBalance) = (100m, 0m, true);
            (await db.PaymentRequestRecords.SingleAsync(r => r.Id == latest)).State = PaymentRequestState.Unconfirmed;
        });
        (await ReadAsync(kit, customer)).Single().GetProperty("paidRequest").GetBoolean().Should().BeFalse();

        // Tam kayıt sorgusundan hemen önce başka bir bağlantı son istekten vazgeçiyor.
        // Bu isteğin zamanı, tek başına sınır dışında kalan eski kaydı listeye sokmamalı.
        factory.Probe.Reset();
        factory.Probe.BeforeRecords = () => kit.WithDbAsync(async db =>
        {
            await db.PaymentRequestRecords.Where(r => r.Id == latest && r.State == PaymentRequestState.Unconfirmed)
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.State, PaymentRequestState.Abandoned)
                    .SetProperty(r => r.Version, r => r.Version + 1));
        });
        var after = (await ReadAsync(kit, customer)).Single().GetProperty("paidRequest");
        factory.Probe.Records.Should().BeEquivalentTo([old]);
        after.ValueKind.Should().Be(JsonValueKind.Null);

        // Adayı içermeyen yeni bir istek de aynı kapsamı yeniden değerlendirmeye sokar.
        var reminder = await RunnerSeed.RequestAsync(kit, customer, session, [], 0m, now.AddMinutes(-30));
        factory.Probe.Reset();
        (await ReadAsync(kit, customer)).Single().GetProperty("paidRequest").GetBoolean().Should().BeTrue();
        factory.Probe.Records.Should().Contain(reminder);
    }

    [Fact]
    public async Task Suresi_gecmis_adaylar_yirminci_kapsamda_ayni_zamanda_ise_kayit_Id_sirasi_korunur()
    {
        using var factory = new RelationalApiFactory(await sql.CreateDatabaseAsync());
        var kit = await Kit.CreateAsync(factory);
        var now = DateTimeOffset.UtcNow;
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        var customer = RunnerSeed.NewCustomer();
        var old = now.AddYears(-1);
        var requests = new Dictionary<Guid, Guid>();
        for (var i = 0; i < 2; i++)
        {
            var stream = await kit.SeedSessionAsync(Kit.Phase.Released);
            var order = await RunnerSeed.OrderAsync(kit, stream, customer, 100m);
            requests[await RunnerSeed.RequestAsync(kit, customer, stream, [order], 0m, old)] = order.Id;
        }
        for (var i = 1; i < PaymentExpectationReader.MaxScopes; i++)
            await RunnerSeed.RequestAsync(kit, customer, Guid.NewGuid(), [], 0m, now.AddHours(-i));

        var rows = (await ReadAsync(kit, customer)).ToDictionary(row => row.GetProperty("orderId").GetGuid());
        rows[requests[requests.Keys.Max()]].GetProperty("paidRequest").GetBoolean().Should().BeFalse();
        rows[requests[requests.Keys.Min()]].GetProperty("paidRequest").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task ElleGir_TekAday_KanitOkumasi_GereksizOdemeIzleriniOkumaz()
    {
        using var factory = new ProbeFactory(await sql.CreateDatabaseAsync());
        var kit = await Kit.CreateAsync(factory);
        var now = DateTimeOffset.UtcNow;
        var canonical = Guid.NewGuid();
        var customer = canonical.ToString("N");
        await kit.SeedReplicaAsync(kit.ReplicaId, now);
        await kit.SeedProjectionAsync(canonical);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var order = await RunnerSeed.OrderAsync(kit, session, customer, 100m);
        var original = await RunnerSeed.RequestAsync(kit, customer, session, [order], 0m, now.AddHours(-6));
        var reminder = await RunnerSeed.RequestAsync(kit, customer, session, [order], 0m, now.AddHours(-4));
        var paid = await RunnerSeed.PaymentAsync(kit, 100m);
        await RunnerSeed.AllocateAsync(kit, paid, original, 100m, now.AddHours(-5));

        // Aynı kişinin başka kapsamları henüz süresi dolmadığı için geniş okuyucunun hesabına girer.
        for (var i = 0; i <= PaymentExpectationReader.MaxScopes; i++)
            await RunnerSeed.RequestAsync(kit, customer, Guid.NewGuid(), [], 0m, now.AddMinutes(-60 - i));

        await AddCopyAsync();
        var first = await CheckAsync();
        for (var i = 0; i < 4; i++) await AddCopyAsync();
        (await CheckAsync()).Should().Be(first, "geçici kopya başına alışverişçi çözümü yapılmamalı");

        async Task AddCopyAsync()
        {
            var copy = Guid.NewGuid();
            await kit.SeedProjectionAsync(copy, mergedInto: canonical);
            var unallocated = await RunnerSeed.PaymentAsync(kit, 100m);
            await kit.WithDbAsync(async db =>
            {
                (await db.WpfCustomerProjections.IgnoreQueryFilters().SingleAsync(p => p.Id == copy)).CreatedByShopper = true;
                var payment = await db.Payments.SingleAsync(p => p.Id == unallocated);
                payment.WpfCustomerId = copy;
                payment.ShopperId = Guid.NewGuid();
                payment.ApprovedAt = now;
            });
        }

        async Task<int> CheckAsync()
        {
            using var scope = factory.Services.CreateScope();
            var reader = scope.ServiceProvider.GetRequiredService<PaymentExpectationReader>();
            factory.Probe.Reset();
            var full = await reader.ReadAsync(kit.LicenseId, canonical, 0m, now, CancellationToken.None);
            var remaining = full.Allocation.Single(r => r.RecordId == reminder).Remaining;
            remaining.Should().Be(0m, "ilk kaydın tahsisi hatırlatmanın da kalanını kapatır");
            factory.Probe.ReadPayment.Should().BeTrue();
            factory.Probe.Records.Count.Should().BeGreaterThan(PaymentExpectationReader.MaxScopes);

            factory.Probe.Reset();
            var row = (await ReadAsync(kit, customer)).Single();
            row.GetProperty("orderId").GetGuid().Should().Be(order.Id);
            row.GetProperty("paidRequest").GetBoolean().Should().Be(remaining <= 0m);
            factory.Probe.ReadPayment.Should().BeFalse();
            factory.Probe.Records.Should().BeEquivalentTo([original, reminder]);
            return factory.Probe.Reads;
        }
    }

    private sealed class AttachFactory(string connection) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };
    }

    private sealed class ProbeFactory(string connection) : RelationalApiFactory(connection)
    {
        public ReadProbe Probe { get; } = new();
        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Probe);
    }

    private sealed class ReadProbe : DbCommandInterceptor, IMaterializationInterceptor
    {
        public int Reads { get; private set; }
        public bool ReadPayment { get; private set; }
        public List<Guid> Records { get; } = [];
        public Func<Task>? BeforeRecords { get; set; }

        public void Reset()
        {
            Reads = 0;
            ReadPayment = false;
            Records.Clear();
            BeforeRecords = null;
        }

        public object InitializedInstance(MaterializationInterceptionData data, object entity)
        {
            if (entity is PaymentRequestRecord record) Records.Add(record.Id);
            return entity;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Reads++;
            ReadPayment |= command.CommandText.Contains("[Payments]", StringComparison.Ordinal)
                || command.CommandText.Contains("[Shoppers]", StringComparison.Ordinal);
            if (BeforeRecords is { } before && command.CommandText.Contains("[PaymentRequestRecords]", StringComparison.Ordinal)
                && command.CommandText.Contains("[NetAmount]", StringComparison.Ordinal))
            {
                BeforeRecords = null;
                await before();
            }
            return result;
        }
    }

    private static Task<HttpResponseMessage> PostCandidatesAsync(Kit kit, string customer) =>
        kit.Client.PostAsJsonAsync(
            $"/api/v1/licenses/{kit.LicenseId:D}/sales/manual-shipment-candidates",
            new { customerId = customer, replicaId = kit.ReplicaId });

    private static async Task<JsonElement[]> ReadAsync(Kit kit, string customer)
    {
        using var response = await PostCandidatesAsync(kit, customer);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("orders").EnumerateArray().ToArray();
    }
}
