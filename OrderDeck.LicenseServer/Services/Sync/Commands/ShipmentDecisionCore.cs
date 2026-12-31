using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.Shared.Sales;

namespace OrderDeck.LicenseServer.Services.Sync.Commands;

/// <summary>
/// Kargo kararının havuz kapsamı (birleşik müşteri spec'i 2026-12-21 §7.1, §8): hedef açıksa kararın birlikte uygulandığı öbür açık
/// dosyaların müşteri anahtarları. İki fabrika vardır: <see cref="Person"/> masaüstü kararı (<c>shipment-decision</c>) içindir,
/// <see cref="Rows"/> banka satır yolu içindir (kural testi <c>PoolScope.Rows(</c>'u <c>Services/Bank</c> dışında yasaklar).
/// </summary>
public sealed class PoolScope
{
    private readonly IReadOnlyList<string> _customers;

    private PoolScope(IReadOnlyList<string> customers) => _customers = customers;

    /// <summary>
    /// Kişi havuzu: eylem üyeleri ve kopyaları (<see cref="PersonScope.ActionOrderKeys"/>; gruplu kişide silinmişler dahil, A3) ∪
    /// hedefin müşterisi. Kişi kapsamı uygulanmadıysa (<see cref="PersonScope.IsRowScope"/>: kapalı anahtar ya da masaüstü sürüm
    /// kapısı) bugünkü satır havuzu: asıl kayıt ∪ hedefin müşterisi. Kapsam kilit altında okunmuş olmalı.
    /// </summary>
    public static PoolScope Person(PersonScope person)
    {
        ArgumentNullException.ThrowIfNull(person);
        return new PoolScope(person.IsRowScope ? [person.CanonicalKey] : person.ActionOrderKeys);
    }

    /// <summary>
    /// Banka satır havuzu: adımın satırının asıl kaydı ∪ hedefin müşterisi (taşınmamış kopya yazımı). Banka adım koşucusu her satır
    /// için kendi kardeş adımını açar; iki karar birbirinin dosyasını kapatmasın diye karar satırda kalır (§7.1).
    /// </summary>
    public static PoolScope Rows(string customer, string targetCustomer)
    {
        ArgumentException.ThrowIfNullOrEmpty(customer);
        ArgumentException.ThrowIfNullOrEmpty(targetCustomer);
        return new PoolScope([customer, targetCustomer]);
    }

    /// <summary>Havuzun müşteri anahtarları, hedefin müşterisiyle (tekil, ordinal).</summary>
    internal IReadOnlyList<string> CustomersWith(Shipment target) =>
        _customers.Append(target.CustomerId).Distinct(StringComparer.Ordinal).ToList();
}

/// <summary>
/// Kargo kararını uygulamanın çekirdeği — spec 2026-10-13 §7.2 (Y5), §7.3, U12, M13. Kilidi, hedefin yüklenmesini ve
/// denetimini (kargolanmış, bayat sürüm) çağıran yapar (<see cref="ShipmentDecisionCommandHandler"/>). Kaydetmez: işlem,
/// SaveChanges ve jeton çakışması da çağıranındır.
/// </summary>
internal static class ShipmentDecisionCore
{
    /// <param name="ShipmentIds">Kararın uygulandığı dosyalar: hedef, sonra öbürleri en yenisi başta.</param>
    /// <param name="UnlinkedOrderIds">Kargoya verirken bağı çözülen siparişler (Id sırasıyla).</param>
    /// <param name="StatusChangedCustomerIds">Durumu gerçekten değişen dosyaların müşteri anahtarları (dosyadaki gibi, tekil).</param>
    internal sealed record Result(
        IReadOnlyList<Guid> ShipmentIds, IReadOnlyList<Guid> UnlinkedOrderIds, IReadOnlyList<string> StatusChangedCustomerIds)
    {
        /// <summary>En az bir dosyanın durumu gerçekten değişti.</summary>
        public bool StatusChanged => StatusChangedCustomerIds.Count > 0;
    }

