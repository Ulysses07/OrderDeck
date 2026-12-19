using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

// S04 öncesinin tam kolon listesi. Güncel StockMovement ile SELECT, henüz olmayan RequestId'yi de ister.
internal sealed record OldMovement(Guid Id, Guid LicenseId, Guid ProductId, Guid? ProductVariantId, int Quantity,
    int Reason, Guid? OrderId, string? Note, DateTimeOffset OccurredAt, DateTimeOffset CreatedAt, Guid? CreatedByOperatorId)
{
    public Task<int> InsertAsync(LicenseDbContext db) => db.Database.ExecuteSqlAsync($"""
        INSERT INTO StockMovements (Id, LicenseId, ProductId, ProductVariantId, Quantity, Reason,
                                    OrderId, Note, OccurredAt, CreatedAt, CreatedByOperatorId)
        VALUES ({Id}, {LicenseId}, {ProductId}, {ProductVariantId}, {Quantity}, {Reason},
                {OrderId}, {Note}, {OccurredAt}, {CreatedAt}, {CreatedByOperatorId})
        """);

    public static Task<OldMovement[]> ReadAsync(LicenseDbContext db, Guid productId, Guid[]? ids = null)
    {
        var query = db.Database.SqlQuery<OldMovement>($"""
            SELECT Id, LicenseId, ProductId, ProductVariantId, Quantity, Reason,
                   OrderId, Note, OccurredAt, CreatedAt, CreatedByOperatorId
            FROM StockMovements WHERE ProductId = {productId}
            """);
        if (ids is not null) query = query.Where(m => ids.Contains(m.Id));
        return query.OrderBy(m => m.Id).ToArrayAsync();
    }
}

internal sealed class StockFixDatabase
{
    private const string Before = "20261214192511_BankManualShipmentBW1";
    internal const string Refresh = "20261216193157_OperatorRefresh";
    internal const string Request = "20261217144106_StockEntryRequestId";

    public Guid LicenseId { get; } = Guid.NewGuid();
    public Guid ProductId { get; } = Guid.NewGuid();
    public Guid VariantId { get; } = Guid.NewGuid();
    public string Email { get; } = $"{Guid.NewGuid():N}@example.test";
    public string Password { get; } = $"stok-{Guid.NewGuid():N}";
    public string OperatorEmail { get; } = $"{Guid.NewGuid():N}@example.test";
    public string OperatorPassword { get; } = $"stok-{Guid.NewGuid():N}";
    private readonly Guid _operatorId = Guid.NewGuid();
    private readonly DateTimeOffset _time = DateTimeOffset.UtcNow.AddHours(-2);
    private OldMovement[] _original = [];
    private Order[] _orders = [];
    public Order AutoOrder => _orders.Single(o => o.ProductVariantId == VariantId);

