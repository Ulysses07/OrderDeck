using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Catalog;

/// <summary>
/// <c>product-barcode-repair</c>, gerçek SQL Server (ürün barkodu tasarımı §5.7): yapı kilidi <c>sp_getapplock</c>,
/// InMemory'de yok. Kilidi başka bir işlem tutan ürün atlanır, koşunun geri kalanı tamamlanır; sonraki koşu onu da
/// tamamlar. Müşteri <see cref="CustomerAuthHelper"/>'dan, lisans ve iki eksensiz ürün (<c>busy</c>, <c>free</c>)
/// doğrudan.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ProductBarcodeRepairJobRelationalTests(SqlServerContainerFixture sql) : IAsyncLifetime
{
    private RelationalApiFactory factory = null!;
    private Guid licenseId;
    private Guid busy;
    private Guid free;

    public async Task InitializeAsync()
    {
        factory = new RelationalApiFactory(await sql.CreateDatabaseAsync());
        var (_, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        licenseId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Database.IsSqlServer().Should().BeTrue();
            var now = DateTimeOffset.UtcNow;
            db.Licenses.Add(new License
            {
                Id = licenseId, CustomerId = customerId, LicenseKey = $"test-{Guid.NewGuid():N}",
                SkuCode = "STD", ActivationSlots = 1, IssuedAt = now.AddDays(-1), ExpiresAt = now.AddDays(30),
            });
            await db.SaveChangesAsync();
        }

        busy = await SeedPlainAsync(factory, licenseId);
        free = await SeedPlainAsync(factory, licenseId);
    }

    public Task DisposeAsync() => factory.DisposeAsync().AsTask();

    [Fact]
    public async Task KilitMesgulse_UrunuAtlar_SonrakiKosuTamamlar()
    {
        using var holder = factory.Services.CreateScope();
        var lockDb = holder.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var tx = await lockDb.Database.BeginTransactionAsync();
        (await new ProductStructureLock(lockDb).AcquireAsync(licenseId, busy, ProductLockMode.Exclusive, default)).Should().BeTrue();
        (await RunAsync(factory)).Should().Be(new ProductBarcodeRepairJob.Report(2, 1, 1, 1, 0));
        (await RowsAsync(factory, busy)).Should().BeEmpty();
        await tx.RollbackAsync();
        (await RunAsync(factory)).ProductsRepaired.Should().Be(1);
        (await RowsAsync(factory, busy)).Should().ContainSingle();
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>İşi yeni kapsamda DI'dan çözer (kayıt böylece sınanır) ve bir kez koşturur.</summary>
    private static async Task<ProductBarcodeRepairJob.Report> RunAsync(ApiFactory f)
    {
        using var scope = f.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ProductBarcodeRepairJob>().RunAsync(default);
    }

    /// <summary>Ürünün hedef satırları veritabanından, numaraya göre: (eksen adı, ham değer, numara).</summary>
    private static async Task<(string Name, string? Value, string Barcode)[]> RowsAsync(ApiFactory f, Guid productId)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var rows = await db.ProductTargetBarcodes.AsNoTracking()
            .Where(t => t.ProductId == productId)
            .Select(t => new { t.SellerAxisName, t.SellerAxisValue, t.Barcode })
            .ToListAsync();
        return rows
            .OrderBy(r => r.Barcode, StringComparer.Ordinal)
            .Select(r => (r.SellerAxisName, r.SellerAxisValue, r.Barcode))
            .ToArray();
    }

    /// <summary>O lisansta eksensiz, otomatik satırlı (barkod sayaç biçiminde değil), hedef satırsız ürün.</summary>
    private static async Task<Guid> SeedPlainAsync(ApiFactory f, Guid licenseId)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Code = $"ESKI-{Guid.NewGuid():N}"[..17], Name = "Örnek Şal",
            DefaultPrice = 100m, CreatedAt = now, UpdatedAt = now,
        };
        db.Products.Add(product);
        db.ProductVariants.Add(new ProductVariant
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = product.Id,
            Barcode = $"v-{Guid.NewGuid():N}", IsActive = true, CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return product.Id;
    }
}
