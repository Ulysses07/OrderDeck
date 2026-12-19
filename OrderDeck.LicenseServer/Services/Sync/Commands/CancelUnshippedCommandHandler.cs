using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;

namespace OrderDeck.LicenseServer.Services.Sync.Commands;

/// <summary>
/// <c>cancel-unshipped</c> komutu — kişinin kargoya çıkmamış satırlarının toplu iptali (plan 2026-12-18 D11, tasarım §6
/// "Toplu iptalin sunucu yolu"). Yük <c>{customerId, items, reason}</c>; <c>expected</c> her satırın sürümünü taşır.
/// <list type="bullet">
///   <item><b>Müşteri</b> istemcinin gönderdiği ham kimliktir (en çok <see cref="MaxCustomerIdLength"/> karakter); asıl
///   kayıt komut uygulanırken çözülür (<c>add-sale</c> gibi): iki deneme arasında müşteri birleştirilse de tekrar aynı
///   özeti üretir.</item>
///   <item><b>Satırlar</b> en az bir, en çok <see cref="UnshippedCancellation.MaxOrders"/>; tekilleştirilir ve sıralanır.
///   <b>Neden</b> <c>cancel</c>'ınkiyle aynı sınırda (<see cref="CancelCommandHandler.MaxReasonLength"/>).</item>
/// </list>
///
/// <para><b>Uygulama</b>, servisin işleminde ve bu sırayla; hepsi ya da hiçbiri:</para>
/// <list type="number">
///   <item><b>Kişi</b>: müşterinin asıl kaydı ve ona yönlenen kopyaları (<see cref="CustomerIdResolver"/>).</item>
///   <item><b>Kilit</b>: asıl kaydın <c>ship:{lisans}:{müşteri}</c> işlem kilidi
///   (<see cref="SalesCommandLock.ShipmentResource"/>) — <c>shipment-decision</c>, <c>attach-shipment</c> ve banka
///   havalesinin kargo adımıyla aynı ad. Kişinin asıl ve kopya kayıtları tek asıl kayda çözülür, ad tektir. Kargo kararı
///   ve toplu iptal aynı müşteride sırayla koşar: dosyanın durumu kilit altında okunduktan sonra değişemez.</item>
///   <item><b>Siparişler</b> kilitten SONRA izlenerek yüklenir. Lisansta olmayan ya da kişiye (asıl ve kopya kayıtları)
///   ait olmayan satır 409 <c>selection-changed</c>.</item>
///   <item><b>Görünürlük</b> (<see cref="SalesCommandScope.EnsureReleasedAsync"/>: canlı, devrediliyor ya da yayınsız
///   satır 409 <c>session-live</c>) ve <b>beklenen sürüm</b> (<see cref="SalesCommandScope.EnsureExpectedVersions"/>:
///   409 <c>stale</c>).</item>
///   <item><b>Bağlı dosyalar</b> izlenerek yüklenir (K7 türetmesi aynı nesneleri yazar); her satıra
///   <see cref="UnshippedCancellation.IsEligible"/> (kartın okumasıyla aynı kural, D10). Biri bile uymazsa 409
///   <c>selection-changed</c>: seçim bu arada kargoya çıkmış, iptal edilmiş ya da değişmiştir.</item>
///   <item><b>Birim değişikliği</b> <c>cancel</c> ile aynıdır (<see cref="CancelCommandHandler.Apply"/>): iptal alanları
///   sunucu anıyla, kargo bağı kalır. Dosya türetmesini (K7) ve stok defterini (+1) servis yazar; defterin ürün kilitleri
///   müşteri kilidinden sonra alınır (S10 sırası).</item>
/// </list>
/// Yayın dışı satış kapısına bakmaz: eski masaüstüyle de çalışır. Bildirim yok.
/// </summary>
public sealed class CancelUnshippedCommandHandler : ISalesCommandHandler
{
    public const string KindName = "cancel-unshipped";

    /// <summary><c>Orders.CustomerId</c> kolonunun uzunluğu.</summary>
    public const int MaxCustomerIdLength = 64;

    private readonly CustomerIdResolver _customerIds;

    public CancelUnshippedCommandHandler(CustomerIdResolver customerIds) => _customerIds = customerIds;

    public string Kind => KindName;

    /// <summary>Kanonik yük: ham müşteri kimliği, tekil ve sıralı satırlar, neden.</summary>
    public sealed record Payload(string CustomerId, IReadOnlyList<Guid> Items, string Reason);

