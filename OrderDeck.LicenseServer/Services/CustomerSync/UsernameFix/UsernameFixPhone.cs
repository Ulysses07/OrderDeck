using OrderDeck.LicenseServer.Services.IntakeForm;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmesinin telefon eşitliği (spec 2026-12-22 §6): ret kuralı, takma ad yedeği ve form listesi hep bununla
/// karşılaştırır. Birleşik müşteri tasarımının §9.1 uyarı kuralının (masaüstünde <c>MergeConfirmViewModel.PhoneKey</c>)
/// yapısındadır: sabit hat ve yabancı numara da yakalanır. Birebir aynı değildir: sunucunun <see cref="PhoneNormalizer"/>'ı
/// abone numarasının 5 ile başladığını denetlemez, masaüstündeki <c>OrderDeck.Core</c> eşi denetler. Eşitlik sonucu yalnız
/// 0 ya da 90 ile başlayan 10 haneli bozuk yazımlarda ayrışır (9 haneli cebin başına 0 eklenmiş hâli gibi). Spec sunucunun
/// normalleştiricisini adlandırır; kayıt formu telefonu da onunla saklar, bu yüzden saklanan biçim ham yazıma her zaman
/// eşittir. Shopper yolları bunu değil OTP'li <c>WpfCustomerLinkMatcher.PhoneProves</c>'u kullanır.
/// </summary>
public static class UsernameFixPhone
{
    /// <summary>Karşılaştırma anahtarı: <see cref="PhoneNormalizer.NormalizeTr"/>; o null ise yalnız rakamlar, baştaki
    /// "90" ya da "0" atılarak. Rakam kalmazsa null.</summary>
    public static string? KeyOf(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        if (PhoneNormalizer.NormalizeTr(phone) is { } normalized) return normalized;

        var digits = new string(phone.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("90", StringComparison.Ordinal)) digits = digits[2..];
        else if (digits.StartsWith('0')) digits = digits[1..];
        return digits.Length == 0 ? null : digits;
    }

    /// <summary>Telefon dolu mu: anahtarı (<see cref="KeyOf"/>) var. Rakamı olmayan değer ("-", "yok") ve yalnız önekten
    /// oluşan değer boştur. Düzeltmenin "telefon dolu" tanımı budur: S3 satır kuralı ve alan kuralının "biri boşsa dolu olan"ı
    /// bunu kullanır.</summary>
    public static bool IsFilled(string? phone) => KeyOf(phone) is not null;

    /// <summary>İki telefon eşit mi: iki anahtar da dolu ve ordinal eşit. Boş telefon hiçbir telefona eşit değildir.</summary>
    public static bool Same(string? a, string? b)
        => KeyOf(a) is { } left && KeyOf(b) is { } right && string.Equals(left, right, StringComparison.Ordinal);
}
