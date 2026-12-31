using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

public class PanelStockControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public PanelStockControllerTests(ApiFactory factory) => _factory = factory;

    private sealed record Seed(HttpClient Client, Guid LicenseId, Guid ProductId, Guid VariantId);

    private async Task<Seed> SeedAsync(bool axisless = false, ApiFactory? factory = null)
    {
        factory ??= _factory;
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = "LDK-PSTK-" + Guid.NewGuid().ToString("N"),
            SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        };
        db.Licenses.Add(license);

        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = license.Id,
            Code = "A1", Name = "Tişört", DefaultPrice = 100m,
            Axis1Name = axisless ? null : "Beden",
            Axis1Role = axisless ? null : AxisRole.Viewer,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.Products.Add(product);

        var variant = new ProductVariant
        {
            Id = Guid.NewGuid(), LicenseId = license.Id, ProductId = product.Id,
            Barcode = $"ilk-{Guid.NewGuid():N}",
            Axis1Value = axisless ? null : "M",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.ProductVariants.Add(variant);

        await db.SaveChangesAsync();
        return new Seed(client, license.Id, product.Id, variant.Id);
    }

    private static async Task<string> VersionAsync(Seed seed) =>
        (await seed.Client.GetFromJsonAsync<JsonElement>($"/api/panel/stock/count-context?productId={seed.ProductId}"))
            .GetProperty("version").GetString()!;

    [Fact]
    public async Task SayimGoruntusu_SatisVeKargoyuBakiyedenOnceOkur()
    {
        await using var factory = new StockReadProbeFactory();
        var s = await SeedAsync(factory: factory);
        await VersionAsync(s);
        // Kargo adetleri, kargo kararı bekleyen iptaller (iade planı G17), sonra hareketler.
        factory.CountReads.Should().Equal(typeof(Order), typeof(Shipment), typeof(Order), typeof(StockMovement));
    }

    [Fact]
    public async Task SayimGoruntusu_SatissizUrun_SifirlarVePasifVaryantDahil()
    {
        var s = await SeedAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var product = db.Products.Single(p => p.Id == s.ProductId);
        product.Axis2Name = "Renk";
        product.Axis2Role = AxisRole.Seller;
        var variant = db.ProductVariants.Single(v => v.Id == s.VariantId);
        variant.Axis2Value = "Yeşil";
        variant.IsActive = false;
        await db.SaveChangesAsync();

        var url = $"/api/panel/stock/count-context?productId={s.ProductId}";
        var response = await s.Client.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var image = await response.Content.ReadFromJsonAsync<JsonElement>();
        image.GetProperty("productId").GetGuid().Should().Be(s.ProductId);
        var version = image.GetProperty("version").GetString();
        version.Should().MatchRegex("^[0-9A-F]{64}$").And.Be(await VersionAsync(s));
        var axes = image.GetProperty("axes").EnumerateArray().ToArray();
        axes.Select(a => a.GetProperty("name").GetString()).Should().Equal("Beden", "Renk");
        axes.Select(a => a.GetProperty("role").GetInt32()).Should().Equal((int)AxisRole.Viewer, (int)AxisRole.Seller);
        image.GetProperty("unshippedCount").GetInt32().Should().Be(0);
        image.GetProperty("unknownShipmentCount").GetInt32().Should().Be(0);
        var rows = image.GetProperty("rows").EnumerateArray().ToArray();
        rows.Should().HaveCount(2);
        rows[0].GetProperty("productVariantId").ValueKind.Should().Be(JsonValueKind.Null);
        rows[0].GetProperty("axisValues").GetArrayLength().Should().Be(0);
        rows[1].GetProperty("productVariantId").GetGuid().Should().Be(s.VariantId);
        rows[1].GetProperty("axisValues").EnumerateArray().Select(v => v.GetString()).Should().Equal("M", "Yeşil");
        rows[1].GetProperty("isActive").GetBoolean().Should().BeFalse();
        foreach (var row in rows)
        {
            row.GetProperty("quantity").GetInt32().Should().Be(0);
            row.GetProperty("unshippedCount").GetInt32().Should().Be(0);
            row.GetProperty("unknownShipmentCount").GetInt32().Should().Be(0);
        }

        var other = await SeedAsync();
        (await other.Client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SayimGoruntusu_SatirlarBedenSirasinda_SurumKimlikSirasiyla()
    {
        var s = await SeedAsync();
        var productId = Guid.NewGuid();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
        var values = new Dictionary<Guid, string> { [ids[0]] = "XL", [ids[1]] = "S", [ids[2]] = "M" };
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.Products.Add(new Product { Id = productId, LicenseId = s.LicenseId, Code = "SK90001", Name = "Örnek Elbise",
                DefaultPrice = 100m, Axis1Name = "Beden", Axis1Role = AxisRole.Viewer, CreatedAt = now, UpdatedAt = now });
            foreach (var (id, value) in values)
                db.ProductVariants.Add(new ProductVariant { Id = id, LicenseId = s.LicenseId, ProductId = productId,
                    Axis1Value = value, Barcode = $"b-{id:N}", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        var image = await s.Client.GetFromJsonAsync<JsonElement>($"/api/panel/stock/count-context?productId={productId}");

        // Sürüm sıralamadan önceki formülle aynı (CountSnapshot.cs:85, 93-99): değişkenler kimlik sırasında.
        // Satır sırasından önce sınanır: kırmızı koşuda da çalışır ve bugünkü kodla geçer.
        var variants = ids.Select(id => new CountSnapshot.Variant(id, values[id], null, true, 0, default)).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            licenseId = s.LicenseId, productId, Name = "Örnek Elbise", IsArchived = false,
            Axis1Name = (string?)"Beden", Axis1Role = (AxisRole?)AxisRole.Viewer, Axis2Name = (string?)null, Axis2Role = (AxisRole?)null,
            general = 0, generalSales = default(CountSnapshot.SalesCounts), variants, movementCount = 0L,
        });
        image.GetProperty("version").GetString().Should().Be(Convert.ToHexString(SHA256.HashData(bytes)));

        var rows = image.GetProperty("rows").EnumerateArray().ToArray();
        rows[0].GetProperty("productVariantId").ValueKind.Should().Be(JsonValueKind.Null);
        rows.Skip(1).Select(r => r.GetProperty("axisValues")[0].GetString()).Should().Equal("S", "M", "XL");
    }

    [Fact]
    public async Task BekleyenToplamiAyni_KargoBagiSatirDegistirirse_SayimBayat()
    {
        var s = await SeedAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var shipped = new Shipment
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, CustomerId = Guid.NewGuid().ToString("N"),
            Status = ShipmentStatus.Shipped, ShippedAt = DateTimeOffset.UtcNow
        };
        Order Sale(Guid? variantId, Guid? shipmentId) => new()
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ProductId = s.ProductId, ProductVariantId = variantId,
            OriginReplicaId = Guid.NewGuid(), ShipmentId = shipmentId, CustomerId = shipped.CustomerId
        };
        var general = Sale(null, shipped.Id);
        var medium = Sale(s.VariantId, null);
        db.AddRange(shipped, general, medium);
        await db.SaveChangesAsync();
        var version = await VersionAsync(s);
        (general.ShipmentId, medium.ShipmentId) = (medium.ShipmentId, general.ShipmentId);
        await db.SaveChangesAsync();

        var stale = await FullAsync(s, version, (s.VariantId, 2));
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync()).Should().Contain("stock-count-stale");
        db.StockMovements.Where(m => m.ProductId == s.ProductId).Should().BeEmpty();
    }

    private static Task<HttpResponseMessage> FullAsync(Seed s, string? version,
        params (Guid? Variant, int Quantity)[] lines)
        => s.Client.PostAsJsonAsync("/api/panel/stock/full-counts", new
        {
            productId = s.ProductId,
            lines = lines.Select(l => new { productVariantId = l.Variant, countedQuantity = l.Quantity }),
            expectedVersion = version,
            note = "Raf sayımı"
        });

    [Theory]
    [InlineData(-3)]
    [InlineData(2)]
    public async Task TamSayim_VaryantlarVeGenel_TekIslem(int general)
    {
        var s = await SeedAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var large = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.ProductVariants.Add(new ProductVariant
        {
            Id = large, LicenseId = s.LicenseId, ProductId = s.ProductId, Axis1Value = "L",
            Barcode = $"ikinci-{Guid.NewGuid():N}",
            IsActive = false, CreatedAt = now, UpdatedAt = now
        });
        StockMovement Initial(Guid? variant, int quantity) => new()
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ProductId = s.ProductId,
            ProductVariantId = variant, Quantity = quantity, Reason = StockMovementReason.CountAdjustment,
            OccurredAt = now, CreatedAt = now
        };
        db.StockMovements.AddRange(Initial(s.VariantId, 10), Initial(large, 5), Initial(null, general));
        await db.SaveChangesAsync();
        // InMemory, SQL Server'ın lisans başına benzersiz barkod indeksini uygulamıyor.
        var barcodes = db.ProductVariants.Where(v => v.LicenseId == s.LicenseId).Select(v => v.Barcode).ToList();
        barcodes.Should().HaveCount(2).And.OnlyHaveUniqueItems().And.OnlyContain(b => b.Length > 0);
        var version = await VersionAsync(s);
        Task<HttpResponseMessage> SubmitAsync(string v) => FullAsync(s, v, (large, 4), (s.VariantId, 8));

        // Pasif L'yi atlamak veya onun yerine M'yi iki kez göndermek de geçersiz.
        (await FullAsync(s, version, (s.VariantId, 8))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await FullAsync(s, version, (s.VariantId, 8), (s.VariantId, 4)))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var response = await SubmitAsync(version);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var expected = new[]
        {
            new StockBalance(s.ProductId, null, 0), new StockBalance(s.ProductId, s.VariantId, 8),
            new StockBalance(s.ProductId, large, 4)
        };
        (await response.Content.ReadFromJsonAsync<StockBalance[]>()).Should().BeEquivalentTo(expected);
        var movements = db.StockMovements.Where(m => m.LicenseId == s.LicenseId);
        var changes = movements.Where(m => m.Note == "Raf sayımı").ToList();
        changes.Select(m => (m.ProductVariantId, m.Quantity)).Should().BeEquivalentTo(
            new (Guid?, int)[] { (s.VariantId, -2), (large, -1), (null, -general) });
        changes.Should().OnlyContain(m => m.Reason == StockMovementReason.CountAdjustment
            && m.CreatedAt == changes[0].CreatedAt && m.OccurredAt == m.CreatedAt
            && m.CreatedByOperatorId == changes[0].CreatedByOperatorId);
        var after = await new StockBalanceService(db).GetAsync(s.LicenseId, [s.ProductId], default);
        after.Should().BeEquivalentTo(expected);
        after.Sum(b => b.Quantity).Should().Be(12);
        var retry = await SubmitAsync(version);
        retry.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await retry.Content.ReadAsStringAsync()).Should().Contain("stock-count-stale");
        movements.Count().Should().Be(6);
        (await SubmitAsync(await VersionAsync(s))).StatusCode.Should().Be(HttpStatusCode.OK);
        movements.Count().Should().Be(6);
    }

    [Fact]
    public async Task TekilSayim_GenelEksiyiDegistirmez()
    {
        var s = await SeedAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.StockMovements.Add(new StockMovement
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ProductId = s.ProductId,
            Quantity = -3, Reason = StockMovementReason.CountAdjustment,
            CreatedAt = DateTimeOffset.UtcNow, OccurredAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var resp = await s.Client.PostAsJsonAsync("/api/panel/stock/counts", new
        {
            productId = s.ProductId, productVariantId = s.VariantId, countedQuantity = 8,
            expectedVersion = await VersionAsync(s)
        });
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        (await BalanceOfAsync(s.Client, s.ProductId, null)).Should().Be(-3);
        (await BalanceOfAsync(s.Client, s.ProductId, s.VariantId)).Should().Be(8);
    }

    [Fact]
    public async Task Surumsuz_YalnizEtkisizTekilSayimKabulEdilir()
    {
        var s = await SeedAsync();
        Task<HttpResponseMessage> SingleAsync(int countedQuantity) =>
            s.Client.PostAsJsonAsync("/api/panel/stock/counts",
                new { productId = s.ProductId, productVariantId = s.VariantId, countedQuantity });
        (await SingleAsync(0)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SingleAsync(1)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await FullAsync(s, null, (s.VariantId, 0))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await BalanceOfAsync(s.Client, s.ProductId, s.VariantId)).Should().Be(0);
    }

    [Fact]
    public async Task SayimAcikkenBakiyeDegisirse_TekilSayimFarkYazmaz()
    {
        var s = await SeedAsync();
        var version = await VersionAsync(s);
        (await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = s.VariantId, quantity = 9 }))
            .EnsureSuccessStatusCode();
        var resp = await s.Client.PostAsJsonAsync("/api/panel/stock/counts", new
        {
            productId = s.ProductId, productVariantId = s.VariantId, countedQuantity = 10, expectedVersion = version
        });
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await resp.Content.ReadAsStringAsync()).Should().Contain("stock-count-stale");
        (await BalanceOfAsync(s.Client, s.ProductId, s.VariantId)).Should().Be(9);
    }

    [Fact]
    public async Task SayimAcikkenBedenDegisirse_SilinenHedeftenOnceSurumDogrulanir()
    {
        var s = await SeedAsync();
        var variant = $"/api/panel/products/{s.ProductId}/variants/{s.VariantId}";
        var version = await VersionAsync(s);
        foreach (var item in new[] { new { axis1Value = "XL", isActive = true },
                                      new { axis1Value = "XL", isActive = false } })
        {
            (await s.Client.PutAsJsonAsync(variant, item)).EnsureSuccessStatusCode();
            var stale = await FullAsync(s, version, (s.VariantId, 1));
            stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await stale.Content.ReadAsStringAsync()).Should().Contain("stock-count-stale");
            version = await VersionAsync(s);
        }
        (await s.Client.DeleteAsync(variant)).EnsureSuccessStatusCode();
        var removed = await FullAsync(s, version, (s.VariantId, 1));
        removed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await removed.Content.ReadAsStringAsync()).Should().Contain("stock-count-stale");
        var fresh = await VersionAsync(s);
        (await FullAsync(s, fresh)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await FullAsync(s, fresh, (s.VariantId, 1))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await s.Client.GetFromJsonAsync<StockMovement[]>($"/api/panel/stock/movements?productId={s.ProductId}"))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task TamSayim_GecersizSatirlarVeYabanciVaryant_Yazilmaz()
    {
        var s = await SeedAsync();
        var other = await SeedAsync(axisless: true);
        var version = await VersionAsync(s);
        var id = s.VariantId;
        foreach (var response in new[]
        {
            await FullAsync(s, version),
            await FullAsync(s, version, (id, 2), (id, 2)),
            await FullAsync(s, version, (null, 0)),
            await FullAsync(s, version, (id, -1)),
            await FullAsync(s, version, (id, 1_000_001)),
            await FullAsync(other, await VersionAsync(other), (other.VariantId, 2))
        })
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await FullAsync(s, version, (other.VariantId, 1))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var foreign = await s.Client.PostAsJsonAsync("/api/panel/stock/counts", new
        {
            productId = s.ProductId, productVariantId = other.VariantId, countedQuantity = 1, expectedVersion = version
        });
        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await BalanceOfAsync(s.Client, s.ProductId, id)).Should().Be(0);
    }

    private static async Task<string?> DetailAsync(HttpResponseMessage resp)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("detail", out var d) ? d.GetString() : null;
    }

    /// <summary>Durum, <c>title</c> ve <c>detail</c> birebir.</summary>
    private static async Task ExpectAsync(HttpResponseMessage resp, int status, string title, string detail)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var actualTitle = doc.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
        ((int)resp.StatusCode, actualTitle, await DetailAsync(resp)).Should().Be((status, title, detail));
    }

    private static async Task<int> BalanceOfAsync(HttpClient client, Guid productId, Guid? variantId)
    {
        var resp = await client.GetAsync($"/api/panel/stock/balances?productId={productId}");
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var rowVariant = row.GetProperty("productVariantId");
            var matches = variantId is null
                ? rowVariant.ValueKind == JsonValueKind.Null
                : rowVariant.ValueKind != JsonValueKind.Null
                  && rowVariant.GetGuid() == variantId.Value;
            if (matches) return row.GetProperty("quantity").GetInt32();
        }
        return 0;
    }

    [Fact]
    public async Task Eksensiz_SurumsuzOtomatikHedef_DefterOkunmadanReddedilir()
    {
        await using var factory = new StockReadProbeFactory();
        var s = await SeedAsync(axisless: true, factory: factory);
        var response = await s.Client.PostAsJsonAsync("/api/panel/stock/counts",
            new { productId = s.ProductId, productVariantId = s.VariantId, countedQuantity = 0 });
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("axisless-count-use-product");
        factory.LedgerRead.Should().BeFalse();
        (await BalanceOfAsync(s.Client, s.ProductId, null)).Should().Be(0);
        factory.LedgerRead.Should().BeTrue("bakiye sorgusu defteri okur");
    }

    [Fact]
    public async Task Eksensiz_EskiPanel_YediSonraSifir()
    {
        var s = await SeedAsync(axisless: true);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var oldEntryId = Guid.NewGuid();
        db.StockMovements.Add(new StockMovement
        {
            Id = oldEntryId, LicenseId = s.LicenseId, ProductId = s.ProductId,
            ProductVariantId = s.VariantId, Quantity = 10, Reason = StockMovementReason.Entry,
            OccurredAt = now, CreatedAt = now
        });
        for (var i = 0; i < 3; i++)
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = s.LicenseId, ProductId = s.ProductId,
                OrderId = Guid.NewGuid(), Quantity = -1, Reason = StockMovementReason.Sale,
                OccurredAt = now, CreatedAt = now
            });
        await db.SaveChangesAsync();

        // Web ve Android aynı gövdeyi gönderir. Eski panel eksik varyant satırını 0 gösterir.
        Task<HttpResponseMessage> CountAsync(Guid? productVariantId, int countedQuantity, string? expectedVersion = null)
            => s.Client.PostAsJsonAsync("/api/panel/stock/counts",
                new { productId = s.ProductId, productVariantId, countedQuantity, note = (string?)null, expectedVersion });
        var url = $"/api/panel/stock/balances?productId={s.ProductId}";
        var seven = new StockBalance(s.ProductId, null, 7);
        using (new AssertionScope())
        {
            (await s.Client.GetFromJsonAsync<StockBalance[]>(url)).Should().Equal(seven);
            var general = await CountAsync(null, 7);
            general.StatusCode.Should().Be(HttpStatusCode.OK);
            (await general.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(seven);
            var balances = await s.Client.GetFromJsonAsync<StockBalance[]>(url);
            balances!.Sum(b => b.Quantity).Should().Be(7);

            foreach (var value in new[] { 0, 7 })
            {
                var automatic = await CountAsync(s.VariantId, value);
                automatic.StatusCode.Should().Be(HttpStatusCode.Conflict);
                (await automatic.Content.ReadAsStringAsync()).Should().Contain("axisless-count-use-product");
                (await DetailAsync(automatic)).Should().Be(
                    "Bu ürün tek stokla sayılır. Paneli güncelle ve Ürün geneli satırını kullan.");
                (await s.Client.GetFromJsonAsync<StockBalance[]>(url)).Should().Equal(seven);
                db.StockMovements.Count(m => m.LicenseId == s.LicenseId).Should().Be(4);
            }
        }

        var adjustment = await CountAsync(null, 9, await VersionAsync(s));
        adjustment.StatusCode.Should().Be(HttpStatusCode.Created);
        (await adjustment.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(seven with { Quantity = 9 });

        var entry = await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = s.VariantId, quantity = 1, note = (string?)null });
        entry.StatusCode.Should().Be(HttpStatusCode.Created);
        var ten = seven with { Quantity = 10 };
        (await entry.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(ten);
        (await s.Client.GetFromJsonAsync<StockBalance[]>(url)).Should().Equal(ten);

        var movements = await s.Client.GetFromJsonAsync<StockMovement[]>(
            $"/api/panel/stock/movements?productId={s.ProductId}");
        movements.Should().HaveCount(6);
        movements.Should().ContainSingle(m => m.Id == oldEntryId
            && m.ProductVariantId == s.VariantId && m.Quantity == 10);
        movements.Should().ContainSingle(m => m.ProductVariantId == null
            && m.Quantity == 2 && m.Reason == StockMovementReason.CountAdjustment);
        movements.Should().ContainSingle(m => m.ProductVariantId == null
            && m.Quantity == 1 && m.Reason == StockMovementReason.Entry);
        var raw = await new StockBalanceService(db).GetAsync(s.LicenseId, [s.ProductId], default);
        raw.Should().BeEquivalentTo(new[]
        {
            new StockBalance(s.ProductId, s.VariantId, 10), new StockBalance(s.ProductId, null, 0)
        });
    }

    [Fact]
    public async Task Eksensiz_YabanciVaryant_GirisVeSayimdaBulunamaz()
    {
        var s = await SeedAsync(axisless: true);
        var other = await SeedAsync();
        var entry = await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = other.VariantId, quantity = 1 });
        var count = await s.Client.PostAsJsonAsync("/api/panel/stock/counts",
            new { productId = s.ProductId, productVariantId = other.VariantId, countedQuantity = 1 });

        entry.StatusCode.Should().Be(HttpStatusCode.NotFound);
        count.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await BalanceOfAsync(s.Client, s.ProductId, null)).Should().Be(0);
    }

    /// <summary>Bakiye satırı ve varsa açık değişim notu sayısı (iade planı G26); alan yanıtta yoksa null.</summary>
    private sealed record ReservedRow(Guid ProductId, Guid? ProductVariantId, int Quantity, int? ReservedCount);

    /// <summary>WPF'in stok çekme sayfası (<c>LicensesWpfStockPullController.BalancesSince</c>).</summary>
    private sealed record WpfPage(WpfRow[] Balances, DateTimeOffset CursorCreatedAt, Guid CursorId, bool HasMore);

    private sealed record WpfRow(Guid ProductId, Guid? ProductVariantId, int Quantity);

    /// <summary>
    /// İade planı G26: sahipte (<c>stock</c> ve <c>returns</c> açık) bakiye satırı varyantın açık değişim notu sayısını
    /// taşır. Not hareket değildir: miktar defterden gelir, sayı ondan düşülmez. Kapanmış not, başka varyant, başka
    /// lisans ve ürün geneli ayrı kalır; defteri olmayan hedef 0 miktarla görünür. Not kapatma iki kararda da yalnız
    /// sayıyı değiştirir: defter, iki kargo adedi, sayım sürümü, WPF bakiyesi ve imleci aynı kalır, kapatmadan önce
    /// alınmış sürümle yapılan sayım fark yazmaz. Giriş ve sayım yanıtları yeni alanı taşımaz. Eksensiz üründe ayrı not
    /// satırı yoktur.
    /// </summary>
    [Fact]
    public async Task AcikNotSayisi_VaryantLisansFiltre_SifirHareket()
    {
        var s = await SeedAsync();
        var theirs = await SeedAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var bare = new ProductVariant
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ProductId = s.ProductId,
            Barcode = $"bos-{Guid.NewGuid():N}", Axis1Value = "L", CreatedAt = now, UpdatedAt = now
        };
        db.ProductVariants.Add(bare);
        await db.SaveChangesAsync();

        // Defter: varyantta 5, ürün genelinde 3. Giriş yanıtı yeni alanı taşımaz.
        foreach (var (variantId, quantity) in new[] { ((Guid?)s.VariantId, 5), ((Guid?)null, 3) })
        {
            var entry = await s.Client.PostAsJsonAsync(Entries,
                new { productId = s.ProductId, productVariantId = variantId, quantity });
            entry.StatusCode.Should().Be(HttpStatusCode.Created);
            (await entry.Content.ReadAsStringAsync()).Should().NotContain("reservedCount");
        }

        // WPF çekmesi 60 sn kararlılık ufkunun gerisini okur: iki giriş ufkun gerisine alınır ki WPF bakiyesi görünsün.
        foreach (var movement in db.StockMovements.Where(m => m.LicenseId == s.LicenseId).ToList())
            movement.CreatedAt = now.AddMinutes(-5);
        await db.SaveChangesAsync();

        // Varyantta iki açık, bir gönderilmiş, bir iptal edilmiş not; defteri olmayan hedefte bir açık not. Başka
        // lisansta aynı ürün ve varyant kimliğine açılmış not bu lisansta sayılmaz.
        PendingExchange Note(Guid licenseId, Guid productId, Guid variantId,
            PendingExchangeStatus status = PendingExchangeStatus.Open) => new()
        {
            LicenseId = licenseId, Id = Guid.NewGuid(), BatchId = Guid.NewGuid(), SourceOrderId = Guid.NewGuid(),
            WpfCustomerId = Guid.NewGuid(), ProductId = productId, ProductVariantId = variantId, CreatedAt = now,
            Status = status, ClosedAt = status == PendingExchangeStatus.Open ? null : now
        };
        var open = new[] { Note(s.LicenseId, s.ProductId, s.VariantId), Note(s.LicenseId, s.ProductId, s.VariantId) };
        db.PendingExchanges.AddRange(open);
        db.PendingExchanges.AddRange(
            Note(s.LicenseId, s.ProductId, s.VariantId, PendingExchangeStatus.Dispatched),
            Note(s.LicenseId, s.ProductId, s.VariantId, PendingExchangeStatus.Cancelled),
            Note(s.LicenseId, s.ProductId, bare.Id),
            Note(theirs.LicenseId, s.ProductId, s.VariantId));
        await db.SaveChangesAsync();

        var url = $"/api/panel/stock/balances?productId={s.ProductId}";
        ReservedRow[] Expected(int reserved) =>
        [
            new(s.ProductId, null, 3, 0),
            new(s.ProductId, s.VariantId, 5, reserved),
            new(s.ProductId, bare.Id, 0, 1),
        ];
        (await s.Client.GetFromJsonAsync<ReservedRow[]>(url)).Should().BeEquivalentTo(Expected(2));
        (await s.Client.GetFromJsonAsync<ReservedRow[]>("/api/panel/stock/balances"))
            .Should().BeEquivalentTo(Expected(2), "ürün süzgeci yokken de yalnız bu lisansın notları sayılır");
        (await theirs.Client.GetFromJsonAsync<ReservedRow[]>(url))
            .Should().BeEmpty("not başka lisansın ürünü için satır üretmez");

        // İki karar da yalnız açık sayıyı değiştirir: defter, iki kargo adedi, sayım sürümü, WPF bakiyesi ve imleci aynı
        // kalır.
        var contextUrl = $"/api/panel/stock/count-context?productId={s.ProductId}";
        var context = await s.Client.GetStringAsync(contextUrl);
        var version = await VersionAsync(s);
        var moves = db.StockMovements.Count(m => m.LicenseId == s.LicenseId);
        var wpfUrl = $"/api/v1/licenses/{s.LicenseId}/stock/balances/since"
                     + $"?since={Uri.EscapeDataString(DateTimeOffset.UnixEpoch.ToString("O"))}&sinceId={Guid.Empty}&take=100";
        var wpf = await s.Client.GetStringAsync(wpfUrl);
        var wpfPage = JsonSerializer.Deserialize<WpfPage>(wpf, JsonSerializerOptions.Web)!;
        wpfPage.Balances.Should().BeEquivalentTo(new WpfRow[] { new(s.ProductId, null, 3), new(s.ProductId, s.VariantId, 5) },
            "WPF ham defteri görür, not sayısını görmez");
        wpfPage.CursorId.Should().NotBe(Guid.Empty);
        const string exchanges = "/api/panel/returns/pending-exchanges";
        (await s.Client.PostAsJsonAsync($"{exchanges}/{open[0].Id}/close", new { status = "Dispatched" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await s.Client.GetFromJsonAsync<ReservedRow[]>(url)).Should().BeEquivalentTo(Expected(1));
        (await s.Client.GetStringAsync(contextUrl)).Should().Be(context);
        (await s.Client.GetStringAsync(wpfUrl)).Should().Be(wpf, "not kapatma WPF bakiyesini ve imlecini değiştirmez");

        // Kapatmadan önce alınmış sürümle 5 sayılır: fark ve hareket yok, yanıtta not alanı yok.
        var count = await s.Client.PostAsJsonAsync("/api/panel/stock/counts",
            new { productId = s.ProductId, productVariantId = s.VariantId, countedQuantity = 5, expectedVersion = version });
        count.StatusCode.Should().Be(HttpStatusCode.OK);
        (await count.Content.ReadAsStringAsync()).Should().NotContain("reservedCount");
        (await count.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(new StockBalance(s.ProductId, s.VariantId, 5));
        db.StockMovements.Count(m => m.LicenseId == s.LicenseId).Should().Be(moves);

        (await s.Client.PostAsJsonAsync($"{exchanges}/{open[1].Id}/close", new { status = "Cancelled" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await s.Client.GetFromJsonAsync<ReservedRow[]>(url)).Should().BeEquivalentTo(Expected(0));
        (await s.Client.GetStringAsync(contextUrl)).Should().Be(context);
        (await s.Client.GetStringAsync(wpfUrl)).Should().Be(wpf, "not kapatma WPF bakiyesini ve imlecini değiştirmez");
        db.StockMovements.Count(m => m.LicenseId == s.LicenseId).Should().Be(moves);

        // Tam sayım yanıtı da yeni alanı taşımaz (genel 3 kapanır, varyantlar aynı).
        var full = await s.Client.PostAsJsonAsync("/api/panel/stock/full-counts", new
        {
            productId = s.ProductId, expectedVersion = version,
            lines = new[]
            {
                new { productVariantId = s.VariantId, countedQuantity = 5 },
                new { productVariantId = bare.Id, countedQuantity = 0 },
            }
        });
        full.StatusCode.Should().Be(HttpStatusCode.Created, await full.Content.ReadAsStringAsync());
        (await full.Content.ReadAsStringAsync()).Should().NotContain("reservedCount");

        // Eksensiz ürün: eski otomatik +10 ve genel −3 tek genel 7; otomatik varyanta açılmış not ayrı satır üretmez.
        var axisless = await SeedAsync(axisless: true);
        db.StockMovements.AddRange(
            new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = axisless.LicenseId, ProductId = axisless.ProductId,
                ProductVariantId = axisless.VariantId, Quantity = 10, Reason = StockMovementReason.Entry,
                OccurredAt = now, CreatedAt = now
            },
            new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = axisless.LicenseId, ProductId = axisless.ProductId,
                Quantity = -3, Reason = StockMovementReason.CountAdjustment, OccurredAt = now, CreatedAt = now
            });
        db.PendingExchanges.Add(Note(axisless.LicenseId, axisless.ProductId, axisless.VariantId));
        await db.SaveChangesAsync();
        (await axisless.Client.GetFromJsonAsync<ReservedRow[]>(
                $"/api/panel/stock/balances?productId={axisless.ProductId}"))
            .Should().Equal(new ReservedRow(axisless.ProductId, null, 7, 0));
    }

    [Fact]
    public async Task Eksenli_TekAktifVaryant_GeneldenAyriSayilir()
    {
        var s = await SeedAsync();
        (await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = s.VariantId, quantity = 10 }))
            .EnsureSuccessStatusCode();
        var count = await s.Client.PostAsJsonAsync("/api/panel/stock/counts",
            new { productId = s.ProductId, productVariantId = (Guid?)null, countedQuantity = 3,
                expectedVersion = await VersionAsync(s) });
        count.StatusCode.Should().Be(HttpStatusCode.Created);
        var balances = await s.Client.GetFromJsonAsync<StockBalance[]>("/api/panel/stock/balances");
        balances.Should().BeEquivalentTo(new[]
        {
            new StockBalance(s.ProductId, null, 3), new StockBalance(s.ProductId, s.VariantId, 10)
        });
    }

    [Fact]
    public async Task Entry_increases_the_balance()
    {
        var s = await SeedAsync();

        var resp = await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = s.VariantId, quantity = 12, note = "irsaliye 4412" });

        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        (await BalanceOfAsync(s.Client, s.ProductId, s.VariantId)).Should().Be(12);
    }

    private const string Entries = "/api/panel/stock/entries";

    [Fact]
    public async Task Giris_VaryantPasiflesince_YalnizKabulEdilenIstekTekrarlanabilir()
    {
        var s = await SeedAsync();
        var request = new
        {
            productId = s.ProductId, productVariantId = s.VariantId,
            quantity = 12, requestId = (Guid?)Guid.NewGuid()
        };
        var first = await s.Client.PostAsJsonAsync(Entries, request);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        var balance = new StockBalance(s.ProductId, s.VariantId, 12);
        (await first.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(balance);

        (await s.Client.PutAsJsonAsync($"/api/panel/products/{s.ProductId}/variants/{s.VariantId}",
            new { axis1Value = "M", isActive = false })).EnsureSuccessStatusCode();

        var retry = await s.Client.PostAsJsonAsync(Entries, request);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        (await retry.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(balance);
        var changed = await s.Client.PostAsJsonAsync(Entries, request with { quantity = 13 });
        changed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await changed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString()
            .Should().Be("stock-entry-conflict");

        foreach (var id in new Guid?[] { Guid.NewGuid(), null })
        {
            var rejected = await s.Client.PostAsJsonAsync(Entries, request with { requestId = id });
            rejected.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var problem = await rejected.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("title").GetString().Should().Be("variant-inactive");
            problem.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var entry = db.StockMovements.Single(m => m.LicenseId == s.LicenseId);
        entry.RequestId.Should().Be(request.requestId);
        entry.ProductVariantId.Should().Be(s.VariantId);
        entry.Quantity.Should().Be(12);
    }

    [Fact]
    public async Task Giris_SatirVeYanitDegismez()
    {
        var s = await SeedAsync();
        var requestId = Guid.NewGuid();
        var resp = await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = s.VariantId, quantity = 3, note = "irsaliye", requestId });
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("quantity").GetInt32().Should().Be(3);
        using (var scope = _factory.Services.CreateScope())
        {
            var row = scope.ServiceProvider.GetRequiredService<LicenseDbContext>().StockMovements.Single(m => m.RequestId == requestId);
            (row.Reason, row.Note, row.ProductVariantId, row.CreatedByOperatorId, row.OccurredAt)
                .Should().Be((StockMovementReason.Entry, "irsaliye", (Guid?)s.VariantId, (Guid?)null, row.CreatedAt));
        }
        var empty = await s.Client.PostAsJsonAsync("/api/panel/stock/entries", new { productId = s.ProductId, quantity = 1, requestId = Guid.Empty });
        await ExpectAsync(empty, 400, "invalid-request-id", "İstek kimliği boş olamaz.");
    }

    [Fact]
    public async Task Giris_EksensizUrununPasifOtomatikVaryanti_GeneleYazilir()
    {
        var s = await SeedAsync(axisless: true);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.ProductVariants.Single(v => v.Id == s.VariantId).IsActive = false;
        await db.SaveChangesAsync();

        var response = await s.Client.PostAsJsonAsync(Entries,
            new { productId = s.ProductId, productVariantId = s.VariantId, quantity = 4 });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await response.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(new StockBalance(s.ProductId, null, 4));
        db.StockMovements.Single(m => m.LicenseId == s.LicenseId).ProductVariantId.Should().BeNull();
    }

    [Fact]
    public async Task Giris_Tekrar_KanonikHedefVeGuncelBakiye()
    {
        var s = await SeedAsync(axisless: true);
        var request = new
        {
            productId = s.ProductId, productVariantId = (Guid?)s.VariantId,
            quantity = 20, note = "  Raf 1  ", requestId = Guid.NewGuid()
        };
        var first = await s.Client.PostAsJsonAsync(Entries, request);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        var balance = new StockBalance(s.ProductId, null, 20);
        (await first.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(balance);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var entry = db.StockMovements.Single(m => m.LicenseId == s.LicenseId);
        var retry = await s.Client.PostAsJsonAsync(Entries, request with { productVariantId = null, note = "Raf 1" });
        using (new AssertionScope())
        {
            retry.StatusCode.Should().Be(HttpStatusCode.OK);
            (await retry.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(balance);
            db.StockMovements.Where(m => m.LicenseId == s.LicenseId).Sum(m => m.Quantity).Should().Be(20);
        }

        db.StockMovements.Add(new StockMovement
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, ProductId = s.ProductId,
            ProductVariantId = s.VariantId, OrderId = Guid.NewGuid(), Quantity = -1,
            Reason = StockMovementReason.Sale, OccurredAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var again = await s.Client.PostAsJsonAsync(Entries, request);
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        (await again.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(balance with { Quantity = 19 });

        var other = await SeedAsync(axisless: true);
        var foreign = await s.Client.PostAsJsonAsync(Entries, request with { productVariantId = other.VariantId });
        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var independent = await other.Client.PostAsJsonAsync(Entries,
            request with { productId = other.ProductId, productVariantId = null });
        independent.StatusCode.Should().Be(HttpStatusCode.Created);
        db.StockMovements.Where(m => m.LicenseId == s.LicenseId && m.Reason == StockMovementReason.Entry)
            .Select(m => m.Id).Should().Equal(entry.Id);
    }

    [Fact]
    public async Task Giris_AyniKimlikFarkliIcerik_CakismaVeTekHareket()
    {
        var s = await SeedAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var other = new Product
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId, Code = "A2", Name = "Kazak",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.Products.Add(other);
        await db.SaveChangesAsync();
        var request = new
        {
            productId = s.ProductId, productVariantId = (Guid?)null,
            quantity = 20, note = "Raf 1", requestId = Guid.NewGuid()
        };
        (await s.Client.PostAsJsonAsync(Entries, request)).StatusCode.Should().Be(HttpStatusCode.Created);
        using var assertions = new AssertionScope();
        foreach (var changed in new[]
        {
            request with { quantity = 21 }, request with { productId = other.Id },
            request with { productVariantId = s.VariantId }, request with { note = "Raf 2" }
        })
        {
            var response = await s.Client.PostAsJsonAsync(Entries, changed);
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadAsStringAsync()).Should().Contain("stock-entry-conflict");
        }
        db.StockMovements.Where(m => m.LicenseId == s.LicenseId).Select(m => m.Quantity).Should().Equal(20);
    }

    [Fact]
    public async Task Giris_BosGuid_Reddedilir()
    {
        var s = await SeedAsync();
        var response = await s.Client.PostAsJsonAsync(Entries,
            new { productId = s.ProductId, quantity = 20, requestId = Guid.Empty });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await BalanceOfAsync(s.Client, s.ProductId, null)).Should().Be(0);
    }

    [Fact]
    public async Task Giris_FarkliKimliklerVeKimliksizIstekler_AyriYazilir()
    {
        var s = await SeedAsync();
        var request = new { productId = s.ProductId, quantity = 20, requestId = (Guid?)Guid.NewGuid() };
        (await s.Client.PostAsJsonAsync(Entries, request)).StatusCode.Should().Be(HttpStatusCode.Created);
        var next = request with { requestId = Guid.NewGuid() };
        var second = await s.Client.PostAsJsonAsync(Entries, next);
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        (await second.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(new StockBalance(s.ProductId, null, 40));
        (await s.Client.PostAsJsonAsync(Entries, request with { requestId = null }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await s.Client.PostAsJsonAsync(Entries, new { productId = s.ProductId, quantity = 20 }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        foreach (var retry in new[] { request, next })
        {
            var response = await s.Client.PostAsJsonAsync(Entries, retry);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(new StockBalance(s.ProductId, null, 80));
        }
        (await BalanceOfAsync(s.Client, s.ProductId, null)).Should().Be(80);
    }

    [Fact]
    public async Task Entry_rejects_zero_and_negative_quantity()
    {
        var s = await SeedAsync();

        foreach (var qty in new[] { 0, -3 })
        {
            var resp = await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
                new { productId = s.ProductId, productVariantId = (Guid?)null, quantity = qty });
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task Entry_rejects_a_product_that_does_not_exist()
    {
        var s = await SeedAsync();

        var resp = await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = Guid.NewGuid(), productVariantId = (Guid?)null, quantity = 1 });

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Yukarıdaki test rastgele bir GUID gönderiyor — o satır zaten hiç yok, yani
    /// kiracı süzgeci tamamen kaldırılsa bile 404 gelirdi ve test yeşil yanardı.
    /// Burada ürün GERÇEKTEN var, sadece başkasının: 404 ancak süzgeç çalışıyorsa
    /// gelir. İzolasyonu ölçen tek test bu.
    /// </summary>
    [Fact]
    public async Task Entry_rejects_a_product_that_belongs_to_another_broadcaster()
    {
        var mine = await SeedAsync();
        var theirs = await SeedAsync();

        var resp = await mine.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = theirs.ProductId, productVariantId = (Guid?)null, quantity = 1 });

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Ve girişin sahibinin defterine de düşmediğini doğrula: 404 dönüp satırı
        // yine de yazmak sessiz veri bozulması olurdu.
        (await BalanceOfAsync(theirs.Client, theirs.ProductId, null)).Should().Be(0);
    }

    /// <summary>Başkasının bakiyesi hiç görünmemeli — ürün kimliğini bilmek yetmez.</summary>
    [Fact]
    public async Task Balances_never_leak_another_broadcasters_product()
    {
        var mine = await SeedAsync();
        var theirs = await SeedAsync();

        await theirs.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = theirs.ProductId, productVariantId = (Guid?)null, quantity = 7 });

        var resp = await mine.Client.GetAsync(
            $"/api/panel/stock/balances?productId={theirs.ProductId}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<List<JsonElement>>())!.Should().BeEmpty();
    }

    /// <summary>
    /// Aktif lisansı olmayan yayıncı. Kardeş panel controller'ları bu durumda
    /// <c>no-active-license</c> başlıklı 400 dönüyor; buradan 404 dönerse panel
    /// "lisansın yok" ile "ürün yok"u ayırt edemez ve kullanıcıya yanlış şey söyler.
    /// </summary>
    [Fact]
    public async Task Without_an_active_license_the_answer_is_a_titled_400()
    {
        var (client, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        foreach (var resp in new[]
                 {
                     await client.GetAsync("/api/panel/stock/balances"),
                     await client.GetAsync($"/api/panel/stock/movements?productId={Guid.NewGuid()}"),
                     await client.PostAsJsonAsync("/api/panel/stock/entries",
                         new { productId = Guid.NewGuid(), quantity = 1 }),
                     await client.PostAsJsonAsync("/api/panel/stock/counts",
                         new { productId = Guid.NewGuid(), countedQuantity = 1 }),
                 })
        {
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await resp.Content.ReadAsStringAsync()).Should().Contain("no-active-license");
        }
    }

    /// <summary>
    /// <c>productId</c> tekrar edilebilir bir sorgu parametresi, yani istemci
    /// binlercesini gönderebilir ve her biri doğrudan bir <c>IN</c> listesine
    /// giriyor. Tavan sessizce kırpılmıyor: kırpılsaydı panel eksik bakiye
    /// görürdü ve bunu anlamasının bir yolu olmazdı.
    /// </summary>
    [Fact]
    public async Task Balances_rejects_more_product_ids_than_the_cap()
    {
        var s = await SeedAsync();

        var query = string.Join("&", Enumerable.Range(0, 201)
            .Select(_ => $"productId={Guid.NewGuid()}"));

        var resp = await s.Client.GetAsync($"/api/panel/stock/balances?{query}");

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await resp.Content.ReadAsStringAsync()).Should().Contain("too-many-products");
    }

    [Fact]
    public async Task Entry_rejects_a_variant_that_belongs_to_another_product()
    {
        var s = await SeedAsync();

        var resp = await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = Guid.NewGuid(), quantity = 1 });

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await DetailAsync(resp)).Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Count_writes_the_difference_only()
    {
        var s = await SeedAsync();

        await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = s.VariantId, quantity = 10 });

        var resp = await s.Client.PostAsJsonAsync("/api/panel/stock/counts",
            new { productId = s.ProductId, productVariantId = s.VariantId, countedQuantity = 7, note = "sayım",
                expectedVersion = await VersionAsync(s) });

        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        (await BalanceOfAsync(s.Client, s.ProductId, s.VariantId)).Should().Be(7);

        var movements = await s.Client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/panel/stock/movements?productId={s.ProductId}");
        movements!.Should().HaveCount(2);
        movements.Should().Contain(m => m.GetProperty("quantity").GetInt32() == -3);
    }

    [Fact]
    public async Task Count_matching_the_ledger_writes_no_movement()
    {
        var s = await SeedAsync();

        await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = s.VariantId, quantity = 5 });

        var resp = await s.Client.PostAsJsonAsync("/api/panel/stock/counts",
            new { productId = s.ProductId, productVariantId = s.VariantId, countedQuantity = 5 });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var movements = await s.Client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/panel/stock/movements?productId={s.ProductId}");
        movements!.Should().ContainSingle();
    }

    [Fact]
    public async Task Count_rejects_negative_counted_quantity()
    {
        var s = await SeedAsync();

        var resp = await s.Client.PostAsJsonAsync("/api/panel/stock/counts",
            new { productId = s.ProductId, productVariantId = (Guid?)null, countedQuantity = -1 });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Movements_are_returned_newest_first()
    {
        var s = await SeedAsync();

        await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = (Guid?)null, quantity = 1, note = "ilk" });
        await s.Client.PostAsJsonAsync("/api/panel/stock/entries",
            new { productId = s.ProductId, productVariantId = (Guid?)null, quantity = 2, note = "ikinci" });

        var movements = await s.Client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/panel/stock/movements?productId={s.ProductId}");

        movements!.Should().HaveCount(2);
        movements[0].GetProperty("note").GetString().Should().Be("ikinci");
    }
}