    public static LicenseDbContext Open(string connectionString, params IInterceptor[] interceptors)
    {
        var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer(connectionString).AddInterceptors(interceptors).Options);
        db.Database.IsSqlServer().Should().BeTrue();
        return db;
    }

    public static async Task<StockFixDatabase> RunUpgradeAsync(string connectionString)
    {
        (await ReadCommittedSnapshot.IsOnAsync(connectionString)).Should().BeTrue();
        await using var db = Open(connectionString);
        var seed = await PrepareAsync(db);
        await db.GetService<IMigrator>().MigrateAsync();
        await AssertSchemaAsync(db);
        await seed.AssertOriginalAsync(db);
        (await db.StockMovements.CountAsync()).Should().Be(4);
        (await db.Orders.CountAsync()).Should().Be(3);
        return seed;
    }

    public static async Task<StockFixDatabase> PrepareAsync(LicenseDbContext db)
    {
        await db.GetService<IMigrator>().MigrateAsync(Before);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(Before);
        (await db.Database.GetPendingMigrationsAsync()).Take(2).Should().Equal(Refresh, Request);
        (await db.Database.SqlQuery<string>($"""
            SELECT name AS [Value] FROM sys.tables WHERE name IN
            ('StockMovements','OperatorUsers','OperatorRefreshSessions','OperatorRefreshTokens')
            """).ToListAsync()).Should().BeEquivalentTo(new[] { "StockMovements", "OperatorUsers" });
        (await db.Database.SqlQuery<string>($"""
            SELECT name AS [Value] FROM sys.columns WHERE object_id = OBJECT_ID('StockMovements')
            """).ToListAsync()).Should().BeEquivalentTo(typeof(OldMovement).GetProperties().Select(p => p.Name));

        var seed = new StockFixDatabase();
        await seed.SeedAsync(db);
        return seed;
    }

    public Product NewProduct(string code, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(), LicenseId = LicenseId, Code = code, Name = "Kazak",
        CreatedAt = _time, UpdatedAt = _time
    };

    public OldMovement OldEntry(Guid product, Guid? variant, int quantity) =>
        new(Guid.NewGuid(), LicenseId, product, variant, quantity, (int)StockMovementReason.Entry,
            null, "İlk giriş", _time.AddMinutes(1), _time.AddMinutes(2), _operatorId);

    public Order NewOrder(Guid? variant) => new()
    {
        Id = Guid.NewGuid(), LicenseId = LicenseId, ProductId = ProductId, ProductVariantId = variant,
        CustomerId = Guid.NewGuid().ToString("N"), Platform = "youtube", Username = Guid.NewGuid().ToString("N"),
        MessageText = "SK00001", Code = "SK00001", Price = 100m, SyncVersion = 1,
        AddedAt = _time.AddMinutes(3), UpdatedAt = _time.AddMinutes(4)
    };

    private async Task SeedAsync(LicenseDbContext db)
    {
        var owner = new Customer
        {
            Id = Guid.NewGuid(), Email = Email, EmailConfirmedAt = _time, Name = Guid.NewGuid().ToString("N"),
            PasswordHash = new PasswordHasher().Hash(Password), CreatedAt = _time
        };
        var product = NewProduct("SK00001", ProductId);
        db.Customers.Add(owner);
        await db.SaveChangesAsync();
        // Lisans ve eleman eski şemaya yalnız eski sütunlarla yazılır (güncel model sonraki göçlerin sütunlarını ister).
        await LegacyLicenseRows.InsertLicenseAsync(db, LicenseId, owner.Id, $"stok-{Guid.NewGuid():N}",
            _time, _time.AddDays(30));
        await LegacyLicenseRows.InsertOperatorAsync(db, _operatorId, LicenseId, OperatorEmail,
            Guid.NewGuid().ToString("N"), new PasswordHasher().Hash(OperatorPassword), OperatorRoles.Staff, _time);
        db.AddRange(product, new ProductVariant
        {
            Id = VariantId, ProductId = ProductId, LicenseId = LicenseId, Barcode = Guid.NewGuid().ToString("N")[..12],
            CreatedAt = _time, UpdatedAt = _time
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        // Siparişler de öyle: model iade göçünün (G10) sütunlarını taşır; yazım ve okuma yalnız önceki sütunlarla.
        foreach (var order in new[] { NewOrder(VariantId), NewOrder(null), NewOrder(null) })
            await PreOrderReturnsRows.InsertOrderAsync(db, order);
        _orders = await db.Orders.AsNoTracking().OrderBy(o => o.Id)
            .Select(PreOrderReturnsRows.OrderColumns).ToArrayAsync();
        _orders.Should().HaveCount(3);
        await OldEntry(ProductId, VariantId, 10).InsertAsync(db);
        foreach (var order in _orders)
            await new OldMovement(Guid.NewGuid(), LicenseId, ProductId, order.ProductVariantId, -1,
                (int)StockMovementReason.Sale, order.Id, null, order.AddedAt, order.UpdatedAt, null).InsertAsync(db);
        _original = await OldMovement.ReadAsync(db, ProductId);
        _original.Should().HaveCount(4);
        _original.Where(m => m.ProductVariantId == VariantId).Select(m => m.Quantity)
            .Should().BeEquivalentTo(new[] { 10, -1 });
        _original.Where(m => m.ProductVariantId == null).Select(m => m.Quantity).Should().Equal(-1, -1);
    }

    // Her istekten sonra taze SQL okuması. İptal edilen siparişin damgaları ve sürümü değişebilir.
    public async Task AssertOriginalAsync(LicenseDbContext db, DateTimeOffset? cancelledAt = null)
    {
        var ids = _original.Select(m => m.Id).ToArray();
        var rows = await OldMovement.ReadAsync(db, ProductId, ids);
        rows.Should().Equal(_original);
        (await db.StockMovements.CountAsync(m => ids.Contains(m.Id) && m.RequestId != null)).Should().Be(0);
        var orderIds = _orders.Select(o => o.Id).ToArray();
        var orders = await db.Orders.AsNoTracking().Where(o => orderIds.Contains(o.Id))
            .Select(PreOrderReturnsRows.OrderColumns).ToListAsync();
        foreach (var old in _orders)
        {
            var current = orders.Single(o => o.Id == old.Id);
            if (cancelledAt.HasValue && old.Id == AutoOrder.Id)
            {
                current.CancelledAt.Should().Be(cancelledAt);
                current.Should().BeEquivalentTo(old, opt => opt.Excluding(o => o.CancelledAt).Excluding(o => o.CancelReason)
                    .Excluding(o => o.UpdatedAt).Excluding(o => o.ChangeSeq).Excluding(o => o.SyncVersion));
            }
            else current.Should().BeEquivalentTo(old);
        }
    }

    private sealed record KeyColumn(string Name, string Filter);

    public static async Task AssertSchemaAsync(LicenseDbContext db, bool latest = true)
    {
        (await db.Database.GetAppliedMigrationsAsync()).Should().ContainInOrder(Before, Refresh, Request);
        if (latest) (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM sys.columns
            WHERE object_id = OBJECT_ID('StockMovements') AND name = 'RequestId'
              AND is_nullable = 1 AND TYPE_NAME(user_type_id) = 'uniqueidentifier'
            """).SingleAsync()).Should().Be(1);
        var keys = await db.Database.SqlQuery<KeyColumn>($"""
            SELECT c.name AS [Name], i.filter_definition AS [Filter]
            FROM sys.indexes i
            JOIN sys.index_columns k ON i.object_id = k.object_id AND i.index_id = k.index_id
            JOIN sys.columns c ON c.object_id = k.object_id AND c.column_id = k.column_id
            WHERE i.object_id = OBJECT_ID('StockMovements') AND i.name = 'IX_StockMovements_LicenseId_RequestId'
              AND i.is_unique = 1 AND i.is_disabled = 0 AND i.has_filter = 1 AND k.key_ordinal > 0
            ORDER BY k.key_ordinal
            """).ToListAsync();
        keys.Select(k => k.Name).Should().Equal("LicenseId", "RequestId");
        keys[0].Filter.Trim('(', ')').Should().Be("[RequestId] IS NOT NULL");

        var links = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(OBJECT_NAME(f.parent_object_id), '.', COL_NAME(f.parent_object_id, k.parent_column_id),
                          '->', OBJECT_NAME(f.referenced_object_id), '.', COL_NAME(f.referenced_object_id, k.referenced_column_id),
                          '/', f.delete_referential_action_desc) AS [Value]
            FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON f.object_id = k.constraint_object_id
            WHERE OBJECT_NAME(f.parent_object_id) IN ('OperatorRefreshSessions','OperatorRefreshTokens','StockMovements')
              AND f.is_disabled = 0 AND f.is_not_trusted = 0
            """).ToListAsync();
        links.Should().BeEquivalentTo(new[]
        {
            "OperatorRefreshSessions.OperatorId->OperatorUsers.Id/CASCADE",
            "OperatorRefreshTokens.SessionId->OperatorRefreshSessions.Id/CASCADE",
            "StockMovements.LicenseId->Licenses.Id/CASCADE", "StockMovements.ProductId->Products.Id/NO_ACTION",
            "StockMovements.ProductVariantId->ProductVariants.Id/NO_ACTION"
        });
    }
}
