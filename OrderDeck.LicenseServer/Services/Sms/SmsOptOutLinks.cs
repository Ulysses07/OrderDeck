using System.Security.Cryptography;

namespace OrderDeck.LicenseServer.Services.Sms;

/// <summary>
/// Ticari kampanya SMS'inin sonuna eklenen ret satırının TEK kurucusu
/// (spec docs/superpowers/specs/2026-12-25-sms-ret-baglantisi-design.md §6.1).
/// Önizleme, kampanya açılışı ve gönderim işi buradan geçer: satır tek yerde
/// değişir, segment hesabı ile giden metin ayrışmaz.
///
/// <para><b>Satır:</b> <c>Ret: {Host}/ret/{kod}</c>, gövdeye satır sonuyla
/// eklenir. Yalnız GSM-7 temel alfabe karakterleri: tek bir Türkçe harf mesajı
/// UCS-2'ye çevirip SMS başına 160 karakteri 70'e düşürürdü. Prod adresiyle
/// satır 34 karakter, satır sonuyla 35.</para>
///
/// <para><b>Kod:</b> 8 karakter base62, kriptografik rastgele
/// (62⁸ ≈ 2,2×10¹⁴; tahmin edilemez). Sabit uzunluk bilinçli: operatörler
/// ticari SMS'in sonuna B001 gibi bir ek koyuyor; boşluksuz yapışırsa bağlantı
/// <c>…/ret/Ab3dE9xKB001</c> olur ve <see cref="TryParseCode"/> yalnız ilk 8
/// karakteri okuyarak yine doğru alıcıyı bulur.</para>
/// </summary>
public sealed class SmsOptOutLinks
{
    public const int CodeLength = 8;

    private const string Base62 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>Segment hesabı için gerçek kodla aynı uzunlukta yer tutucu.</summary>
    private static readonly string SampleCode = new('A', CodeLength);

    /// <param name="config"><c>App:PublicBaseUrl</c> zorunlu — e-posta
    /// bağlantılarıyla aynı taban (prod <c>https://orderdeckapp.com</c>). Yoksa
    /// sınıf ilk çözümlendiği anda (ilk önizleme ya da gönderim) düşer:
    /// localhost'a giden bir ret bağlantısıyla ticari SMS göndermek, ret imkânı
    /// olmayan SMS göndermekten farksız.</param>
    public SmsOptOutLinks(IConfiguration config)
    {
        var baseUrl = config["App:PublicBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException(
                "App:PublicBaseUrl ayarı gerekli: SMS ret bağlantısının adresi buradan kurulur.");
        Host = HostOf(baseUrl);
    }

    /// <summary>Şemasız ve sondaki eğik çizgisiz adres (SMS'te her karakter
    /// para): <c>orderdeckapp.com</c>.</summary>
    public string Host { get; }

    public static string NewCode() => RandomNumberGenerator.GetString(Base62, CodeLength);

    /// <summary>Yol parçasının ilk <see cref="CodeLength"/> karakteri kod;
    /// kalanı (operatör eki, noktalama) yok sayılır. Kısa ya da alfabe dışı
    /// karakterli parça geçersiz.</summary>
    public static bool TryParseCode(string? pathSegment, out string code)
    {
        code = "";
        if (pathSegment is null || pathSegment.Length < CodeLength) return false;

        var head = pathSegment[..CodeLength];
        foreach (var ch in head)
        {
            if (!char.IsAsciiLetterOrDigit(ch)) return false;
        }

        code = head;
        return true;
    }

    public string Line(string code) => $"Ret: {Host}/ret/{code}";

    public string Compose(string body, string code) => body + "\n" + Line(code);

    /// <summary><see cref="Compose"/> ile aynı metin, gerçek kod yerine aynı
    /// uzunlukta yer tutucuyla: önizlemede gösterilir.</summary>
    public string ComposePreview(string body) => Compose(body, SampleCode);

    /// <summary>Gönderimde gidecek metnin (gövde + satır) segment sayısı.
    /// Önizleme ve kampanya açılışı bunu kullanır; yayıncı gerçek maliyeti
    /// görür.</summary>
    public int SegmentsFor(string body) => SmsSegmentCalculator.Segments(ComposePreview(body));

    private static string HostOf(string baseUrl)
    {
        var s = baseUrl.Trim();
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        return s.TrimEnd('/');
    }
}
