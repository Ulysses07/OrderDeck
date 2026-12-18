using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.LicenseServer.Tools;
using Xunit.Abstractions;

namespace OrderDeck.LicenseServer.Tests.Tools;

public sealed class RepairAutoBarcodesCommandTests
{
    private const string Command = "repair-auto-barcodes";

    [Fact]
    public void VarsayilanOnKontrol_YazmakIcinTekLisansVeApplyGerekir()
    {
        var id = Guid.NewGuid();
        RepairAutoBarcodes.TryParseArgs([Command], out var license, out var apply).Should().BeTrue();
        license.Should().BeNull();
        apply.Should().BeFalse();

        RepairAutoBarcodes.TryParseArgs([Command, "--license", id.ToString()], out license, out apply)
            .Should().BeTrue();
        license.Should().Be(id);
        apply.Should().BeFalse();

        RepairAutoBarcodes.TryParseArgs([Command, "--license", id.ToString(), "--apply"], out license, out apply)
            .Should().BeTrue();
        license.Should().Be(id);
        apply.Should().BeTrue();
    }

    [Fact]
    public async Task EksikHataliVeyaTekrarliSecenek_BaglantiKurmadanReddedilir()
    {
        var id = Guid.NewGuid().ToString();
        string[][] invalid =
        [
            [Command, "--apply"],
            [Command, "--license"],
            [Command, "--license", "geçersiz"],
            [Command, "--license", Guid.Empty.ToString(), "--apply"],
            [Command, "--license", id, "--license", Guid.NewGuid().ToString(), "--apply"],
            [Command, "--apply", "--license", id, "--apply"],
            [Command, "--license", id, "--all"],
        ];
        foreach (var args in invalid)
        {
            RepairAutoBarcodes.TryParseArgs(args, out _, out _).Should().BeFalse();
            (await RepairAutoBarcodes.RunAsync(args)).Should().Be(2);
        }
    }

    [Fact]
    public async Task YalnizAyniLisanstakiEksensizVeDegersizBosVaryantOnarilir()
    {
        // Burada yalnız aday seçimi ve tahsis sınanır. Geri alma ve yarış gerçek SQL'de.
        await using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        var id = Guid.NewGuid();
        ProductVariant Add(string? axis1 = null, string? axis2 = null, string? value1 = null,
            string? value2 = null, string barcode = "", Guid? owner = null)
        {
            var row = new ProductVariant
            {
                Id = Guid.NewGuid(), LicenseId = id, Barcode = barcode, Axis1Value = value1, Axis2Value = value2,
                Product = new Product
                {
                    Id = Guid.NewGuid(), LicenseId = owner ?? id, Axis1Name = axis1, Axis2Name = axis2,
                },
            };
            db.ProductVariants.Add(row);
            return row;
        }

        var auto = Add();
        Add(axis1: "Renk");
        Add(axis2: "Beden");
        Add(value1: "Mavi");
        Add(value2: "S");
        Add(owner: Guid.NewGuid());
        var manual = Add(barcode: "0000000001");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Func<Task> unscoped = () => RepairAutoBarcodes.RunCoreAsync(db, null, true, default);
        await unscoped.Should().ThrowAsync<ArgumentException>();
        (await RepairAutoBarcodes.RunCoreAsync(db, id, false, default))
            .Should().Be(new RepairAutoBarcodes.Result(1, 0));
        (await RepairAutoBarcodes.RunCoreAsync(db, id, true, default))
            .Should().Be(new RepairAutoBarcodes.Result(1, 1));
        (await db.ProductVariants.Where(v => v.Barcode != "").ToDictionaryAsync(v => v.Id, v => v.Barcode))
            .Should().BeEquivalentTo(new Dictionary<Guid, string> { [auto.Id] = "0000000002", [manual.Id] = "0000000001" });
        (await db.BarcodeCounters.SingleAsync()).Next.Should().Be(3);
    }
}

