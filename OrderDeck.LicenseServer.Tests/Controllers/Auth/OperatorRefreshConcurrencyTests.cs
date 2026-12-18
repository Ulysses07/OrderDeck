using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit.Abstractions;
using static OrderDeck.LicenseServer.Tests.Controllers.Auth.OperatorRefreshData;

namespace OrderDeck.LicenseServer.Tests.Controllers.Auth;

public sealed class OperatorRefreshMigrationTests
{
    [Fact]
    public void OperatorRefresh_BetikTekilOzetVeZincirlemeSilmeIcerir()
    {
        using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer().Options);
        var migrations = db.Database.GetMigrations().ToList();
        var target = migrations.Should().ContainSingle(m => m.EndsWith("_OperatorRefresh", StringComparison.Ordinal)).Which;
        var script = db.GetService<IMigrator>().GenerateScript(migrations[migrations.IndexOf(target) - 1], target);

        script.Should().Contain("PRIMARY KEY ([TokenHash])")
            .And.Contain("FOREIGN KEY ([OperatorId]) REFERENCES [OperatorUsers] ([Id]) ON DELETE CASCADE")
            .And.Contain("FOREIGN KEY ([SessionId]) REFERENCES [OperatorRefreshSessions] ([Id]) ON DELETE CASCADE");
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }
}

