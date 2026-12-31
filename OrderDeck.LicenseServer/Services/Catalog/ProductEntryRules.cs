using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.BroadcastPosts;

namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>
/// Tek ekran ürün kaydının saf kuralları: ret kataloğu (tasarım §6.1.11), alan sırasıyla denetim (§6.1.4 adım 8),
/// stok alanlarının varlığı (§6.1.3), hareket sayısı (§6.1.13) ve tekrar özetinin kanonik biçimi (§6.1.5).
/// Veritabanına ve ağa dokunmaz.
///
/// <para>Metinler sahibin dilinde ve yalnız yeni uçlar içindir; eski uçların başlık ve metinleri kendi yerlerinde,
/// değişmeden kalır (§6.1.12). Yeni metinlerin tek kopyası <c>ProductEntryRulesTests</c>'teki tablodur.</para>
/// </summary>
public static class ProductEntryRules
{
    /// <summary><c>SalesCommandLogs</c> satırının türü; özetin <c>kind</c> alanı.</summary>
    public const string LogKind = "product-create";

    /// <summary>Bedenli kartın tek ekseninin adı (izleyici ekseni, §6.1.2).</summary>
    public const string SizeAxisName = "Beden";

    /// <summary>Özetin biçim sürümü. Kanonik biçim değişirse artar: saklı özetler eski biçimle yazılmıştır.</summary>
    public const int DigestFormat = 1;

    /// <summary>Bir adedin üst sınırı (Giriş ucunun sınırı, §6.1.2).</summary>
    public const int MaxQuantity = 100_000;

    /// <summary>
    /// Fiyat ve maliyetin üst sınırı (hariç). <c>decimal(18,2)</c> en çok 16 tam hane alır; uzun rakam dizisi
    /// yazılmaz.
    /// </summary>
    public const decimal MoneyCeiling = 1e16m;

    public static readonly ProductEntryRejection NoActiveLicense =
        new(400, "no-active-license", "Etkin lisans bulunamadı; ürün kaydedilmedi.");

    public static readonly ProductEntryRejection InvalidProductId =
        new(400, "invalid-product-id", "Kayıt kimliği eksik; ürün kaydedilmedi. Sayfayı yenileyip yeniden dene.", "productId");

    public static readonly ProductEntryRejection ProductExists =
        new(409, "product-exists", "Bu ürün zaten kaydedilmiş. Fotoğrafı ürün sayfasından ekle.");

    public static readonly ProductEntryRejection CreateInProgress =
        new(409, "product-create-in-progress", "Bu ürünün kaydı sürüyor. Birkaç saniye sonra “Tekrar dene”ye bas; ürün iki kez açılmaz.");

    public static readonly ProductEntryRejection CreateConflict =
        new(409, "product-create-conflict", "Bu ürün daha önce kaydedilmiş. Son hâlini ürün sayfasında görüyorsun; değiştirmek istediğin bir şey varsa orada düzelt.");

    public static readonly ProductEntryRejection CreateGone =
        new(409, "product-create-gone", "Bu ürün kaydedilmiş, sonra silinmiş. Yeniden girmek istersen “Yeniden gir”e bas.");

    public static readonly ProductEntryRejection IdConflict =
        new(409, "product-id-conflict", "Bu kayıt yapılamadı. Kaydet'e yeniden bas.");

    public static readonly ProductEntryRejection CostForbidden =
        new(403, "cost-forbidden", "Ürün maliyetini yalnız Raporlar yetkisi olan görebilir ve değiştirebilir.", "cost");

    public static readonly ProductEntryRejection StockForbidden =
        new(403, "stock-forbidden", "Adet ve yayın kodunu yalnız Stok yetkisi olan girebilir.");

    public static readonly ProductEntryRejection CategoryNotFound =
        new(400, "category-not-found", "Seçtiğin kategori silinmiş. Başka bir kategori seç.", "categoryId");

    public static readonly ProductEntryRejection CodeShadowsBarcode =
        new(409, "code-shadows-barcode", "Bu kod bir ürünün barkod numarasıyla aynı. Başka bir kod yaz.", "broadcastCode");

    public static readonly ProductEntryRejection PhotoStorageUnavailable =
        new(503, "photo-storage-unavailable", "Fotoğraf deposuna şu an ulaşılamıyor; ürün kaydedilmedi. Biraz sonra yeniden dene ya da fotoğrafları çıkarıp kaydet.");