    /// <summary>
    /// Kararı hedefe ve hedef açıksa (Pending/Held) havuzun öbür açık dosyalarına uygular (U12, tek havuz; havuz
    /// <paramref name="pool"/>: masaüstü kararında kişinin, banka adımında satırın). Kargoya
    /// verirken türetilmiş dosyalarda şu anda iptal edilmiş bağlar çözülür ve tutar, durum değişmeden önce, bir kez
    /// türetilip donar; kabul edilmiş (türetilmemiş) dosyada bağ kalır, tutar saklanan değeriyle donar
    /// (<see cref="ShipmentShipping"/>). Her dosyada komut damgası basılır; dosyaya kapsamda ilk dokunan buysa sürüm bir
    /// artar (durum değişmese de; bağlamadan sonrası için <see cref="ShipmentBindCore.BindAsync"/>).
    /// </summary>
    /// <param name="pool">Havuzun kapsamı (<see cref="PoolScope.Person"/> ya da <see cref="PoolScope.Rows"/>); hedefin müşterisi
    /// (taşınmamış bir kopya olabilir) her durumda havuzdadır.</param>
    /// <param name="target">İzlenen, kargolanmamış hedef; bağlı siparişlerden ÖNCE yüklenmiş olmalı (jeton sırası).</param>
    /// <param name="decision"><see cref="ShipmentDecisionCommandHandler.ShipNow"/>,
    /// <see cref="ShipmentDecisionCommandHandler.Hold"/> ya da
    /// <see cref="ShipmentDecisionCommandHandler.RecipientPays"/>.</param>
    public static async Task<Result> ApplyAsync(
        SalesCommandScope scope, PoolScope pool, Shipment target, string decision, CancellationToken ct)
    {
        var decided = new List<Shipment> { target };
        if (target.Status is ShipmentStatus.Pending or ShipmentStatus.Held)
            decided.AddRange((await scope.LoadOpenShipmentsAsync(pool, target, ct))
                .Where(s => s.Id != target.Id));

        // Kargoya verme (§7.2): o anda iptal edilmiş bağlar çözülür, sonra tutar bir kez türetilip donar.
        var unlinked = new List<Guid>();
        if (decision == ShipmentDecisionCommandHandler.ShipNow)
        {
            var linked = await scope.LoadLinkedOrdersAsync(decided.Select(s => s.Id).ToList(), ct);
            foreach (var order in ShipmentShipping.UnlinkCancelled(linked, decided, scope.Now))
            {
                scope.MarkChanged(order, OrderUnit.Shipment);
                unlinked.Add(order.Id);
            }
            await scope.DeriveShipmentsAsync(decided, ct);
        }

        var statusChanged = new List<string>();
        foreach (var shipment in decided)
        {
            var before = shipment.Status;
            Decide(shipment, decision, scope.Now);
            if (shipment.Status != before && !statusChanged.Contains(shipment.CustomerId, StringComparer.Ordinal))
                statusChanged.Add(shipment.CustomerId);
            shipment.CommandedAt = scope.Now;
            scope.MarkShipmentChanged(shipment);
        }

        return new Result(decided.Select(s => s.Id).ToList(), unlinked, statusChanged);
    }

    /// <summary>Yerel <c>ShipmentService.Decide</c>'ın aynası.</summary>
    private static void Decide(Shipment shipment, string decision, DateTimeOffset now)
    {
        switch (decision)
        {
            case ShipmentDecisionCommandHandler.ShipNow:
                shipment.Status = ShipmentStatus.Shipped;
                shipment.ShippedAt = now;
                break;
            case ShipmentDecisionCommandHandler.Hold:
                shipment.Status = ShipmentStatus.Held;
                // Yalnız ilk bekletmede; sonraki kararlar korur.
                shipment.HeldAt ??= now;
                break;
            case ShipmentDecisionCommandHandler.RecipientPays:
                shipment.Status = ShipmentStatus.RecipientPays;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(decision), decision, null);
        }
    }
}