[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OperatorRefreshConcurrencyTests(SqlServerContainerFixture sql, ITestOutputHelper output)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private readonly SqlServerContainerFixture _sql = sql;

    private const string PanelMin = "3.4.0";

    /// <summary>
    /// Açık lisansta (Y03) yarış güncel panelle aynı kalır: sürüm kontrolü oturum kilidinin içinde, tüketimden
    /// önce yapılır.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AyniYenileme_TekKazanan(bool acikLisans)
    {
        const int attempts = 8;
        var gate = new SessionGate(attempts);
        await using var factory = new GatedFactory(await _sql.CreateDatabaseAsync(), gate, PanelMin);
        using var scope = factory.Services.CreateScope();
        var db = SqlDb(scope);
        var op = await SeedAsync(db);
        if (acikLisans) await OpenSectionsAsync(db, op.LicenseId);
        await scope.ServiceProvider.GetRequiredService<RefreshTokenService>()
            .IssueAsync(op.License.CustomerId, 0, null, default);
        var owner = await db.RefreshTokens.AsNoTracking().SingleAsync();
        var grant = await scope.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>().IssueAsync(op, default);
        var sessionId = await db.OperatorRefreshSessions.Select(s => s.Id).SingleAsync();

        var version = acikLisans ? PanelMin : null;
        var calls = Enumerable.Range(0, attempts)
            .Select(_ => ChangeAsync(factory, grant.Raw, rotate: true, version)).ToArray();
        OperatorGrant?[] results;
        try
        {
            await gate.AllFound.Task.WaitAsync(Limit);
        }
        finally
        {
            gate.Release.TrySetResult();
            results = await Task.WhenAll(calls).WaitAsync(Limit);
        }

        CheckSignals(gate, attempts);
        results.Count(g => g is not null).Should().Be(1);
        results.Count(g => g is null).Should().Be(7);
        (await LiveAsync(db, sessionId)).Should().Be(1);
        (await db.OperatorRefreshTokens.CountAsync()).Should().Be(2);
        (await db.OperatorRefreshTokens.CountAsync(t => t.ConsumedAt != null)).Should().Be(1);
        (await db.RefreshTokens.AsNoTracking().SingleAsync()).Should().BeEquivalentTo(owner);
    }

    /// <summary>
    /// Açık lisansta eski panelin eşzamanlı yenilemeleri kilidi alır ama hiçbiri tüketmez veya yeni değer
    /// üretmez. Aynı değer sonra güncel panelle tek kez çalışır.
    /// </summary>
    [Fact]
    public async Task AcikLisans_EskiPanelYarisi_HicbiriTuketmez()
    {
        const int attempts = 8;
        var gate = new SessionGate(attempts);
        await using var factory = new GatedFactory(await _sql.CreateDatabaseAsync(), gate, PanelMin);
        using var scope = factory.Services.CreateScope();
        var db = SqlDb(scope);
        var op = await SeedAsync(db);
        await OpenSectionsAsync(db, op.LicenseId);
        var service = scope.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>();
        var grant = await service.IssueAsync(op, default);
        var sessionId = await db.OperatorRefreshSessions.Select(s => s.Id).SingleAsync();

        var calls = Enumerable.Range(0, attempts)
            .Select(i => CatchAsync(ChangeAsync(factory, grant.Raw, rotate: true, i % 2 == 0 ? null : "3.3.9")))
            .ToArray();
        Exception?[] errors;
        try
        {
            await gate.AllFound.Task.WaitAsync(Limit);
        }
        finally
        {
            gate.Release.TrySetResult();
            errors = await Task.WhenAll(calls).WaitAsync(Limit);
        }

        CheckSignals(gate, attempts);
        errors.Should().AllBeOfType<PanelUpdateRequiredException>();
        (await db.OperatorRefreshTokens.CountAsync()).Should().Be(1);
        (await db.OperatorRefreshTokens.CountAsync(t => t.ConsumedAt != null)).Should().Be(0);
        (await LiveAsync(db, sessionId)).Should().Be(1);

        var next = await service.RotateAsync(grant.Raw, default, PanelMin);
        next.Should().NotBeNull();
        (await service.RotateAsync(grant.Raw, default, PanelMin)).Should().BeNull();
        (await LiveAsync(db, sessionId)).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CikisVeRotasyon_DevamKaydiKalmaz(bool onceRotasyon)
    {
        var gate = new SessionGate(2);
        var connection = await _sql.CreateDatabaseAsync();
        await using var factory = new GatedFactory(connection, gate);
        using var scope = factory.Services.CreateScope();
        var db = SqlDb(scope);
        var op = await SeedAsync(db);
        var service = scope.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>();
        var grant = await service.IssueAsync(op, default);
        var id = await db.OperatorRefreshSessions.Select(s => s.Id).SingleAsync();
        await service.IssueAsync(op, default);
        var other = await db.OperatorRefreshSessions.Where(s => s.Id != id).Select(s => s.Id).SingleAsync();

        var calls = new List<Task<OperatorGrant?>> { ChangeAsync(factory, grant.Raw, onceRotasyon) };
        OperatorGrant?[] results;
        try
        {
            var blocker = await gate.FirstLocked.Task.WaitAsync(Limit);
            calls.Add(ChangeAsync(factory, grant.Raw, !onceRotasyon));
            await gate.SecondStarted.Task.WaitAsync(Limit);
            var waited = await BlockedRequestProbe.WaitsOnAsync(connection, blocker, calls[1], Limit / 2);
            waited.Should().BeTrue("ikinci istek SQL Server'da ilk işlemin oturum kilidini beklemeli");
        }
        finally
        {
            gate.Release.TrySetResult();
            results = await Task.WhenAll(calls).WaitAsync(Limit);
        }

        CheckSignals(gate, 2);
        var rotation = results[onceRotasyon ? 0 : 1];
        (rotation is not null).Should().Be(onceRotasyon);
        (await LiveAsync(db, id)).Should().Be(0);
        (await LiveAsync(db, other)).Should().Be(1);
        (await db.OperatorRefreshSessions.AnyAsync(s => s.Id == id && s.RevokedAt != null)).Should().BeTrue();
        if (rotation != null)
            (await service.RotateAsync(rotation.Raw, default)).Should().BeNull();
    }

    [Fact]
    public async Task SilinenOperator_Yenileyemez()
    {
        await using var factory = new RelationalApiFactory(await _sql.CreateDatabaseAsync());
        using var scope = factory.Services.CreateScope();
        var db = SqlDb(scope);
        var op = await SeedAsync(db);
        var service = scope.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>();
        var grant = await service.IssueAsync(op, default);

        (await db.OperatorUsers.Where(o => o.Id == op.Id).ExecuteDeleteAsync()).Should().Be(1);
        (await service.RotateAsync(grant.Raw, default)).Should().BeNull();
        (await db.OperatorRefreshSessions.CountAsync()).Should().Be(0);
        (await db.OperatorRefreshTokens.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SuresiBitenVeIptalEdilenKayit_Yenilenemez()
    {
        await using var factory = new RelationalApiFactory(await _sql.CreateDatabaseAsync());
        using var scope = factory.Services.CreateScope();
        var db = SqlDb(scope);
        var op = await SeedAsync(db);
        var service = scope.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>();
        var expired = await service.IssueAsync(op, default);
        var id = await db.OperatorRefreshSessions.Select(s => s.Id).SingleAsync();
        var revoked = await service.IssueAsync(op, default);
        var now = DateTimeOffset.UtcNow;
        await db.OperatorRefreshTokens.Where(t => t.SessionId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ExpiresAt, now));
        await db.OperatorRefreshTokens.Where(t => t.SessionId != id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now));

        (await service.RotateAsync(expired.Raw, default)).Should().BeNull();
        (await service.RotateAsync(revoked.Raw, default)).Should().BeNull();
        (await db.OperatorRefreshTokens.CountAsync()).Should().Be(2);
        (await db.OperatorRefreshTokens.AnyAsync(t => t.ConsumedAt != null)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OperatorRefresh_GocSonrasiTekilOzetVeSilme(bool dolu)
    {
        var connection = await _sql.CreateDatabaseAsync();
        LegacyOperator? before = null;
        await using (var previous = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer(connection).Options))
        {
            var migrations = previous.Database.GetMigrations().ToList();
            var target = migrations.Single(m => m.EndsWith("_OperatorRefresh", StringComparison.Ordinal));
            var migrator = previous.GetService<IMigrator>();
            await migrator.MigrateAsync(migrations[migrations.IndexOf(target) - 1]);
            if (dolu)
                before = await SeedLegacyAsync(previous);
            await migrator.MigrateAsync(target);
            (await previous.Database.GetAppliedMigrationsAsync()).Should().Contain(target);
        }

        // Yeni model ancak son göçten sonra okunur: fabrika açılışta kalan göçleri uygular.
        await using var factory = new RelationalApiFactory(connection);
        using var scope = factory.Services.CreateScope();
        var db = SqlDb(scope);
        (await db.OperatorRefreshSessions.CountAsync()).Should().Be(0);
        (await db.OperatorRefreshTokens.CountAsync()).Should().Be(0);
        var op = before == null ? await SeedAsync(db)
            : await db.OperatorUsers.Include(o => o.License).ThenInclude(l => l.Customer).SingleAsync();
        if (before != null)
        {
            op.Id.Should().Be(before.Id);
            op.Email.Should().Be(before.Email);
            op.License.Id.Should().Be(before.LicenseId);
            op.License.Customer.Id.Should().Be(before.CustomerId);
        }

        var service = scope.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>();
        await service.IssueAsync(op, default);
        var original = await db.OperatorRefreshTokens.SingleAsync();
        await service.IssueAsync(op, default);
        var other = await db.OperatorRefreshSessions.Where(s => s.Id != original.SessionId).Select(s => s.Id).SingleAsync();

        // Ayrı oturum ve doğrudan SQL ile deneyerek EF izleyicisinin çakışmayı önce yakalamasını önle.
        Func<Task> duplicate = () => db.Database.ExecuteSqlAsync($"""
            INSERT INTO [OperatorRefreshTokens] ([TokenHash], [SessionId], [CreatedAt], [ExpiresAt])
            VALUES ({original.TokenHash}, {other}, {original.CreatedAt}, {original.ExpiresAt})
            """);
        var error = await duplicate.Should().ThrowAsync<SqlException>();
        error.Which.Number.Should().Be(2627);
        error.Which.Message.Should().Contain("PK_OperatorRefreshTokens");

        (await db.OperatorUsers.Where(o => o.Id == op.Id).ExecuteDeleteAsync()).Should().Be(1);
        (await db.OperatorRefreshSessions.CountAsync()).Should().Be(0);
        (await db.OperatorRefreshTokens.CountAsync()).Should().Be(0);
    }

    private static LicenseDbContext SqlDb(IServiceScope scope)
    {
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        return db;
    }

    private static async Task<OperatorGrant?> ChangeAsync(
        RelationalApiFactory factory, string raw, bool rotate, string? panelVersion = null)
    {
        using var scope = factory.Services.CreateScope();
        // Özet okuması ile kilit arasında bağlantı havuza dönmesin.
        await SqlDb(scope).Database.OpenConnectionAsync();
        var service = scope.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>();
        if (rotate) return await service.RotateAsync(raw, default, panelVersion);
        await service.RevokeSessionAsync(raw, default);
        return null;
    }

    private static async Task<Exception?> CatchAsync(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>Kutucukları bağımsız SQL güncellemesiyle açar (Y07/Y09 öncesi).</summary>
    private static async Task OpenSectionsAsync(LicenseDbContext db, Guid licenseId) =>
        (await db.Licenses.Where(l => l.Id == licenseId)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.OperatorSectionsEnabledAt, DateTimeOffset.UtcNow)))
            .Should().Be(1);

    private void CheckSignals(SessionGate gate, int expected)
    {
        var connections = gate.Connections.Distinct().Count();
        output.WriteLine($"Özet okuma {gate.Connections.Count}, bağlantı {connections}, kilit isteği {gate.LockStarts}");
        gate.Connections.Count.Should().Be(expected);
        connections.Should().Be(expected);
        gate.LockStarts.Should().Be(expected);
    }

    private sealed class GatedFactory(string connection, SessionGate gate, string? panelMin = null)
        : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { ["OperatorPanel:MinClientVersion"] = panelMin };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(gate);
    }

    private sealed class SessionGate(int attempts) : DbCommandInterceptor
    {
        public readonly TaskCompletionSource AllFound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<int> FirstLocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SecondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentBag<Guid> Connections = [];
        public int LockStarts;

        private static bool IsLock(DbCommand command) =>
            command.CommandText.Contains("[OperatorRefreshSessions] WITH (UPDLOCK, HOLDLOCK)");

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (IsLock(command))
            {
                command.Transaction.Should().NotBeNull();
                if (Interlocked.Increment(ref LockStarts) == 2)
                    SecondStarted.TrySetResult();
            }
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (Release.Task.IsCompleted) return result;
            // İşlem dışındaki ilk okuma özeti buldu. İşlem içindeki ikinci okumayı burada bekletme.
            if (command.Transaction == null && command.CommandText.Contains("FROM [OperatorRefreshTokens]")
                && command.CommandText.Contains("[TokenHash]"))
            {
                result.HasRows.Should().BeTrue();
                Connections.Add(((SqlConnection)command.Connection!).ClientConnectionId);
                if (attempts > 2)
                {
                    if (Connections.Count == attempts) AllFound.TrySetResult();
                    await Release.Task.WaitAsync(Limit, cancellationToken);
                }
            }
            else if (attempts == 2 && IsLock(command))
            {
                result.HasRows.Should().BeTrue();
                FirstLocked.TrySetResult(((SqlConnection)command.Connection!).ServerProcessId);
                await Release.Task.WaitAsync(Limit, cancellationToken);
            }
            return result;
        }
    }
}

