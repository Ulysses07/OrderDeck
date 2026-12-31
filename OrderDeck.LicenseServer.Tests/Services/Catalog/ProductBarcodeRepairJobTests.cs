using FluentAssertions;
using Hangfire;
using Hangfire.MemoryStorage;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.Controllers.Panel;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Catalog;

/// <summary>
/// <c>product-barcode-repair</c> (ürün barkodu tasarımı §5.7, §5.3 "Yarışlar"): eksik canlı hedefleri tamamlar, var olan
/// satıra dokunmaz, çakışan ürünü geri alıp sonraki koşuya bırakır. InMemory; kilit iddiası
/// <c>ProductBarcodeRepairJobRelationalTests</c>'tedir. Ürünler doğrudan, satırsız yazılır: özellikten ya da geri alma
/// penceresinden kalma kartlar gibi. Her test kendi fabrikasını açar: sayaç lisans başına, numaralar 1'den başlar.
/// </summary>
public sealed class ProductBarcodeRepairJobTests
{
    [Fact]
    public async Task Eksikleri_tamamlar_ikinci_kosuda_yazmaz_var_olani_degistirmez()
    {
        await using var factory = new RepairFactory();
        // Tek lisans; kimlikler Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).Order() ile bu sırada verilir (iş kimlik sırasıyla işler):
        // shawl (eksensiz, otomatik satır), dress (Beden izleyici; S, M), skirt (Renk satıcı + Beden izleyici; Kırmızı/S, sonra yazılmış
        // kırmızı/M, Mavi/S) + (Renk,Mavi,70); trial (arşivde, Renk satıcı tek değer Siyah, Beden 4 pasif beden); renamed (Renk satıcı;
        // Kırmızı) + uyuyan (Model,Kırmızı,71); empty (Renk satıcı, varyantsız). Varyant barkodları $"v-{Guid.NewGuid():N}".
        var license = await PanelMediaAccessTests.AddLicenseAsync(factory, Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(-1));
        var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).Order().ToArray();
        var (shawl, dress, skirt, trial, renamed, empty) = (ids[0], ids[1], ids[2], ids[3], ids[4], ids[5]);
        await SeedProductAsync(factory, license, shawl, "ESKI-SAL", "Örnek Şal", null, null, null, null, false,
            (null, null, true));
        await SeedProductAsync(factory, license, dress, "ESKI-ELBISE", "Örnek Elbise", "Beden", AxisRole.Viewer, null, null, false,
            ("S", null, true), ("M", null, true));
        await SeedProductAsync(factory, license, skirt, "ESKI-ETEK", "Örnek Etek", "Renk", AxisRole.Seller, "Beden", AxisRole.Viewer, false,
            ("Kırmızı", "S", true), ("kırmızı", "M", true), ("Mavi", "S", true));
        await SeedRowsAsync(factory, license, skirt, ("Renk", "Mavi", 70));
        await SeedProductAsync(factory, license, trial, "ESKI-DENEME", "Örnek Deneme", "Renk", AxisRole.Seller, "Beden", AxisRole.Viewer, true,
            ("Siyah", "S", false), ("Siyah", "M", false), ("Siyah", "L", false), ("Siyah", "XL", false));
        await SeedProductAsync(factory, license, renamed, "ESKI-GOMLEK", "Örnek Gömlek", "Renk", AxisRole.Seller, null, null, false,
            ("Kırmızı", null, true));
        await SeedRowsAsync(factory, license, renamed, ("Model", "Kırmızı", 71));
        await SeedProductAsync(factory, license, empty, "ESKI-BOS", "Örnek Kart", "Renk", AxisRole.Seller, null, null, false);

