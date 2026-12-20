using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Stock;

/// <summary>
/// Defterin toplandığı anahtar. Varyant null ise ürün seviyesi.
/// </summary>
public readonly record struct StockKey(Guid ProductId, Guid? ProductVariantId);

/// <summary>
/// Mutabakata giren siparişin stok açısından tek ilgilendiren yüzü. Fiyat,
/// müşteri, platform gibi alanlar bilerek yok — defter bunları umursamıyor.
/// </summary>
/// <param name="OrderId">Yalnız izlenebilirlik için; mutabakat kararını etkilemez.</param>
/// <param name="Cancellation">
/// İptalin kargo sınıfı (iade planı 2026-12-16 G14). Yalnız iptalli siparişte okunur. Boşsa iade kuralı
/// açılmadan kabul edilmiş sınıfsız eski iptaldir: hedefi fiziksel dönüşe dek 0 kalır.
/// </param>
/// <param name="ReturnedAs">Fiziksel dönüş; doluysa iptal sınıfından önce gelir.</param>
/// <param name="HasWaste">
/// Siparişin geçmişinde miktarı ne olursa olsun bir <see cref="StockMovementReason.Waste"/> satırı var.
/// Yazıcı geçmişten doldurur; hasarlı dönüşün tek firesi bununla tekrar yazılmaz.
/// </param>
public sealed record LedgerOrderState(
    Guid OrderId,
    Guid? ProductId,
    Guid? ProductVariantId,
    bool IsShippingFee,
    bool IsCancelled,
    bool IsTentativeBackup,
    StockCancellation? Cancellation = null,
    ReturnKind? ReturnedAs = null,
    bool HasWaste = false);

/// <summary>
/// Bir anahtara yazılacak fark. Sıfır fark üretilmez; tek istisna hasarlı dönüşün ilk fire satırıdır: önceki net
/// zaten −1 ise fire 0 miktarla yazılır ki dönüş defterde görünsün ve tekrar edilmesin.
/// </summary>
/// <param name="Reason">
/// Açık gerekçe (<see cref="StockMovementReason.Return"/>, <see cref="StockMovementReason.Waste"/>). Boşsa yazıcı
/// gerekçeyi işaretten belirler: eksi satış, artı iptal telafisi.
/// </param>
public sealed record LedgerDelta(StockKey Key, int QuantityDelta, StockMovementReason? Reason = null);

/// <summary>
/// Bir siparişin <b>olması gereken</b> stok etkisi ile <b>hâlihazırdaki</b> etkisi
/// arasındaki farkı üretir. Saf: veritabanı, saat, kimlik yok.
///
/// Neden "olay ekleme" değil de mutabakat: WPF aynı siparişi defalarca gönderir.
/// <c>LabelRepository</c>'de iptal (<c>MarkCancelled</c>), <b>iptali geri alma</b>
/// (<c>Uncancel</c>), basım (<c>MarkPrinted</c>) ve fiyat düzeltme
/// (<c>UpdatePrice</c>) hepsi <c>SyncedAt = NULL</c> yapıyor — yani satır yeniden
/// senkron kuyruğuna giriyor. "Sipariş geldi → −1 yaz" tasarımı ikinci gelişte
/// stoğu ikinci kez düşürürdü. Burada fark sıfırsa hiçbir şey yazılmaz.
///
/// Ters işlem de aynı fonksiyondan çıkar: kargodan önce iptal edilmiş siparişin
/// olması gereken etkisi 0'dır, defterde −1 duruyorsa fark +1 olur ve çağıran bunu
/// <c>CancelReturn</c> olarak yazar. Hiçbir satır silinmez.
///
/// Hedef tablosu (iade planı 2026-12-16 G11): kargodan önce ya da sınıfsız eski
/// iptal 0; Shipped iken iptal ve kargo kararı bekleyen iptal −1 (ürün müşteride);
/// sağlam fiziksel dönüş 0 (telafisi <c>Return</c>); hasarlı dönüş −1 ve tek
/// <c>Waste</c> satırı. Fiziksel dönüş iptal sınıfından önce gelir.
/// </summary>
public static class StockLedgerReconciler
{
    /// <param name="order">Siparişin güncel hâli.</param>
    /// <param name="existing">
    /// Bu siparişin bugüne kadar yazılmış hareketlerinin anahtar bazlı
    /// <b>toplamı</b>. Boş sözlük "hiç yazılmamış" demektir.
    /// </param>
    public static IReadOnlyList<LedgerDelta> Reconcile(
        LedgerOrderState order,
        IReadOnlyDictionary<StockKey, int> existing)
    {
        var (desired, waste) = Desired(order);
        var deltas = new List<LedgerDelta>();

        // Sağlam dönüşün gerçek telafisi iadedir. Eski telafiyle net zaten 0 ise
        // fark çıkmaz, ikinci +1 yazılmaz.
        StockMovementReason? credit = order.ReturnedAs is ReturnKind.Refund or ReturnKind.Exchange
            ? StockMovementReason.Return
            : null;

        foreach (var (key, want) in desired)
        {
            // Hasarlı anahtar olağan fark döngüsüne girmez; aşağıda tek fire olarak yazılır.
            if (key == waste) continue;
            existing.TryGetValue(key, out var have);
            if (want != have) deltas.Add(Delta(key, want - have, credit));
        }

        // Artık istenmeyen anahtarlar: iptal, iade, varyant yeniden bağlama, ürün
        // değişikliği. Sıfırlanacak kadar ters hareket yazılır.
        foreach (var (key, have) in existing)
        {
            if (desired.ContainsKey(key)) continue;
            if (have != 0) deltas.Add(Delta(key, -have, credit));
        }

        if (waste is { } wasteKey)
        {
            // İlk fire hedef −1 ile önceki netin farkıdır: telafisiz −1'de 0,
            // eski telafiyle 0'da −1. Fire yazıldıktan sonra hedef sağlanmışsa
            // hareket yok; sağlanmamışsa olağan fark yazılır, ikinci fire yazılmaz.
            existing.TryGetValue(wasteKey, out var have);
            var gap = desired[wasteKey] - have;
            if (!order.HasWaste) deltas.Add(new LedgerDelta(wasteKey, gap, StockMovementReason.Waste));
            else if (gap != 0) deltas.Add(new LedgerDelta(wasteKey, gap));
        }

        return deltas;
    }