    public static readonly ProductEntryRejection CodeRace =
        new(409, "code-race", "Aynı anda başka bir ürün de kaydedildi; bu ürün kaydedilmedi. Kaydet'e yeniden bas.");

    public static readonly ProductEntryRejection CounterBusy =
        new(409, "barcode-counter-busy", "Aynı anda başka bir ürün de kaydedildi; bu ürün kaydedilmedi. Kaydet'e yeniden bas.");

    public static readonly ProductEntryRejection CreateBusy =
        new(409, "product-create-busy", "Aynı anda başka bir işlem yapıldı; bu ürün kaydedilmedi. Kaydet'e yeniden bas.");

    /// <summary>
    /// Benzersiz indeks iki bedeni aynı saydı, ama hangi ikisi olduğu bulunamadı (uygulamanın karşılaştırması
    /// ayırıyor, yalnız veritabanı harmanlaması aynı sayıyor). Öğe yolu yazılamadığı için alan liste düzeyinde.
    /// </summary>
    public static readonly ProductEntryRejection DuplicateSizeUnlocated =
        new(400, "duplicate-size", "İki beden aynı sayılıyor. Bedenleri kontrol edip birini çıkar.", "sizes");

    /// <summary>Fotoğraf anahtarı eşzamanlı bir yazımla çakıştı, öğe bulunamadı: alan liste düzeyinde.</summary>
    public static readonly ProductEntryRejection PhotoKeyUnlocated =
        new(400, "invalid-photo-key", "Fotoğraflardan biri bu ürüne ait değil. Çıkarıp yeniden ekle.", "photos");

    private static readonly ProductEntryRejection MissingName = new(400, "missing-name", "Ürün adını yaz.", "name");
    private static readonly ProductEntryRejection NameTooLong = new(400, "name-too-long", "Ürün adı en fazla 200 harf olabilir.", "name");
    private static readonly ProductEntryRejection MissingPrice = new(400, "missing-price", "Satış fiyatını yaz.", "defaultPrice");
    private static readonly ProductEntryRejection InvalidPrice =
        new(400, "invalid-price", "Satış fiyatı 0 ya da üstü olmalı; kuruş en fazla iki hane.", "defaultPrice");
    private static readonly ProductEntryRejection InvalidCost =
        new(400, "invalid-cost", "Alış maliyeti 0 ya da üstü olmalı; kuruş en fazla iki hane.", "cost");
    private static readonly ProductEntryRejection ShelfTooLong = new(400, "shelf-too-long", "Raf en fazla 40 harf olabilir.", "shelfLocation");
    private static readonly ProductEntryRejection InvalidSizeShape =
        new(400, "invalid-size-shape", "Kayıt isteği eksik; ürün kaydedilmedi. Sayfayı yenileyip yeniden dene.");
    private static readonly ProductEntryRejection SizesEmpty =
        new(400, "sizes-empty", "En az bir beden ekle ya da “Bu ürünün bedeni yok”a dokun.", "sizes");
    private static readonly ProductEntryRejection TooManySizes = new(400, "too-many-sizes", "Bir ürüne en fazla 200 beden eklenebilir.", "sizes");
    private static readonly ProductEntryRejection MissingCode = new(400, "missing-code", "Yayın kodu yalnız boşluktan oluşamaz.", "broadcastCode");
    private static readonly ProductEntryRejection CodeTooLong = new(400, "code-too-long", "Yayın kodu en fazla 32 harf olabilir.", "broadcastCode");
    private static readonly ProductEntryRejection InvalidCode = new(400, "invalid-code", "Kodda en az bir harf ya da rakam olmalı.", "broadcastCode");
    private static readonly ProductEntryRejection ReservedBarcodeFormat =
        new(400, "reserved-barcode-format", "10 haneli sayılar barkod numarasıdır; yayın kodu olamaz. Harf kullan, ör. NAR.", "broadcastCode");
    private static readonly ProductEntryRejection TooManyPhotos = new(400, "too-many-photos", "En fazla 4 fotoğraf eklenebilir.", "photos");

    private static ProductEntryRejection MissingSize(int index) =>
        new(400, "missing-size", "Beden adı boş olamaz.", $"sizes[{index}].value");

    private static ProductEntryRejection SizeTooLong(int index) =>
        new(400, "size-too-long", "Beden adı en fazla 60 harf olabilir.", $"sizes[{index}].value");

    private static ProductEntryRejection InvalidQuantity(string field) =>
        new(400, "invalid-quantity", "Adet 0 ile 100.000 arasında bir tam sayı olmalı.", field);