    private sealed record Body(string? CustomerId, List<Guid>? Items, string? Reason);

    public bool TryParse(
        JsonElement payload,
        IReadOnlyList<SalesCommandExpected> expected,
        [NotNullWhen(true)] out ISalesCommand? command,
        [NotNullWhen(false)] out string? error)
    {
        command = null;
        if (!SalesCommandPayload.TryRead<Body>(payload, out var body, out error)) return false;
        if (string.IsNullOrWhiteSpace(body.CustomerId) || body.CustomerId.Length > MaxCustomerIdLength)
        {
            error = $"customerId boş olamaz, en çok {MaxCustomerIdLength} karakter.";
            return false;
        }
        if (body.Items is { Count: > UnshippedCancellation.MaxOrders })
        {
            error = $"items en çok {UnshippedCancellation.MaxOrders} sipariş taşır.";
            return false;
        }
        if (!SalesCommandPayload.TryReadItems(body.Items, out var items, out error)) return false;
        if (string.IsNullOrWhiteSpace(body.Reason) || body.Reason.Length > CancelCommandHandler.MaxReasonLength)
        {
            error = $"reason boş olamaz, en çok {CancelCommandHandler.MaxReasonLength} karakter.";
            return false;
        }
        if (!SalesCommandPayload.TryMatchExpected(items, expected, out error)) return false;

        command = new Command(new Payload(body.CustomerId, items, body.Reason), _customerIds);
        return true;
    }

    private sealed class Command(Payload payload, CustomerIdResolver customerIds) : ISalesCommand
    {
        public object CanonicalPayload => payload;

        public IReadOnlyList<Guid> OrderIds => payload.Items;

        public async Task<SalesCommandOutcome> ExecuteAsync(SalesCommandScope scope, CancellationToken ct)
        {
            var licenseId = scope.LicenseId;

            // Kişi: asıl kayıt ve ona yönlenen kopyalar. GUID olmayan (yerel) kimliğin kopyası yoktur.
            var raw = payload.CustomerId;
            var canonical = (await customerIds.CanonicalHexOfAsync(licenseId, [raw], ct))[raw];
            var person = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { raw, canonical };
            if (Guid.TryParseExact(canonical, "N", out var canonicalId))
                foreach (var copy in await customerIds.CopiesOfAsync(licenseId, [canonicalId], ct))
                    person.Add(copy.ToString("N"));

            await scope.AcquireLockAsync(SalesCommandLock.ShipmentResource(licenseId, canonical), ct);

            // Kilitten SONRA, izleyerek: kargo kararı ve bağlama bu kilidi tuttuğu için okunan durum kayda kadar geçerli.
            var orders = await scope.TryLoadOrdersAsync(payload.Items, ct);
            var foreign = payload.Items
                .Where(id => !orders.TryGetValue(id, out var order) || !person.Contains(order.CustomerId))
                .ToList();
            if (foreign.Count > 0) throw SalesCommandRejection.SelectionChanged(foreign);

            await scope.EnsureReleasedAsync(orders.Values, ct);
            scope.EnsureExpectedVersions(orders.Values);

            var shipments = await scope.LoadShipmentsAsync(
                orders.Values.Where(o => o.ShipmentId is not null).Select(o => o.ShipmentId!.Value), ct);
            var sessionIds = orders.Values.Select(o => o.SessionId!.Value).Distinct().ToList();
            var sessions = await scope.Db.StreamSessions.AsNoTracking()
                .Where(s => s.LicenseId == licenseId && sessionIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);

            var ineligible = payload.Items
                .Where(id => !IsEligible(orders[id], sessions, shipments))
                .ToList();
            if (ineligible.Count > 0) throw SalesCommandRejection.SelectionChanged(ineligible);

            var changed = new List<Guid>();
            var skipped = new List<Guid>();
            foreach (var id in payload.Items)
                (CancelCommandHandler.Apply(scope, orders[id], payload.Reason) ? changed : skipped).Add(id);

            return new SalesCommandOutcome(changed, skipped);
        }

        private static bool IsEligible(
            Order order,
            IReadOnlyDictionary<Guid, StreamSession> sessions,
            IReadOnlyDictionary<Guid, Shipment> shipments) =>
            UnshippedCancellation.IsEligible(
                order,
                order.SessionId is { } sessionId ? sessions.GetValueOrDefault(sessionId) : null,
                order.ShipmentId is { } shipmentId ? shipments.GetValueOrDefault(shipmentId) : null);
    }
}
