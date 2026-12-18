namespace OrderDeck.LicenseServer.Services.Auth;

/// <summary>
/// Elemanın panelde açılabilen dokuz bölümü. Değer <c>OperatorUser</c> satırında
/// tek sayı olarak saklanır; bitler ve sıraları kalıcı sözleşmedir.
/// </summary>
[Flags]
public enum PanelSection
{
    None = 0,
    Payments = 1,
    Orders = 2,
    Catalog = 4,
    Stock = 8,
    Customers = 16,
    WhatsApp = 32,
    Announcements = 64,
    Reports = 128,
    Returns = 256,
    All = 511,
}

/// <summary>
/// Bölüm maskesi ile API'nin anahtar dizisi arasındaki tek sözlük.
/// <see cref="PanelSection.None"/> ve <see cref="PanelSection.All"/> dış anahtar değildir.
/// Eşleme sıralı (ordinal) karşılaştırır; kültür ve harf büyüklüğü dönüşümü yapılmaz.
/// </summary>
public static class PanelSections
{
    // Sıra sabit: Keys() bu sırayla döner, panel de bu sırayı gösterir.
    private static readonly (PanelSection Section, string Key)[] Map =
    [
        (PanelSection.Payments, "payments"),
        (PanelSection.Orders, "orders"),
        (PanelSection.Catalog, "catalog"),
        (PanelSection.Stock, "stock"),
        (PanelSection.Customers, "customers"),
        (PanelSection.WhatsApp, "whatsapp"),
        (PanelSection.Announcements, "announcements"),
        (PanelSection.Reports, "reports"),
        (PanelSection.Returns, "returns"),
    ];

    /// <summary>
    /// Anahtar dizisini maskeye çevirir. Boş dizi geçerlidir (hiçbir bölüm açık değil).
    /// Null dizi, null öge, tekrar eden veya bilinmeyen anahtar dizinin tamamını
    /// geçersiz kılar; o durumda <paramref name="value"/> <see cref="PanelSection.None"/> olur.
    /// </summary>
    public static bool TryParse(IReadOnlyList<string>? keys, out PanelSection value)
    {
        value = PanelSection.None;
        if (keys is null) return false;

        var result = PanelSection.None;
        foreach (var key in keys)
        {
            var section = Find(key);
            if (section == PanelSection.None || (result & section) != 0) return false;
            result |= section;
        }

        value = result;
        return true;
    }

    /// <summary>
    /// Maskedeki tanımlı bölümlerin anahtarları, sabit sırayla. Tanımsız bitler yok sayılır.
    /// </summary>
    public static string[] Keys(PanelSection value)
    {
        var keys = new List<string>(Map.Length);
        foreach (var (section, key) in Map)
        {
            if ((value & section) == section) keys.Add(key);
        }
        return keys.ToArray();
    }

    private static PanelSection Find(string? key)
    {
        if (key is null) return PanelSection.None;
        foreach (var (section, candidate) in Map)
        {
            if (string.Equals(candidate, key, StringComparison.Ordinal)) return section;
        }
        return PanelSection.None;
    }
}