    /// <summary>
    /// Fotoğraf bu ürünün önekinde değil, istekte tekrar ediyor, boş ya da anahtar 512'den uzun; eşzamanlı bir
    /// yazım aynı anahtarı aldıysa da. Sıra numarası <paramref name="index"/> + 1.
    /// </summary>
    public static ProductEntryRejection PhotoKeyInvalid(int index) =>
        new(400, "invalid-photo-key", $"{index + 1}. fotoğraf bu ürüne ait değil. Çıkarıp yeniden ekle.", $"photos[{index}]");

    /// <summary>Anahtar depoda yok (yükleme bitmemiş ya da nesne silinmiş).</summary>
    public static ProductEntryRejection PhotoMissing(int index) =>
        new(400, "photo-missing", $"{index + 1}. fotoğraf bulunamadı. Çıkarıp yeniden ekle.", $"photos[{index}]");

    /// <summary>Yükleme yetim süpürücüsünün sınırına yaklaştı (§6.1.10).</summary>
    public static ProductEntryRejection PhotoExpired(int index) =>
        new(400, "photo-expired", $"{index + 1}. fotoğrafın yüklemesi eskidi. Çıkarıp yeniden ekle.", $"photos[{index}]");

    /// <summary>Depodaki nesnenin türü ya da boyutu fotoğraf kuralına uymuyor.</summary>
    public static ProductEntryRejection PhotoInvalid(int index) =>
        new(400, "photo-invalid", $"{index + 1}. fotoğraf eklenemedi: yalnız JPEG, PNG ya da WebP, en fazla 5 MB.", $"photos[{index}]");

    /// <summary>
    /// İstek içinde iki beden aynı sayılıyor. <paramref name="first"/> ve <paramref name="second"/> kırpılmış
    /// yazımlardır; ordinal aynıysa "iki kez yazılmış", değilse yazım farkı söylenir. Alan ikinci yazımın yolu.
    /// </summary>
    public static ProductEntryRejection DuplicateSize(string first, string second, int secondIndex)
    {
        var detail = string.Equals(first, second, StringComparison.Ordinal)
            ? $"“{second}” iki kez yazılmış. Birini çıkar."
            : $"“{first}” ile “{second}” aynı beden sayılıyor. Birini çıkar.";
        return new(400, "duplicate-size", detail, $"sizes[{secondIndex}].value");
    }

    /// <summary>
    /// Kod lisansta başka bir kartta. <paramref name="holderCode"/> kodu tutan satırın yazımı,
    /// <paramref name="ownerLabel"/> sahibin SK'sı ve adı ("SK00012 Örnek Elbise Lila"),
    /// <paramref name="sellerAxisValue"/> kod eski bir kartta bir renge verildiyse o renk. Renk eki adın kapanan
    /// tırnağından sonra gelir: ad tırnağın içinde değişmeden kalır.
    /// </summary>
    public static ProductEntryRejection CodeTaken(string code, string holderCode, string ownerLabel, string? sellerAxisValue)
    {
        var suffix = sellerAxisValue is { Length: > 0 } v ? $" ({v} için)" : "";
        var detail = string.Equals(code, holderCode, StringComparison.Ordinal)
            ? $"“{code}” kodu daha önce “{ownerLabel}”{suffix} ürününe verilmiş. Başka bir kod yaz."
            : $"Yazdığın “{code}”, “{holderCode}” ile aynı sayılıyor; bu kod daha önce “{ownerLabel}”{suffix} ürününe verilmiş. Başka bir kod yaz.";
        return new(409, "broadcast-code-taken", detail, "broadcastCode");
    }

