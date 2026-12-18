using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Xunit.Abstractions;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class StockEntryIdempotencyTests(SqlServerContainerFixture sql, ITestOutputHelper output)
{
    private const string Entries = "/api/panel/stock/entries";
    private const string IndexName = "IX_StockMovements_LicenseId_RequestId";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Giris_AyniRequestId_TekHareket(bool farkliNot)
    {
        var gate = new EntryGate();
        await using var factory = new EntryFactory(await sql.CreateDatabaseAsync(), gate);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var product = await AddProductAsync(db, customerId);
        var requestId = Guid.NewGuid();

        var responses = await RaceAsync(gate, client, product.Id, requestId, farkliNot);
        var rows = db.StockMovements.AsNoTracking().Where(m => m.LicenseId == product.LicenseId);
        (await rows.SumAsync(m => m.Quantity)).Should().Be(20);
        var winner = (await rows.ToListAsync()).Should().ContainSingle().Which;
        winner.Reason.Should().Be(StockMovementReason.Entry);
        winner.RequestId.Should().Be(requestId);
        responses.Select(r => r.StatusCode).Should().BeEquivalentTo(
            new[] { HttpStatusCode.Created, farkliNot ? HttpStatusCode.Conflict : HttpStatusCode.OK });
        var balance = new StockBalance(product.Id, null, 20);
        foreach (var response in responses)
        {
            if (response.StatusCode == HttpStatusCode.Conflict)
                (await response.Content.ReadAsStringAsync()).Should().Contain("stock-entry-conflict");
            else
                (await response.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(balance);
        }

        // Kaybeden, yapıyı ve hedefi yeni bir işlemde yeniden okuyarak kazananı bulmalı.
        var retryTransaction = gate.Hits.Should().ContainSingle().Which;
        gate.Misses.Should().NotContain(retryTransaction);
        gate.Locks.Should().Contain(retryTransaction);
        gate.Targets.Should().Contain(retryTransaction);

        var now = DateTimeOffset.UtcNow;
        db.StockMovements.Add(new StockMovement
        {
            Id = Guid.NewGuid(), LicenseId = product.LicenseId, ProductId = product.Id,
            OrderId = Guid.NewGuid(), Quantity = -1, Reason = StockMovementReason.Sale,
            OccurredAt = now, CreatedAt = now
        });
        await db.SaveChangesAsync();
        var request = new { productId = product.Id, quantity = 20, note = winner.Note, requestId };
        var retry = await client.PostAsJsonAsync(Entries, request);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        (await retry.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(balance with { Quantity = 19 });
        (await rows.CountAsync(m => m.Reason == StockMovementReason.Entry)).Should().Be(1);

        var (other, otherCustomerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var otherProduct = await AddProductAsync(db, otherCustomerId);
        var independent = await other.PostAsJsonAsync(Entries, request with { productId = otherProduct.Id });
        independent.StatusCode.Should().Be(HttpStatusCode.Created);
        (await independent.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(balance with { ProductId = otherProduct.Id });
        (await db.StockMovements.CountAsync(m => m.LicenseId == otherProduct.LicenseId && m.RequestId == requestId))
            .Should().Be(1);
    }

    private async Task<HttpResponseMessage[]> RaceAsync(EntryGate gate, HttpClient client,
        Guid productId, Guid requestId, bool differentNote)
    {
        var request = new { productId, quantity = 20, note = "Raf 1", requestId };
        var first = client.PostAsJsonAsync(Entries, request);
        var second = client.PostAsJsonAsync(Entries, differentNote ? request with { note = "Raf 2" } : request);
        try
        {
            await gate.BothArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
            output.WriteLine($"Boş ön okuma {gate.Misses.Count}, INSERT öncesi varış {gate.Inserts.Count}.");
            gate.Inserts.Select(i => i.Connection).Should().HaveCount(2).And.OnlyHaveUniqueItems();
            gate.Misses.Should().HaveCount(2).And.OnlyHaveUniqueItems();
            foreach (var (transaction, _) in gate.Inserts)
            {
                gate.Misses.Should().Contain(transaction);
                gate.Locks.Should().Contain(transaction);
                gate.Targets.Should().Contain(transaction);
            }
        }
        finally
        {
            gate.Release.TrySetResult();
        }
        return await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class EntryFactory(string connection, EntryGate gate) : RelationalApiFactory(connection)
    {
        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(gate);
    }

    private sealed class EntryGate : DbCommandInterceptor
    {
        public TaskCompletionSource BothArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<(DbTransaction Transaction, Guid Connection)> Inserts { get; } = new();
        public ConcurrentQueue<DbTransaction> Locks { get; } = new();
        public ConcurrentQueue<DbTransaction> Targets { get; } = new();
        public ConcurrentQueue<DbTransaction> Misses { get; } = new();
        public ConcurrentQueue<DbTransaction> Hits { get; } = new();

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.Transaction is { } tx)
            {
                var text = command.CommandText;
                if (text.Contains("sp_getapplock")) Locks.Enqueue(tx);
                if (text.Contains("FROM [Products]")) Targets.Enqueue(tx);
                if (text.Contains("FROM [StockMovements]") && text.Contains("[RequestId]"))
                    (result.HasRows ? Hits : Misses).Enqueue(tx);
            }
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Release.Task.IsCompleted && command.CommandText.Contains("INSERT INTO [StockMovements]"))
            {
                eventData.Context!.Database.IsSqlServer().Should().BeTrue();
                command.Transaction.Should().NotBeNull();
                Inserts.Enqueue((command.Transaction!, ((SqlConnection)command.Connection!).ClientConnectionId));
                if (Inserts.Count == 2) BothArrived.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(40), cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task GirisGocu_FiltreliTekillik()
    {
        var connection = await sql.CreateDatabaseAsync();
        await using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer(connection).Options);
        db.Database.IsSqlServer().Should().BeTrue();
        var migrations = db.Database.GetMigrations().ToList();
        var target = migrations.Single(m => m.EndsWith("_StockEntryRequestId", StringComparison.Ordinal));
        var previous = migrations[migrations.IndexOf(target) - 1];
        previous.Should().EndWith("_OperatorRefresh");
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(previous);

        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@example.test", Name = Guid.NewGuid().ToString("N"),
            PasswordHash = $"hash-{Guid.NewGuid():N}", CreatedAt = DateTimeOffset.UtcNow
        };
        db.Customers.Add(customer);
        var product = await AddProductAsync(db, customer.Id);
        var oldEntry = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO [StockMovements] ([Id], [LicenseId], [ProductId], [Quantity], [Reason], [OccurredAt], [CreatedAt])
            VALUES ({oldEntry}, {product.LicenseId}, {product.Id}, 7, {(int)StockMovementReason.Entry}, {now}, {now})
            """);
        await migrator.MigrateAsync(target);
        (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(target);
        var original = await db.StockMovements.AsNoTracking().SingleAsync();
        (original.Id, original.ProductId, original.Quantity, original.CreatedAt, original.RequestId)
            .Should().Be((oldEntry, product.Id, 7, now, (Guid?)null));

        await InsertEntryAsync(db, product, null);
        await InsertEntryAsync(db, product, null);
        var requestId = Guid.NewGuid();
        await InsertEntryAsync(db, product, requestId);
        await AssertDuplicateAsync(db, product, requestId);

        var keys = await db.Database.SqlQuery<IndexColumn>($"""
            SELECT c.name AS [Name], i.is_unique AS [IsUnique], i.filter_definition AS [Filter]
            FROM sys.indexes i
            JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = k.object_id AND c.column_id = k.column_id
            WHERE i.object_id = OBJECT_ID(N'StockMovements') AND i.name = {IndexName} AND k.key_ordinal > 0
            ORDER BY k.key_ordinal
            """).ToListAsync();
        keys.Select(c => c.Name).Should().Equal("LicenseId", "RequestId");
        foreach (var key in keys)
        {
            key.IsUnique.Should().BeTrue();
            key.Filter.Should().NotBeNull();
            key.Filter!.Trim('(', ')').Should().Be("[RequestId] IS NOT NULL");
        }
    }

    private sealed record IndexColumn(string Name, bool IsUnique, string? Filter);

    [Fact]
    public async Task GirisGocu_KontrolSemalari_FiltresizIkinciBosReddedilir_IndekssizBakiyeKirk()
    {
        // Yalnız bu testin boş veritabanında iki hatalı şemayı da sınar.
        var gate = new EntryGate();
        await using var factory = new EntryFactory(await sql.CreateDatabaseAsync(), gate);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var product = await AddProductAsync(db, customerId);
        await db.Database.ExecuteSqlRawAsync("DROP INDEX [IX_StockMovements_LicenseId_RequestId] ON [StockMovements]");
        await using (var control = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE UNIQUE INDEX [IX_StockMovements_LicenseId_RequestId] ON [StockMovements] ([LicenseId], [RequestId])
                """);
            await InsertEntryAsync(db, product, null);
            await AssertDuplicateAsync(db, product, null);
            await control.RollbackAsync();
        }

        var requestId = Guid.NewGuid();
        var responses = await RaceAsync(gate, client, product.Id, requestId, differentNote: false);
        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Created);
        var duplicates = await db.StockMovements.Where(m => m.LicenseId == product.LicenseId && m.RequestId == requestId)
            .Select(m => m.Quantity).ToListAsync();
        duplicates.Should().Equal(20, 20);
        (await db.StockMovements.Where(m => m.LicenseId == product.LicenseId).SumAsync(m => m.Quantity)).Should().Be(40);
    }

    private static Task<int> InsertEntryAsync(LicenseDbContext db, Product product, Guid? requestId)
    {
        var now = DateTimeOffset.UtcNow;
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO [StockMovements] ([Id], [LicenseId], [ProductId], [Quantity], [Reason], [OccurredAt], [CreatedAt], [RequestId])
            VALUES ({Guid.NewGuid()}, {product.LicenseId}, {product.Id}, 20, {(int)StockMovementReason.Entry}, {now}, {now}, {requestId})
            """);
    }

    private static async Task AssertDuplicateAsync(LicenseDbContext db, Product product, Guid? requestId)
    {
        Func<Task> insert = () => InsertEntryAsync(db, product, requestId);
        var error = await insert.Should().ThrowAsync<SqlException>();
        error.Which.Number.Should().Be(2601);
        error.Which.Message.Should().Contain(IndexName);
    }

    private static async Task<Product> AddProductAsync(LicenseDbContext db, Guid customerId)
    {
        var now = DateTimeOffset.UtcNow;
        // Göç testi bunu hedeften önceki şemada da çağırır: lisans yalnız eski sütunlarla yazılır. Bekleyen
        // müşteri önce kaydedilir.
        await db.SaveChangesAsync();
        var licenseId = Guid.NewGuid();
        await LegacyLicenseRows.InsertLicenseAsync(db, licenseId, customerId, $"stok-{Guid.NewGuid():N}",
            now, now.AddDays(30));
        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Code = "A1", Name = "Kazak", CreatedAt = now, UpdatedAt = now
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }
}