internal static class OperatorRefreshData
{
    public static async Task<OperatorUser> SeedAsync(LicenseDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@example.test",
            Name = Guid.NewGuid().ToString("N"), PasswordHash = $"hash-{Guid.NewGuid():N}", CreatedAt = now
        };
        var license = new License
        {
            Id = Guid.NewGuid(), Customer = customer, CustomerId = customer.Id,
            LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = now, ExpiresAt = now.AddYears(1)
        };
        var op = new OperatorUser
        {
            Id = Guid.NewGuid(), License = license, LicenseId = license.Id,
            Email = $"{Guid.NewGuid():N}@example.test", Name = Guid.NewGuid().ToString("N"),
            PasswordHash = $"hash-{Guid.NewGuid():N}", Role = OperatorRoles.Stock, CreatedAt = now
        };
        db.OperatorUsers.Add(op);
        await db.SaveChangesAsync();
        return op;
    }

    public sealed record LegacyOperator(Guid Id, string Email, Guid LicenseId, Guid CustomerId);

    /// <summary>
    /// Göç öncesi şemaya <see cref="SeedAsync"/> ile aynı hesabı yazar, ama lisans ve elemanı yalnız eski
    /// sütunlarla parametreli ekler: güncel model henüz olmayan sütunları da yazmaya çalışırdı.
    /// </summary>
    public static async Task<LegacyOperator> SeedLegacyAsync(LicenseDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@example.test",
            Name = Guid.NewGuid().ToString("N"), PasswordHash = $"hash-{Guid.NewGuid():N}", CreatedAt = now
        };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        var op = new LegacyOperator(Guid.NewGuid(), $"{Guid.NewGuid():N}@example.test", Guid.NewGuid(), customer.Id);
        await LegacyLicenseRows.InsertLicenseAsync(db, op.LicenseId, customer.Id, $"key-{Guid.NewGuid():N}",
            now, now.AddYears(1));
        await LegacyLicenseRows.InsertOperatorAsync(db, op.Id, op.LicenseId, op.Email, Guid.NewGuid().ToString("N"),
            $"hash-{Guid.NewGuid():N}", OperatorRoles.Stock, now);
        return op;
    }

    public static Task<int> LiveAsync(LicenseDbContext db, Guid sessionId)
    {
        var now = DateTimeOffset.UtcNow;
        return db.OperatorRefreshTokens.CountAsync(t => t.SessionId == sessionId
            && t.Session.RevokedAt == null && t.RevokedAt == null && t.ConsumedAt == null && t.ExpiresAt > now);
    }
}

