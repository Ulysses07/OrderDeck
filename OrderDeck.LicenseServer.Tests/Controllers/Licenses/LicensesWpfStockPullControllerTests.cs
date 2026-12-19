using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Licenses;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

public class LicensesWpfStockPullControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public LicensesWpfStockPullControllerTests(ApiFactory factory) => _factory = factory;

    private static readonly DateTimeOffset Stamp =
        new(2026, 8, 13, 10, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Bir ürün + <paramref name="variantCount"/> varyant açar ve her varyanta
    /// <paramref name="movementsPerVariant"/> adet −1 hareketi yazar. Hareketlerin
    /// HEPSİ aynı <c>CreatedAt</c> damgasını taşır — tek senkron paketinin
    /// gerçek davranışı budur ve eşitlik tuzağını ancak böyle sınayabiliriz.
    /// </summary>
    private async Task<(HttpClient Client, Guid LicenseId, Guid ProductId, List<Guid> VariantIds)>
        SeedAsync(int variantCount, int movementsPerVariant)
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = "LDK-STKP-" + Guid.NewGuid().ToString("N"),
            SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        };
        db.Licenses.Add(license);

        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = license.Id,
            Code = "A1", Name = "Tişört", DefaultPrice = 100m,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.Products.Add(product);

        var variantIds = new List<Guid>();
        for (var v = 0; v < variantCount; v++)
        {
            var variant = new ProductVariant
            {
                Id = Guid.NewGuid(), LicenseId = license.Id, ProductId = product.Id,
                Axis1Value = $"B{v}", IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            };
            db.ProductVariants.Add(variant);
            variantIds.Add(variant.Id);

            for (var i = 0; i < movementsPerVariant; i++)
            {
                db.StockMovements.Add(new StockMovement
                {
                    Id = Guid.NewGuid(),
                    LicenseId = license.Id,
                    ProductId = product.Id,
                    ProductVariantId = variant.Id,
                    Quantity = -1,
                    Reason = StockMovementReason.Sale,
                    OccurredAt = Stamp.AddHours(-6),
                    CreatedAt = Stamp,
                });
            }
        }

        await db.SaveChangesAsync();
        return (client, license.Id, product.Id, variantIds);
    }

    private static string Url(Guid licenseId, DateTimeOffset since, Guid sinceId, int take)
        => $"/api/v1/licenses/{licenseId}/stock/balances/since"
           + $"?since={Uri.EscapeDataString(since.ToString("O"))}&sinceId={sinceId}&take={take}";

    private async Task<JsonElement> GetPageAsync(
        HttpClient client, Guid licenseId, DateTimeOffset since, Guid sinceId, int take)
        => await client.GetFromJsonAsync<JsonElement>(Url(licenseId, since, sinceId, take));

    [Fact]
    public async Task Returns_recomputed_balances_for_keys_touched_after_the_cursor()
    {
        var (client, licenseId, productId, variantIds) = await SeedAsync(1, 1);

        var page = await GetPageAsync(client, licenseId, Stamp.AddMinutes(-1), Guid.Empty, 100);

        var balances = page.GetProperty("balances").EnumerateArray().ToList();
        balances.Should().HaveCount(1);
        balances[0].GetProperty("productId").GetGuid().Should().Be(productId);
        balances[0].GetProperty("productVariantId").GetGuid().Should().Be(variantIds[0]);
        balances[0].GetProperty("quantity").GetInt32().Should().Be(-1);
        page.GetProperty("hasMore").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Quantity_is_the_absolute_balance_not_the_paged_delta()
    {
        // Tek anahtarda iki hareket, sayfa boyu 1: sayfa anahtarın hareketlerini
        // ortasından kesiyor. Dönen sayı yine de TAM bakiye (−2) olmalı.
        var (client, licenseId, _, _) = await SeedAsync(1, 2);

        var page = await GetPageAsync(client, licenseId, Stamp.AddMinutes(-1), Guid.Empty, 1);

        var balances = page.GetProperty("balances").EnumerateArray().ToList();
        balances.Should().HaveCount(1);
        balances[0].GetProperty("quantity").GetInt32().Should().Be(-2);
        page.GetProperty("hasMore").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Paging_never_loses_keys_that_share_a_created_at()
    {
        var (client, licenseId, _, variantIds) = await SeedAsync(5, 1);

        var seen = new HashSet<Guid>();
        var since = Stamp.AddMinutes(-1);
        var sinceId = Guid.Empty;

        while (true)
        {
            var page = await GetPageAsync(client, licenseId, since, sinceId, 2);
            var balances = page.GetProperty("balances").EnumerateArray().ToList();
            if (balances.Count == 0) break;

            foreach (var b in balances)
                seen.Add(b.GetProperty("productVariantId").GetGuid());

            since = page.GetProperty("cursorCreatedAt").GetDateTimeOffset();
            sinceId = page.GetProperty("cursorId").GetGuid();
        }

        seen.Should().BeEquivalentTo(variantIds);
    }

    [Fact]
    public async Task Cursor_at_the_end_returns_nothing_and_preserves_the_cursor()
    {
        var (client, licenseId, _, _) = await SeedAsync(2, 1);

        var first = await GetPageAsync(client, licenseId, Stamp.AddMinutes(-1), Guid.Empty, 100);
        var cursorCreatedAt = first.GetProperty("cursorCreatedAt").GetDateTimeOffset();
        var cursorId = first.GetProperty("cursorId").GetGuid();

        var next = await GetPageAsync(client, licenseId, cursorCreatedAt, cursorId, 100);

        next.GetProperty("balances").GetArrayLength().Should().Be(0);
        next.GetProperty("hasMore").GetBoolean().Should().BeFalse();
        // İmleç geri sarmamalı: boş sayfa istemcinin imlecini olduğu gibi döndürür.
        next.GetProperty("cursorCreatedAt").GetDateTimeOffset().Should().Be(cursorCreatedAt);
        next.GetProperty("cursorId").GetGuid().Should().Be(cursorId);
    }

    [Fact]
    public async Task Movements_newer_than_the_stability_horizon_are_not_returned()
    {
        // Ufkun altındaki varyant: −1, Stamp damgalı.
        var (client, licenseId, productId, variantIds) = await SeedAsync(1, 1);

        // Aynı ürüne ufkun ÜSTÜNDE (şu an damgalı) bir hareket ekle. Uçuşta olan
        // bir işlemin bu damganın gerisine yazma ihtimali sürdüğü için uç bu
        // satırı henüz okumamalı.
        Guid freshVariantId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var fresh = new ProductVariant
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = productId,
                Axis1Value = "B9", IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            };
            db.ProductVariants.Add(fresh);
            freshVariantId = fresh.Id;

            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(),
                LicenseId = licenseId,
                ProductId = productId,
                ProductVariantId = fresh.Id,
                Quantity = -5,
                Reason = StockMovementReason.Sale,
                OccurredAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var page = await GetPageAsync(client, licenseId, Stamp.AddMinutes(-1), Guid.Empty, 100);

        var balances = page.GetProperty("balances").EnumerateArray().ToList();
        balances.Should().HaveCount(1);
        balances[0].GetProperty("productVariantId").GetGuid().Should().Be(variantIds[0]);
        balances[0].GetProperty("quantity").GetInt32().Should().Be(-1);
        balances.Should().NotContain(
            b => b.GetProperty("productVariantId").GetGuid() == freshVariantId);
        // İmleç de taze satıra atlamamalı; ufkun altındaki son satırda kalır.
        page.GetProperty("cursorCreatedAt").GetDateTimeOffset().Should().Be(Stamp);
    }

    [Fact]
    public async Task BalancesSince_OperatoruLisansSorgusundanOnceReddeder()
    {
        // Ortak politikadan bağımsız olarak eylemin kendi kontrolünü sına.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var controller = new LicensesWpfStockPullController(db, new StockBalanceService(db));
        var identity = new ClaimsIdentity([
            new Claim(TenantClaims.PrincipalType, "operator"),
            new Claim(TenantClaims.TenantCustomerId, Guid.NewGuid().ToString()),
        ]);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };

        // İlk veritabanı sorgusu iptal olur. Ret için sorgu gerekmemeli.
        var result = await controller.BalancesSince(Guid.NewGuid(), Stamp, Guid.Empty,
            ct: new CancellationToken(canceled: true));

        result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task Another_customers_license_is_not_readable()
    {
        var (client, _, _, _) = await SeedAsync(1, 1);
        var (_, otherLicenseId, _, _) = await SeedAsync(1, 1);

        var resp = await client.GetAsync(Url(otherLicenseId, Stamp.AddMinutes(-1), Guid.Empty, 100));

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// İade planı G21: iade paketinin dönüş ve fire hareketleri gerçek SQL Server'ın <c>(CreatedAt, Id)</c>
    /// sırasıyla ve sabit saatle sınanır. SQL <c>uniqueidentifier</c>'ı .NET'ten farklı sıralar; aynı damgalı
    /// eşitlik kümesinde sayfa sınırının doğru yerde kesildiği yalnız burada kanıtlanır.
    /// </summary>
    [Collection(SqlServerCollection.Name)]
    [Trait("Category", "Testcontainers")]
    public sealed class Relational(SqlServerContainerFixture sql) : IAsyncLifetime
    {
        private RelationalApiFactory _factory = null!;

        public async Task InitializeAsync()
        {
            _factory = new RelationalApiFactory(await sql.CreateDatabaseAsync());
            using var scope = _factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
        }

        public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

        private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => utcNow;
        }

        /// <summary>
        /// G12'nin aynı yazımda bıraktığı üç satır aynı <c>CreatedAt</c>'i taşır: sağlam dönüşün +1
        /// <c>Return</c>'ü, telafisiz hasarın 0 <c>Waste</c>'i ve eski iptalle telafi edilmiş hasarın −1
        /// <c>Waste</c>'i. Sahip <c>take=1</c> ile çeker. 59,999 sn'de kararlılık eşiği hiçbirini seçmez; tam
        /// 60 sn'de üçü de SQL sırasıyla birer sayfada geçer, 0 fire de imleci ilerletir. Son boş sayfa imleci
        /// korur. Her sayfa aynı ham anahtarın mutlak bakiyesini taşır; birden çok kez uygulamak toplamı
        /// değiştirmez, sonraki tur da hareket sayısını ve toplamı değiştirmez.
        /// </summary>
        [Fact]
        public async Task IadeVeFire_AyniCreatedAt_SayfaSiniri()
        {
            var t0 = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
            var (_, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

            var licenseId = Guid.NewGuid();
            var productId = Guid.NewGuid();
            var variantId = Guid.NewGuid();
            Guid returnId, zeroWasteId, wasteId;
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
                db.Licenses.Add(new License
                {
                    Id = licenseId, CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}",
                    SkuCode = "STD", ActivationSlots = 1,
                    IssuedAt = t0.AddDays(-1), ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
                });
                db.Products.Add(new Product
                {
                    Id = productId, LicenseId = licenseId, Code = "A1", Name = "Tişört", DefaultPrice = 1000m,
                    Axis1Name = "Beden", CreatedAt = t0.AddDays(-1), UpdatedAt = t0.AddDays(-1),
                });
                db.ProductVariants.Add(new ProductVariant
                {
                    Id = variantId, LicenseId = licenseId, ProductId = productId, Axis1Value = "M", IsActive = true,
                    CreatedAt = t0.AddDays(-1), UpdatedAt = t0.AddDays(-1),
                });

                StockMovement Move(int quantity, StockMovementReason reason, Guid? orderId, DateTimeOffset createdAt)
                {
                    var m = new StockMovement
                    {
                        Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = productId,
                        ProductVariantId = variantId, Quantity = quantity, Reason = reason, OrderId = orderId,
                        OccurredAt = createdAt.AddMinutes(-5), CreatedAt = createdAt,
                    };
                    db.StockMovements.Add(m);
                    return m;
                }

                // İmlecin gerisindeki geçmiş: giriş 5, üç satış, C'nin eski iptali.
                var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
                var past = t0.AddHours(-1);
                Move(5, StockMovementReason.Entry, null, past);
                foreach (var order in new[] { a, b, c }) Move(-1, StockMovementReason.Sale, order, past);
                Move(1, StockMovementReason.CancelReturn, c, past);

                // Aynı iade yazımı: A sağlam (+1), B telafisiz hasar (0 fire), C telafili hasar (−1 fire). Satırlar
                // elle eklenir; aynı CreatedAt, StockLedgerWriter'ın bir yazımdaki bütün satırlara tek `now` basmasının
                // (G12, CreatedAt = now) aynasıdır; yazıcının kendisi burada koşmaz.
                returnId = Move(1, StockMovementReason.Return, a, t0).Id;
                zeroWasteId = Move(0, StockMovementReason.Waste, b, t0).Id;
                wasteId = Move(-1, StockMovementReason.Waste, c, t0).Id;
                await db.SaveChangesAsync();
            }

            // 5 − 3 + 1 (eski iptal) + 1 (dönüş) + 0 − 1 (fireler)
            const int absolute = 3;
            var key = (productId, (Guid?)variantId);

            List<Guid> sqlOrder;
            using (var scope = _factory.Services.CreateScope())
            {
                sqlOrder = await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().StockMovements
                    .Where(m => m.LicenseId == licenseId && m.CreatedAt == t0)
                    .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
                    .Select(m => m.Id)
                    .ToListAsync();
            }
            sqlOrder.Should().BeEquivalentTo(new[] { returnId, zeroWasteId, wasteId });

            async Task<LicensesWpfStockPullController.StockBalancePullResponse> PullAsync(
                DateTimeOffset now, DateTimeOffset since, Guid sinceId)
            {
                using var scope = _factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
                var controller = new LicensesWpfStockPullController(db, new StockBalanceService(db), new FixedClock(now));
                var owner = new ClaimsIdentity([
                    new Claim(TenantClaims.PrincipalType, "customer"),
                    new Claim(TenantClaims.TenantCustomerId, customerId.ToString()),
                ]);
                controller.ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(owner) },
                };
                var result = await controller.BalancesSince(licenseId, since, sinceId, take: 1);
                return (LicensesWpfStockPullController.StockBalancePullResponse)
                    result.Should().BeOfType<OkObjectResult>().Subject.Value!;
            }

            var since = t0.AddMinutes(-1);
            var sinceId = Guid.Empty;

            // 59,999 sn: eşik t0'ın 1 ms gerisinde, yeni anahtar seçilmez, imleç yerinde kalır.
            var early = await PullAsync(t0.AddSeconds(59.999), since, sinceId);
            early.Balances.Should().BeEmpty();
            early.HasMore.Should().BeFalse();
            early.CursorCreatedAt.Should().Be(since);
            early.CursorId.Should().Be(sinceId);

            // Tam 60 sn: eşik t0'a eşit, üç satır SQL'in (CreatedAt, Id) sırasıyla birer sayfada geçer.
            var now = t0.AddSeconds(60);
            var replica = new Dictionary<(Guid, Guid?), int>();
            var cursors = new List<Guid>();
            for (var i = 0; i < sqlOrder.Count; i++)
            {
                var page = await PullAsync(now, since, sinceId);
                page.Balances.Should().ContainSingle().Which.Should().Be(
                    new LicensesWpfStockPullController.StockBalancePullItem(productId, variantId, absolute),
                    "her sayfa aynı ham anahtarın mutlak bakiyesini taşır");
                page.HasMore.Should().BeTrue("sayfa take=1 ile doldu");
                page.CursorCreatedAt.Should().Be(t0);

                // İstemci upsert eder: aynı mutlak bakiyeyi tekrar uygulamak toplamı değiştirmez.
                foreach (var b in page.Balances) replica[(b.ProductId, b.ProductVariantId)] = b.Quantity;
                replica.Values.Sum().Should().Be(absolute);

                cursors.Add(page.CursorId);
                (since, sinceId) = (page.CursorCreatedAt, page.CursorId);
            }
            cursors.Should().Equal(sqlOrder, "imleç SQL'in (CreatedAt, Id) sırasını izler");
            cursors.Should().Contain(zeroWasteId, "0 fire de imleci ilerletir");

            // Son boş sayfa: imleç geri sarmaz, tur biter.
            var last = await PullAsync(now, since, sinceId);
            last.Balances.Should().BeEmpty();
            last.HasMore.Should().BeFalse();
            last.CursorCreatedAt.Should().Be(t0);
            last.CursorId.Should().Be(sqlOrder[^1]);
            replica.Should().Equal(new Dictionary<(Guid, Guid?), int> { [key] = absolute });

            // Sonraki tur: hareket sayısı ve toplam değişmez.
            var later = await PullAsync(now.AddMinutes(5), since, sinceId);
            later.Balances.Should().BeEmpty();
            later.HasMore.Should().BeFalse();
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
                (await db.StockMovements.CountAsync(m => m.LicenseId == licenseId)).Should().Be(8);
                (await new StockBalanceService(db).GetAsync(licenseId, [productId], CancellationToken.None))
                    .Should().Equal(new StockBalance(productId, variantId, absolute));
            }
        }
    }
}
