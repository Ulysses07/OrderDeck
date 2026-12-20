using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Stock;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Stock;

/// <summary>
/// İptalin kargo kararı (iade planı 2026-12-16 G14), saf kural. Yalnız iade kuralı açılmış lisansta çağrılır; damga
/// boşken yazıcılar kararı hiç sormaz. Kabul edilmiş birleşik durumdan karar verilir: ilk iptal güncel kanıtla sınıflanır,
/// verilmiş karar sabittir, bekleyen karar yeni kanıtla çözülür, geri alma kararı temizler.
/// </summary>
public sealed class StockCancellationPolicyTests
{
    private static readonly DateTimeOffset CancelledAt = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    private static Order Cancelled(Guid? shipmentId = null, Guid? origin = null, StockCancellation? decision = null) => new()
    {
        Id = Guid.NewGuid(),
        LicenseId = Guid.NewGuid(),
        CancelledAt = CancelledAt,
        ShipmentId = shipmentId,
        OriginReplicaId = origin,
        StockCancellation = decision,
    };

    /// <summary>İlk iptal: bağlı dosya bulunduysa yalnız Shipped kargodan sonradır; dosya eksikse kargo beklenir;
    /// bağsızlık ancak kaynak kopya ya da yetkili bağ birimiyle bilinir, eksik v1 alanı kanıt değildir.</summary>
    [Fact]
    public void IlkIptal_KanitaGoreSiniflanir()
    {
        var link = Guid.NewGuid();
        var origin = Guid.NewGuid();

        StockCancellationPolicy.Decide(Cancelled(link), false, false, ShipmentStatus.Shipped)
            .Should().Be(StockCancellation.AfterShipment);
        foreach (var open in new[] { ShipmentStatus.Pending, ShipmentStatus.Held, ShipmentStatus.RecipientPays })
            StockCancellationPolicy.Decide(Cancelled(link), false, false, open)
                .Should().Be(StockCancellation.BeforeShipment, open.ToString());
        StockCancellationPolicy.Decide(Cancelled(link, origin), false, true, null)
            .Should().Be(StockCancellation.AwaitingShipment, "kargo kimliği var, aynı lisansın dosyası yok");
        StockCancellationPolicy.Decide(Cancelled(origin: origin), false, false, null)
            .Should().Be(StockCancellation.BeforeShipment, "kaynak kopya bağın bilindiğini söyler");
        StockCancellationPolicy.Decide(Cancelled(), false, true, null)
            .Should().Be(StockCancellation.BeforeShipment, "yetkili bağ birimi bağsızlığı kanıtladı");
        StockCancellationPolicy.Decide(Cancelled(), false, false, null)
            .Should().Be(StockCancellation.AwaitingLink, "eksik v1 alanı bağsızlık kanıtı değildir");
    }

    /// <summary>Panelden doğan siparişin kopyası <see cref="Guid.Empty"/>'dir (PM kararı 4): bilinen bağdır, bekleyen
    /// karar değil.</summary>
    [Fact]
    public void PaneldenDoganSiparis_BilinenBagdir()
    {
        StockCancellationPolicy.Decide(Cancelled(origin: Guid.Empty), false, false, null)
            .Should().Be(StockCancellation.BeforeShipment);
        StockCancellationPolicy.Decide(Cancelled(origin: Guid.Empty, decision: StockCancellation.AwaitingLink),
                true, false, null)
            .Should().Be(StockCancellation.BeforeShipment, "bekleyen karar da çözülür");
    }

    /// <summary>Önceden kabul edilmiş iptalde verilmiş karar sabittir: sonradan Shipped olan dosya kargo öncesi kararı
    /// değiştirmez. Kural açılmadan kabul edilmiş sınıfsız iptal de boş kalır (geçmiş atlanır).</summary>
    [Fact]
    public void VerilmisKarar_ve_EskiIptal_Sabittir()
    {
        var link = Guid.NewGuid();
        StockCancellationPolicy.Decide(Cancelled(link, decision: StockCancellation.BeforeShipment),
                true, false, ShipmentStatus.Shipped)
            .Should().Be(StockCancellation.BeforeShipment);
        StockCancellationPolicy.Decide(Cancelled(link, decision: StockCancellation.AfterShipment),
                true, true, ShipmentStatus.Pending)
            .Should().Be(StockCancellation.AfterShipment);
        StockCancellationPolicy.Decide(Cancelled(link), true, true, ShipmentStatus.Shipped)
            .Should().BeNull("kural öncesi sınıfsız iptal toplu düzeltilmez");
        StockCancellationPolicy.Decide(Cancelled(origin: Guid.NewGuid()), true, false, null).Should().BeNull();
    }

    /// <summary>Bekleyen karar yeni kanıtla çözülür; kanıt yoksa bekler. Bağ gelip dosya eksikse
    /// <see cref="StockCancellation.AwaitingShipment"/>'a geçer.</summary>
    [Fact]
    public void BekleyenKarar_YeniKanitlaCozulur()
    {
        var link = Guid.NewGuid();
        StockCancellationPolicy.Decide(Cancelled(decision: StockCancellation.AwaitingLink), true, false, null)
            .Should().Be(StockCancellation.AwaitingLink);
        StockCancellationPolicy.Decide(Cancelled(origin: Guid.NewGuid(), decision: StockCancellation.AwaitingLink),
                true, false, null)
            .Should().Be(StockCancellation.BeforeShipment);
        StockCancellationPolicy.Decide(Cancelled(link, decision: StockCancellation.AwaitingLink), true, false, null)
            .Should().Be(StockCancellation.AwaitingShipment);
        StockCancellationPolicy.Decide(Cancelled(link, decision: StockCancellation.AwaitingShipment),
                true, false, ShipmentStatus.Shipped)
            .Should().Be(StockCancellation.AfterShipment);
        StockCancellationPolicy.Decide(Cancelled(link, decision: StockCancellation.AwaitingShipment),
                true, false, ShipmentStatus.Held)
            .Should().Be(StockCancellation.BeforeShipment);
    }

    /// <summary>Geri alma kararı temizler; iptalsiz siparişin kararı yoktur.</summary>
    [Fact]
    public void GeriAlma_KarariTemizler()
    {
        var uncancelled = Cancelled(decision: StockCancellation.AfterShipment);
        uncancelled.CancelledAt = null;
        StockCancellationPolicy.Decide(uncancelled, true, true, ShipmentStatus.Shipped).Should().BeNull();
        StockCancellationPolicy.Decide(new Order { Id = Guid.NewGuid() }, false, false, null).Should().BeNull();
    }
}