        var first = await RunAsync(factory);
        first.Should().Be(new ProductBarcodeRepairJob.Report(6, 5, 5, 0, 0));
        (await RowsAsync(factory, skirt)).Should().Equal(("Renk", "Kırmızı", BarcodeAllocator.Format(3)), ("Renk", "Mavi", BarcodeAllocator.Format(70)));
        (await RowsAsync(factory, trial)).Should().Equal(("Renk", "Siyah", BarcodeAllocator.Format(4)));
        (await RowsAsync(factory, renamed)).Should().Equal(("Renk", "Kırmızı", BarcodeAllocator.Format(5)), ("Model", "Kırmızı", BarcodeAllocator.Format(71)));
        (await RowsAsync(factory, empty)).Should().BeEmpty();
        (await RunAsync(factory)).Should().Be(new ProductBarcodeRepairJob.Report(6, 0, 0, 0, 0));
    }

    [Fact]
    public async Task Cakisan_urunu_atlar_izleyiciyi_temizler_digerlerini_tamamlar()
    {
        await using var factory = new RepairFactory();
        var license = await PanelMediaAccessTests.AddLicenseAsync(factory, Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(-1));
        var (a, b) = (await SeedPlainAsync(factory, license), await SeedPlainAsync(factory, license));   // aynı lisans: kirli sayaç ikinci Add'de patlardı
        var conflicted = new[] { a, b }.Order().First();                                  // iş ürünleri kimlik sırasıyla işler
        factory.Hook.Once(_ => throw new DbUpdateException("kayıt düştü", SqlExceptionFactory.Create(2601,
            $"Cannot insert duplicate key row in object 'dbo.ProductTargetBarcodes' with unique index '{ProductTargetBarcode.BarcodeIndex}'.")));
        (await RunAsync(factory)).Should().Be(new ProductBarcodeRepairJob.Report(2, 1, 1, 0, 1));
        (await RowsAsync(factory, conflicted)).Should().BeEmpty("kirli satır sonraki kayda taşınmadı");
        (await RunAsync(factory)).ProductsRepaired.Should().Be(1);
        (await RowsAsync(factory, conflicted)).Should().ContainSingle();
    }

    /// <summary>
    /// İlk yazım kazanır: aynı normdaki iki yazımdan satıra, varyantı önce yazılmış olanınki geçer (<c>CreatedAt</c>).
    /// Varyantlar ters sırada eklenir ve kimlikleri de ters verilir: ekleme ya da kimlik sırası "kırmızı"yı seçerdi,
    /// yalnız yazılma zamanı "Kırmızı"yı seçer.
    /// </summary>
    [Fact]
    public async Task Ilk_yazim_varyantin_yazilma_zamaniyla_secilir()
    {
        await using var factory = new RepairFactory();
        var license = await PanelMediaAccessTests.AddLicenseAsync(factory, Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(-1));
        var skirt = Guid.NewGuid();
        await SeedProductAsync(factory, license, skirt, "ESKI-ETEK", "Örnek Etek", "Renk", AxisRole.Seller, "Beden", AxisRole.Viewer, false);
        var ids = Enumerable.Range(0, 2).Select(_ => Guid.NewGuid()).Order().ToArray();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var now = DateTimeOffset.UtcNow;
            foreach (var (id, color, size, createdAt) in new[] { (ids[0], "kırmızı", "M", now.AddMinutes(5)), (ids[1], "Kırmızı", "S", now) })
                db.ProductVariants.Add(new ProductVariant
                {
                    Id = id, LicenseId = license, ProductId = skirt, Axis1Value = color, Axis2Value = size,
                    Barcode = $"v-{Guid.NewGuid():N}", IsActive = true, CreatedAt = createdAt, UpdatedAt = createdAt,
                });
            await db.SaveChangesAsync();
        }

        (await RunAsync(factory)).Should().Be(new ProductBarcodeRepairJob.Report(1, 1, 1, 0, 0));
        (await RowsAsync(factory, skirt)).Should().Equal(("Renk", "Kırmızı", BarcodeAllocator.Format(1)));
    }

    /// <summary>
    /// Kilit altında yeniden okuma: sayfa okunduktan sonra ürünün satırı yazılmış ya da ürün silinmiş olabilir. İki eksik
    /// ürün aynı sayfada; birincinin kaydı sırasında ikincisi değişir. İkincisi ne onarılmış ne çakışmış sayılır, numara da
    /// almaz. Taramadaki liste yeniden kullanılsaydı satır ikinci kez yazılırdı; boş ürün denetimi kalksaydı koşu düşerdi.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Taramadan_sonra_degisen_urun_kilit_altinda_yeniden_okunur(bool deleted)
    {
        await using var factory = new RepairFactory();
        var license = await PanelMediaAccessTests.AddLicenseAsync(factory, Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(-1));
        var ordered = new[] { await SeedPlainAsync(factory, license), await SeedPlainAsync(factory, license) }.Order().ToArray();
        var (first, second) = (ordered[0], ordered[1]);                                  // iş ürünleri kimlik sırasıyla işler
        factory.Hook.Once(async () =>
        {
            if (!deleted)
            {
                await SeedRowsAsync(factory, license, second, (string.Empty, null, 50));
                return;
            }
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Products.Remove(await db.Products.Include(p => p.Variants).SingleAsync(p => p.Id == second));
            await db.SaveChangesAsync();
        });

        (await RunAsync(factory)).Should().Be(new ProductBarcodeRepairJob.Report(2, 1, 1, 0, 0));
        (await RowsAsync(factory, first)).Should().Equal((string.Empty, (string?)null, BarcodeAllocator.Format(1)));
        if (deleted)
            (await RowsAsync(factory, second)).Should().BeEmpty();
        else
            (await RowsAsync(factory, second)).Should().Equal((string.Empty, (string?)null, BarcodeAllocator.Format(50)));
    }

    /// <summary>
    /// Sayfa döngüsü (kimlik anahtarı): sayfa küçültülür, ürünler birden çok sayfaya yayılır. 5/2 kısa son sayfayla,
    /// 6/2 tam katla (son sayfa boş) biter. Her ürün bir kez taranır ve kimlik sırasıyla birer numara alır: anahtar
    /// ilerlemezse ya da karşılaştırma şaşarsa sayı tutmaz, ürün atlanır ya da koşu süre dolunca iptalle düşer.
    /// </summary>
    [Theory]
    [InlineData(5, 2)]
    [InlineData(6, 2)]
    public async Task Sayfalar_kimlik_sirasiyla_ilerler_her_urun_bir_kez_taranir(int count, int pageSize)
    {
        await using var factory = new RepairFactory();
        var license = await PanelMediaAccessTests.AddLicenseAsync(factory, Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(-1));
        var products = new List<Guid>();
        for (var i = 0; i < count; i++) products.Add(await SeedPlainAsync(factory, license));

        (await RunAsync(factory, pageSize)).Should().Be(new ProductBarcodeRepairJob.Report(count, count, count, 0, 0));
        var ordered = products.Order().ToArray();
        for (var i = 0; i < ordered.Length; i++)
            (await RowsAsync(factory, ordered[i])).Should().Equal((string.Empty, (string?)null, BarcodeAllocator.Format(i + 1)));
        (await RunAsync(factory, pageSize)).Should().Be(new ProductBarcodeRepairJob.Report(count, 0, 0, 0, 0));
    }

    [Fact]
    public void Takvim_0528_UTC_ve_acilista_bir_kez_kuyruga_alinir()
    {
        var storage = new MemoryStorage();
        Program.ScheduleProductBarcodeJobs(new RecurringJobManager(storage), new BackgroundJobClient(storage));
        using var connection = storage.GetConnection();
        var job = connection.GetRecurringJobs().Should().ContainSingle(j => j.Id == ProductBarcodeRepairJob.JobId).Subject;
        (job.Cron, job.TimeZoneId, job.Job.Type).Should().Be(("28 5 * * *", "UTC", typeof(ProductBarcodeRepairJob)));
        storage.GetMonitoringApi().EnqueuedCount("default").Should().Be(1);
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

    /// <summary>O lisansta eksensiz, otomatik satırlı, hedef satırsız ürün.</summary>
    private static async Task<Guid> SeedPlainAsync(ApiFactory f, Guid licenseId)
    {
        var id = Guid.NewGuid();
        await SeedProductAsync(f, licenseId, id, $"ESKI-{Guid.NewGuid():N}"[..17], "Örnek Şal", null, null, null, null, false,
            (null, null, true));
        return id;
    }

    /// <summary>
    /// Veritabanına doğrudan, hedef satırsız kart: varyantlar verilen sırayla, birer saniye arayla yazılır (iş satıcı
    /// değerlerini <c>CreatedAt</c> sırasıyla okur). Varyant barkodları sayaç biçiminde değil.
    /// </summary>
    private static async Task SeedProductAsync(
        ApiFactory f, Guid licenseId, Guid productId, string code, string name,
        string? axis1, AxisRole? role1, string? axis2, AxisRole? role2, bool archived,
        params (string? Axis1Value, string? Axis2Value, bool IsActive)[] variants)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.Products.Add(new Product
        {
            Id = productId, LicenseId = licenseId, Code = code, Name = name, DefaultPrice = 100m,
            Axis1Name = axis1, Axis1Role = role1, Axis2Name = axis2, Axis2Role = role2,
            IsArchived = archived, ArchivedAt = archived ? now : null, CreatedAt = now, UpdatedAt = now,
        });
        for (var i = 0; i < variants.Length; i++)
        {
            db.ProductVariants.Add(new ProductVariant
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = productId,
                Axis1Value = variants[i].Axis1Value, Axis2Value = variants[i].Axis2Value,
                Barcode = $"v-{Guid.NewGuid():N}", IsActive = variants[i].IsActive,
                CreatedAt = now.AddSeconds(i), UpdatedAt = now.AddSeconds(i),
            });
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Hedef satırları doğrudan: verilen eksen adı ve ham değerle, numara <see cref="BarcodeAllocator.Format"/>(N).</summary>
    private static async Task SeedRowsAsync(ApiFactory f, Guid licenseId, Guid productId, params (string Name, string? Value, int N)[] rows)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.ProductTargetBarcodes.AddRange(rows.Select(r => new ProductTargetBarcode
        {
            LicenseId = licenseId, ProductId = productId, SellerAxisName = r.Name, SellerAxisValue = r.Value,
            Barcode = BarcodeAllocator.Format(r.N), CreatedAt = now,
        }));
        await db.SaveChangesAsync();
    }

    /// <summary>Kayıt kancalı fabrika: <see cref="RaceSaveHook"/> işin kaydından hemen önce çakışma fırlatır.</summary>
    private sealed class RepairFactory : ApiFactory
    {
        public RaceSaveHook Hook { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);
    }
}
