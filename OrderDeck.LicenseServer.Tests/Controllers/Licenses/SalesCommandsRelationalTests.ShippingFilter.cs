using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.CustomerSync;
using Xunit;
using Kit = OrderDeck.LicenseServer.Tests.Controllers.Licenses.SalesCommandTestKit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Kargo bağının tek süzgeci (<see cref="ShippingOrderFilter"/>) ile <c>attach-shipment</c>'ın SQL süzgecinin
/// (<c>SalesCommandScope.LoadAttachCandidatesAsync</c>) eşdeğerliği gerçek SQL Server'da (banka havalesi spec'i 2026-10-10 §4.6.2 H3/H4;
/// S3d planı Görev 3, Karar 10). SQL süzgeci değişmez; koşucu, <c>candidates</c> ve <c>decide</c> bellekteki süzgeci okur. Matristeki
/// siparişlerde (müşterisi asıl kaydın GUID'li Id'siyle saklanmış) ikisinin bağlanabilir kümesi çağıranın kendi yayını yokken aynıdır
/// (süzgeçte "kendi yayın" kavramı yok); kopya Id'siyle saklanmış siparişte ve GUID'siz Id'nin harf farkında ayrılırlar (süzgecin
/// özeti). Eşdeğerlik attach'ın kendi kuralıyla kanıtlanır: süzgecin bağlanabilir kümesi işaretsiz attach'ın <c>expected</c>'i olur.
/// </summary>
public sealed partial class SalesCommandsRelationalTests
{
    /// <summary>
    /// Matris: devredilmiş, canlı, devrediliyor, iptal, başka dosyaya bağlı, geçici yedek, kaynaksız, yayınsız, kargo ücreti satırı ve
    /// başka müşterinin siparişi; çağıranın kendi yayını yok. Süzgeç satırları veritabanından okur, müşteriyi asıl kayda çözer ve
    /// sınıflar. Bağlanabilir kümeden bir eleman eksik gönderilen attach 409 <c>stale</c> alır ve güncel küme süzgecinkidir (hiçbir şey
    /// yazılmaz); kümenin tamamı 200 ile bağlanır, <c>changed</c> kümenin kendisidir, öbür satırlar değişmez.
    /// </summary>
    [Fact]
    public async Task Suzgecin_baglanabilir_kumesi_attach_adaylariyla_ayni()
    {
        var customer = Guid.NewGuid().ToString("N");
        var released = await _kit.SeedSessionAsync(Kit.Phase.Released);
        var live = await _kit.SeedSessionAsync(Kit.Phase.Live);
        var handingOver = await _kit.SeedSessionAsync(Kit.Phase.HandingOver);
        var shipped = await _kit.SeedShipmentAsync(customer, ShipmentStatus.Shipped, 100m, derived: true);
        var matrix = new Dictionary<string, Order>
        {
            ["devredilmiş"] = await _kit.SeedOrderAsync(released, o => o.CustomerId = customer),
            ["canlı"] = await _kit.SeedOrderAsync(live, o => o.CustomerId = customer),
            ["devrediliyor"] = await _kit.SeedOrderAsync(handingOver, o => o.CustomerId = customer),
            ["iptal"] = await _kit.SeedOrderAsync(released, o =>
            {
                o.CustomerId = customer;
                o.CancelledAt = Kit.StartedAt.AddHours(3);
                o.CancelReason = "customer";
            }),
            ["bağlı"] = await _kit.SeedOrderAsync(released, o => { o.CustomerId = customer; o.ShipmentId = shipped.Id; }),
            ["yedek"] = await _kit.SeedOrderAsync(released, o => { o.CustomerId = customer; o.IsTentativeBackup = true; }),
            ["kaynaksız"] = await _kit.SeedOrderAsync(released, o => { o.CustomerId = customer; o.OriginReplicaId = null; }),
            ["yayınsız"] = await _kit.SeedOrderAsync(null, o => o.CustomerId = customer),
            ["ücret satırı"] = await _kit.SeedOrderAsync(released, o =>
            {
                o.CustomerId = customer;
                o.IsShippingFee = true;
                o.Price = 80m;
                o.PrintedAt = null;
            }),
            ["başka müşteri"] = await _kit.SeedOrderAsync(released),
        };

        var verdicts = await ClassifyFromDbAsync(customer, matrix.Values.Select(o => o.Id).ToList());
        var bindable = matrix.Values
            .Where(o => verdicts[o.Id] == ShippingOrderVerdict.Bindable)
            .OrderBy(o => o.Id)
            .ToList();

        var stale = await _kit.SendAsync(_kit.AttachShipment(Guid.NewGuid(), customer, Guid.NewGuid(), bindable.Skip(1)));

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync());
        var problem = await Kit.ProblemAsync(stale);
        problem.GetProperty("title").GetString().Should().Be("stale");
        problem.GetProperty("candidates").EnumerateArray()
            .Select(c => (c.GetProperty("orderId").GetGuid(), c.GetProperty("version").GetInt32()))
            .Should().BeEquivalentTo(
                bindable.Select(o => (o.Id, o.SyncVersion)), "attach'ın aday kümesi süzgecin bağlanabilir kümesidir");
        (await _kit.LogsAsync()).Should().BeEmpty("reddedilen attach yazmaz");

