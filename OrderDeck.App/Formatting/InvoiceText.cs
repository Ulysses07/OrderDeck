using System.Globalization;
using System.Text.RegularExpressions;
using OrderDeck.Core.Customers;

namespace OrderDeck.App.Formatting;

/// <summary>
/// Şirket adına fatura bloğunun ekran metinleri (spec 2026-12-23 §8): müşteri kartının salt okunur fatura satırı ve fatura
/// türünün adı. Tür ayrı alan değildir, vergi nosunun uzunluğundandır (<see cref="InvoiceBlock.IsSoleProprietor"/>).
/// Prototipten bilinçli sapma (plan Görev 12 Step 5): blok yoksa kartta satır hiç yoktur ("Bireysel" yazılmaz), beyan
/// yoksa "Hayır" yazılmaz.
/// </summary>
public static class InvoiceText
{
    private const string TaxOfficeSuffix = "Vergi Dairesi";

    /// <summary>Parçaların ayracı: önce bölünmez boşluk (U+00A0), sonra "·", sonra düz boşluk. Satır kartın metin kutusunda
    /// kaydırılır; düz " · " ile yeni satır "·" ile başlayabiliyordu (Görev 12 uçtan uca turu). Bölünmez boşluk "·"yu önceki
    /// parçaya bağlar, satır yalnız "·"dan sonra kırılır: ayraç satır sonunda kalır.</summary>
    private const string Separator = "\u00A0· ";

    /// <summary>Sonu ayrı bir sözcük olarak (öncesinde boşluk ya da başlangıç) "V.D." ya da "VD", harf duyarsız.</summary>
    private static readonly Regex AbbreviatedSuffix =
        new(@"(?:^|\s)(?:V\.D\.|VD)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Fatura türünün adı (prototipin kart satırı): blok yoksa "Bireysel"; 11 haneli vergi noda (şahıs şirketi,
    /// sahibinin TC kimlik nosu) "Kurumsal (şahıs şirketi)", değilse "Kurumsal (şirket)".</summary>
    public static string KindLabel(InvoiceBlock? b) => b switch
    {
        null => "Bireysel",
        { IsSoleProprietor: true } => "Kurumsal (şahıs şirketi)",
        _ => "Kurumsal (şirket)",
    };

    /// <summary>
    /// Kartın fatura satırı: "{tür} · {unvan} · VKN/TCKN {vergi no} · {daire} Vergi Dairesi", beyan varsa
    /// " · e-Fatura mükellefi (beyan)", sonra " · Fatura adresi: " ve "kargo adresiyle aynı" ya da
    /// "{adres}, {ilçe} / {il}". Vergi no olduğu gibi yazılır (baştaki sıfır korunur). Daire adı eki zaten taşıyorsa
    /// (<see cref="TaxOfficeText"/>) ek tekrarlanmaz. Boş parça ayracıyla birlikte yazılmaz: unvan ya da daire boşsa o bölüm;
    /// ayrı fatura adresinde yalnız dolu parçalar birleşir, hiçbiri yoksa adres bölümü yazılmaz. Eksik blok
    /// (<see cref="InvoiceBlock.IsComplete"/> değil) da kartta görünür. Parçalar arasındaki " · " ayracının ilk boşluğu
    /// bölünmez boşluktur (<see cref="Separator"/>): kaydırılan satır "·" ile başlamaz.
    /// </summary>
    public static string CardLine(InvoiceBlock b)
    {
        var parts = new List<string> { KindLabel(b) };
        if (!string.IsNullOrWhiteSpace(b.Title)) parts.Add(b.Title);
        parts.Add($"VKN/TCKN {b.TaxNumber}");
        if (!string.IsNullOrWhiteSpace(b.TaxOffice)) parts.Add(TaxOfficeText(b.TaxOffice));
        if (b.EInvoiceDeclared) parts.Add("e-Fatura mükellefi (beyan)");
        var address = b.AddressSameAsShipping
            ? "kargo adresiyle aynı"
            : JoinFilled(", ", b.Address, JoinFilled(" / ", b.District, b.City));
        if (address.Length > 0) parts.Add($"Fatura adresi: {address}");
        return string.Join(Separator, parts);
    }

    /// <summary>Dolu (boş ya da yalnız boşluk olmayan) parçalar, aralarında <paramref name="separator"/>; hiçbiri dolu değilse "".</summary>
    private static string JoinFilled(string separator, params string?[] parts)
        => string.Join(separator, parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    /// <summary>Daire ve "Vergi Dairesi" eki. Ad eki zaten taşıyorsa ek yazılmaz: "Vergi Dairesi" adın herhangi bir yerinde
    /// ayrı sözcük olarak geçiyorsa (resmî ad "… Vergi Dairesi Müdürlüğü"; harf duyarsız, Türkçe kuralla ya da değişmez
    /// kültürle: Türkçe kuralda ASCII "I", "ı"nın büyüğüdür, İngilizce klavyeyle yazılmış "VERGI DAIRESI" ancak değişmez
    /// kültürle eşleşir) ya da sonu ayrı bir sözcük olarak "V.D." ya da "VD".</summary>
    private static string TaxOfficeText(string office)
        => ContainsWord(TrFormats.TR.CompareInfo, office, TaxOfficeSuffix)
           || ContainsWord(CultureInfo.InvariantCulture.CompareInfo, office, TaxOfficeSuffix)
           || AbbreviatedSuffix.IsMatch(office)
            ? office
            : $"{office} {TaxOfficeSuffix}";

    /// <summary><paramref name="text"/>, <paramref name="word"/>'ü ayrı sözcük olarak (eşleşmenin iki yanında harf ya da
    /// rakam yok) taşıyor mu; harf duyarsız, <paramref name="compare"/>'in kuralıyla.</summary>
    private static bool ContainsWord(CompareInfo compare, string text, string word)
    {
        for (var start = 0; start < text.Length;)
        {
            var at = compare.IndexOf(text.AsSpan(start), word, CompareOptions.IgnoreCase, out var length);
            if (at < 0) return false;
            at += start;
            var end = at + length;
            if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (end >= text.Length || !char.IsLetterOrDigit(text[end])))
                return true;
            start = at + 1;
        }
        return false;
    }
}