public sealed class OperatorRefreshTokenServiceTests
{
    [Fact]
    public async Task Giris_OzetiVeGirisAnindakiBagiSaklar()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var op = await SeedAsync(db);
        var service = new OperatorRefreshTokenService(db, Options.Create(new JwtOptions { RefreshTokenLifetimeDays = 2 }),
            new OperatorPanelVersion(Options.Create(new OperatorPanelOptions())));

        var grant = await service.IssueAsync(op, default);

        grant.Operator.Id.Should().Be(op.Id);
        grant.Raw.Should().HaveLength(64);
        var row = await db.OperatorRefreshTokens.AsNoTracking().Include(t => t.Session).SingleAsync();
        row.TokenHash.Should().Be(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(grant.Raw))));
        row.ExpiresAt.Should().Be(row.CreatedAt.AddDays(2)).And.Be(grant.ExpiresAt);
        row.Session.OperatorId.Should().Be(op.Id);
        row.Session.LicenseId.Should().Be(op.LicenseId);
        row.Session.CustomerId.Should().Be(op.License.CustomerId);
        (await db.RefreshTokens.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Rotasyon_GuncelRoluOkur_IzlenenEskiKaydiTekrarTuketmez()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>();
        var op = await SeedAsync(db);
        var first = await service.IssueAsync(op, default);
        using var other = factory.Services.CreateScope();
        var writer = other.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await writer.OperatorUsers.SingleAsync()).Role = OperatorRoles.Staff;
        await writer.SaveChangesAsync();

        var next = await other.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>()
            .RotateAsync(first.Raw, default);
        next.Should().NotBeNull();
        next!.Raw.Should().NotBe(first.Raw);
        (await service.RotateAsync(first.Raw, default)).Should().BeNull();

        var last = await service.RotateAsync(next.Raw, default);
        last.Should().NotBeNull();
        last!.Operator.Role.Should().Be(OperatorRoles.Staff);
        last.Operator.License.CustomerId.Should().Be(op.License.CustomerId);
        var session = await db.OperatorRefreshSessions.SingleAsync();
        (await db.OperatorRefreshTokens.CountAsync(t => t.SessionId == session.Id && t.ConsumedAt != null)).Should().Be(2);
        (await LiveAsync(db, session.Id)).Should().Be(1);

        await other.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>().RevokeSessionAsync(first.Raw, default);
        (await service.RotateAsync(last.Raw, default)).Should().BeNull();
    }

    [Fact]
    public async Task TuketilmisDegerleCikis_YalnizKendiOturumunuKapatir()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>();
        var op = await SeedAsync(db);
        var owner = await scope.ServiceProvider.GetRequiredService<RefreshTokenService>()
            .IssueAsync(op.License.CustomerId, 0, null, default);
        var original = await db.RefreshTokens.AsNoTracking().SingleAsync();
        var first = await service.IssueAsync(op, default);
        var sessionId = await db.OperatorRefreshSessions.Select(s => s.Id).SingleAsync();
        var other = await service.IssueAsync(op, default);
        var next = await service.RotateAsync(first.Raw, default);
        next.Should().NotBeNull();

        (await service.RotateAsync(owner.RawToken, default)).Should().BeNull();
        await service.RevokeSessionAsync(owner.RawToken, default);
        await service.RevokeSessionAsync(first.Raw, default);
        await service.RevokeSessionAsync(first.Raw, default);

        (await LiveAsync(db, sessionId)).Should().Be(0);
        (await service.RotateAsync(next!.Raw, default)).Should().BeNull();
        (await service.RotateAsync(other.Raw, default)).Should().NotBeNull();
        (await db.RefreshTokens.AsNoTracking().SingleAsync()).Should().BeEquivalentTo(original);
    }

    public enum Engel { Sure, Iptal, OperatorIptali, Silme, LisansIptali, LisansSuresi, LisansDegisimi, SahipDegisimi }

    [Theory]
    [InlineData(Engel.Sure)]
    [InlineData(Engel.Iptal)]
    [InlineData(Engel.OperatorIptali)]
    [InlineData(Engel.Silme)]
    [InlineData(Engel.LisansIptali)]
    [InlineData(Engel.LisansSuresi)]
    [InlineData(Engel.LisansDegisimi)]
    [InlineData(Engel.SahipDegisimi)]
    public async Task GecersizVeyaBagiDegismisKayit_Yenilenemez(Engel engel)
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<OperatorRefreshTokenService>();
        var first = await service.IssueAsync(await SeedAsync(db), default);
        using var other = factory.Services.CreateScope();
        var writer = other.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var op = await writer.OperatorUsers.Include(o => o.License).ThenInclude(l => l.Customer).SingleAsync();
        var now = DateTimeOffset.UtcNow;
        switch (engel)
        {
            case Engel.Sure: (await writer.OperatorRefreshTokens.SingleAsync()).ExpiresAt = now; break;
            case Engel.Iptal: (await writer.OperatorRefreshTokens.SingleAsync()).RevokedAt = now; break;
            case Engel.OperatorIptali: op.RevokedAt = now; break;
            case Engel.Silme: writer.OperatorUsers.Remove(op); break;
            case Engel.LisansIptali: op.License.RevokedAt = now; break;
            case Engel.LisansSuresi: op.License.ExpiresAt = now; break;
            case Engel.LisansDegisimi:
                var otherLicense = (await SeedAsync(writer)).License;
                otherLicense.Customer = op.License.Customer;
                op.License = otherLicense;
                break;
            case Engel.SahipDegisimi: op.License.Customer = (await SeedAsync(writer)).License.Customer; break;
        }
        await writer.SaveChangesAsync();
        var before = await db.OperatorRefreshTokens.CountAsync();

        (await service.RotateAsync(first.Raw, default)).Should().BeNull();
        (await db.OperatorRefreshTokens.CountAsync(t => t.ConsumedAt != null)).Should().Be(0);
        (await db.OperatorRefreshTokens.CountAsync()).Should().Be(before);
    }
}
