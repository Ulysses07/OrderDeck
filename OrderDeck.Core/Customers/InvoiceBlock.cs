using System;
using System.Collections.Generic;
using System.Linq;

namespace OrderDeck.Core.Customers;

/// <summary>
/// Müşteri satırındaki şirket adına fatura bloğu (spec 2026-12-23 §8; göç 056): kendi damgalı (<c>InvoiceChangedAt</c>)
/// tek senkron birimi, her yolda BÜTÜN yazılır ya da bütün doldurulur. Blok vergi nosu doluysa vardır; vergi nosu boşsa
/// blok boştur (sekiz parça boş) ve bu tip kurulmaz (<see cref="FromColumns"/> null döner). Tür ayrı alan değildir:
/// vergi nosunun uzunluğundan, 10 hane şirket (VKN), 11 hane şahıs şirketi (sahibinin TC kimlik nosu). "Kargo adresiyle
/// aynı" seçiliyken fatura il, ilçe ve adresi boştur. Unvan <see cref="Customer.FullName"/>'e ya da
/// <see cref="Customer.DisplayName"/>'e yazılmaz (termal etiket, WhatsApp {ad} ve arama değişmez).
/// <para><b>Yazar sözleşmesi:</b> masaüstünde bloğu kolonlara yazan her yol (form yazımı, tek seferlik yetişme ve
/// "Şirket faturasını kaldır"; plan 2026-12-23 Görev 7, 9, 10) sekiz kolonun değerlerini <see cref="ColumnsOf"/>'tan
/// alır: metinler kırpılmış (boş metin NULL), iki bayrak dolu, "aynı adres" seçiliyken il, ilçe ve adres NULL. Böylece
/// göç 056'nın damga tetikleyicisinin "değişti" ölçütü ile <see cref="FromColumns"/>'un okuması aynı bloğu görür; aynı
/// okunan bloğa taze damga basılmaz (o damga son yazan kazanır kuralıyla öbür bilgisayarın gerçek düzenlemesini
/// yenebilirdi). Ham yazım bunu bozardı: ör. SQLite'ın TRIM'i yalnız boşluğu kırpar, C#'ın Trim'i her beyaz boşluğu.</para>
/// </summary>
/// <param name="Title">Firma adı (vergi levhasındaki unvan).</param>
/// <param name="TaxNumber">VKN ya da şahıs şirketinde TCKN; düz metin, baştaki sıfır korunur.</param>
/// <param name="TaxOffice">Vergi dairesi (serbest metin).</param>
/// <param name="EInvoiceDeclared">"E-fatura mükellefiyim": müşterinin beyanı, GİB kaydı değil.</param>
/// <param name="AddressSameAsShipping">Fatura adresi kargo adresiyle aynı; öyleyse il, ilçe ve adres boş.</param>
public sealed record InvoiceBlock(
    string Title,
    string TaxNumber,
    string TaxOffice,
    bool EInvoiceDeclared,
    bool AddressSameAsShipping,
    string? City,
    string? District,
    string? Address)
{
    /// <summary>Şahıs şirketi: vergi no 11 hane (sahibinin TC kimlik nosu); 10 hane şirkettir.</summary>
    public bool IsSoleProprietor => TaxNumber.Length == 11;

    /// <summary>Faturaya yetecek kadar tam: unvan ve daire dolu; vergi no yalnız rakam ve 10 ya da 11 hane (kontrol
    /// hanesine bakılmaz, onu form sunucuda denetler); kargo adresiyle aynı ya da il, ilçe ve adres dolu.</summary>
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(Title)
        && !string.IsNullOrWhiteSpace(TaxOffice)
        && TaxNumber.Length is 10 or 11
        && TaxNumber.All(char.IsAsciiDigit)
        && (AddressSameAsShipping
            || (!string.IsNullOrWhiteSpace(City)
                && !string.IsNullOrWhiteSpace(District)
                && !string.IsNullOrWhiteSpace(Address)));

    /// <summary>Müşteri satırının dokuz blok kolonundan sekiz parçası (damga ayrı). Vergi nosu boşsa null (blok yok;
    /// damga doluysa kaldırılmış). Metinler kırpılır: unvan, vergi no ve daire null ise "", boş adres parçası null.
    /// Bayrak null ise beyan yok (<c>false</c>), adres kargo adresiyle aynı (<c>true</c>; formun varsayılanı).</summary>
    public static InvoiceBlock? FromColumns(
        string? title, string? taxNumber, string? taxOffice,
        bool? eInvoiceDeclared, bool? addressSameAsShipping,
        string? city, string? district, string? address)
    {
        var tax = taxNumber?.Trim();
        if (string.IsNullOrEmpty(tax)) return null;
        return new InvoiceBlock(
            title?.Trim() ?? "",
            tax,
            taxOffice?.Trim() ?? "",
            eInvoiceDeclared ?? false,
            addressSameAsShipping ?? true,
            BlankToNull(city),
            BlankToNull(district),
            BlankToNull(address));
    }

    /// <summary>Bloğun yazılacak sekiz kolonu (yazar sözleşmesi, bkz. tip belgesi; damga ayrı). Blok null ya da vergi
    /// nosu boşsa sekizi null. Değilse metinler kırpılmış, boş metin null; iki bayrak dolu; kargo adresiyle aynıysa il,
    /// ilçe ve adres null. Vergi nosu dolu her <c>b</c> için <c>FromColumns(ColumnsOf(b))</c>, <c>b</c>'nin
    /// normalleştirilmiş hâlidir.</summary>
    public static InvoiceColumns ColumnsOf(InvoiceBlock? block)
    {
        var taxNumber = BlankToNull(block?.TaxNumber);
        if (block is null || taxNumber is null) return default;
        var same = block.AddressSameAsShipping;
        return new InvoiceColumns(
            BlankToNull(block.Title),
            taxNumber,
            BlankToNull(block.TaxOffice),
            block.EInvoiceDeclared,
            same,
            same ? null : BlankToNull(block.City),
            same ? null : BlankToNull(block.District),
            same ? null : BlankToNull(block.Address));
    }

    private static string? BlankToNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// Fatura bloğunun müşteri satırına yazılan sekiz kolonu (damga hariç): <see cref="InvoiceBlock.ColumnsOf"/>'un çıktısı,
/// bloğu yazan SQL'in değerleri. Bayraklar SQLite'a 0/1 yazılır. Günlüğe yazılmaz: kendiliğinden ToString vergi nosunu
/// içerir.
/// </summary>
public readonly record struct InvoiceColumns(
    string? Title,
    string? TaxNumber,
    string? TaxOffice,
    bool? EInvoiceDeclared,
    bool? AddressSameAsShipping,
    string? City,
    string? District,
    string? Address);

/// <summary>
/// <see cref="InvoiceBlockRule"/>'un tek adayı: kişinin bir müşteri satırının bloğu (<see cref="Block"/>, vergi nosu
/// boşsa null) ve damgası (<see cref="ChangedAt"/>). Kalan alanlar yalnız Dönem Raporu için, kazanan adayın satırından
/// (bloğu yazan formun satırı; kart vermez): <see cref="FullName"/> şahıs şirketinin faturadaki adı; kargo adresinin üç
/// parçası (<see cref="Address"/>, <see cref="City"/>, <see cref="District"/>) ve <see cref="Email"/>, dönem satırlarında
/// yokken kişinin adresi ve e-postası (form Instagram'dan, alışveriş formu hiç görmemiş gruptaki TikTok hesabından).
/// </summary>
public sealed record InvoiceBlockCandidate(
    string CustomerId,
    string? GroupId,
    InvoiceBlock? Block,
    long? ChangedAt,
    string? FullName = null,
    string? Address = null,
    string? City = null,
    string? District = null,
    string? Email = null);

/// <summary>
/// Kişinin fatura bloğu: müşteri kartının ve Dönem Raporu'nun TEK kuralı (spec 2026-12-23 §8; "grup her yerde tek
/// kişi"). Blok, kişinin satırları arasında damgası en yeni olandan BÜTÜN okunur, alan alan seçilmez (iki formun
/// parçaları karışmaz). Damgalı boş blok bir değerdir: kaldırılmış ("Şirket faturasını kaldır"); daha eski dolu bloğa
/// düşülmez.
/// <list type="bullet">
/// <item>Aday: damgalı ya da bloğu dolu satır. Damgasız boş satır aday değildir (bloğu hiç olmamış satır kaldırma
///   sayılmaz).</item>
/// <item>Sıra: damgalılar önce, damga büyükten küçüğe, eşitlikte <c>CustomerId</c> ordinal. Damgasız dolu blok (taze
///   bilgisayarın doldurması) yalnız damgalı aday yokken seçilir.</item>
/// </list>
/// <para><b>Çağıranın sözleşmesi:</b> silinmiş (KVKK) satır aday verilmez. Boşaltılmış satırın blok değerleri boştur ama
/// damgası kalır; aday verilseydi o kalan damga kaldırma okunur, kişinin canlı satırlarındaki blok gizlenirdi.</para>
/// </summary>
public static class InvoiceBlockRule
{
    /// <summary>Kazanan aday; aday yoksa null. Kazananın bloğu null olabilir (kaldırılmış).</summary>
    public static InvoiceBlockCandidate? PickCandidate(IEnumerable<InvoiceBlockCandidate> candidates)
        => candidates
            .Where(c => c.ChangedAt is not null || c.Block is not null)
            .OrderBy(c => c.ChangedAt is null)
            .ThenByDescending(c => c.ChangedAt)
            .ThenBy(c => c.CustomerId, StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>Kişinin bloğu; yoksa ya da kaldırılmışsa (damgalı boş) null.</summary>
    public static InvoiceBlock? PickForPerson(IEnumerable<InvoiceBlockCandidate> candidates)
        => PickCandidate(candidates)?.Block;
}
