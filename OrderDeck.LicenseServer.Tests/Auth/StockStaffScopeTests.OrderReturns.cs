using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using Xunit;
using Item = OrderDeck.LicenseServer.Tests.Controllers.Licenses.OrderSyncV2Tests.Item;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Auth;

public partial class StockStaffScopeTests
{
    /// <summary>
    /// İade planı G19 (S21): ödenmiş ve kargolanmış satışın iptalini ve iadesi işlenmiş siparişe gecikmiş yazımı taşıyan
    /// senkron ve komut yalnız sahibindir. Yalnız <c>returns</c> izni açık eleman da dokuz izni açık eleman da v1 ve v2
    /// <c>orders/sync</c> ile <c>sales/commands</c> yollarında 403 alır; sipariş, defter ve komut günlüğü değişmez.
    /// </summary>
    [Fact]
    public async Task OdenmisVeIadeliIptal_MasaustuYazimi_ElemanaKapali()
    {
        var kit = await Kit.CreateAsync(_factory);
        await kit.WithDbAsync(async db =>
            (await db.Licenses.SingleAsync(l => l.Id == kit.LicenseId)).StockCancellationEnabledAt = DateTimeOffset.UtcNow);
        var session = await kit.SeedSessionAsync(Kit.Phase.Released);
        var customer = Guid.NewGuid().ToString("N");
        var productId = await kit.SeedProductAsync();
        var shipped = await kit.SeedShipmentAsync(customer, ShipmentStatus.Shipped, 2000m, derived: true);
        var batchId = Guid.NewGuid();
        await kit.WithDbAsync(db =>
        {
            db.ReturnBatches.Add(new ReturnBatch
            {
                LicenseId = kit.LicenseId, Id = batchId, WpfCustomerId = Guid.Parse(customer),
                CreatedAt = Kit.StartedAt.AddDays(5),
            });
            return Task.CompletedTask;
        });
        async Task<Order> SoldAsync(Action<Order> shape)
        {
            var order = await kit.SeedOrderAsync(session, o =>
            {
                o.CustomerId = customer;
                o.Price = 1000m;
                o.ProductId = productId;
                o.ShipmentId = shipped.Id;
                shape(o);
            });
            await kit.SeedSaleMovementAsync(order);
            return order;
        }
        var paid = await SoldAsync(_ => { });
        var returned = await SoldAsync(o =>
        {
            o.ReturnBatchId = batchId;
            o.ReturnedAs = ReturnKind.Refund;
        });
        var orders = new[] { paid, returned };

        var returnsOnly = await LoginOperatorAsync(kit.Client, OperatorRoles.Staff, ["returns"]);
        var allNine = await LoginOperatorAsync(kit.Client, OperatorRoles.Staff);
        (await kit.ReadDbAsync(db => db.OperatorUsers.Where(o => o.Id == returnsOnly.OperatorId)
            .Select(o => o.SectionMask).SingleAsync())).Should().Be((int)PanelSection.Returns);
        (await kit.ReadDbAsync(db => db.OperatorUsers.Where(o => o.Id == allNine.OperatorId)
            .Select(o => o.SectionMask).SingleAsync())).Should().Be((int)PanelSection.All);

        var cancelledAt = Kit.StartedAt.AddDays(6);
        var items = orders.Select(o => new Item(
            o.Id, o.SessionId, o.CustomerId, o.Platform, o.Username, o.DisplayName, o.MessageText, o.Code, o.Price,
            o.AddedAt, o.PrintedAt, cancelledAt, "customer", o.IsShippingFee, o.IsBackupPromoted,
            o.IsTentativeBackup, o.ProductId, o.ProductVariantId, BaseVersion: o.SyncVersion,
            ShipmentId: o.ShipmentId)).ToArray();
        var ordersUrl = $"/api/v1/licenses/{kit.LicenseId}/orders/sync";
        (string Name, string Url, object Body)[] probes =
        [
            ("orders/sync v1", ordersUrl, new { orders = items, catalogAware = true }),
            ("orders/sync v2", ordersUrl, new
            {
                orders = items, catalogAware = true, format = 2, replicaId = kit.ReplicaId, protocol = 2, seenMode = 1,
            }),
            ("sales/commands cancel", kit.Url, kit.Cancel(Guid.NewGuid(), "customer", orders)),
        ];

        using var checks = new AssertionScope();
        foreach (var (role, token) in new[] { ("yalnız returns", returnsOnly.Token), ("dokuz izin", allNine.Token) })
        {
            using var client = WithAccess(token);
            foreach (var (name, url, body) in probes)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = JsonContent.Create(body, body.GetType()),
                };
                request.Headers.UserAgent.ParseAdd(Kit.WpfUserAgent);
                using var response = await client.SendAsync(request);
                response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "{0} ({1})", name, role);
            }
        }

        foreach (var order in orders)
        {
            var saved = await kit.OrderAsync(order.Id);
            saved.CancelledAt.Should().BeNull();
            saved.SyncVersion.Should().Be(order.SyncVersion);
            (await kit.MovementsAsync(order.Id)).Select(m => m.Quantity).Should().Equal(-1);
        }
        (await kit.LogsAsync()).Should().BeEmpty();
    }
}
