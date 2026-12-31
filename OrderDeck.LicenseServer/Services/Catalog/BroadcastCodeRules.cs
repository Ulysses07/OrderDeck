using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// <see cref="BroadcastCodeRules.CheckFormat"/> sonucu. Metin değil, sonuç
/// kodu: başlığı ve <c>detail</c>'i her uç kendi kurar.
/// </summary>
public enum BroadcastCodeFormat { Valid, Blank, TooLong, NoLetterOrDigit, ReservedBarcode }

/// <summary>
/// Yayın kodu kuralları: biçim, barkod gölgesi ve kodun sahibi. Yayın koduna
/// yazan her uç bu kuralları buradan çağırır; kuralın iki tanımı olsaydı
/// zamanla ayrışırdı.
///
/// <para>Sonuç kodu ve veri döner, metin değil. <c>PUT broadcast-codes</c>
/// (<c>PanelBroadcastCodesController.Put</c>) başlık ve metinlerini kendi
/// kurar.</para>
/// </summary>
public static class BroadcastCodeRules
{
    /// <summary>
    /// Kodun biçimini denetler. <paramref name="code"/> kırpılmış hâldir (ham
    /// değer <c>null</c> ise boş dize). Sıra: boş → uzun → harf/rakam yok →
    /// 10 ASCII rakam.
    /// </summary>
    public static BroadcastCodeFormat CheckFormat(string? raw, out string code)
    {
        code = (raw ?? string.Empty).Trim();
        if (code.Length == 0)
            return BroadcastCodeFormat.Blank;

        if (code.Length > CatalogLimits.BroadcastCode)
            return BroadcastCodeFormat.TooLong;

        // En az bir harf ya da rakam ŞART. Normalize'ın boş dönmesine
        // güvenilemez: SearchNormalizer noktalamayı BİLEREK koruyor, yani
        // "---" normalize edildiğinde de dolu kalır. Böyle bir kod canlı
        // yorumda hiçbir zaman eşleşmez ama kaydedilince kalıcı olarak
        // rezerve olur (satır asla silinmiyor) — hem yanlış güven verir hem
        // geri alınamaz çöp bırakır.
        if (!code.Any(char.IsLetterOrDigit))
            return BroadcastCodeFormat.NoLetterOrDigit;

        // Barkod numara uzayıyla çakışmayı engelle. WPF'te kod kutusu tek:
        // önce yayın kodu, bulunamazsa barkod aranıyor. 10 haneli saf sayı
        // her iki kümede de bulunabilseydi aynı metin iki farklı ürüne
        // çözülür, hangisinin açılacağı sıralamaya kalırdı.
        if (code.Length == BarcodeAllocator.Digits && code.All(char.IsAsciiDigit))
            return BroadcastCodeFormat.ReservedBarcode;

        return BroadcastCodeFormat.Valid;
    }

    /// <summary>
    /// Kod, lisanstaki bir varyantın barkodunu gölgeliyor mu.
    /// <paramref name="normalized"/> = <c>SearchNormalizer.Normalize(code)</c>.
    /// </summary>
    /// <remarks>
    /// 10 hane bekçisi yalnız SAYAÇ barkodlarını koruyor; elle yazılan barkod
    /// herhangi bir ASCII dizisi olabildiği için ikinci bir çakışma yolu var.
    /// Kutuda kod barkodu YENDİĞİ için (BroadcastCodeResolver) böyle bir kod
    /// açıldığı anda barkodun sahibi varyanta o yoldan erişilemez olur:
    /// basılmış etiket sessizce işe yaramaz hâle gelir. Sessiz bozulma yerine
    /// yazarken reddediyoruz — burada kaybedilen tek şey bir kod tercihi.
    ///
    /// <para>Karşılaştırma normalize hâl üzerinden: kutu kodu normalize ederek
    /// arıyor, yani "ates" barkodu "ATEŞ" kodunu da gölgeler. Barkodlar
    /// ASCII 32-126 ile sınırlı olduğu için (IsPrintableCode128) barkodun
    /// normalize hâli sadece büyük harfe çevrilmiş hâlidir — Türkçe katlama
    /// hiç devreye girmez, bu yüzden ToUpper karşılaştırması tam.</para>
    ///
    /// <para>Geriye dönük DEĞİL: bekçiden önce yazılmış veriyi onarmıyor.</para>
    /// </remarks>
    public static Task<bool> ShadowsBarcodeAsync(
        LicenseDbContext db, Guid licenseId, string normalized, CancellationToken ct)
        => db.ProductVariants
            .AsNoTracking()
            .AnyAsync(v => v.LicenseId == licenseId
                        && v.Barcode != null
                        && v.Barcode.ToUpper() == normalized, ct);

    /// <summary>
    /// Lisansta bu kodu tutan satır(lar). Benzersizlik normalize hâl üstünde
    /// (<c>CodeNormalized</c>), yani "ates" ile "ATEŞ" aynı kod. İzleme kararı
    /// çağıranın: <paramref name="codes"/> izlemeli ya da
    /// <c>AsNoTracking()</c> verilir.
    /// </summary>
    public static IQueryable<ProductBroadcastCode> Holding(
        IQueryable<ProductBroadcastCode> codes, Guid licenseId, string normalized)
        => codes.Where(x => x.LicenseId == licenseId && x.CodeNormalized == normalized);

    /// <summary>
    /// Kodu tutan ürünün etiketi: stok kodu ve adı ("SK00012 Örnek Elbise Lila").
    /// Ürün bulunamazsa <c>null</c>. Ön koşul: <paramref name="holder"/>
    /// arayanın lisansıyla <see cref="Holding"/>'den gelmiş olmalı.
    /// </summary>
    /// <remarks>
    /// Süzgeç arayanın değil, satırın lisansıyla (<c>holder.LicenseId</c>):
    /// kiracı yalıtımını bu yardımcı tek başına sağlamaz, ön koşul sağlar.
    /// İki çağıran da (<c>PUT broadcast-codes</c> ve tek ekran kaydı) satırı
    /// <c>Holding(…, arayanın lisansı, …)</c> ile buluyor. Süzgeç yine de
    /// duruyor, depo kuralı: yayın kodu yolundaki sorgular istisnasız
    /// kiracıyla süzülüyor.
    /// </remarks>
    public static Task<string?> OwnerLabelAsync(
        LicenseDbContext db, ProductBroadcastCode holder, CancellationToken ct)
        => db.Products.AsNoTracking()
            .Where(p => p.Id == holder.ProductId && p.LicenseId == holder.LicenseId)
            .Select(p => p.Code + " " + p.Name)
            .FirstOrDefaultAsync(ct);
}