        var proposed = Guid.NewGuid();
        var reply = await Kit.ReadAsync(await SendOkAsync(_kit.AttachShipment(Guid.NewGuid(), customer, proposed, bindable)));

        reply.Result.GetProperty("shipmentId").GetGuid().Should().Be(proposed);
        reply.Result.GetProperty("changed").EnumerateArray().Select(e => e.GetGuid())
            .Should().BeEquivalentTo(bindable.Select(o => o.Id), "bağlananlar süzgecin bağlanabilir kümesidir");
        foreach (var (vaka, order) in matrix)
        {
            var saved = await _kit.OrderAsync(order.Id);
            if (verdicts[order.Id] == ShippingOrderVerdict.Bindable)
                saved.Should().BeEquivalentTo(new { ShipmentId = (Guid?)proposed, SyncVersion = 2 }, vaka);
            else
                saved.Should().BeEquivalentTo(new { order.ShipmentId, SyncVersion = 1 }, vaka);
        }
        bindable.Select(o => o.Id).Should().BeEquivalentTo(
            [matrix["devredilmiş"].Id, matrix["ücret satırı"].Id],
            "matrisin bağlanabilir satırları devredilmiş sipariş ve ücret satırıdır "
            + "(iki süzgeç birlikte daralsa test boşa geçmesin)");
    }

    /// <summary>
    /// Süzgecin çağıranları gibi: siparişleri ve yayınlarını bu lisanstan okur, müşteriyi asıl kayda çözer
    /// (<see cref="CustomerIdResolver.CanonicalHexOfAsync"/>) ve <see cref="ShippingOrderFilter.Classify"/>'la sınıflar.
    /// </summary>
    private async Task<Dictionary<Guid, ShippingOrderVerdict>> ClassifyFromDbAsync(string customer, List<Guid> orderIds)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var licenseId = _kit.LicenseId;
        var orders = await db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && orderIds.Contains(o.Id))
            .ToListAsync();
        var sessionIds = orders.Where(o => o.SessionId != null).Select(o => o.SessionId!.Value).Distinct().ToList();
        var sessions = await db.StreamSessions.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && sessionIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id);
        var canonical = await scope.ServiceProvider.GetRequiredService<CustomerIdResolver>()
            .CanonicalHexOfAsync(licenseId, orders.Select(o => o.CustomerId), default);
        var customers = new HashSet<string>(StringComparer.Ordinal) { customer };

        var verdicts = orders.ToDictionary(
            o => o.Id,
            o => ShippingOrderFilter.Classify(
                o, o.SessionId is { } sessionId ? sessions.GetValueOrDefault(sessionId) : null, canonical[o.CustomerId],
                customers));
        verdicts.Keys.Should().BeEquivalentTo(orderIds, "matrisin her siparişi okunur");
        return verdicts;
    }
}
