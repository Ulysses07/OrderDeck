using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit.Abstractions;
using static OrderDeck.LicenseServer.Controllers.Licenses.LicensesWpfStockPullController;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class StockFixFlowTests(SqlServerContainerFixture sql, ITestOutputHelper output)
{
    private const string Entries = "/api/panel/stock/entries";
    private readonly Guid _requestId = Guid.NewGuid();
    private readonly DateTimeOffset _cancelledAt = DateTimeOffset.UtcNow.AddMinutes(-1);
    private StockMovement[] _previous = [];

    [StockFixVersionsFact("B", "A")]
    public async Task Yeni_UyumluEski_Yeni_TekGirisTekIptal()
    {
        var connection = await sql.CreateDatabaseAsync();
        var seed = await StockFixDatabase.RunUpgradeAsync(connection);
        await FirstDeploymentAsync(connection, seed);

        foreach (var version in new[] { "A", "B" })
        {
            await using var host = await StartAsync(version, connection, seed);
            await VerifyAsync(connection, seed, $"{version} açıldı", 28, 6);
            await PostEntryAsync(host.Client, seed, _requestId, HttpStatusCode.OK, 28);
            await VerifyAsync(connection, seed, $"{version} aynı giriş", 28, 6);
            await SyncAsync(host.Client, seed.AutoOrder, _cancelledAt);
            await VerifyAsync(connection, seed, $"{version} aynı iptal", 28, 6);
            await AssertBalanceAsync(host.Client, seed, 28);
            if (version == "B")
                await LegacySaleAndPullAsync(connection, seed, host.Client);
        }
    }

    [StockFixVersionsFact("B", "Old")]
    public async Task UyumsuzGeriDonus_Kontrol()
    {
        var connection = await sql.CreateDatabaseAsync();
        var seed = await StockFixDatabase.RunUpgradeAsync(connection);
        await FirstDeploymentAsync(connection, seed);

        await using (var old = await StartAsync("Old", connection, seed))
        {
            await VerifyAsync(connection, seed, "Eski yazıcı açıldı", 28, 6);
            // Ham genelde -2 +20 +1 +20 = 39, otomatikte 9. Eski DTO requestId'yi tanımıyor.
            await PostEntryAsync(old.Client, seed, _requestId, HttpStatusCode.Created, 39);
            var duplicate = (await VerifyAsync(connection, seed, "Eski yazıcı aynı giriş", 48, 7)).Single();
            (duplicate.Reason, duplicate.Quantity, duplicate.RequestId, duplicate.ProductVariantId)
                .Should().Be((StockMovementReason.Entry, 20, (Guid?)null, (Guid?)null));

            await SyncAsync(old.Client, seed.AutoOrder, _cancelledAt);
            var extra = await VerifyAsync(connection, seed, "Eski yazıcı aynı iptal", 48, 9);
            extra.Should().OnlyContain(m => m.OrderId == seed.AutoOrder.Id && m.RequestId == null);
            extra.Select(m => (m.ProductVariantId, m.Quantity, m.Reason)).Should().BeEquivalentTo(new[]
            {
                ((Guid?)seed.VariantId, 1, StockMovementReason.CancelReturn), ((Guid?)null, -1, StockMovementReason.Sale)
            });
        }

        await using var next = await StartAsync("B", connection, seed);
        await VerifyAsync(connection, seed, "B tekrar açıldı", 48, 9);
        await AssertBalanceAsync(next.Client, seed, 48);
        await PostEntryAsync(next.Client, seed, _requestId, HttpStatusCode.OK, 48);
        await VerifyAsync(connection, seed, "B aynı giriş", 48, 9);
        await SyncAsync(next.Client, seed.AutoOrder, _cancelledAt);
        await VerifyAsync(connection, seed, "B aynı iptal", 48, 9);
    }

    // Bu ayrı veritabanındaki elle Down deneyi dağıtım geri almasının parçası değildir.
    [Fact]
    public async Task ElleDown_TekrarUp_KimlikleriKaybeder_AyniGirisYenidenYazilir()
    {
        var connection = await sql.CreateDatabaseAsync();
        var seed = await StockFixDatabase.RunUpgradeAsync(connection);
        var secondId = Guid.NewGuid();
        await using (var factory = new RelationalApiFactory(connection))
        {
            using var client = factory.CreateClient();
            await LoginAsync(client, seed);
            await PostEntryAsync(client, seed, _requestId, HttpStatusCode.Created, 27);
            await PostEntryAsync(client, seed, secondId, HttpStatusCode.Created, 47);
            await PostEntryAsync(client, seed, _requestId, HttpStatusCode.OK, 47);
        }

        await using var db = StockFixDatabase.Open(connection);
        await seed.AssertOriginalAsync(db);
        var before = await OldMovement.ReadAsync(db, seed.ProductId);
        before.Should().HaveCount(6);
        before.Sum(m => m.Quantity).Should().Be(47);
        var ids = await db.StockMovements.Where(m => m.RequestId != null).Select(m => m.RequestId).ToArrayAsync();
        ids.Should().BeEquivalentTo(new Guid?[] { _requestId, secondId });
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(StockFixDatabase.Refresh);
        (await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM sys.columns
            WHERE object_id = OBJECT_ID('StockMovements') AND name = 'RequestId'
            """).SingleAsync()).Should().Be(0);
        (await OldMovement.ReadAsync(db, seed.ProductId)).Should().Equal(before);
        await migrator.MigrateAsync();
        await StockFixDatabase.AssertSchemaAsync(db);
        (await OldMovement.ReadAsync(db, seed.ProductId)).Should().Equal(before);
        var remaining = await db.StockMovements.CountAsync(m => m.RequestId != null);
        output.WriteLine($"Elle Down → Up, {before.Length} hareket korundu. Dolu RequestId {ids.Length} → {remaining}.");
        remaining.Should().Be(0);

        await using var restarted = new RelationalApiFactory(connection);
        using var retry = restarted.CreateClient();
        await LoginAsync(retry, seed);
        await PostEntryAsync(retry, seed, _requestId, HttpStatusCode.Created, 67);
        await seed.AssertOriginalAsync(db);
        var after = await db.StockMovements.AsNoTracking().ToListAsync();
        after.Should().HaveCount(7);
        after.Sum(m => m.Quantity).Should().Be(67);
        after.Single(m => m.RequestId == _requestId).Quantity.Should().Be(20);
        output.WriteLine($"Aynı UUID tekrarlandı. Hareket {before.Length} → {after.Count}, bakiye " +
                         $"{before.Sum(m => m.Quantity)} → {after.Sum(m => m.Quantity)}.");
    }

    private async Task FirstDeploymentAsync(string connection, StockFixDatabase seed)
    {
        await using var host = await StartAsync("B", connection, seed, cut: true);
        var client = host.Client;
        await VerifyAsync(connection, seed, "B açıldı", 7, 4);
        await AssertBalanceAsync(client, seed, 7);
        var image = await client.GetFromJsonAsync<JsonElement>($"/api/panel/stock/count-context?productId={seed.ProductId}");
        var row = image.GetProperty("rows").EnumerateArray().Single();
        row.GetProperty("productVariantId").ValueKind.Should().Be(JsonValueKind.Null);
        row.GetProperty("quantity").GetInt32().Should().Be(7);
        row.GetProperty("unknownShipmentCount").GetInt32().Should().Be(3);
        var version = image.GetProperty("version").GetString();
        version.Should().NotBeNullOrEmpty();
        const string counts = "/api/panel/stock/counts";
        var count = new { seed.ProductId, countedQuantity = 7, expectedVersion = version };
        using var same = await client.PostAsJsonAsync(counts, count);
        same.StatusCode.Should().Be(HttpStatusCode.OK);
        (await same.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(new StockBalance(seed.ProductId, null, 7));
        await VerifyAsync(connection, seed, "B hedef 7", 7, 4);

        using var legacy = await client.PostAsJsonAsync(counts, new { seed.ProductId, countedQuantity = 0 });
        legacy.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await legacy.Content.ReadAsStringAsync()).Should().Contain("stock-count-version-required");
        await VerifyAsync(connection, seed, "B sürümsüz sıfırlama reddedildi", 7, 4);

        // Sunucu, SQL COMMIT tamamlanınca ve yanıt başlamadan önce bağlantıyı keser.
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.PostAsJsonAsync(Entries, Entry(seed, _requestId)));
        var signal = await host.Process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var entry = (await VerifyAsync(connection, seed, "B commit, yanıt kayıp", 27, 5)).Single();
        signal.Should().Be($"COMMIT {entry.Id}");
        using var stale = await client.PostAsJsonAsync(counts, count);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync()).Should().Contain("stock-count-stale");
        await VerifyAsync(connection, seed, "B bayat sayım reddedildi", 27, 5);

        await SyncAsync(client, seed.AutoOrder, _cancelledAt);
        await VerifyAsync(connection, seed, "B ilk iptal", 28, 6);
    }

    private async Task<StockMovement[]> VerifyAsync(string connection, StockFixDatabase seed,
        string step, int balance, int count)
    {
        await using var db = StockFixDatabase.Open(connection);
        await seed.AssertOriginalAsync(db, count >= 6 ? _cancelledAt : null);
        var rows = await db.StockMovements.AsNoTracking().ToArrayAsync();
        output.WriteLine($"{step}. SQL bakiye {rows.Sum(m => m.Quantity)}, hareket {rows.Length}, " +
            $"dolu RequestId {rows.Count(m => m.RequestId != null)}, telafi {rows.Count(m => m.Reason == StockMovementReason.CancelReturn)}.");
        rows.Should().HaveCount(count).And.OnlyContain(m => m.LicenseId == seed.LicenseId && m.ProductId == seed.ProductId);
        rows.Sum(m => m.Quantity).Should().Be(balance);
        if (count >= 5)
        {
            var entry = rows.Single(m => m.RequestId != null);
            (entry.RequestId, entry.Quantity, entry.ProductVariantId, entry.OrderId, entry.Reason, entry.Note)
                .Should().Be(((Guid?)_requestId, 20, (Guid?)null, (Guid?)null, StockMovementReason.Entry, "Raf 1"));
        }
        var returns = rows.Where(m => m.Reason == StockMovementReason.CancelReturn).ToArray();
        returns.Length.Should().Be(count == 9 ? 2 : count >= 6 ? 1 : 0);
        if (count >= 6)
        {
            var general = returns.Single(m => m.ProductVariantId == null);
            (general.OrderId, general.Quantity, general.OccurredAt).Should().Be(((Guid?)seed.AutoOrder.Id, 1, _cancelledAt));
        }
        foreach (var old in _previous)
            rows.Single(m => m.Id == old.Id).Should().BeEquivalentTo(old);
        var inserted = rows.Where(m => !_previous.Any(old => old.Id == m.Id)).ToArray();
        _previous = rows;
        return inserted;
    }

    private async Task LegacySaleAndPullAsync(string connection, StockFixDatabase seed, HttpClient owner)
    {
        var order = seed.NewOrder(seed.VariantId);
        await SyncAsync(owner, order, null);
        var sale = (await VerifyAsync(connection, seed, "B v1 satış", 27, 7)).Single();
        (sale.OrderId, sale.ProductVariantId, sale.Reason, sale.Quantity)
            .Should().Be(((Guid?)order.Id, (Guid?)null, StockMovementReason.Sale, -1));
        await SyncAsync(owner, order, null, catalogAware: false);
        await VerifyAsync(connection, seed, "B katalog bilmeyen v1 tekrarı", 27, 7);
        await AssertBalanceAsync(owner, seed, 27);
        await using var db = StockFixDatabase.Open(connection);
        var saved = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        (saved.ProductId, saved.ProductVariantId, saved.OriginReplicaId)
            .Should().Be(((Guid?)seed.ProductId, (Guid?)seed.VariantId, (Guid?)null));

        var url = $"/api/v1/licenses/{seed.LicenseId}/stock/balances/since?since=2000-01-01T00:00:00Z&sinceId={Guid.Empty}";
        using var staff = new HttpClient { BaseAddress = owner.BaseAddress };
        await LoginAsync(staff, seed, staff: true);
        await AssertBalanceAsync(staff, seed, 27);
        (await staff.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // İlk dört satır zaten eski. İmleç yeni satışa ulaşmadan güncel toplam tek başına kanıt olmaz.
        var wait = sale.CreatedAt.AddSeconds(60) - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait + TimeSpan.FromMilliseconds(100));
        var page = await owner.GetFromJsonAsync<StockBalancePullResponse>(url);
        page!.HasMore.Should().BeFalse();
        page.CursorId.Should().Be(sale.Id);
        page.Balances.Should().BeEquivalentTo(new[]
        {
            new StockBalancePullItem(seed.ProductId, seed.VariantId, 9), new StockBalancePullItem(seed.ProductId, null, 18)
        });
        page.Balances.Sum(b => b.Quantity).Should().Be(27);
        await VerifyAsync(connection, seed, "B masaüstü sahibi 9 + 18, operatör 403", 27, 7);
    }

    private static async Task SyncAsync(HttpClient client, Order order, DateTimeOffset? cancelledAt, bool catalogAware = true)
    {
        var item = new
        {
            order.Id, order.SessionId, order.CustomerId, order.Platform, order.Username, order.DisplayName,
            order.MessageText, order.Code, order.Price, order.AddedAt, order.PrintedAt, cancelledAt,
            order.CancelReason, order.IsShippingFee, order.IsBackupPromoted, order.IsTentativeBackup
        };
        object body;
        if (catalogAware)
        {
            var linked = JsonSerializer.SerializeToNode(item, JsonSerializerOptions.Web)!.AsObject();
            linked["productId"] = order.ProductId;
            linked["productVariantId"] = order.ProductVariantId;
            body = new { orders = new[] { linked }, catalogAware };
        }
        else body = new { orders = new[] { item } };

        using var response = await client.PostAsJsonAsync($"/api/v1/licenses/{order.LicenseId}/orders/sync", body);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var echo = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Single();
        echo.GetProperty("id").GetGuid().Should().Be(order.Id);
        echo.GetProperty("productId").GetGuid().Should().Be(order.ProductId!.Value);
        echo.GetProperty("productVariantId").GetGuid().Should().Be(order.ProductVariantId!.Value);
        echo.GetProperty("cancelledAt").Deserialize<DateTimeOffset?>().Should().Be(cancelledAt);
        echo.TryGetProperty("status", out _).Should().BeFalse();
    }

    private static object Entry(StockFixDatabase seed, Guid requestId) =>
        new { seed.ProductId, quantity = 20, note = "Raf 1", requestId };

    private static async Task PostEntryAsync(HttpClient client, StockFixDatabase seed, Guid requestId,
        HttpStatusCode status, int balance)
    {
        using var result = await client.PostAsJsonAsync(Entries, Entry(seed, requestId));
        result.StatusCode.Should().Be(status);
        (await result.Content.ReadFromJsonAsync<StockBalance>()).Should().Be(new StockBalance(seed.ProductId, null, balance));
    }

    private static async Task AssertBalanceAsync(HttpClient client, StockFixDatabase seed, int quantity)
    {
        var rows = await client.GetFromJsonAsync<StockBalance[]>($"/api/panel/stock/balances?productId={seed.ProductId}");
        rows.Should().Equal(new StockBalance(seed.ProductId, null, quantity));
    }

    private static async Task LoginAsync(HttpClient client, StockFixDatabase seed, bool staff = false)
    {
        using var login = staff
            ? await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email = seed.OperatorEmail, password = seed.OperatorPassword })
            : await client.PostAsJsonAsync("/api/v1/auth/login", new { seed.Email, seed.Password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
    }

    private sealed record Server(Process Process, HttpClient Client) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            using (Process)
            {
                Process.StandardInput.Close();
                await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Process.ExitCode.Should().Be(0);
            }
        }
    }

    private static string Executable(string version) => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../obj/S24", version, "OrderDeck.LicenseServer.Tests/bin/Debug/net10.0",
        OperatingSystem.IsWindows() ? "OrderDeck.LicenseServer.Tests.exe" : "OrderDeck.LicenseServer.Tests"));

    // Sürüm hazırlığı yarıda kalırsa yalnız eksik sürümü kullanan prova atlanır.
    internal sealed class StockFixVersionsFactAttribute : FactAttribute
    {
        private readonly string[] _required;

        public StockFixVersionsFactAttribute(params string[] required)
        {
            _required = required;
            Skip = SkipReason(version => File.Exists(Executable(version)));
        }

        internal string? SkipReason(Func<string, bool> ready)
        {
            var missing = _required.Where(version => !ready(version)).ToArray();
            return missing.Length == 0 ? null : $"Eksik sürüm {string.Join(", ", missing)}. " +
                "Önce dotnet build OrderDeck.LicenseServer.Tests/TestHelpers/StockFixHosts.proj -m:1 çalıştırın.";
        }
    }

    private async Task<Server> StartAsync(string version, string connection, StockFixDatabase seed, bool cut = false)
    {
        var expected = version switch { "B" => "e72c2f58", "A" => "4c575eec", "Old" => "a0bb6f72", _ => throw new ArgumentException(version) };
        var file = Executable(version);
        var process = Process.Start(new ProcessStartInfo(file)
        {
            WorkingDirectory = Path.GetDirectoryName(file)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        })!;
        var server = new Server(process, new HttpClient());
        try
        {
            await process.StandardInput.WriteLineAsync(connection);
            await process.StandardInput.WriteLineAsync(cut ? "cut" : "keep");
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
            var parts = (line ?? "").Split(' ');
            parts.Should().HaveCount(3);
            parts[0].Should().Contain("+" + expected);
            parts[1].Should().Be(new SqlConnectionStringBuilder(connection).InitialCatalog);
            var address = new Uri(parts[2]);
            address.IsLoopback.Should().BeTrue();
            server.Client.BaseAddress = address;
            output.WriteLine($"{version} {parts[0]}, süreç {process.Id}, SQL Server {parts[1]}.");
            await using var db = StockFixDatabase.Open(connection);
            await StockFixDatabase.AssertSchemaAsync(db);
            await LoginAsync(server.Client, seed);
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }
}

public sealed class StockFixVersionDiscoveryTests
{
    [Theory]
    [InlineData(nameof(StockFixFlowTests.Yeni_UyumluEski_Yeni_TekGirisTekIptal), "B", "A")]
    [InlineData(nameof(StockFixFlowTests.UyumsuzGeriDonus_Kontrol), "B", "Old")]
    [InlineData(nameof(StockFixFlowTests.Yeni_UyumluEski_Yeni_TekGirisTekIptal), "B,A", null)]
    [InlineData(nameof(StockFixFlowTests.UyumsuzGeriDonus_Kontrol), "B,A", "Old")]
    [InlineData(nameof(StockFixFlowTests.UyumsuzGeriDonus_Kontrol), "B,Old", null)]
    [InlineData(nameof(StockFixFlowTests.Yeni_UyumluEski_Yeni_TekGirisTekIptal), "A", "B")]
    [InlineData(nameof(StockFixFlowTests.UyumsuzGeriDonus_Kontrol), "Old", "B")]
    public void Kesif_YalnizProvaninGerektirdigiSurumleriDenetler(string method, string ready, string? missing)
    {
        var fact = typeof(StockFixFlowTests).GetMethod(method)!
            .GetCustomAttribute<StockFixFlowTests.StockFixVersionsFactAttribute>()!;
        var reason = fact.SkipReason(ready.Split(',').Contains);
        if (missing is null) reason.Should().BeNull();
        else reason.Should().Contain($"Eksik sürüm {missing}.").And.Contain("StockFixHosts.proj");
    }
}
