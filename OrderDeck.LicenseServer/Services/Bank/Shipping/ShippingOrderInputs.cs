using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// Kargo bağı süzgecinin (<see cref="ShippingOrderFilter.Classify"/>) veritabanından gelen girdileri: siparişlerin yayınları ve asıl
/// kaydın adım anahtarı biçimi. Koşucunun satır sınıfı (<c>PaymentShipmentStepRunner.Sort</c>) ve <see cref="ShortageTracker"/>'ın
/// bekleyen bağ okuması (S3d kontrolcü kararı 6) aynı girdileri buradan alır: ayrı yazılan girdi süzgecin sonucunu ayrıştırırdı.
/// </summary>
internal static class ShippingOrderInputs
{
    /// <summary>Siparişlerin yayınları, bu lisanstan, izlemesiz.</summary>
    public static async Task<IReadOnlyDictionary<Guid, StreamSession>> SessionsAsync(
        LicenseDbContext db, Guid licenseId, IEnumerable<Order> orders, CancellationToken ct)
    {
        var ids = orders.Where(o => o.SessionId is not null).Select(o => o.SessionId!.Value).Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<Guid, StreamSession>();
        return await db.StreamSessions.AsNoTracking()
            .Where(s => s.LicenseId == licenseId && ids.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);
    }

    /// <summary>Asıl kaydın adım anahtarı biçimi: GUID'li kayıt küçük harf "N", GUID'siz yerel müşteri ham.</summary>
    public static string KeyOf(string customer) =>
        PaymentPersonKey.TryParseGuid(customer, out var id) ? id.ToString("N") : customer;
}