    private static LedgerDelta Delta(StockKey key, int quantity, StockMovementReason? credit)
        => new(key, quantity, quantity > 0 ? credit : null);

    /// <summary>
    /// Siparişin olması gereken stok etkisi. En fazla tek girdi döner; sipariş
    /// stoğu ilgilendirmiyorsa ya da hedefi 0 ise boş. <c>Waste</c> doluysa o
    /// anahtarın farkı tek fire satırına yazılır.
    /// </summary>
    /// <remarks>
    /// Anahtarı çözmez: ürün ve varyant çağıranın (<see cref="StockLedgerWriter"/>)
    /// katalogla doğruladığı ve S09 ile eksensiz üründe genele indirdiği değerdir.
    /// </remarks>
    private static (Dictionary<StockKey, int> Quantities, StockKey? Waste) Desired(LedgerOrderState o)
    {
        var desired = new Dictionary<StockKey, int>();

        // Ürün bağlanmamış: kullanıcı kararı gereği satış YİNE OLUR, kart
        // "tanımlı değil" der; stok hareketi yazılmaz. Dönüşü de fire yazamaz.
        if (o.ProductId is null) return (desired, null);

        // Kargo ücreti satırı ürün değil.
        if (o.IsShippingFee) return (desired, null);

        // Geçici yedek henüz satış değil: asıl satış iptal edilirse yedek
        // yükselir ve O ZAMAN düşülür. Şimdi düşmek çift sayım olurdu.
        if (o.IsTentativeBackup) return (desired, null);

        // Miktar alanı yok: her etiket bir adettir.
        var key = new StockKey(o.ProductId.Value, o.ProductVariantId);

        // Fiziksel dönüş iptal sınıfından önce gelir: ürün artık elimizde.
        switch (o.ReturnedAs)
        {
            case ReturnKind.Refund or ReturnKind.Exchange:
                // Sağlam ürün rafa döner.
                return (desired, null);
            case ReturnKind.Damaged:
                // Hasarlı ürün satılamaz: satış düşümü kalır, dönüş fire olarak görünür.
                desired[key] = -1;
                return (desired, key);
            case null:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(o), o.ReturnedAs, "Bilinmeyen iade türü.");
        }

        if (o.IsCancelled)
        {
            switch (o.Cancellation)
            {
                // Kargodan önce iptal: ürün hiç çıkmadı. İade kuralı öncesinden
                // kalan sınıfsız iptal de eski kuraldaki gibi fiziksel dönüşe dek 0.
                case null or StockCancellation.BeforeShipment:
                    return (desired, null);
                // Ürün müşteride ya da kargo kararı bekleniyor: fiziksel dönüşe
                // veya karara dek artış yok.
                case StockCancellation.AfterShipment
                    or StockCancellation.AwaitingLink
                    or StockCancellation.AwaitingShipment:
                    desired[key] = -1;
                    return (desired, null);
                default:
                    throw new ArgumentOutOfRangeException(nameof(o), o.Cancellation, "Bilinmeyen iptal sınıfı.");
            }
        }

        desired[key] = -1;
        return (desired, null);
    }
}
