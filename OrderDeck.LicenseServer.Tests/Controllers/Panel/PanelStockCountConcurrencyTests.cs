using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Mutlak sayım read/compute/write yarışını gerçek SQL Server'da ölçer.
/// Testcontainers kullandığı için canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelStockCountConcurrencyTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private readonly FirstCountSaveGate _gate = new();
    private CountRelationalFactory _factory = null!;

    public PanelStockCountConcurrencyTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
        => _factory = new CountRelationalFactory(
            await _sql.CreateDatabaseAsync(), _gate);

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Eksensiz_AyniOtomatikHedefeIkiSurumsuzSayim_IkisiDeUrunGenelineYonlendirir()
    {
        var s = await SeedAsync(axisless: true);
        HttpResponseMessage? second = null;
        // İlk istek yapı kilidi altında ürünü okurken ikinci isteği aynı hedefte tamamla.
        _gate.BeforeProduct = async () =>
            second = await CountAsync(NewClient(s.Jwt), s.ProductId, s.VariantId, 7);
        var first = await CountAsync(s.Client, s.ProductId, s.VariantId, 0);

        Assert.NotNull(second);
        foreach (var response in new[] { first, second })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadAsStringAsync()).Should().Contain("axisless-count-use-product");
        }
        await AssertNoCountsAsync(s);
    }

    [Fact]
    public async Task Eksensiz_IkiGenelSayim_AyniKilit()
    {
        var seed = await SeedAsync(axisless: true);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = seed.LicenseId, ProductId = seed.ProductId,
                ProductVariantId = seed.VariantId, Quantity = 10, Reason = StockMovementReason.Entry,
                OccurredAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var version = await VersionAsync(seed);
        var firstTask = CountAsync(seed.Client, seed.ProductId, null, 5, version);
        var second = await WhileFirstCountHeldAsync(firstTask, async () =>
        {
            var started = _gate.Transactions;
            var automatic = await CountAsync(NewClient(seed.Jwt), seed.ProductId, seed.VariantId, 0);
            automatic.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await automatic.Content.ReadAsStringAsync()).Should().Contain("axisless-count-use-product");
            _gate.Transactions.Should().Be(started + 1, "otomatik hedef de yapı kilidi altında doğrulanır");

            var conflict = await CountAsync(NewClient(seed.Jwt), seed.ProductId, null, 7, version);
            _gate.Transactions.Should().Be(started + 2);
            return conflict;
        });

        (await firstTask).StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await second.Content.ReadAsStringAsync()).Should().Contain("stock-count-conflict");
        _gate.Saves.Should().Be(1);
        (await BalanceAsync(seed.LicenseId, seed.ProductId, seed.VariantId)).Should().Be(10);
        (await BalanceAsync(seed.LicenseId, seed.ProductId, null)).Should().Be(-5);
    }

    [Fact]
    public async Task Eszamanli_ayni_sayim_bakiyeyi_iki_kez_duzeltmez()
    {
        var seed = await SeedAsync();
        await EntryAsync(seed.Client, seed.ProductId, seed.VariantId, 10);

        var (first, second) = await RaceCountsAsync(seed, 5, 5);

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await BalanceAsync(seed.LicenseId, seed.ProductId, seed.VariantId))
            .Should().Be(5);
    }

    [Fact]
    public async Task Eszamanli_farkli_sayimlardan_kaybeden_retry_edebilir()
    {
        var seed = await SeedAsync();
        await EntryAsync(seed.Client, seed.ProductId, seed.VariantId, 10);

        var (first, second) = await RaceCountsAsync(seed, 5, 7);

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await BalanceAsync(seed.LicenseId, seed.ProductId, seed.VariantId))
            .Should().Be(5);

        (await CountAsync(seed.Client, seed.ProductId, seed.VariantId, 7, await VersionAsync(seed)))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await BalanceAsync(seed.LicenseId, seed.ProductId, seed.VariantId))
            .Should().Be(7);
    }

    [Fact]
    public async Task Sayim_ile_gercek_giris_birbirinin_deltasini_kaybetmez()
    {
        var seed = await SeedAsync();
        await EntryAsync(seed.Client, seed.ProductId, seed.VariantId, 10);

        var firstTask = CountAsync(seed.Client, seed.ProductId, seed.VariantId, 5, await VersionAsync(seed));
        var entry = await WhileFirstCountHeldAsync(
            firstTask,
            () => EntryAsync(
                    NewClient(seed.Jwt), seed.ProductId, seed.VariantId, 3)
                );
        var first = await firstTask;

        entry.StatusCode.Should().Be(HttpStatusCode.Created);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        (await BalanceAsync(seed.LicenseId, seed.ProductId, seed.VariantId))
            .Should().Be(8);
    }

    [Fact]
    public async Task Sayim_ile_siparis_dusumu_birbirinin_deltasini_kaybetmez()
    {
        var seed = await SeedAsync();
        await EntryAsync(seed.Client, seed.ProductId, seed.VariantId, 10);

        var firstTask = CountAsync(seed.Client, seed.ProductId, seed.VariantId, 5, await VersionAsync(seed));
        var sale = await WhileFirstCountHeldAsync(
            firstTask,
            () => SaleAsync(seed with { Client = NewClient(seed.Jwt) }));
        var first = await firstTask;

        sale.IsSuccessStatusCode.Should().BeTrue();
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        (await BalanceAsync(seed.LicenseId, seed.ProductId, seed.VariantId))
            .Should().Be(4);
    }

    [Fact]
    public async Task Farkli_varyant_urun_ve_tenant_sayimlari_birbirini_kilitlemez()
    {
        var first = await SeedAsync();
        var secondTenant = await SeedAsync();
        var otherProduct = await AddProductAsync(first.LicenseId);

        var version = await VersionAsync(first);
        var otherVersion = await VersionAsync(first with { ProductId = otherProduct });
        var secondVersion = await VersionAsync(secondTenant);
        var blockedTask = CountAsync(first.Client, first.ProductId, first.VariantId, 2, version);
        var independent = await WhileFirstCountHeldAsync(
            blockedTask,
            () => Task.WhenAll(
                    CountAsync(NewClient(first.Jwt), first.ProductId, null, 3, version),
                    CountAsync(NewClient(first.Jwt), otherProduct, null, 4, otherVersion),
                    CountAsync(NewClient(secondTenant.Jwt),
                        secondTenant.ProductId, secondTenant.VariantId, 5, secondVersion)));
        var blocked = await blockedTask;

        independent.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Created);
        blocked.StatusCode.Should().Be(HttpStatusCode.Created);
        (await BalanceAsync(first.LicenseId, first.ProductId, first.VariantId)).Should().Be(2);
        (await BalanceAsync(first.LicenseId, first.ProductId, null)).Should().Be(3);
    }

    [Fact]
    public async Task FarkliVaryantlar_TekilSayimlarBirbiriniKilitlemez()
    {
        var s = await SeedAsync();
        var second = await AddVariantAsync(s);
        var version = await VersionAsync(s);
        var first = CountAsync(s.Client, s.ProductId, s.VariantId, 2, version);
        var independent = await WhileFirstCountHeldAsync(first,
            () => CountAsync(NewClient(s.Jwt), s.ProductId, second, 3, version));
        independent.StatusCode.Should().Be(HttpStatusCode.Created);
        (await first).StatusCode.Should().Be(HttpStatusCode.Created);
        (await BalanceAsync(s.LicenseId, s.ProductId, s.VariantId)).Should().Be(2);
        (await BalanceAsync(s.LicenseId, s.ProductId, second)).Should().Be(3);
    }

    [Fact]
    public async Task SayimGoruntusu_YazimdanOnce_AyriBaglantidaTekOkumaIslemi()
    {
        var s = await SeedAsync();
        var reads = new List<(DbTransaction Transaction, DbConnection Connection)>();
        _gate.Observe = command =>
        {
            if (!command.CommandText.Contains("FROM [Products]", StringComparison.Ordinal)
                && !command.CommandText.Contains("FROM [StockMovements]", StringComparison.Ordinal)
                && !command.CommandText.Contains("FROM [Orders]", StringComparison.Ordinal)) return;
            command.Transaction.Should().NotBeNull();
            command.Transaction!.IsolationLevel.Should().Be(IsolationLevel.Serializable);
            reads.Add((command.Transaction, command.Connection!));
        };
        var version = await VersionAsync(s);
        reads.Should().HaveCount(4).And.OnlyContain(r => r.Transaction == reads[0].Transaction);

        reads.Clear();
        var isCount = _gate.Hold;
        _gate.Hold = db =>
        {
            if (!isCount(db)) return false;
            reads.Should().HaveCount(4).And.OnlyContain(r => r.Transaction == reads[0].Transaction);
            reads[0].Connection.State.Should().Be(ConnectionState.Closed);
            reads[0].Connection.Should().NotBeSameAs(db.Database.GetDbConnection());
            // Kaydın ardından yalnız yanıt için yapılan bakiye okuması görüntünün dışında.
            _gate.Observe = null;
            return false;
        };
        (await CountAsync(s.Client, s.ProductId, s.VariantId, 2, version)).StatusCode.Should().Be(HttpStatusCode.Created);
        _gate.Observe.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SayimAcikkenSatis_FarkYazmaz(bool full)
    {
        var s = await SeedAsync();
        (await EntryAsync(s.Client, s.ProductId, s.VariantId, 10)).EnsureSuccessStatusCode();
        var version = await VersionAsync(s);
        (await BalanceAsync(s.LicenseId, s.ProductId, s.VariantId)).Should().Be(10);
        // Satış, görüntünün ilk sipariş okumasından önce ayrı istekte tamamlanır.
        _gate.BeforeSales = async () =>
        {
            var sale = await SaleAsync(s with { Client = NewClient(s.Jwt) }, general: full);
            sale.EnsureSuccessStatusCode();
        };
        var response = await (full
            ? FullAsync(s, version, (s.VariantId, 10))
            : CountAsync(s.Client, s.ProductId, s.VariantId, 10, version));
        Assert.Null(_gate.BeforeSales);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("stock-count-stale");
        (await BalanceAsync(s.LicenseId, s.ProductId, s.VariantId)).Should().Be(full ? 10 : 9);
        (await BalanceAsync(s.LicenseId, s.ProductId, null)).Should().Be(full ? -1 : 0);
        await AssertNoCountsAsync(s);
    }

    [Theory]
    [InlineData("count-context")]
    [InlineData("counts")]
    [InlineData("full-counts")]
    public async Task SiparisYazildi_HareketBekliyor_SayimSatislaKilitlenmez(string endpoint)
    {
        var s = await SeedAsync();
        (await EntryAsync(s.Client, s.ProductId, s.VariantId, 10)).EnsureSuccessStatusCode();
        var version = await VersionAsync(s);

        // MaxBatchSize(1) ile ayrı komutlar. Sipariş INSERT'i tamamlanınca aynı işlemin
        // hareket INSERT'ini beklet. Okuyucu siparişlere geldiğinde satışı serbest bırak.
        _gate.HoldSaleInsert = true;
        using var writer = NewClient(s.Jwt);
        var sale = SaleAsync(s with { Client = writer });
        using var response = await WhileFirstCountHeldAsync(sale, () =>
        {
            _gate.BeforeSales = () =>
            {
                _gate.Release();
                return Task.CompletedTask;
            };
            return endpoint switch
            {
                "count-context" => s.Client.GetAsync($"/api/panel/stock/count-context?productId={s.ProductId}"),
                "counts" => CountAsync(s.Client, s.ProductId, s.VariantId, 10, version),
                _ => FullAsync(s, version, (s.VariantId, 10))
            };
        });
        (await sale).StatusCode.Should().Be(HttpStatusCode.OK);
        Assert.Null(_gate.BeforeSales);
        if (endpoint == "count-context")
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var image = await response.Content.ReadFromJsonAsync<JsonElement>();
            image.GetProperty("version").GetString().Should().NotBe(version);
            image.GetProperty("unknownShipmentCount").GetInt32().Should().Be(1);
            image.GetProperty("rows")[1].GetProperty("quantity").GetInt32().Should().Be(9);
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadAsStringAsync()).Should().Contain("stock-count-stale");
        }
        (await BalanceAsync(s.LicenseId, s.ProductId, s.VariantId)).Should().Be(9);
        await AssertNoCountsAsync(s);
    }

    [Fact]
    public async Task IkiBaglantiliHavuz_IkinciSayim_DisIslemAcmadanCakismaDoner()
    {
        _factory.MaxPoolSize = 2;
        var s = await SeedAsync();
        var other = s with { ProductId = await AddProductAsync(s.LicenseId) };
        var version = await VersionAsync(s);
        var otherVersion = await VersionAsync(other);

        // İlk dış işlem bir bağlantıyı tutuyor. Kalan bağlantı görüntüye ayrılmalı.
        _gate.HoldOuterTransaction = true;
        var first = FullAsync(s, version, (s.VariantId, 3));
        using var second = await WhileFirstCountHeldAsync(first, async () =>
        {
            var started = _gate.Transactions;
            var response = await CountAsync(s.Client, other.ProductId, null, 4, otherVersion);
            _gate.Transactions.Should().Be(started);
            return response;
        });
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await second.Content.ReadAsStringAsync()).Should().Contain("stock-count-conflict");
        (await first).StatusCode.Should().Be(HttpStatusCode.Created);
        (await CountAsync(s.Client, other.ProductId, null, 4, otherVersion))
            .StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("ekle")]
    [InlineData("toplu")]
    [InlineData("değer")]
    [InlineData("pasif")]
    [InlineData("sil")]
    public async Task YapisalYaris_SonKontroldenKayda(string operation)
    {
        var s = await SeedAsync();
        var client = NewClient(s.Jwt);
        var path = $"/api/panel/products/{s.ProductId}/variants";
        var item = new { axis1Value = "XL", isActive = true };
        Task<HttpResponseMessage> ChangeAsync() => operation switch
        {
            "ekle" => client.PostAsJsonAsync(path, item),
            "toplu" => client.PostAsJsonAsync($"{path}/bulk", new { items = new[] { item } }),
            "değer" => client.PutAsJsonAsync($"{path}/{s.VariantId}", item),
            "pasif" => client.PutAsJsonAsync($"{path}/{s.VariantId}", new { axis1Value = "M", isActive = false }),
            "sil" => client.DeleteAsync($"{path}/{s.VariantId}"),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        // Silinecek beden hareketsiz kalsın. Tam sayım yalnız genel bakiyeyi kapatır.
        (await EntryAsync(s.Client, s.ProductId, null, 3)).EnsureSuccessStatusCode();
        var version = await VersionAsync(s);
        var first = FullAsync(s, version, (s.VariantId, 0));
        var blocked = await WhileFirstCountHeldAsync(first, ChangeAsync);
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await first).StatusCode.Should().Be(HttpStatusCode.Created);
        (await BalanceAsync(s.LicenseId, s.ProductId, null)).Should().Be(0);

        // Katalog önce kaydedilirse aynı kimlikteki değer ve aktiflik de sürümü değiştirmeli.
        version = await VersionAsync(s);
        (await ChangeAsync()).EnsureSuccessStatusCode();
        var stale = await FullAsync(s, version, (s.VariantId, 5));
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync()).Should().Contain("stock-count-stale");
        _gate.Saves.Should().Be(1);
        (await BalanceAsync(s.LicenseId, s.ProductId, s.VariantId)).Should().Be(0);
    }

    [Fact]
    public async Task Giris_PasiflestirmeSirasindaVeSonrasinda_HareketYazmaz()
    {
        var s = await SeedAsync();
        _gate.Hold = db => db.ChangeTracker.Entries<ProductVariant>()
            .Any(e => e.State == EntityState.Modified && !e.Entity.IsActive);
        var update = NewClient(s.Jwt).PutAsJsonAsync(
            $"/api/panel/products/{s.ProductId}/variants/{s.VariantId}", new { axis1Value = "M", isActive = false });
        Task<HttpResponseMessage> EnterAsync() => EntryAsync(s.Client, s.ProductId, s.VariantId, 12);

        var busy = await WhileFirstCountHeldAsync(update, EnterAsync);
        (await update).StatusCode.Should().Be(HttpStatusCode.OK);
        busy.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await busy.Content.ReadAsStringAsync()).Should().Contain("product-structure-conflict");

        var inactive = await EnterAsync();
        inactive.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await inactive.Content.ReadAsStringAsync()).Should().Contain("variant-inactive");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.StockMovements.CountAsync(m => m.LicenseId == s.LicenseId)).Should().Be(0);
    }

    [Theory]
    [InlineData("genel", true)]
    [InlineData("otomatik", true)]
    [InlineData("satış", true)]
    [InlineData("genel", false)]
    [InlineData("otomatik", false)]
    [InlineData("satış", false)]
    public async Task IlkHareket_EksenDegisimi_TekKazanan(string source, bool catalogFirst)
    {
        var s = await SeedAsync(axisless: true);
        var client = NewClient(s.Jwt);
        Task<HttpResponseMessage> AxisAsync() => client.PutAsJsonAsync($"/api/panel/products/{s.ProductId}",
            new { name = "Yarış ürünü", defaultPrice = 100m, axis1Name = "Beden", axis1Role = AxisRole.Viewer });
        Task<HttpResponseMessage> MoveAsync() => source == "satış"
            ? SaleAsync(s, general: true)
            : EntryAsync(s.Client, s.ProductId, source == "genel" ? null : s.VariantId, 20);

        _gate.Hold = db => catalogFirst
            ? db.ChangeTracker.Entries<Product>().Any(e => e.State == EntityState.Modified)
            : db.ChangeTracker.Entries<StockMovement>().Any(e => e.State == EntityState.Added);
        var first = catalogFirst ? AxisAsync() : MoveAsync();
        var second = await WhileFirstCountHeldAsync(first, () => catalogFirst ? MoveAsync() : AxisAsync());
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
        if (catalogFirst && source == "satış")
            (await second.Content.ReadAsStringAsync()).Should().Contain("sync-conflict");
        (await first).EnsureSuccessStatusCode();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var orders = await db.Orders.CountAsync(o => o.LicenseId == s.LicenseId);
        orders.Should().Be(!catalogFirst && source == "satış" ? 1 : 0);
        var moves = await db.StockMovements.Where(m => m.LicenseId == s.LicenseId).ToListAsync();
        var product = await db.Products.Include(p => p.Variants).SingleAsync(p => p.Id == s.ProductId);
        if (catalogFirst)
        {
            moves.Should().BeEmpty();
            product.Axis1Name.Should().Be("Beden");
            product.Variants.Should().BeEmpty();
            return;
        }

        var retry = await AxisAsync();
        retry.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await retry.Content.ReadAsStringAsync()).Should().Contain("axis-in-use-stock");
        moves.Should().ContainSingle(m => m.ProductId == s.ProductId && m.ProductVariantId == null
            && m.Quantity == (source == "satış" ? -1 : 20));
        product.Axis1Name.Should().BeNull();
        product.Variants.Should().ContainSingle(v => v.Id == s.VariantId);
    }

    [Fact]
    public async Task TamVeTekilSayim_CakismaYarimYazmaz()
    {
        var s = await SeedAsync();
        var second = await AddVariantAsync(s);
        var version = await VersionAsync(s);
        var first = CountAsync(s.Client, s.ProductId, s.VariantId, 5, version);
        var conflict = await WhileFirstCountHeldAsync(first, () =>
            FullAsync(s with { Client = NewClient(s.Jwt) }, version, (second, 6), (s.VariantId, 4)));
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await conflict.Content.ReadAsStringAsync()).Should().Contain("stock-count-conflict");
        (await first).StatusCode.Should().Be(HttpStatusCode.Created);
        (await BalanceAsync(s.LicenseId, s.ProductId, second)).Should().Be(0);
        (await BalanceAsync(s.LicenseId, s.ProductId, s.VariantId)).Should().Be(5);
        _gate.Saves.Should().Be(1);
    }

    [Fact]
    public async Task IlkSqlYazimindanSonraHata_TumuGeriAlinir()
    {
        var s = await SeedAsync();
        var second = await AddVariantAsync(s);
        (await EntryAsync(s.Client, s.ProductId, s.VariantId, 10)).EnsureSuccessStatusCode();
        (await EntryAsync(s.Client, s.ProductId, second, 5)).EnsureSuccessStatusCode();
        for (var i = 0; i < 3; i++)
            (await SaleAsync(s, general: true)).EnsureSuccessStatusCode();
        var version = await VersionAsync(s);
        _gate.Release();
        _gate.FailSecondInsert = true;
        await Assert.ThrowsAsync<DbUpdateException>(() => FullAsync(s, version, (s.VariantId, 8), (second, 4)));
        _gate.CompletedInserts.Should().Be(1);
        _gate.FailedInsert.Should().BeTrue();
        await AssertNoCountsAsync(s);
        (await BalanceAsync(s.LicenseId, s.ProductId, s.VariantId)).Should().Be(10);
        (await BalanceAsync(s.LicenseId, s.ProductId, second)).Should().Be(5);
        (await BalanceAsync(s.LicenseId, s.ProductId, null)).Should().Be(-3);
    }

    [Fact]
    public async Task SonVaryantSilindi_GeneliSay()
    {
        var s = await SeedAsync();
        (await EntryAsync(s.Client, s.ProductId, null, 6)).EnsureSuccessStatusCode();
        var version = await VersionAsync(s);
        (await s.Client.DeleteAsync($"/api/panel/products/{s.ProductId}/variants/{s.VariantId}"))
            .EnsureSuccessStatusCode();
        var stale = await FullAsync(s, version, (s.VariantId, 2));
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync()).Should().Contain("stock-count-stale");
        await AssertNoCountsAsync(s);
        version = await VersionAsync(s);
        (await FullAsync(s, version)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _gate.Release();
        var single = await CountAsync(s.Client, s.ProductId, null, 4, version);
        single.StatusCode.Should().Be(HttpStatusCode.Created);
        (await BalanceAsync(s.LicenseId, s.ProductId, null)).Should().Be(4);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.StockMovements.SingleAsync(m => m.LicenseId == s.LicenseId
            && m.Reason == StockMovementReason.CountAdjustment)).Quantity.Should().Be(-2);
    }

    private async Task AssertNoCountsAsync(Seed s)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.StockMovements.AnyAsync(m => m.LicenseId == s.LicenseId
            && m.Reason == StockMovementReason.CountAdjustment)).Should().BeFalse();
    }

    private async Task<Guid> AddVariantAsync(Seed s)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var large = new ProductVariant
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ProductId = s.ProductId,
            Barcode = $"ikinci-{Guid.NewGuid():N}",
            Axis1Value = "L", IsActive = true, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.ProductVariants.Add(large);
        await db.SaveChangesAsync();
        return large.Id;
    }

    private async Task<string> VersionAsync(Seed s)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        var image = await s.Client.GetFromJsonAsync<JsonElement>($"/api/panel/stock/count-context?productId={s.ProductId}");
        return image.GetProperty("version").GetString()!;
    }

    private static Task<HttpResponseMessage> FullAsync(Seed s, string version,
        params (Guid Id, int Quantity)[] items)
        => s.Client.PostAsJsonAsync("/api/panel/stock/full-counts", new
        {
            productId = s.ProductId, expectedVersion = version,
            lines = items.Select(i => new { productVariantId = i.Id, countedQuantity = i.Quantity })
        });

    private sealed record Seed(
        HttpClient Client, string Jwt, Guid LicenseId, Guid ProductId, Guid VariantId);

    private async Task<Seed> SeedAsync(bool axisless = false)
    {
        var (client, customerId, jwt) =
            await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            // LicenseKey HasMaxLength(40) — gerçek SQL'de tam Guid taşar (bkz. CustomerPurgeRelationalTests deseni).
            LicenseKey = "stock-race-" + Guid.NewGuid().ToString("N")[..12],
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = now,
            ExpiresAt = now.AddDays(30),
        };
        var product = NewProduct(license.Id, "race-main", now);
        if (!axisless)
        {
            product.Axis1Name = "Beden";
            product.Axis1Role = AxisRole.Viewer;
        }
        var variant = new ProductVariant
        {
            Id = Guid.NewGuid(),
            LicenseId = license.Id,
            ProductId = product.Id,
            Barcode = $"ilk-{Guid.NewGuid():N}",
            Axis1Value = axisless ? null : "M",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.AddRange(license, product, variant);
        await db.SaveChangesAsync();
        return new Seed(client, jwt, license.Id, product.Id, variant.Id);
    }

    private async Task<(HttpResponseMessage First, HttpResponseMessage Second)> RaceCountsAsync(
        Seed seed, int firstQuantity, int secondQuantity)
    {
        var version = await VersionAsync(seed);
        var firstTask = CountAsync(
            seed.Client, seed.ProductId, seed.VariantId, firstQuantity, version);
        var second = await WhileFirstCountHeldAsync(
            firstTask,
            () => CountAsync(
                    NewClient(seed.Jwt), seed.ProductId, seed.VariantId, secondQuantity, version)
                );

        return (await firstTask, second);
    }

    private async Task<T> WhileFirstCountHeldAsync<T>(
        Task<HttpResponseMessage> firstCount,
        Func<Task<T>> concurrentAction)
    {
        Task<T>? concurrentTask = null;
        try
        {
            await _gate.Arrived.WaitAsync(TimeSpan.FromSeconds(30));
            concurrentTask = concurrentAction();
            return await concurrentTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch
        {
            _gate.Release();
            await ObserveAsync(firstCount);
            if (concurrentTask is not null)
                await ObserveAsync(concurrentTask);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch
        {
            // Asıl timeout/hata korunur; amaç arka plan görevini gözlemlemektir.
        }
    }

    private HttpClient NewClient(string jwt)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    private async Task<Guid> AddProductAsync(Guid licenseId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var product = NewProduct(
            // Products.Code HasMaxLength(CatalogLimits.ProductCode) — tam Guid gerçek SQL'de taşar.
            licenseId, "race-" + Guid.NewGuid().ToString("N")[..12], DateTimeOffset.UtcNow);
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product.Id;
    }

    private static Product NewProduct(Guid licenseId, string code, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        LicenseId = licenseId,
        Code = code,
        Name = "Yarış ürünü",
        DefaultPrice = 100m,
        CreatedAt = now,
        UpdatedAt = now,
    };

    private static Task<HttpResponseMessage> EntryAsync(
        HttpClient client, Guid productId, Guid? variantId, int quantity)
        => client.PostAsJsonAsync("/api/panel/stock/entries", new
        {
            productId,
            productVariantId = variantId,
            quantity,
        });

    private static Task<HttpResponseMessage> CountAsync(
        HttpClient client, Guid productId, Guid? variantId, int countedQuantity, string? expectedVersion = null)
        => client.PostAsJsonAsync("/api/panel/stock/counts", new
        {
            productId,
            productVariantId = variantId,
            countedQuantity,
            expectedVersion,
        });

    private static Task<HttpResponseMessage> SaleAsync(Seed seed, bool general = false)
        => seed.Client.PostAsJsonAsync(
            $"/api/v1/licenses/{seed.LicenseId}/orders/sync",
            new
            {
                catalogAware = true,
                orders = new[]
                {
                    new
                    {
                        id = Guid.NewGuid(),
                        customerId = Guid.NewGuid().ToString("N"),
                        platform = "youtube",
                        username = Guid.NewGuid().ToString("N"),
                        messageText = "race-main M",
                        code = "race-main",
                        price = 100m,
                        addedAt = DateTimeOffset.UtcNow,
                        isShippingFee = false,
                        isBackupPromoted = false,
                        isTentativeBackup = false,
                        productId = seed.ProductId,
                        productVariantId = general ? null : (Guid?)seed.VariantId,
                    }
                }
            });

    private async Task<int> BalanceAsync(Guid licenseId, Guid productId, Guid? variantId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.StockMovements
            .Where(m => m.LicenseId == licenseId
                && m.ProductId == productId
                && m.ProductVariantId == variantId)
            .SumAsync(m => m.Quantity);
    }

    private sealed class FirstCountSaveGate : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource<bool> _arrived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _seen;
        private int _transactions;

        public Func<LicenseDbContext, bool> Hold = db => db.ChangeTracker.Entries<StockMovement>()
            .Any(e => e.State == EntityState.Added && e.Entity.Reason == StockMovementReason.CountAdjustment);
        public Func<Task>? BeforeSales;
        public Func<Task>? BeforeProduct;
        public Action<DbCommand>? Observe;
        public bool HoldOuterTransaction;
        public bool HoldSaleInsert;
        public bool FailSecondInsert;
        public int CompletedInserts;
        public bool FailedInsert;

        public int Saves => Volatile.Read(ref _seen);
        public int Transactions => Volatile.Read(ref _transactions);
        public Task Arrived => _arrived.Task;
        public void Release() => _release.TrySetResult(true);

        public override async ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection, TransactionEndEventData eventData,
            DbTransaction result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _transactions);
            if (HoldOuterTransaction && result.IsolationLevel == IsolationLevel.ReadCommitted)
                await HoldFirstAsync(cancellationToken);
            return result;
        }

        public async Task HoldFirstAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _seen) != 1) return;
            _arrived.TrySetResult(true);
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
    }

    private sealed class FirstCountSaveInterceptor : SaveChangesInterceptor
    {
        private readonly FirstCountSaveGate _gate;
        public FirstCountSaveInterceptor(FirstCountSaveGate gate) => _gate = gate;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is LicenseDbContext db && _gate.Hold(db))
            {
                db.Database.IsSqlServer().Should().BeTrue();
                db.Database.CurrentTransaction.Should().NotBeNull();
                await _gate.HoldFirstAsync(cancellationToken);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class CountCommandInterceptor(FirstCountSaveGate gate) : DbCommandInterceptor
    {
        private DbTransaction? _orderInsert;
        private static bool IsInsert(DbCommand command) =>
            command.CommandText.Contains("INSERT INTO [StockMovements]", StringComparison.Ordinal);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            gate.Observe?.Invoke(command);
            if (command.CommandText.Contains("FROM [Products]", StringComparison.Ordinal)
                && Interlocked.Exchange(ref gate.BeforeProduct, null) is { } read)
            {
                command.Transaction.Should().NotBeNull();
                await read();
            }
            if (command.CommandText.Contains("FROM [Orders]", StringComparison.Ordinal)
                && command.Transaction?.IsolationLevel == IsolationLevel.Serializable
                && Interlocked.Exchange(ref gate.BeforeSales, null) is { } sale)
                await sale();
            if (gate.HoldSaleInsert && IsInsert(command))
            {
                _orderInsert.Should().NotBeNull("sipariş hareketten önce yazılmalı");
                command.Transaction.Should().BeSameAs(_orderInsert);
                await gate.HoldFirstAsync(cancellationToken);
            }
            if (gate.FailSecondInsert && IsInsert(command) && gate.CompletedInserts == 1)
            {
                gate.FailedInsert = true;
                throw new DbUpdateException("İkinci hareket yazımı kesildi.");
            }
            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (gate.HoldSaleInsert && command.CommandText.Contains("INSERT INTO [Orders]", StringComparison.Ordinal))
                _orderInsert = command.Transaction;
            if (gate.FailSecondInsert && IsInsert(command)) gate.CompletedInserts++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CountRelationalFactory : RelationalApiFactory
    {
        private readonly FirstCountSaveGate _gate;
        private readonly string _connectionString;
        public int? MaxPoolSize { get; set; }

        public CountRelationalFactory(string connectionString, FirstCountSaveGate gate)
            : base(connectionString) => (_connectionString, _gate) = (connectionString, gate);

        protected override void ConfigureDatabase(DbContextOptionsBuilder opt)
        {
            if (MaxPoolSize is { } size)
                opt.UseSqlServer(new SqlConnectionStringBuilder(_connectionString) { MaxPoolSize = size }.ConnectionString);
            else
                base.ConfigureDatabase(opt);
        }

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt)
            => opt.UseSqlServer(sql => sql.MaxBatchSize(1))
                .AddInterceptors(_gate, new FirstCountSaveInterceptor(_gate), new CountCommandInterceptor(_gate));
    }
}
