using System.Data.Common;
using System.Net;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit.Abstractions;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class LegacyBackupRelationalTests(SqlServerContainerFixture sql, ITestOutputHelper output)
    : LegacyBackupCases, IAsyncLifetime
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private string _connection = null!;
    private BackupFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _connection = await sql.CreateDatabaseAsync();
        _factory = new BackupFactory(_connection);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    protected override Task<Kit> CreateAsync(SalesSyncMode mode = SalesSyncMode.Off) => Kit.CreateAsync(_factory, mode);

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task AsilVeYedek_AyniAnda_BagKacmaz(bool parentFirst, bool backfill, bool command)
    {
        var kit = await CreateAsync(command ? SalesSyncMode.On : SalesSyncMode.Off);
        var (parent, backup) = await PairAsync(kit);
        await SendAsync(kit, false, backup);
        var open = await kit.OrderAsync(backup.Id);
        var confirm = kit.ConfirmBackup(Guid.NewGuid(), open);
        var confirmed = backup with { IsTentativeBackup = false };
        Task<HttpResponseMessage> WriteAsync(bool insertParent) => insertParent
            ? PostAsync(kit, backfill, [parent], seenMode: command ? 1 : 0)
            : command ? kit.SendAsync(confirm) : PostAsync(kit, false, [confirmed]);

        // İki isteği de ilk sipariş okumasında durdur. İlki yayın kilidini alıp kayda gelince
        // ikinciyi yürüt. SQL kilit bekleyişini bildirene kadar ilk kaydı bırakma.
        var firstStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startSignals = 0;
        var saveSignals = 0;
        void PauseNextRead(TaskCompletionSource<int> started, TaskCompletionSource run) =>
            _factory.Read.Before = async session =>
            {
                Interlocked.Increment(ref startSignals);
                started.SetResult(session);
                await run.Task.WaitAsync(Limit);
            };
        _factory.Save.Before = async db =>
        {
            db.Database.CurrentTransaction.Should().NotBeNull();
            Interlocked.Increment(ref saveSignals);
            firstReady.SetResult(((SqlConnection)db.Database.GetDbConnection()).ServerProcessId);
            await releaseFirst.Task.WaitAsync(Limit);
        };

        PauseNextRead(firstStarted, runFirst);
        var first = WriteAsync(parentFirst);
        Task<HttpResponseMessage>? second = null;
        try
        {
            var firstSession = await firstStarted.Task.WaitAsync(Limit);
            PauseNextRead(secondStarted, runSecond);
            second = WriteAsync(!parentFirst);
            (await secondStarted.Task.WaitAsync(Limit)).Should().NotBe(firstSession);
            runFirst.SetResult();
            var blocker = await firstReady.Task.WaitAsync(Limit);
            runSecond.SetResult();
            (await BlockedRequestProbe.WaitsOnAsync(_connection, blocker, second, Limit)).Should().BeTrue();
            (await AppLockWaiterProbe.WaitForWaiterAsync(_connection, SalesCommandLock.DefaultTimeout, default))
                .Should().BeTrue();
        }
        finally
        {
            runFirst.TrySetResult();
            runSecond.TrySetResult();
            releaseFirst.TrySetResult();
            if (second is not null) await Task.WhenAll(first, second).WaitAsync(Limit);
            else await first.WaitAsync(Limit);
        }

        foreach (var response in new[] { await first, await second })
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        output.WriteLine($"Başlangıç sinyali {startSignals}, ilk kayıt sinyali {saveSignals}");
        startSignals.Should().Be(2);
        saveSignals.Should().Be(1);
        await CheckLinkAsync(kit, parent, backup);
        await CheckLedgerAsync(kit, parent, backup, [-1], [-1]);
        if (command)
        {
            var cancel = await kit.SendAsync(kit.Cancel(Guid.NewGuid(), "İptal", await kit.OrderAsync(parent.Id)));
            cancel.StatusCode.Should().Be(HttpStatusCode.OK, await cancel.Content.ReadAsStringAsync());
        }
        else
            await SendAsync(kit, false, parent with { CancelledAt = Kit.StartedAt.AddHours(1) });
        await CheckLedgerAsync(kit, parent, backup, [-1, 1], [-1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EskiV1Yedegi_KilitBeklerkenOnaylanirsa_CakismaVeTekrar(bool backfill)
    {
        var kit = await CreateAsync();
        var (parent, backup) = await PairAsync(kit);
        var open = backup with { ParentOrderId = null };
        var before = await SaveV1BackupAsync(kit, open);

        // A eski satırı yükledi. B yayın kilidini alıp onayı hazırlayana kadar A'yı beklet.
        var loaded = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runParent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirming = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveConfirmation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var writes = 0;
        var insertAttempted = false;
        _factory.Read.AfterTracking = async db =>
        {
            db.Database.IsSqlServer().Should().BeTrue();
            var tracked = db.Orders.Local.Single(o => o.Id == backup.Id);
            tracked.ParentOrderId.Should().BeNull();
            tracked.IsTentativeBackup.Should().BeTrue();
            tracked.SyncVersion.Should().Be(before.SyncVersion);
            db.SavingChanges += (_, _) => insertAttempted = true;
            Interlocked.Increment(ref reads);
            loaded.SetResult(((SqlConnection)db.Database.GetDbConnection()).ServerProcessId);
            await runParent.Task.WaitAsync(Limit);
        };
        _factory.Save.Before = async db =>
        {
            db.Database.CurrentTransaction.Should().NotBeNull();
            var tracked = db.Orders.Local.Single(o => o.Id == backup.Id);
            tracked.ParentOrderId.Should().Be(parent.Id);
            tracked.IsTentativeBackup.Should().BeFalse();
            Interlocked.Increment(ref writes);
            confirming.SetResult(((SqlConnection)db.Database.GetDbConnection()).ServerProcessId);
            await saveConfirmation.Task.WaitAsync(Limit);
        };

        var insert = PostAsync(kit, backfill, [parent, open]);
        Task<HttpResponseMessage>? confirm = null;
        try
        {
            var reader = await loaded.Task.WaitAsync(Limit);
            confirm = PostAsync(kit, false, [backup with { IsTentativeBackup = false }]);
            var blocker = await confirming.Task.WaitAsync(Limit);
            blocker.Should().NotBe(reader);
            runParent.SetResult();
            (await BlockedRequestProbe.WaitsOnAsync(_connection, blocker, insert, Limit)).Should().BeTrue();
            (await AppLockWaiterProbe.WaitForWaiterAsync(_connection, SalesCommandLock.DefaultTimeout, default))
                .Should().BeTrue();
        }
        finally
        {
            runParent.TrySetResult();
            saveConfirmation.TrySetResult();
            if (confirm is not null) await Task.WhenAll(insert, confirm).WaitAsync(Limit);
            else await insert.WaitAsync(Limit);
        }

        output.WriteLine($"Eski satır okuma sinyali {reads}, onay kayıt sinyali {writes}");
        reads.Should().Be(1);
        writes.Should().Be(1);
        (await confirm).StatusCode.Should().Be(HttpStatusCode.OK);
        insertAttempted.Should().BeFalse("eski izlenen satır ters sorguda, yazımdan önce reddedilmeli");
        await CheckConflictAndRetryAsync(kit, backfill, parent, open, before, await insert);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GecGelenAsil_YazimCakisincaBagVeHareketlerGeriAlinir(bool backfill)
    {
        var kit = await CreateAsync();
        var (parent, backup) = await PairAsync(kit);
        await SendAsync(kit, false, backup with { IsTentativeBackup = false });
        var before = await kit.OrderAsync(backup.Id);
        var hits = 0;
        _factory.Save.Before = async db =>
        {
            db.Database.CurrentTransaction.Should().NotBeNull();
            db.ChangeTracker.Entries<StockMovement>().Count(e => e.State == EntityState.Added).Should().Be(2);
            db.ChangeTracker.Entries<Order>().Single(e => e.Entity.Id == backup.Id)
                .Entity.ProductVariantId.Should().Be(parent.ProductVariantId);
            // Gerçek UPDATE'i sürüm denetiminde düşür. Bu ara yazım da aynı işlemle geri alınmalı.
            (await db.Orders.Where(o => o.LicenseId == kit.LicenseId && o.Id == backup.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.SyncVersion, o => o.SyncVersion + 1))).Should().Be(1);
            hits++;
        };
        var failed = await PostAsync(kit, backfill, [parent]);
        failed.StatusCode.Should().Be(HttpStatusCode.Conflict, await failed.Content.ReadAsStringAsync());
        (await Kit.ProblemAsync(failed)).GetProperty("title").GetString().Should().Be("sync-conflict");
        hits.Should().Be(1);
        (await kit.OrdersWithIdAsync(parent.Id)).Should().BeEmpty();
        var unchanged = await kit.OrderAsync(backup.Id);
        unchanged.SyncVersion.Should().Be(before.SyncVersion);
        unchanged.UpdatedAt.Should().Be(before.UpdatedAt);
        unchanged.ProductId.Should().BeNull();
        unchanged.ProductVariantId.Should().BeNull();
        await CheckLedgerAsync(kit, parent, backup, [], []);
        await SendAsync(kit, backfill, parent);
        await CheckLinkAsync(kit, parent, backup);
        await CheckLedgerAsync(kit, parent, backup, [-1], [-1]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BagKilidiZamanAsimi_Yazmadan409Doner(bool backfill, bool command)
    {
        var kit = await CreateAsync(command ? SalesSyncMode.On : SalesSyncMode.Off);
        var (parent, backup) = await PairAsync(kit);
        await SendAsync(kit, false, command ? backup : backup with { IsTentativeBackup = false });
        var open = await kit.OrderAsync(backup.Id);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await SalesCommandLock.AcquireAsync(db, $"backup-link:{kit.LicenseId:N}:{parent.SessionId:N}",
            SalesCommandLock.DefaultTimeout, default);
        var response = await (command
            ? kit.SendAsync(kit.ConfirmBackup(Guid.NewGuid(), open))
            : PostAsync(kit, backfill, [parent])).WaitAsync(Limit);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await Kit.ProblemAsync(response)).GetProperty("title").GetString().Should().Be(command ? "stale" : "sync-conflict");
        (await kit.OrdersWithIdAsync(parent.Id)).Should().BeEmpty();
        (await kit.OrderAsync(backup.Id)).SyncVersion.Should().Be(open.SyncVersion);
        (await kit.LogsAsync()).Should().BeEmpty();
        await CheckLedgerAsync(kit, parent, backup, [], []);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task IlkDusum_YapiKilidiVarkenPaketOnaylanmaz(bool backfill, bool command)
    {
        var kit = await CreateAsync(command ? SalesSyncMode.On : SalesSyncMode.Off);
        var (parent, backup) = await PairAsync(kit);
        await SendAsync(kit, false, backup with { IsTentativeBackup = command });
        var open = await kit.OrderAsync(backup.Id);
        open.ProductId.Should().BeNull();
        if (command)
            await kit.SeedOrderAsync(parent.SessionId, o =>
            {
                o.Id = parent.Id;
                o.ProductId = parent.ProductId;
                o.ProductVariantId = parent.ProductVariantId;
            });
        var confirm = kit.ConfirmBackup(Guid.NewGuid(), open);
        Task<HttpResponseMessage> WriteAsync() => command
            ? kit.SendAsync(confirm) : PostAsync(kit, backfill, [parent]);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            (await new ProductStructureLock(db).AcquireAsync(kit.LicenseId, parent.ProductId!.Value,
                ProductLockMode.Exclusive, default)).Should().BeTrue();
            var blocked = await WriteAsync().WaitAsync(Limit);
            blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, await blocked.Content.ReadAsStringAsync());
            (await Kit.ProblemAsync(blocked)).GetProperty("title").GetString().Should().Be(command ? "stale" : "sync-conflict");
            if (!command) (await kit.OrdersWithIdAsync(parent.Id)).Should().BeEmpty();
            var unchanged = await kit.OrderAsync(backup.Id);
            unchanged.SyncVersion.Should().Be(open.SyncVersion);
            unchanged.ProductId.Should().BeNull();
            (await kit.LogsAsync()).Should().BeEmpty();
            await CheckLedgerAsync(kit, parent, backup, [], []);
            await tx.RollbackAsync();
        }

        _factory.Save.Before = async writer =>
        {
            writer.Database.CurrentTransaction.Should().NotBeNull();
            await using var tx = await db.Database.BeginTransactionAsync();
            (await new ProductStructureLock(db).AcquireAsync(kit.LicenseId, parent.ProductId!.Value,
                ProductLockMode.Exclusive, default)).Should().BeFalse();
        };
        (await WriteAsync()).EnsureSuccessStatusCode();
        Assert.Null(_factory.Save.Before);
        await CheckLinkAsync(kit, parent, backup);
        await CheckLedgerAsync(kit, parent, backup, command ? [] : [-1], [-1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TersSiraliPartiler_AsilVeDigerUrunuAyniSiraylaKilitler(bool backfill)
    {
        var kit = await CreateAsync();
        var (parent, backup) = await PairAsync(kit);
        var product = await kit.SeedProductAsync();
        var ids = new[] { product, parent.ProductId!.Value }.Order().ToArray();
        var expected = ids.Select(id => $"orderdeck:product-structure:{kit.LicenseId:N}:{id:N}").ToArray();
        // İlk pakette ürün yalnız veritabanındaki asıldan geliyor, ikincisinde asıl geç geliyor.
        await kit.SeedOrderAsync(parent.SessionId, o =>
        {
            o.Id = parent.Id;
            o.ProductId = parent.ProductId;
            o.ProductVariantId = parent.ProductVariantId;
        });
        var other = parent with { Id = Guid.NewGuid(), ProductId = product, ProductVariantId = null };
        _factory.Read.ExpectedLocks = expected;
        await SendAsync(kit, backfill, other, backup with { IsTentativeBackup = false });
        _factory.Read.Locks.Should().Equal(expected);
        await CheckLinkAsync(kit, parent, backup);
        _factory.Read.ExpectedLocks = null;

        var late = parent with { Id = Guid.NewGuid() };
        var waiting = backup with { Id = Guid.NewGuid(), ParentOrderId = late.Id, IsTentativeBackup = false };
        await SendAsync(kit, false, waiting);
        _factory.Read.Locks.Clear();
        _factory.Read.ExpectedLocks = expected;
        await SendAsync(kit, backfill, late, other with { Id = Guid.NewGuid() });
        _factory.Read.Locks.Should().Equal(expected);
        await CheckLinkAsync(kit, late, waiting);
    }

    private sealed class BackupFactory(string connection) : RelationalApiFactory(connection)
    {
        public OrderSaveHook Save { get; } = new();
        public OrderReadHook Read { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["SalesSync:MinClientVersion"] = SalesSyncConfiguredApiFactory.MinClientVersion,
            [OrderReturnsConfiguredApiFactory.ConfigKey] = SalesSyncConfiguredApiFactory.MinClientVersion,
        };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Save, Read);
    }

    private sealed class OrderReadHook : DbCommandInterceptor
    {
        public Func<int, Task>? Before;
        public Func<LicenseDbContext, Task>? AfterTracking;
        public string[]? ExpectedLocks;
        public List<string> Locks { get; } = [];

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken ct = default)
        {
            if (ExpectedLocks is not null)
            {
                if (command.CommandText.Contains("sp_getapplock", StringComparison.Ordinal))
                {
                    command.Transaction.Should().NotBeNull();
                    var values = command.Parameters.Cast<DbParameter>().Select(p => p.Value).OfType<string>().ToList();
                    values.Should().Contain("Shared");
                    Locks.Add(values.Single(v => v.StartsWith("orderdeck:product-structure:", StringComparison.Ordinal)));
                }
                if (command.CommandText.Contains("FROM [Products]", StringComparison.Ordinal)
                    || command.CommandText.Contains("FROM [ProductVariants]", StringComparison.Ordinal))
                    Locks.Should().Equal(ExpectedLocks, "ürün doğrulaması başlamadan bütün kilitler alınmalı");
            }
            if (command.CommandText.Contains("FROM [Orders]", StringComparison.Ordinal)
                && Interlocked.Exchange(ref Before, null) is { } before)
                await before(((SqlConnection)command.Connection!).ServerProcessId);
            // İlk sorgunun satırları ancak sonraki komuta gelindiğinde izleyiciye girmiştir.
            if (AfterTracking is not null && eventData.Context is LicenseDbContext db && db.Orders.Local.Count > 0
                && Interlocked.Exchange(ref AfterTracking, null) is { } after)
                await after(db);
            return result;
        }
    }

    private sealed class OrderSaveHook : SaveChangesInterceptor
    {
        public Func<LicenseDbContext, Task>? Before;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (eventData.Context is LicenseDbContext db
                && db.ChangeTracker.Entries<Order>().Any(e => e.State is EntityState.Added or EntityState.Modified))
            {
                db.Database.IsSqlServer().Should().BeTrue();
                if (Interlocked.Exchange(ref Before, null) is { } before) await before(db);
            }
            return result;
        }
    }
}
