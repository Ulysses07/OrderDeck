using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

// Süreçteki bütün sayım yerlerini tutan test başka bir sınıfın sayımını engellememeli.
[CollectionDefinition(nameof(PanelStockCountLimitTests), DisableParallelization = true)]
public sealed class CountLimitCollection;

[Collection(nameof(PanelStockCountLimitTests))]
public sealed class PanelStockCountLimitTests
{
    private const int Capacity = 16;

    [Fact]
    public async Task TekilVeTamSayim_OrtakSinirDolunca_CakismaDonerVeYerlerGeriVerilir()
    {
        var gate = new CountSaveGate();
        await using var factory = new LimitedFactory(gate);
        var kit = await SalesCommandTestKit.CreateAsync(factory, SalesSyncMode.Off);
        var targets = new List<(Guid Product, Guid Variant, string Version)>();
        for (var i = 0; i <= Capacity; i++)
        {
            var (product, variant) = await kit.SeedVariantAsync();
            var image = await kit.Client.GetFromJsonAsync<JsonElement>($"/api/panel/stock/count-context?productId={product}");
            targets.Add((product, variant, image.GetProperty("version").GetString()!));
        }

        Task<HttpResponseMessage> SubmitAsync(int index, bool full)
        {
            var (productId, productVariantId, expectedVersion) = targets[index];
            var line = new { productVariantId, countedQuantity = 1 };
            return full
                ? kit.Client.PostAsJsonAsync("/api/panel/stock/full-counts", new { productId, lines = new[] { line }, expectedVersion })
                : kit.Client.PostAsJsonAsync("/api/panel/stock/counts", new { productId, productVariantId, line.countedQuantity, expectedVersion });
        }

        var held = Task.WhenAll(Enumerable.Range(0, Capacity).Select(i => SubmitAsync(i, full: i % 2 == 0)));
        try
        {
            await gate.Filled.Task.WaitAsync(TimeSpan.FromSeconds(30));
            foreach (var full in new[] { false, true })
            {
                using var response = await SubmitAsync(Capacity, full).WaitAsync(TimeSpan.FromSeconds(5));
                response.StatusCode.Should().Be(HttpStatusCode.Conflict);
                (await response.Content.ReadAsStringAsync()).Should().Contain("stock-count-conflict");
            }
            (await kit.Client.GetAsync($"/api/panel/stock/count-context?productId={targets[^1].Product}"))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            gate.Release.TrySetResult();
            await held;
        }
        (await held).Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Created);
        (await SubmitAsync(Capacity, full: true)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private sealed class LimitedFactory(CountSaveGate gate) : ApiFactory
    {
        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(gate);
    }

    private sealed class CountSaveGate : SaveChangesInterceptor
    {
        private int _arrived;
        public TaskCompletionSource Filled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<StockMovement>()
                .Any(e => e.State == EntityState.Added && e.Entity.Reason == StockMovementReason.CountAdjustment))
            {
                var slot = Interlocked.Increment(ref _arrived);
                if (slot == Capacity) Filled.TrySetResult();
                if (slot <= Capacity) await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
