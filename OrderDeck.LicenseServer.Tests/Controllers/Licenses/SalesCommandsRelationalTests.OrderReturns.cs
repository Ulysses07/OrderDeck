using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// İade kuralı açık lisansta iptalin kargo kararı ile kargoya verme yarışı (iade planı 2026-12-16 G17), gerçek SQL Server'da.
/// İptal kararı dosyanın durumundan verir; kargoya veren üç yol (<c>shipment-decision</c> komutu, kargo adımının koşucusu ve
/// <c>decide</c>) müşterinin <c>ship</c> kilidini alır. İptal de aynı kilidi, durumu okumadan önce alır: iptal önceyse kargoya
/// veren iptali görür (türetilmiş dosyada bağı çözer), net 0; kargo önceyse iptal Shipped'i görür, kargodan sonradır, net −1.
/// Hiçbir sırada çift fark yok. Müşterinin iki açık dosyası vardır: türetilmiş <c>Held</c> ve kabul edilmiş <c>Pending</c>;
/// kargoya verme ikisini birden kargolar (U12). Sıra kancayla kurulur, rakibin kilitte beklediği SQL Server'dan okunur.
/// </summary>
public sealed partial class SalesCommandsRelationalTests
{
    [Theory]
    [InlineData("komut", "iptal önce")]
    [InlineData("komut", "sevk önce")]
    [InlineData("koşucu", "iptal önce")]
    [InlineData("koşucu", "sevk önce")]
    [InlineData("elle karar", "iptal önce")]
    [InlineData("elle karar", "sevk önce")]
    public async Task IptalYarisi_Komut_Kosucu_ElleKarar(string rakip, string sira)
    {
        var customer = RunnerSeed.NewCustomer();
        var session = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var product = await _kit.SeedProductAsync();
        await _kit.WithDbAsync(async db =>
        {
            (await db.Licenses.SingleAsync(l => l.Id == _kit.LicenseId)).StockCancellationEnabledAt =
                DateTimeOffset.UtcNow.AddHours(-1);
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = _kit.LicenseId, ProductId = product, Quantity = 5,
                Reason = StockMovementReason.Entry, OccurredAt = Kit.StartedAt, CreatedAt = Kit.StartedAt,
            });
        });
        var held = await _kit.SeedShipmentAsync(customer, ShipmentStatus.Held, 100m, derived: true,
            createdAt: Kit.StartedAt.AddHours(5));
        var pending = await _kit.SeedShipmentAsync(customer, ShipmentStatus.Pending, 100m, derived: false,
            createdAt: Kit.StartedAt.AddHours(4));
        var inHeld = await RunnerSeed.OrderAsync(_kit, session, customer, 100m, o =>
        {
            o.ProductId = product;
            o.ShipmentId = held.Id;
            o.ShipmentSetAt = Kit.StartedAt.AddHours(5);
        });
        var inPending = await RunnerSeed.OrderAsync(_kit, session, customer, 100m, o =>
        {
            o.ProductId = product;
            o.ShipmentId = pending.Id;
            o.ShipmentSetAt = Kit.StartedAt.AddHours(4);
        });
        foreach (var order in new[] { inHeld, inPending }) await _kit.SeedSaleMovementAsync(order);
        (await BalanceAsync(product)).Should().Be(3, "ön koşul: iki satış düştü");

        // Komutun hedefi kabul edilmiş dosya: iptalin K7 türetmesi onun sürümünü değiştirmez (ekranın sürümü geçerli kalır).
        var rival = await RivalAsync(rakip, customer, session, pending);
        var cancelBody = _kit.Cancel(Guid.NewGuid(), "customer", inHeld, inPending);
        var (waited, doneWhileHeld) = (false, true);
        Task<HttpResponseMessage>? cancel = null;
        Task? rivalTask = null;

        if (sira == "iptal önce")
        {
            _factory.Hook.When = CommandLogs;
            _factory.Hook.Before = async () =>
            {
                rivalTask = Task.Run(rival.Run);
                (waited, doneWhileHeld) = await LockWaitAsync(rivalTask);
                ProbeBeforeRelease();
            };
            var first = await _kit.SendAsync(cancelBody);
            first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
            rivalTask.Should().NotBeNull("kanca rakibi iptalin kaydından önce başlatmalı");
            await rivalTask!;
        }
        else
        {
            _factory.Hook.When = rival.Saves;
            _factory.Hook.Before = async () =>
            {
                cancel = Task.Run(() => _kit.SendAsync(cancelBody));
                (waited, doneWhileHeld) = await LockWaitAsync(cancel);
                ProbeBeforeRelease();
            };
            await rival.Run();
            cancel.Should().NotBeNull("kanca iptali rakibin kaydından önce başlatmalı");
            var late = await cancel!;
            late.StatusCode.Should().Be(HttpStatusCode.OK, await late.Content.ReadAsStringAsync());
        }
        await rival.Verify();

        (await _kit.ShipmentAsync(held.Id)).Status.Should().Be(ShipmentStatus.Shipped, $"{rakip}: kargoya verme iki dosyayı kargolar");
        (await _kit.ShipmentAsync(pending.Id)).Status.Should().Be(ShipmentStatus.Shipped);
        var heldOrder = await _kit.OrderAsync(inHeld.Id);
        var pendingOrder = await _kit.OrderAsync(inPending.Id);
        heldOrder.CancelledAt.Should().NotBeNull();
        pendingOrder.CancelledAt.Should().NotBeNull();
        pendingOrder.ShipmentId.Should().Be(pending.Id, "kabul edilmiş dosyada bağ kalır");
        if (sira == "iptal önce")
        {
            heldOrder.ShipmentId.Should().BeNull($"{rakip}: kargoya veren iptali görür, türetilmiş dosyada bağı çözer");
            heldOrder.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
            pendingOrder.StockCancellation.Should().Be(StockCancellation.BeforeShipment);
            foreach (var id in new[] { inHeld.Id, inPending.Id })
                (await _kit.MovementsAsync(id)).Select(m => (m.Quantity, m.Reason)).Should()
                    .Equal((-1, StockMovementReason.Sale), (1, StockMovementReason.CancelReturn));
            (await BalanceAsync(product)).Should().Be(5, $"{rakip}: önce iptal net 0");
        }
        else
        {
            heldOrder.ShipmentId.Should().Be(held.Id, $"{rakip}: ürün kolideydi, bağ kalır");
            heldOrder.StockCancellation.Should().Be(StockCancellation.AfterShipment, $"{rakip}: iptal Shipped'i okur");
            pendingOrder.StockCancellation.Should().Be(StockCancellation.AfterShipment);
            foreach (var id in new[] { inHeld.Id, inPending.Id })
                (await _kit.MovementsAsync(id)).Should().ContainSingle($"{rakip}: önce sevkte +1 yok");
            (await BalanceAsync(product)).Should().Be(3, $"{rakip}: önce sevk net −1");
        }

        _factory.Release.StillWaiting.Should().BeTrue(
            $"{rakip}, {sira}: kaybeden kilit bırakılmadan hemen önce hâlâ bekler (zaman aşımıyla dönmez)");
        doneWhileHeld.Should().BeFalse($"{rakip}, {sira}: kaybeden önce girenin kilidi bırakılmadan bitmez");
        waited.Should().BeTrue($"{rakip}, {sira}: iptal ve kargoya veren aynı ship kilidini ister");
    }

    /// <summary>Kargoya veren rakip: koşusu, kilidi tuttuğu kayıt ve sonucu.</summary>
    private sealed record Rival(Func<Task> Run, Func<Microsoft.EntityFrameworkCore.DbContext, bool> Saves, Func<Task> Verify);

    private async Task<Rival> RivalAsync(string rakip, string customer, Guid session, Shipment target)
    {
        switch (rakip)
        {
            case "komut":
            {
                Task<HttpResponseMessage>? sent = null;
                var body = _kit.ShipmentDecision(Guid.NewGuid(), target.Id, "ship-now", target.Version);
                return new Rival(
                    () => sent = _kit.SendAsync(body),
                    CommandLogs,
                    async () =>
                    {
                        var response = await sent!;
                        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
                    });
            }
            case "koşucu":
            {
                var extra = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
                var step = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 100m), customer,
                    [new(extra.Id, 100m)], s => s.Decision = PaymentShipmentStepDecision.ShipNow);
                Task<StepRunOutcome>? ran = null;
                return new Rival(
                    () => ran = RunStepAsync(step),
                    db => StepWrites(db, step),
                    async () => (await ran!).Should().Be(StepRunOutcome.Bound));
            }
            default:
            {
                var extra = await RunnerSeed.OrderAsync(_kit, session, customer, 100m);
                var step = await RunnerSeed.StepAsync(_kit, await RunnerSeed.PaymentAsync(_kit, 100m), customer,
                    [new(extra.Id, 100m)], s => RunnerSeed.Ask(s, PaymentShipmentStepReason.Threshold));
                await RunnerSeed.BindWhileAskingAsync(_kit, step);
                var asked = await RunnerSeed.LoadStepAsync(_kit, step);
                var file = await _kit.ShipmentAsync(asked.Orders.Single().BoundShipmentId!.Value);
                var input = new ShippingDecideInput(
                    PaymentShipmentStepDecision.ShipNow, asked.Version, file.Version, Guid.NewGuid(), null);
                Task<ShippingDecideReply>? decided = null;
                return new Rival(
                    () => decided = DecideStepAsync(step, input),
                    db => StepWrites(db, step),
                    async () => (await decided!).Kind.Should().Be(ShippingDecideKind.Ok));
            }
        }
    }

    /// <summary><c>decide</c>'ı DI'ın yeni bir kapsamından, sahibin panel kararı olarak çağırır.</summary>
    private async Task<ShippingDecideReply> DecideStepAsync(Guid stepId, ShippingDecideInput input)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ShippingStepDecisionService>().DecideAsync(
            _kit.LicenseId, stepId, input, new BankActor(BankDecisionActorKind.Owner, null, BankDecisionSurface.Panel),
            CancellationToken.None);
    }

    private Task<int> BalanceAsync(Guid product) => _kit.ReadDbAsync(db => db.StockMovements
        .Where(m => m.LicenseId == _kit.LicenseId && m.ProductId == product).SumAsync(m => m.Quantity));
}