[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class RepairAutoBarcodesTests(SqlServerContainerFixture sql, ITestOutputHelper output)
    : IAsyncLifetime
{
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _variant = Guid.NewGuid();
    private readonly Guid _movement = Guid.NewGuid();
    private string _connection = null!;
    private RelationalApiFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _connection = await sql.CreateDatabaseAsync();
        _factory = new RelationalApiFactory(_connection);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var now = DateTimeOffset.UtcNow;
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@example.test",
            Name = Guid.NewGuid().ToString("N"), PasswordHash = Guid.NewGuid().ToString("N"), CreatedAt = now,
        };
        db.Customers.Add(customer);
        foreach (var id in new[] { _a, _b })
            db.Licenses.Add(new License
            {
                Id = id, CustomerId = customer.Id, LicenseKey = $"test-{Guid.NewGuid():N}",
                SkuCode = "STD", ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
            });

        var archived = AddVariant(db, _a, "SK00001", "", _variant);
        archived.Product.IsArchived = true;
        archived.Product.ArchivedAt = now;
        AddVariant(db, _a, "SK00002", "0000000001");
        AddVariant(db, _b, "SK00001", "");
        db.StockMovements.Add(new StockMovement
        {
            Id = _movement, LicenseId = _a, ProductId = archived.Product.Id, ProductVariantId = _variant,
            Quantity = 1, Reason = StockMovementReason.Entry, OccurredAt = now, CreatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task BosOtomatik_DenemeYazmaz_IkinciOnarimSifir()
    {
        var saves = 0;
        var hook = new SaveHookInterceptor { BeforeSave = () => { saves++; return Task.CompletedTask; } };
        await using var db = CommandDb(hook);
        (await RepairAutoBarcodes.RunCoreAsync(db, null, false, default))
            .Should().Be(new RepairAutoBarcodes.Result(2, 0));
        (await db.ProductVariants.CountAsync(v => v.Barcode == "")).Should().Be(2);
        (await db.BarcodeCounters.AnyAsync()).Should().BeFalse();
        saves.Should().Be(0);

        (await RepairAutoBarcodes.RunCoreAsync(db, _a, true, default))
            .Should().Be(new RepairAutoBarcodes.Result(1, 1));
        (await RepairAutoBarcodes.RunCoreAsync(db, _a, true, default))
            .Should().Be(new RepairAutoBarcodes.Result(0, 0));
        saves.Should().Be(1);

        await AssertSavedAsync("0000000002", 3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Onarim_AyirmaSonrasiYaris_GeriAlir(bool existingCounter)
    {
        using var scope = _factory.Services.CreateScope();
        var winner = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        winner.Database.IsSqlServer().Should().BeTrue();
        if (existingCounter)
        {
            winner.BarcodeCounters.Add(new BarcodeCounter { LicenseId = _a, Next = 2 });
            await winner.SaveChangesAsync();
        }

        var limit = TimeSpan.FromSeconds(30);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new SaveHookInterceptor();
        await using var db = CommandDb(hook);
        var signals = 0;
        hook.BeforeSave = async () =>
        {
            signals++;
            ready.SetResult();
            await release.Task.WaitAsync(limit);
        };

        var repair = RepairAutoBarcodes.RunCoreAsync(db, _a, true, default);
        try
        {
            await ready.Task.WaitAsync(limit);
            db.Database.CurrentTransaction.Should().NotBeNull();
            db.ProductVariants.Local.Single().Barcode.Should().Be("0000000002");
            db.BarcodeCounters.Local.Single().Next.Should().Be(3);
            await winner.Database.OpenConnectionAsync();
            var session = ((SqlConnection)db.Database.GetDbConnection()).ServerProcessId;
            ((SqlConnection)winner.Database.GetDbConnection()).ServerProcessId.Should().NotBe(session);
            var numbers = await new BarcodeAllocator(winner).AllocateAsync(_a, 1, default);
            numbers.Should().Equal("0000000002");
            AddVariant(winner, _a, "SK00003", numbers.Single());
            await winner.SaveChangesAsync();
        }
        finally
        {
            release.TrySetResult();
            await repair.WaitAsync(limit);
        }

        output.WriteLine($"Onarımın ilk kayıt sinyali sayısı {signals}");
        signals.Should().Be(1);
        (await repair).Should().Be(new RepairAutoBarcodes.Result(1, 0, Conflict: true));
        await AssertSavedAsync("", 3, winner: true);

        hook.Reset();
        (await RepairAutoBarcodes.RunCoreAsync(db, _a, true, default))
            .Should().Be(new RepairAutoBarcodes.Result(1, 1));
        await AssertSavedAsync("0000000003", 4, winner: true);
    }

    [Fact]
    public async Task KayitSonrasiHata_BarkoduKimligiSayaciVeHareketiKorur()
    {
        var failure = new DbUpdateException();
        var hook = new SaveHookInterceptor { AfterSave = () => throw failure };
        await using var db = CommandDb(hook);
        Func<Task> repair = () => RepairAutoBarcodes.RunCoreAsync(db, _a, true, default);
        (await repair.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(failure);
        await AssertSavedAsync("", null);
    }

    private LicenseDbContext CommandDb(SaveHookInterceptor hook)
    {
        var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>()
            .UseSqlServer(_connection).AddInterceptors(hook).Options);
        db.Database.IsSqlServer().Should().BeTrue();
        return db;
    }

    private async Task AssertSavedAsync(string barcode, long? next, bool winner = false)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var row = await db.ProductVariants.Include(v => v.Product).SingleAsync(v => v.Id == _variant);
        row.Barcode.Should().Be(barcode);
        row.Product.IsArchived.Should().BeTrue();
        (await db.ProductVariants.SingleAsync(v => v.LicenseId == _b)).Barcode.Should().BeEmpty();
        (await db.ProductVariants.SingleAsync(v => v.LicenseId == _a && v.Product.Code == "SK00002"))
            .Barcode.Should().Be("0000000001");
        if (winner)
            (await db.ProductVariants.SingleAsync(v => v.LicenseId == _a && v.Product.Code == "SK00003"))
                .Barcode.Should().Be("0000000002");
        var counter = await db.BarcodeCounters.SingleOrDefaultAsync();
        (counter?.Next).Should().Be(next);
        if (next.HasValue) counter!.LicenseId.Should().Be(_a);
        var movement = await db.StockMovements.SingleAsync();
        movement.Id.Should().Be(_movement);
        movement.ProductVariantId.Should().Be(_variant);
        movement.ProductId.Should().Be(row.ProductId);
        movement.Quantity.Should().Be(1);
    }

    private static ProductVariant AddVariant(
        LicenseDbContext db, Guid license, string code, string barcode, Guid? id = null)
    {
        var now = DateTimeOffset.UtcNow;
        var variant = new ProductVariant
        {
            Id = id ?? Guid.NewGuid(), LicenseId = license, Barcode = barcode, CreatedAt = now, UpdatedAt = now,
            Product = new Product
            {
                Id = Guid.NewGuid(), LicenseId = license, Code = code, Name = code, CreatedAt = now, UpdatedAt = now,
            },
        };
        db.ProductVariants.Add(variant);
        return variant;
    }
}