    /// <summary>
    /// Saf denetimler, alan sırasıyla (§6.1.4 adım 8); ilk hata döner, geçerliyse <c>null</c>. Ad → fiyat → maliyet
    /// → raf → beden şekli → beden satırları → tekrar eden beden → adetler → kod biçimi → fotoğraf listesi.
    /// </summary>
    /// <remarks>
    /// <see cref="CompleteProductRequest.ProductId"/> dolu varsayılır: eksik ya da boş kimlik bundan önce
    /// <see cref="InvalidProductId"/> ile döner (adım 4). Fotoğraf anahtarı kırpılmaz; sunucunun verdiği anahtar
    /// birebir beklenir.
    /// </remarks>
    public static ProductEntryRejection? Validate(CompleteProductRequest req, Guid licenseId)
    {
        var productId = req.ProductId
            ?? throw new ArgumentException("ProductId dolu olmalı; eksik kimlik Validate'ten önce reddedilir.", nameof(req));

        // 1. Ad.
        var name = Clean(req.Name);
        if (name is null) return MissingName;
        if (name.Length > CatalogLimits.ProductName) return NameTooLong;

        // 2–3. Fiyat ve maliyet.
        if (req.DefaultPrice is not { } price) return MissingPrice;
        if (!IsMoney(price)) return InvalidPrice;
        if (req.Cost is { } cost && !IsMoney(cost)) return InvalidCost;

        // 4. Raf.
        if (Clean(req.ShelfLocation) is { Length: > CatalogLimits.ShelfLocation }) return ShelfTooLong;

        // 5. Beden şekli.
        if (req.HasSizes is not { } hasSizes) return InvalidSizeShape;
        if (!hasSizes)
        {
            if (req.Sizes is not null) return InvalidSizeShape;
        }
        else
        {
            if (req.Sizes is null || req.Quantity is not null || req.Sizes.Any(s => s is null)) return InvalidSizeShape;
            if (req.Sizes.Count == 0) return SizesEmpty;
            if (req.Sizes.Count > CatalogLimits.MaxBulkVariants) return TooManySizes;
        }

        if (hasSizes)
        {
            var sizes = req.Sizes!;

            // 6. Beden satırları: her satırda önce değer, sonra uzunluk.
            var values = new string[sizes.Count];
            for (var i = 0; i < sizes.Count; i++)
            {
                var value = Clean(sizes[i]!.Value);
                if (value is null) return MissingSize(i);
                if (value.Length > CatalogLimits.AxisValue) return SizeTooLong(i);
                values[i] = value;
            }

            // 7. İstek içinde tekrar eden beden (arama ve benzersiz indeksle aynı normalleştirme).
            if (VariantValues.FirstDuplicate(values.Select(v => (VariantValues.Normalize(v), "")).ToList()) is { } dup)
                return DuplicateSize(values[dup.First], values[dup.Second], dup.Second);

            // 8. Adetler.
            for (var i = 0; i < sizes.Count; i++)
                if (sizes[i]!.Quantity is { } q && !IsQuantity(q))
                    return InvalidQuantity($"sizes[{i}].quantity");
        }
        else if (req.Quantity is { } quantity && !IsQuantity(quantity))
        {
            return InvalidQuantity("quantity");
        }

        // 9. Kod biçimi.
        if (req.BroadcastCode is not null)
        {
            ProductEntryRejection? codeRejection = BroadcastCodeRules.CheckFormat(req.BroadcastCode, out _) switch
            {
                BroadcastCodeFormat.Valid => null,
                BroadcastCodeFormat.Blank => MissingCode,
                BroadcastCodeFormat.TooLong => CodeTooLong,
                BroadcastCodeFormat.NoLetterOrDigit => InvalidCode,
                BroadcastCodeFormat.ReservedBarcode => ReservedBarcodeFormat,
                var other => throw new UnreachableException($"Bilinmeyen kod biçimi sonucu: {other}"),
            };
            if (codeRejection is not null) return codeRejection;
        }

        // 10. Fotoğraf listesi: sayı, öğe, önek, istek içinde tekrar, anahtar uzunluğu.
        if (req.Photos is { } photos)
        {
            if (photos.Count > CatalogLimits.MaxProductPhotos) return TooManyPhotos;

            var prefix = BroadcastMediaKeys.ProductPhotoPrefix(licenseId, productId);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < photos.Count; i++)
            {
                var key = photos[i]?.ObjectKey;
                if (key is null
                    || !key.StartsWith(prefix, StringComparison.Ordinal)
                    || !seen.Add(key)
                    || key.Length > CatalogLimits.PhotoObjectKey)
                    return PhotoKeyInvalid(i);
            }
        }

