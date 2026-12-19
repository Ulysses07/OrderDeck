using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tools;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Tools;

/// <summary>
/// <c>sales-sync adopt-orders --apply</c>'ın bekleyen iptali çözen yazımı ile sayım ve geri doldurma yarışları (iade planı
/// 2026-12-16 G17), gerçek SQL Server'da. Benimseme lisans (paylaşımlı) → müşteri → ürün yapısı → kargo kararı (özel) sırasını
/// izler; sayım lisans → ürün yapısı → kargo kararı (paylaşımlı) → hedefler → kısa okuma.
/// </summary>
public sealed partial class SalesSyncRelationalTests
{
    [Fact]
    public async Task V1Iptal_IlkOkumadanSonraBenimseme_KaynakYenidenOkunur()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        var replica = kit.OwnerReplicaId;
        await kit.SeedReplicaAsync(replica, DateTimeOffset.UtcNow.AddMinutes(-5));
        await kit.WithDbAsync(async db =>
        {
            (await db.WpfReplicas.SingleAsync(r => r.LicenseId == kit.LicenseId && r.ReplicaId == replica))
                .BackfillCompletedAt = DateTimeOffset.UtcNow.AddDays(-1);
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt =
                DateTimeOffset.UtcNow.AddHours(-1);
        });
        var sold = OrderSyncV2Tests.NewItem(null) with
        {
            ProductId = await kit.SeedProductAsync(), PrintedAt = Kit.StartedAt.AddMinutes(11),
        };
        await V1Async(kit, sold);
        var initial = await kit.OrderAsync(sold.Id);
        initial.OriginReplicaId.Should().BeNull();
        _factory.ShortRead.AfterSelection = async () =>
        {
            var run = await AdoptAsync(new SalesSync.AdoptOrdersArgs(kit.LicenseId, [sold.Id], replica, Apply: true));
            run.Exit.Should().Be(0, run.Output + run.Error);
            (await kit.OrderAsync(sold.Id)).SyncVersion.Should().Be(initial.SyncVersion);
        };
        await V1Async(kit, sold with { CancelledAt = Kit.StartedAt.AddHours(1), CancelReason = "customer" });
        var row = await kit.OrderAsync(sold.Id);
        row.OriginReplicaId.Should().Be(replica);
        row.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        (await kit.MovementsAsync(sold.Id)).Select(m => m.Quantity).Should().Equal(-1, 1);
    }

    [Fact]
    public async Task AdoptOrders_IlkSecimdenSonraIptal_KararBeklemez()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        var replica = kit.OwnerReplicaId;
        await kit.SeedReplicaAsync(replica, DateTimeOffset.UtcNow.AddMinutes(-5));
        await kit.WithDbAsync(async db =>
        {
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt =
                DateTimeOffset.UtcNow.AddHours(-1);
        });
        var sold = OrderSyncV2Tests.NewItem(null) with
        {
            ProductId = await kit.SeedProductAsync(), PrintedAt = Kit.StartedAt.AddMinutes(11),
        };
        await V1Async(kit, sold);
        var cancelled = sold with { CancelledAt = Kit.StartedAt.AddHours(1), CancelReason = "customer" };
        _factory.ShortRead.AfterSelection = () => V1Async(kit, cancelled);
        var args = new SalesSync.AdoptOrdersArgs(kit.LicenseId, [sold.Id], replica, Apply: true);
        var run = await AdoptAsync(args);
        run.Exit.Should().Be(0, run.Output + run.Error);
        var row = await kit.OrderAsync(sold.Id);
        row.OriginReplicaId.Should().Be(replica);
        row.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        (await kit.MovementsAsync(sold.Id)).Select(m => m.Quantity).Should().Equal(-1, 1);
    }

    /// <summary>
    /// Bekleyen <c>AwaitingLink</c> iptali (5 → 4). Kaynak atanmadan sayım farkı yazılmaz (409 <c>stock-count-stale</c>). Sayım kısa
    /// okumasına girmişken benimseme kargo kararı kilidini alamaz: 1 döner, kaynak ve karar eski hâlinde kalır. Geri doldurma aynı
    /// satırı benimsemenin seçiminden sonra alırsa eski seçimle uygulama 1 döner, öbür satırı kısmen yazmaz. Ürün yapısı kilidi
    /// alınamazsa da hiçbir şey yazılmaz. Atamadan sonra bekleme dönemindeki görüntü reddedilir; güncel görüntüyle 5 kabul edilir.
    /// </summary>
    [Fact]
    public async Task AdoptOrders_SayimVeBagYarisi()
    {
        var kit = await Kit.CreateAsync(_factory, SalesSyncMode.Off);
        var replica = kit.OwnerReplicaId;
        await kit.SeedReplicaAsync(replica, DateTimeOffset.UtcNow.AddMinutes(-5));
        var product = await kit.SeedProductAsync();
        await kit.WithDbAsync(async db =>
        {
            (await db.WpfReplicas.SingleAsync(r => r.LicenseId == kit.LicenseId && r.ReplicaId == replica))
                .BackfillCompletedAt = DateTimeOffset.UtcNow.AddDays(-1);
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt =
                DateTimeOffset.UtcNow.AddHours(-1);
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = kit.LicenseId, ProductId = product, Quantity = 5,
                Reason = StockMovementReason.Entry, OccurredAt = Kit.StartedAt, CreatedAt = Kit.StartedAt,
            });
        });
        Task<int> BalanceAsync() => kit.ReadDbAsync(db => db.StockMovements
            .Where(m => m.LicenseId == kit.LicenseId && m.ProductId == product).SumAsync(m => m.Quantity));
        Task<int> AdjustmentsAsync() => kit.ReadDbAsync(db => db.StockMovements.CountAsync(m =>
            m.LicenseId == kit.LicenseId && m.ProductId == product && m.Reason == StockMovementReason.CountAdjustment));

        var sold = OrderSyncV2Tests.NewItem(null) with { ProductId = product, PrintedAt = Kit.StartedAt.AddMinutes(11) };
        var plain = OrderSyncV2Tests.NewItem(null) with { PrintedAt = Kit.StartedAt.AddMinutes(12) };
        await V1Async(kit, sold, plain);
        var cancelled = sold with { CancelledAt = Kit.StartedAt.AddHours(1), CancelReason = "customer" };
        await V1Async(kit, cancelled);
        var waiting = await kit.OrderAsync(sold.Id);
        waiting.StockCancellation.Should().Be(StockCancellation.AwaitingLink, "ön koşul");
        (await BalanceAsync()).Should().Be(4);

        // Kaynak atanmadan sayım farkı yazılmaz.
        var waitingVersion = await CountVersionAsync(kit, product);
        await ShouldBeCountConflictAsync(await CountAsync(kit, product, 5, waitingVersion), "stock-count-stale");
        (await AdjustmentsAsync()).Should().Be(0);

        // Sayım kısa okumasına girdi: benimseme kargo kararı kilidini alamaz, hiçbir şey yazılmaz.
        (int Exit, string Output, string Error)? duringCount = null;
        _factory.ShortRead.Arm(async () => duringCount = await AdoptAsync(new SalesSync.AdoptOrdersArgs(
            kit.LicenseId, [sold.Id, plain.Id], replica, Apply: true)));
        await ShouldBeCountConflictAsync(await CountAsync(kit, product, 5, waitingVersion), "stock-count-stale");
        duringCount.Should().NotBeNull("kanca benimsemeyi sayımın kısa okumasından önce koşturmalı");
        duringCount!.Value.Exit.Should().Be(1, duringCount.Value.Output + duringCount.Value.Error);
        duringCount.Value.Error.Should().Contain("yeniden çalıştır");
        await ShouldBeUnchangedAsync();

        // Ürün yapısı kilidi alınamaz: kaynak ve karar eski hâlinde.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            (await new ProductStructureLock(db).AcquireAsync(kit.LicenseId, product, ProductLockMode.Exclusive, default))
                .Should().BeTrue();
            (await AdoptAsync(new SalesSync.AdoptOrdersArgs(kit.LicenseId, [sold.Id, plain.Id], replica, Apply: true)))
                .Exit.Should().Be(1);
            await tx.RollbackAsync();
        }
        await ShouldBeUnchangedAsync();

        // Geri doldurma aynı satırı seçimden sonra alır: eski seçimle uygulama 1 döner, öbür satır yazılmaz.
        _factory.BeforeTransaction.Arm(async () =>
        {
            using var response = await kit.SendToAsync($"/api/v1/licenses/{kit.LicenseId}/sales/backfill",
                SalesBackfillTests.Body(replica, [], [cancelled], [], catalogAware: true));
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        });
        var lost = await AdoptAsync(new SalesSync.AdoptOrdersArgs(kit.LicenseId, [sold.Id, plain.Id], replica, Apply: true));
        lost.Exit.Should().Be(1, lost.Output + lost.Error);
        lost.Output.Should().NotContain("UYGULANDI");
        var filled = await kit.OrderAsync(sold.Id);
        filled.OriginReplicaId.Should().Be(replica, "geri doldurma kazandı");
        filled.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
        (await kit.MovementsAsync(sold.Id)).Select(m => (m.Quantity, m.Reason)).Should()
            .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
        (await kit.OrderAsync(plain.Id)).OriginReplicaId.Should().BeNull("başka satır kısmen yazılmaz");
        (await BalanceAsync()).Should().Be(5);

        // Atamadan sonra eski görüntü reddedilir; güncel görüntüyle 5 kabul edilir.
        await ShouldBeCountConflictAsync(await CountAsync(kit, product, 5, waitingVersion), "stock-count-stale");
        using (var accepted = await CountAsync(kit, product, 5, await CountVersionAsync(kit, product)))
            accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        (await AdjustmentsAsync()).Should().Be(0);
        (await BalanceAsync()).Should().Be(5);

        async Task ShouldBeUnchangedAsync()
        {
            var order = await kit.OrderAsync(sold.Id);
            order.OriginReplicaId.Should().BeNull();
            order.StockCancellation.Should().Be(StockCancellation.AwaitingLink);
            order.SyncVersion.Should().Be(waiting.SyncVersion);
            (await kit.OrderAsync(plain.Id)).OriginReplicaId.Should().BeNull();
            (await kit.MovementsAsync(sold.Id)).Should().ContainSingle();
            (await BalanceAsync()).Should().Be(4);
            (await AdjustmentsAsync()).Should().Be(0);
        }
    }

    private static async Task<string> CountVersionAsync(Kit kit, Guid product)
    {
        using var response = await kit.Client.GetAsync($"/api/panel/stock/count-context?productId={product}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetString()!;
    }

    /// <summary>Eksensiz ürünün geneline tekil sayım.</summary>
    private static Task<HttpResponseMessage> CountAsync(Kit kit, Guid product, int counted, string version) =>
        kit.Client.PostAsJsonAsync("/api/panel/stock/counts", new
        {
            productId = product, productVariantId = (Guid?)null, countedQuantity = counted, expectedVersion = version,
        });

    private static async Task ShouldBeCountConflictAsync(HttpResponseMessage response, string title)
    {
        using (response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
            (await Kit.ProblemAsync(response)).GetProperty("title").GetString().Should().Be(title);
        }
    }

    /// <summary>Sayımın ayrı bağlantıdaki kısa okumasının (Serializable) ilk sorgusundan hemen önce gövdeyi bir kez koşturur.</summary>
    private sealed class ShortReadHook : DbCommandInterceptor
    {
        public Func<Task>? AfterSelection { get; set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (AfterSelection is { } after && command.Transaction is not null
                && command.CommandText.Contains("FROM [Orders]", StringComparison.Ordinal))
            {
                AfterSelection = null;
                await after();
            }
            return result;
        }

        private Func<Task>? _before;
        private int _running;

        public void Arm(Func<Task> before) => Volatile.Write(ref _before, before);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.Transaction?.IsolationLevel == IsolationLevel.Serializable
                && command.CommandText.Contains("FROM [Products]", StringComparison.Ordinal)
                && Volatile.Read(ref _before) is not null
                && Interlocked.CompareExchange(ref _running, 1, 0) == 0)
            {
                try
                {
                    if (Interlocked.Exchange(ref _before, null) is { } before) await before();
                }
                finally
                {
                    Volatile.Write(ref _running, 0);
                }
            }
            return result;
        }
    }

    /// <summary>Sıradaki SQL işleminin başlangıcından hemen önce gövdeyi bir kez koşturur; yeniden girmez.</summary>
    private sealed class BeforeTransactionHook : DbTransactionInterceptor
    {
        private Func<Task>? _before;
        private int _running;

        public void Arm(Func<Task> before) => Volatile.Write(ref _before, before);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _before) is not null && Interlocked.CompareExchange(ref _running, 1, 0) == 0)
            {
                try
                {
                    if (Interlocked.Exchange(ref _before, null) is { } before) await before();
                }
                finally
                {
                    Volatile.Write(ref _running, 0);
                }
            }
            return result;
        }
    }
}
