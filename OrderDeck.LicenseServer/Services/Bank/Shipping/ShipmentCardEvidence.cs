using System.Text.Json;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>Kart tahsilatının karar olayı silindikten sonra da gereken kısmı.</summary>
internal sealed record ShipmentCardEvidence(decimal Fee, ShipmentCardEvidence.Line[] Orders)
{
    internal sealed record Line(Guid Id, [property: System.Text.Json.Serialization.JsonRequired] bool Counted);

    public string ToJson() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    // Eski olayda gösterilen fark, seçimli kararı sonraki seçimsiz kararlardan ayırır.
    private sealed record Probe(decimal? ShownDifference, decimal? Fee, Line[]? Orders);

    public static ShipmentCardEvidence? Read(string? stored, IEnumerable<string?> events)
    {
        try
        {
            if (stored is not null) return Parse(stored, requireCard: false);
            foreach (var details in events)
                if (details is not null && Parse(details, requireCard: true) is { } card)
                    return card;
        }
        catch (JsonException)
        {
            // Bozuk kayıttan ücret veya ürün payı türetilmez.
        }
        return null;
    }

    private static ShipmentCardEvidence? Parse(string json, bool requireCard)
    {
        var probe = JsonSerializer.Deserialize<Probe>(json, JsonSerializerOptions.Web);
        if (probe is null || requireCard && probe.ShownDifference is null) return null;
        if (probe.Fee is not { } fee || fee < 0m || probe.Orders is not { } orders
            || orders.Any(o => o is null || o.Id == Guid.Empty))
            throw new JsonException();
        return new ShipmentCardEvidence(fee, orders);
    }
}