        return null;
    }

    /// <summary>
    /// Gövdede Stok isteyen bir alan var mı (§6.1.3): <c>broadcastCode</c>, <c>quantity</c> ya da herhangi bir
    /// bedenin <c>quantity</c>'si; değer <c>null</c> ya da 0 olsa bile. Doğrulanmamış istekle de çağrılır: null
    /// listede ve null öğede atmaz.
    /// </summary>
    public static bool HasStockFields(CompleteProductRequest req)
        => req.BroadcastCodeSpecified
           || req.QuantitySpecified
           || req.Sizes?.Any(s => s?.QuantitySpecified == true) == true;

    /// <summary>
    /// Yazılacak Giriş hareketi sayısı: 1 ve üstü adetler (0 ya da null hareket yazmaz). Günlük satırı için her
    /// istekte çalışır; null listede ve null öğede atmaz.
    /// </summary>
    public static int MovementCount(CompleteProductRequest req)
        => req.HasSizes == true
            ? req.Sizes?.Count(s => s?.Quantity >= 1) ?? 0
            : req.Quantity >= 1 ? 1 : 0;

    /// <summary>
    /// Kırpar; boş ya da yalnız boşluksa <c>null</c>. Kuralın tek tanımı <see cref="VariantValues.Trim"/>: beden
    /// değeri eski uçlarla aynı kırpılır (§6.1.12).
    /// </summary>
    public static string? Clean(string? value) => VariantValues.Trim(value);

    /// <summary>
    /// Tekrar özeti: kanonik içeriğin SHA-256'sı (32 bayt). Anlamı aynı iki gövde aynı baytı verir: metinler
    /// kırpılır (boşsa null), tutarlar sondaki sıfırsız yazılır, eksik adet 0, eksik fotoğraf listesi boş dizi
    /// sayılır. <c>productId</c> girmez. Doğrulanmamış istekle de çağrılır: null listede ve null öğede atmaz.
    /// </summary>
    /// <remarks>
    /// Biçim (girintisiz JSON, bu alan sırasıyla) saklı özetlerin karşılaştırıldığı sözleşmedir; değişirse
    /// <see cref="DigestFormat"/> artar.
    /// </remarks>
    public static byte[] Digest(CompleteProductRequest req)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("kind", LogKind);
            w.WriteNumber("format", DigestFormat);
            WriteText(w, "name", Clean(req.Name));
            WriteMoney(w, "defaultPrice", req.DefaultPrice);
            WriteMoney(w, "cost", req.Cost);
            WriteText(w, "categoryId", req.CategoryId?.ToString("N"));
            WriteText(w, "shelfLocation", Clean(req.ShelfLocation));

            if (req.HasSizes is { } hasSizes) w.WriteBoolean("hasSizes", hasSizes);
            else w.WriteNull("hasSizes");

            if (req.Sizes is null)
            {
                w.WriteNull("sizes");
            }
            else
            {
                w.WriteStartArray("sizes");
                foreach (var size in req.Sizes)
                {
                    if (size is null)
                    {
                        w.WriteNullValue();
                        continue;
                    }

                    w.WriteStartObject();
                    WriteText(w, "value", Clean(size.Value));
                    w.WriteNumber("quantity", size.Quantity ?? 0);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }

            w.WriteNumber("quantity", req.Quantity ?? 0);
            WriteText(w, "broadcastCode", Clean(req.BroadcastCode));

            w.WriteStartArray("photos");
            if (req.Photos is { } photos)
            {
                foreach (var photo in photos)
                {
                    if (photo is null)
                    {
                        w.WriteNullValue();
                        continue;
                    }

                    w.WriteStartObject();
                    WriteText(w, "objectKey", photo.ObjectKey);
                    WriteNumber(w, "width", photo.Width);
                    WriteNumber(w, "height", photo.Height);
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();

            w.WriteEndObject();
        }

        return SHA256.HashData(buffer.WrittenSpan);
    }

    /// <summary>Sondaki sıfırlar atılır (450,00 → "450"); 28 = <c>decimal</c>'ın en büyük ölçeği, yuvarlama olmaz.</summary>
    private static readonly string MoneyFormat = "0." + new string('#', 28);

    private static bool IsMoney(decimal value)
        => value >= 0 && value < MoneyCeiling && decimal.Round(value, 2) == value;

    private static bool IsQuantity(int value) => value is >= 0 and <= MaxQuantity;

    private static void WriteText(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null) w.WriteNull(name);
        else w.WriteString(name, value);
    }

    private static void WriteNumber(Utf8JsonWriter w, string name, int? value)
    {
        if (value is { } v) w.WriteNumber(name, v);
        else w.WriteNull(name);
    }

    private static void WriteMoney(Utf8JsonWriter w, string name, decimal? value)
    {
        w.WritePropertyName(name);
        if (value is { } v) w.WriteRawValue(v.ToString(MoneyFormat, CultureInfo.InvariantCulture));
        else w.WriteNullValue();
    }
}
