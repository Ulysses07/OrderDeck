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
    /// (<see cref="TaxOfficeText"/>) ek tekrarlanmaz; daire boşsa daire bölümü ayracıyla birlikte yazılmaz.
    /// </summary>
    public static string CardLine(InvoiceBlock b)
    {
        var line = $"{KindLabel(b)} · {b.Title} · VKN/TCKN {b.TaxNumber}";
        if (!string.IsNullOrWhiteSpace(b.TaxOffice)) line += $" · {TaxOfficeText(b.TaxOffice)}";
        if (b.EInvoiceDeclared) line += " · e-Fatura mükellefi (beyan)";
        return line + " · Fatura adresi: "
            + (b.AddressSameAsShipping ? "kargo adresiyle aynı" : $"{b.Address}, {b.District} / {b.City}");
    }

    /// <summary>Daire ve "Vergi Dairesi" eki. Ad eki zaten taşıyorsa ek yazılmaz: "Vergi Dairesi" ile bitiyorsa (harf
    /// duyarsız, Türkçe kuralla ya da değişmez kültürle: Türkçe kuralda ASCII "I", "ı"nın büyüğüdür, İngilizce klavyeyle
    /// yazılmış "VERGI DAIRESI" ancak değişmez kültürle eşleşir) ya da sonu ayrı bir sözcük olarak "V.D." ya da "VD".</summary>
    private static string TaxOfficeText(string office)
        => TrFormats.TR.CompareInfo.IsSuffix(office, TaxOfficeSuffix, CompareOptions.IgnoreCase)
           || CultureInfo.InvariantCulture.CompareInfo.IsSuffix(office, TaxOfficeSuffix, CompareOptions.IgnoreCase)
           || AbbreviatedSuffix.IsMatch(office)
            ? office
            : $"{office} {TaxOfficeSuffix}";
}
