using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.Shared.Text;

namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// Panelin ürün aramasının tek kuralı. Katalog ve stok listesi (<c>GET api/panel/products?q=</c>) ile müşteri kartının
/// satış araması (<c>GET api/panel/customers/{customerId}/sale-products?q=</c>) aynı eşleşmeyi ve aynı kapak adresini
/// kullanır; kural bir uçta değişip öbüründe eskimez.
/// </summary>
public static class ProductSearch
{
    /// <summary>
    /// Ürünleri <paramref name="licenseId"/> lisansına daraltır ve <paramref name="q"/> ile süzer: normalleştirilmiş ad
    /// (<see cref="Product.NameSearch"/>) veya SK kodu iğneyi içerir ya da bir varyantın barkodu kırpılmış sorguya
    /// tam eşittir. Boş sorgu yalnız lisansla daraltır. Arşiv ve sıralama çağıranındır.
    /// </summary>
    public static IQueryable<Product> Match(IQueryable<Product> query, Guid licenseId, string q)
    {
        query = query.Where(p => p.LicenseId == licenseId);

        // Aranan iğne de saklanan değer de AYNI normalleştiriciden geçiyor →
        // eşleşme veritabanının collation'ından bağımsız (SQL Server duyarsız,
        // PostgreSQL duyarlı; göçte davranış değişmesin).
        //
        // `Code` sistem tarafından üretilir (SK00001…) ve normalleştirilmemiş
        // sayısal bir sonek içerir; bu nedenle kod araması da needle üzerinden
        // Contains ile çalışır — ayrı bir normalleştirme adımı gerekmez.
        //
        // Barkod NORMALİZE EDİLMEZ: normalleştirici yükü DEĞİŞTİRİR — büyük
        // harfe çevirir ve ardışık boşlukları daraltır. Barkod doğrulaması
        // Code128'in tamamını (ASCII 32-126, boşluk dahil) kabul ettiği için
        // ikisi de gerçek bir yükü kaçırabilir; bu yüzden ham `rawQuery`.
        // Harf duyarlılığı yine sütunun collation'ına bağlı.
        var rawQuery = q.Trim();
        var needle = SearchNormalizer.Normalize(q);
        if (needle.Length == 0) return query;

        // `v.LicenseId` koşulu mantıken gereksiz (varyant zaten kendi
        // ürününün lisansında) ama sorgu için değil indeks için var:
        // benzersiz indeks (LicenseId, Barcode) sıralı, lider sütun bu
        // EXISTS içinde bağlı olmazsa seek yerine tarama yapılır.
        return query.Where(p =>
            p.NameSearch.Contains(needle)
            || p.Code.Contains(needle)
            || p.Variants.Any(v => v.LicenseId == licenseId
                                   && v.Barcode == rawQuery));
    }

    /// <summary>
    /// Ürünlerin kapak adresleri (kapak = en küçük <see cref="ProductPhoto.SortOrder"/>); fotoğrafsız ürün sözlükte yok.
    /// Kapaklar TEK sorguda çekilir; ürün başına sorgu (N+1) atılmaz.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, string>> CoverUrlsAsync(
        LicenseDbContext db, IBroadcastMediaStorage storage, IReadOnlyCollection<Guid> productIds, CancellationToken ct)
    {
        // Presigned URL üretimi ağ çağrısı değil, yerel HMAC imzalama — sayfa
        // başına maliyeti ihmal edilebilir. Bu yüzden panele anahtar değil,
        // doğrudan kullanılabilir URL dönüyoruz ve panel ikinci tur istek atmıyor.
        //
        // GroupBy + First() SQL Server'a çevrilemeyebilir; bu yüzden belleğe alıp
        // gruplamak tercih edildi. Sayfa başına en fazla 50×4 = 200 satır; bu
        // ölçekte bellek gruplaması N+1 sorgusundan çok daha ucuz.
        var coverKeys = (await db.ProductPhotos.AsNoTracking()
            .Where(p => productIds.Contains(p.ProductId))
            .Select(p => new { p.ProductId, p.ObjectKey, p.SortOrder })
            .ToListAsync(ct))
            .GroupBy(p => p.ProductId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(p => p.SortOrder).First().ObjectKey);

        var urls = new Dictionary<Guid, string>(coverKeys.Count);
        foreach (var (productId, key) in coverKeys)
            urls[productId] = await storage.CreateDownloadUrlAsync(key, ct);
        return urls;
    }
}
