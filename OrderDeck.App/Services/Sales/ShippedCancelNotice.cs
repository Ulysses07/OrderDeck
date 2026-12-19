using OrderDeck.Core.Storage.Repositories;

namespace OrderDeck.App.Services.Sales;

/// <summary>
/// Kargolanmış siparişin iptalinde çalışana gösterilen ortak satır içi uyarı (plan 2026-12-16 G18, tasarım: "Ödenmiş ve
/// kargolanmış siparişin iptali engellenmez"). Basılanlar'ın toplu iptali, müşteri kartı ve kuyruktan çıkarma aynı
/// denetimi kullanır. İptal engellenmez; ek stok seçimi ya da zorunlu onay yok. Fiziksel dönüş panelin İade geldi
/// ekranında işlenir, sunucu kararı G14'ündür.
/// </summary>
public static class ShippedCancelNotice
{
    public const string Text = "Bu sipariş kargolanmış. Ürün dönerse İade geldi ekranından işleyin.";

    /// <summary>
    /// İptalden SONRA okunur: yazılan ya da bekleyen komuta giren etiketlerden biri kargolanmış dosyaya bağlıysa metin,
    /// değilse null. Mod On'da komut yanıtı etiketleri ve bağlı dosyalarını aynaya yazmıştır; yerel ayna gerideyse
    /// yenilenen dosya böyle denetlenir. Seçimde kaç kargolanmış satır olursa olsun metin bir kez döner; uygulanamayan
    /// etiket uyarı üretmez. İlk okumada sevk görünmüyorsa aynı seçim bekleyen iptallerin
    /// yerel zarfına işaretlenir. Komut başarıyla bitince güncel ayna bir kez daha denetlenir.
    /// </summary>
    public static string? For(LabelRepository labels, SalesEditResult result)
    {
        var ids = result.Applied.Concat(result.PendingLabelIds).Distinct(StringComparer.Ordinal).ToList();
        return labels.CheckShippedOrWatch(ids, result.PendingLabelIds) ? Text : null;
    }
}
