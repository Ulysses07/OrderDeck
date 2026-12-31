namespace OrderDeck.LicenseServer.Services.Observability;

/// <summary>
/// PII (kişisel veri) masking helpers for log statements. KVKK perspectifinden,
/// hata log'larında müşteri email/telefon/isim ham olarak görünmemeli — log
/// dosyaları yedeklenince hassas veri kopyalanır, üçüncü kişiler tarafından
/// (destek ekibi vs.) görülebilir.
///
/// Bu helper'ı kullanım kuralı: structured logging parametresi olarak ham
/// değeri vermek yerine masked versiyon ver:
///
///   <c>_log.LogWarning("SMTP failed for {Email}", PiiMasker.MaskEmail(toEmail));</c>
///
/// Templates (ILogger context provider'lar tarafından enriched) zaten
/// structured — Mask helper return değeri direkt string olduğu için
/// log analytics tooling'i still kullanışlı kalır.
/// </summary>
public static class PiiMasker
{
    /// <summary>
    /// "ahmet@example.com" → "a***@e***.com". Boş/null veya invalid format
    /// için "***" döner. KVKK incident response'unda email pattern'i hâlâ
    /// audit edilebilir (domain TLD görünür) ama tam adres rebuild edilemez.
    /// </summary>
    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return "***";

        var at = email.IndexOf('@');
        if (at <= 0 || at == email.Length - 1) return "***";

        var local = email[..at];
        var domain = email[(at + 1)..];

        var localMasked = local.Length == 1
            ? local + "***"
            : local[0] + "***";

        var dot = domain.LastIndexOf('.');
        string domainMasked;
        if (dot <= 0 || dot == domain.Length - 1)
        {
            domainMasked = domain[0] + "***";
        }
        else
        {
            domainMasked = domain[0] + "***" + domain[dot..];
        }

        return $"{localMasked}@{domainMasked}";
    }

    /// <summary>
    /// "+90 555 123 45 67" → "***45 67" (son 4 hane). Boş/null → "***".
    /// Operatör destek vakasında müşteriyi son 4 hane ile eşleştirmek
    /// (banka standart pratiği) için yeterli; tam telefon rebuild edilemez.
    /// </summary>
    public static string MaskPhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return "***";

        var digits = new System.Text.StringBuilder();
        foreach (var c in phone)
        {
            if (char.IsDigit(c)) digits.Append(c);
        }

        if (digits.Length < 4) return "***";

        var last4 = digits.ToString()[^4..];
        return "***" + last4;
    }

    /// <summary>
    /// Panelde gösterilen telefon (yazım düzeltme spec 2026-12-22 §13): yalnız son 2 hane, <c>"*** ** 12"</c>.
    /// <see cref="MaskPhone"/> 4 hane gösterir; panel iletişim verisini son 2 haneyle gösterir. Boş ya da null → null
    /// (gösterilecek alan yok); 3'ten az hanesi olan değerde hiç hane görünmez: <c>"***"</c>.
    /// </summary>
    public static string? PhoneLast2(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        return ShownLast2(new string(phone.Where(char.IsDigit).ToArray()));
    }

    /// <summary>
    /// Panelde gösterilen TCKN (spec 2026-12-22 §13): çözülmüş değerin yalnız son 2 karakteri, <c>"*** ** 12"</c>; şifreli
    /// metni çağıran önce çözer. Boş ya da null → null; 3 karakterden kısa değerde hiç karakter görünmez: <c>"***"</c>.
    /// </summary>
    public static string? TcknLast2(string? tckn)
    {
        if (string.IsNullOrWhiteSpace(tckn)) return null;
        return ShownLast2(tckn.Trim());
    }

    /// <summary>
    /// Panelde gösterilen e-posta (spec 2026-12-22 §13): yerel bölümün yalnız son 2 karakteri ve alan adının uzantısı,
    /// <c>"ornek42@example.com"</c> → <c>"***42@***.com"</c>. Boş ya da null → null; yerel bölümü 3 karakterden kısa
    /// adreste yerel bölümden hiç karakter görünmez: <c>"***@***.com"</c>. Uzantısız alan adı <c>"***"</c> olur; biçimi
    /// bozuk değerde (<c>@</c> yok, başta ya da sonda) hiçbir karakter görünmez: <c>"***"</c>.
    /// </summary>
    public static string? EmailLast2(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var value = email.Trim();
        var at = value.IndexOf('@');
        if (at <= 0 || at == value.Length - 1) return "***";

        var local = value[..at];
        var domain = value[(at + 1)..];
        var dot = domain.LastIndexOf('.');
        var suffix = dot > 0 && dot < domain.Length - 1 ? domain[dot..] : "";
        return $"***{(local.Length < 3 ? "" : local[^2..])}@***{suffix}";
    }

    /// <summary>Son 2 karakter <c>"*** ** "</c> önekiyle; 3 karakterden kısa değerde <c>"***"</c>.</summary>
    private static string ShownLast2(string value) => value.Length < 3 ? "***" : "*** ** " + value[^2..];

    /// <summary>
    /// "Ahmet Yıldız" → "A*** Y***". Tek kelime ise "A***".
    /// Destek vakasında "ilk harf eşleşmesi" için yeterli, gizlilik korur.
    /// </summary>
    public static string MaskName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "***";

        var parts = name.Trim().Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "***";

        var masked = new string[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            masked[i] = parts[i].Length > 0 ? parts[i][0] + "***" : "***";
        }
        return string.Join(' ', masked);
    }
}
