namespace OrderDeck.Shared.Sales;

/// <summary>Sunucu ve masaüstündeki sipariş adayının ön işarete giren alanları.</summary>
public interface IShippingPreMarkOrder
{
    Guid Id { get; }
    Guid StreamId { get; }
    decimal Price { get; }
    bool IsShippingFee { get; }
    bool PaidRequest { get; }
    bool Blocked { get; }
}

/// <summary>
/// Kargo ücreti ve ücretsiz kargo eşiğinin <b>tek tanımı</b> — masaüstü ve sunucu aynı kodu çağırır (gerekçe:
/// <see cref="LabelRules"/>). Metinler ve neyin sorulacağı çağırandadır.
/// </summary>
public static class ShippingRules
{
    /// <summary>Kargo ayarı etkin mi: eşik ve ücret ikisi de dolu ve &gt; 0. Yarım, sıfır ya da negatif ayar
    /// kapalıdır.</summary>
    public static bool IsEnabled(decimal? freeShippingThreshold, decimal? shippingFee)
        => freeShippingThreshold is > 0 && shippingFee is > 0;

    /// <summary>Tutar ücretsiz kargo eşiğine ulaştı mı; tam eşik ulaşmıştır. Yalnız etkin ayarın
    /// (<see cref="IsEnabled"/>) eşiğiyle sorulur.</summary>
    public static bool ReachesThreshold(decimal amount, decimal freeShippingThreshold)
        => amount >= freeShippingThreshold;

    /// <summary>Müşteriden istenecek kargo: alıcı ödemeliyse, ayar kapalıysa ya da ürün toplamı eşik ve üstündeyse 0;
    /// değilse ücret.</summary>
    public static decimal FeeToRequest(
        decimal? freeShippingThreshold, decimal? shippingFee, decimal productTotal, bool recipientPays)
    {
        if (recipientPays || !IsEnabled(freeShippingThreshold, shippingFee)) return 0m;
        return ReachesThreshold(productTotal, freeShippingThreshold!.Value) ? 0m : shippingFee!.Value;
    }

    public static bool CountsAsProduct(IShippingPreMarkOrder order) => !order.IsShippingFee && !order.PaidRequest;

    /// <summary>§4.6.2 (b): yayını ödenmemiş ürünler belirler. O yayının seçilebilir ücret satırları da
    /// işaretlenir. Borçta yalnız seçilebilir ürünler ve ayardan hesaplanan ücret vardır.</summary>
    public static (IReadOnlyList<Guid>? OrderIds, decimal? ShortBy) SingleStreamPreMark(
        IReadOnlyList<IShippingPreMarkOrder> orders, decimal payment,
        decimal? freeShippingThreshold, decimal? shippingFee, bool recipientPays)
    {
        var streams = orders.Where(CountsAsProduct).Select(o => o.StreamId).Distinct().Take(2).ToArray();
        if (streams.Length != 1) return (null, null);

        var single = orders.Where(o => o.StreamId == streams[0] && !o.PaidRequest && !o.Blocked).ToArray();
        if (single.Length == 0) return (null, null);
        var total = single.Where(CountsAsProduct).Sum(o => o.Price);
        var debt = total + FeeToRequest(freeShippingThreshold, shippingFee, total, recipientPays);
        return payment < debt ? (null, debt - payment) : (single.Select(o => o.Id).ToArray(), null);
    }
}
