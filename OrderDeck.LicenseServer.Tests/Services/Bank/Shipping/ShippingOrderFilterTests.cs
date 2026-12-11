using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// Kargo bağının tek sipariş süzgeci (<see cref="ShippingOrderFilter"/>; banka havalesi spec'i 2026-10-10 §4.6.2 H3/H4, §4.6.1-4;
/// S3d planı Görev 3, Karar 10). Saf: sipariş, yayın ve müşterinin asıl kaydı bellekte kurulur, veritabanı yok. Taban satır
/// bağlanabilir (bağsız, iptalsiz, yedek değil, kaynaklı, devredilmiş yayında, asıl kaydı beklenen kümede); her vaka tabandan
/// sapanı söyler. <c>attach-shipment</c>'ın SQL süzgeciyle eşdeğerliği (ilişkisel testin matrisi için; ayrıldıkları iki durum
/// süzgecin özetinde) gerçek SQL Server'da (<c>SalesCommandsRelationalTests.Suzgecin_baglanabilir_kumesi_attach_adaylariyla_ayni</c>).
/// </summary>
public sealed class ShippingOrderFilterTests
{
    private static readonly DateTimeOffset StartedAt = new(2026, 11, 2, 20, 0, 0, TimeSpan.FromHours(3));

    /// <summary>
    /// Devredilmiş yayının siparişi bağlanabilir; canlı ya da devrediliyor yayınınki <c>Live</c> (bağ devirde). İptal, başka dosyaya
    /// bağlı, geçici yedek, kaynaksız (<c>OriginReplicaId</c> boş), yayınsız (<c>SessionId</c> boş) ya da yayını bulunmayan, asıl kaydı
    /// kümede olmayan ve bulunmayan sipariş düşme nedeniyle döner; verilen yayın satırı başka yayının ya da başka lisansınsa yayın
    /// bilinmiyor sayılır. Kargo ücreti satırı bağlanabilir. Müşteri asıl kayıttan sınanır: kopya Id'siyle saklanmış sipariş düşmez,
    /// GUID'li asıl kaydın büyük harfli yazımı da kümededir; GUID'siz yerel müşteri ham ve ordinal sınanır (kilit adının kuralı, Karar
    /// 11): aynı yazımı bağlanabilir, harfi farklı yazımı başka müşteridir. Birden çok neden tutarsa ilki döner (iptal başka dosyada
    /// ve kişiden çıkmış olsa da iptaldir).
    /// </summary>
    [Theory]
    [InlineData("devredilmiş")]
    [InlineData("canlı")]
    [InlineData("devrediliyor")]
    [InlineData("iptal")]
    [InlineData("başka dosyada")]
    [InlineData("yedek")]
    [InlineData("OriginReplicaId boş")]
    [InlineData("SessionId boş")]
    [InlineData("yayını bulunmayan")]
    [InlineData("yayın satırı başka yayının")]
    [InlineData("yayın satırı başka lisansın")]
    [InlineData("asıl kaydı kümede olmayan")]
    [InlineData("kopya Id'li, asıl kaydı kümede")]
    [InlineData("asıl kaydı büyük harfli")]
    [InlineData("GUID'siz yerel müşteri")]
    [InlineData("GUID'siz, harfi farklı")]
    [InlineData("bulunmayan")]
    [InlineData("ücret satırı")]
    [InlineData("iptal, başka dosyada ve kişiden çıkmış")]
    public void Suzgec_siniflari(string vaka)
    {
        var customer = Guid.NewGuid().ToString("N");
        var customers = new HashSet<string>(StringComparer.Ordinal) { customer };
        // GUID olmayan yerel müşteri Id'si: "N" biçimine uymaz, asıl kayda çözülmez, ham kalır.
        var localCustomer = $"yerel-{Guid.NewGuid():N}";
        var licenseId = Guid.NewGuid();
        var session = new StreamSession
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            StartedAt = StartedAt,
            EndedAt = StartedAt.AddHours(2),
            ReleasedAt = StartedAt.AddHours(2),
            UpdatedAt = StartedAt.AddHours(2),
            OwnerReplicaId = Guid.NewGuid(),
        };
        var order = new Order
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            SessionId = session.Id,
            CustomerId = customer,
            Price = 100m,
            AddedAt = StartedAt.AddMinutes(10),
            PrintedAt = StartedAt.AddMinutes(11),
            UpdatedAt = StartedAt.AddMinutes(11),
            SyncVersion = 1,
            OriginReplicaId = session.OwnerReplicaId,
        };
        Order? subject = order;
        StreamSession? sessionOf = session;
        string? canonical = customer;

        ShippingOrderVerdict expected;
        switch (vaka)
        {
            case "devredilmiş":
                expected = ShippingOrderVerdict.Bindable;
                break;
            case "canlı":
                session.EndedAt = null;
                session.ReleasedAt = null;
                expected = ShippingOrderVerdict.Live;
                break;
            case "devrediliyor":
                session.ReleasedAt = null;
                expected = ShippingOrderVerdict.Live;
                break;
            case "iptal":
                order.CancelledAt = StartedAt.AddHours(3);
                order.CancelReason = "customer";
                expected = ShippingOrderVerdict.Cancelled;
                break;
            case "başka dosyada":
                order.ShipmentId = Guid.NewGuid();
                expected = ShippingOrderVerdict.BoundElsewhere;
                break;
            case "yedek":
                order.IsTentativeBackup = true;
                expected = ShippingOrderVerdict.Backup;
                break;
            case "OriginReplicaId boş":
                order.OriginReplicaId = null;
                expected = ShippingOrderVerdict.UnknownOrigin;
                break;
            case "SessionId boş":
                order.SessionId = null;
                sessionOf = null;
                expected = ShippingOrderVerdict.UnknownOrigin;
                break;
            case "yayını bulunmayan":
                sessionOf = null;
                expected = ShippingOrderVerdict.UnknownOrigin;
                break;
            case "yayın satırı başka yayının":
                session.Id = Guid.NewGuid();
                expected = ShippingOrderVerdict.UnknownOrigin;
                break;
            case "yayın satırı başka lisansın":
                session.LicenseId = Guid.NewGuid();
                expected = ShippingOrderVerdict.UnknownOrigin;
                break;
            case "asıl kaydı kümede olmayan":
                order.CustomerId = Guid.NewGuid().ToString("N");
                canonical = order.CustomerId;
                expected = ShippingOrderVerdict.OtherCustomer;
                break;
            case "kopya Id'li, asıl kaydı kümede":
                order.CustomerId = Guid.NewGuid().ToString("N");
                expected = ShippingOrderVerdict.Bindable;
                break;
            case "asıl kaydı büyük harfli":
                order.CustomerId = customer.ToUpperInvariant();
                canonical = order.CustomerId;
                expected = ShippingOrderVerdict.Bindable;
                break;
            case "GUID'siz yerel müşteri":
                customers.Clear();
                customers.Add(localCustomer);
                order.CustomerId = localCustomer;
                canonical = localCustomer;
                expected = ShippingOrderVerdict.Bindable;
                break;
            case "GUID'siz, harfi farklı":
                customers.Clear();
                customers.Add(localCustomer);
                order.CustomerId = localCustomer.ToUpperInvariant();
                canonical = order.CustomerId;
                expected = ShippingOrderVerdict.OtherCustomer;
                break;
            case "bulunmayan":
                subject = null;
                sessionOf = null;
                canonical = null;
                expected = ShippingOrderVerdict.Missing;
                break;
            case "ücret satırı":
                order.IsShippingFee = true;
                order.Price = 80m;
                order.PrintedAt = null;
                expected = ShippingOrderVerdict.Bindable;
                break;
            case "iptal, başka dosyada ve kişiden çıkmış":
                order.CancelledAt = StartedAt.AddHours(3);
                order.ShipmentId = Guid.NewGuid();
                order.CustomerId = Guid.NewGuid().ToString("N");
                canonical = order.CustomerId;
                expected = ShippingOrderVerdict.Cancelled;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(vaka), vaka, null);
        }

        ShippingOrderFilter.Classify(subject, sessionOf, canonical, customers).Should().Be(expected, vaka);
    }
}
