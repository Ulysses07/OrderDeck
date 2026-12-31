using System.Data.SqlTypes;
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

    /// <summary>
    /// Sayfa döngüsü SQL'de: sayfa tek ürüne küçültülür, her sayfa dolu, son sayfa boş. <c>Id &gt; @last</c> ve
    /// <c>ORDER BY Id</c> sunucuda, SQL Server'ın <c>uniqueidentifier</c> sırasıyla (.NET'in <see cref="Guid"/>
    /// sırası değil; beklenen sıra <see cref="SqlGuid"/> ile) çalışır. Her ürün bir kez taranır, o sırayla birer
    /// numara alır; ikinci koşu yazmaz.
    /// </summary>
    [Fact]
    public async Task Sayfalama_SqlSirasiyla_HerUrunuBirKezTarar()
    {
        var products = new List<Guid> { busy, free };
        for (var i = 0; i < 3; i++) products.Add(await SeedPlainAsync(factory, licenseId));

        (await RunAsync(factory, pageSize: 1)).Should().Be(new ProductBarcodeRepairJob.Report(5, 5, 5, 0, 0));
        var sqlOrder = products.OrderBy(id => new SqlGuid(id)).ToArray();
        for (var i = 0; i < sqlOrder.Length; i++)
            (await RowsAsync(factory, sqlOrder[i])).Should().Equal((string.Empty, (string?)null, BarcodeAllocator.Format(i + 1)));
        (await RunAsync(factory, pageSize: 1)).Should().Be(new ProductBarcodeRepairJob.Report(5, 0, 0, 0, 0));
    }

    // ── Yardımcılar ───────────────────────────────────────────────────────────

    /// <summary>İşi yeni kapsamda DI'dan çözer (kayıt böylece sınanır) ve bir kez koşturur.</summary>
    private static async Task<ProductBarcodeRepairJob.Report> RunAsync(ApiFactory f)
    {
        using var scope = f.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ProductBarcodeRepairJob>().RunAsync(default);
    }

    /// <summary>Sayfası küçültülmüş iş, yeni kapsamda DI'dan: sayfa döngüsünü sınar. İlerlemeyen anahtar testi
    /// asılı bırakmasın diye koşu süre dolunca iptal edilir.</summary>
    private static async Task<ProductBarcodeRepairJob.Report> RunAsync(ApiFactory f, int pageSize)
    {
        using var scope = f.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<ProductBarcodeRepairJob>();
        job.PageSize = pageSize;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        return await job.RunAsync(timeout.Token);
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
