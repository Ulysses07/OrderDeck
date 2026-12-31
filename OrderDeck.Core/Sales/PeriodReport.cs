using System;
using System.Collections.Generic;
using System.Linq;
using OrderDeck.Core.Customers;

namespace OrderDeck.Core.Sales;

/// <summary>
/// Dönem raporunun ham satırı: TEK bir platform hesabının TEK bir GÜNDEKİ
/// sipariş özeti. Aynı kişi birden fazla platformda ya da birden fazla günde
/// alışveriş yapmışsa burada birden fazla satır olarak görünür —
/// birleştirme <see cref="PeriodReportBuilder"/> işi.
///
/// Gün kırılımı e-Fatura için zorunlu: fatura günlük kesiliyor, yani aynı
/// kişinin farklı günlerdeki alımları ayrı faturalar.
/// </summary>
public sealed record PeriodAccountRow(
    string CustomerId,
    string? GroupId,
    string Platform,
    string Username,
    string? DisplayName,
    string? FullName,
    string? Tckn,
    string? Phone,
    string? Address,
    string? City,
    string? District,
    string? Email,
    long LastSeenAt,
    /// <summary>Yerel takvim günü, <c>yyyy-MM-dd</c>. Fatura gününü belirler.</summary>
    string Day,
    /// <summary>O gün bu hesap için basılan SON etiketin zamanı (unix saniye).
    /// Fatura saati buradan gelir.</summary>
    long LastPrintedAt,
    int OrderCount,
    decimal TotalAmount);

/// <summary>
/// Rapordaki bir KİŞİ — dönemin tamamı için toplanmış hâli. Aynı kişinin
/// farklı platform hesapları <c>GroupId</c> üzerinden tek satırda toplanmıştır.
/// Bu, operatörün ekranda gördüğü ve "Detay" sayfasına yazılan görünüm;
/// e-Fatura satırları için <see cref="PeriodInvoiceRow"/> kullanılır.
/// </summary>
public sealed record PeriodCustomerRow(
    string PersonKey,
    string? FullName,
    string? Tckn,
    string? Phone,
    string? Address,
    string? City,
    string? District,
    string? Email,
    string Accounts,
    string DisplayLabel,
    int AccountCount,
    int DayCount,
    int OrderCount,
    decimal TotalAmount,
    /// <summary>Kişinin şirket adına fatura bloğu (<see cref="PeriodReportBuilder.InvoicesByPerson"/>); yoksa ya da
    /// kaldırılmışsa null. Tam olmayabilir (<see cref="InvoiceBlock.IsComplete"/>): o zaman kişi "Eksik"tir.</summary>
    InvoiceBlock? Invoice = null)
{
    /// <summary>
    /// Fatura kesilebilir mi? e-Fatura satırıyla tek yüklem (<see cref="PeriodReportBuilder.CanInvoice"/>). Bloğu
    /// olmayan kişide tek şart Ad Soyad: adres/e-posta sütunları şablona yazılıyor ama boş olmaları yüklemeyi
    /// engellemiyor; TCKN de bilinmiyorsa ayardaki varsayılanla dolduruluyor. Şirket bloğunda (10 hane) blok tam olmalı,
    /// ad aranmaz (faturada unvan yazılır); şahıs şirketinde (11 hane) blok tam ve Ad Soyad dolu olmalı.
    /// </summary>
    public bool HasInvoiceInfo => PeriodReportBuilder.CanInvoice(FullName, Invoice);

    public string InvoiceStatusLabel => HasInvoiceInfo ? "Tam" : "Eksik";

    /// <summary>Ekranda gösterilecek tek satırlık adres: "Moda Cad. 5, Kadıköy/İstanbul".
    /// Excel'e il/ilçe ayrı sütunlarda gidiyor ama operatör adresi bütün görmeli.
    /// İl/ilçesi olmayan eski kayıtlarda yalnız serbest metin döner.</summary>
    public string AddressLine
    {
        get
        {
            var street = Address?.Trim() ?? "";
            var region = string.Join('/', new[] { District?.Trim(), City?.Trim() }
                .Where(s => !string.IsNullOrEmpty(s)));
            if (region.Length == 0) return street;
            return street.Length == 0 ? region : $"{street}, {region}";
        }
    }
}

/// <summary>
/// Tek bir e-Fatura satırı = bir kişinin bir GÜNDEKİ toplam alımı.
/// Şablonda bir fatura tek kalem olarak gidiyor (miktar 1, tutar KDV dahil).
/// Şablonun alıcı sütunları <c>Buyer*</c> üyelerinden yazılır: bloğu olan kişide şirket adına fatura (spec 2026-12-23
/// §8), olmayanda bugünkü kişi bilgisi.
/// </summary>
public sealed record PeriodInvoiceRow(
    string PersonKey,
    string Day,
    DateTimeOffset IssuedAt,
    /// <summary>Kişinin Ad Soyad'ı; adı olmayan şirket satırında "" (şirkette ad aranmaz).</summary>
    string FullName,
    string? Tckn,
    int OrderCount,
    decimal TotalAmount,
    /// <summary>Adresin serbest metin kısmı — şablonun "Alıcı Sokak" sütunu.
    /// 2026-08-03 öncesi kayıtlarda tüm adres burada, il/ilçe boş.</summary>
    string? Address = null,
    string? City = null,
    string? District = null,
    string? Email = null,
    /// <summary>Kişinin şirket adına fatura bloğu, tam (<see cref="InvoiceBlock.IsComplete"/>; eksik bloklu kişiye satır
    /// üretilmez); yoksa null.</summary>
    InvoiceBlock? Invoice = null)
{
    /// <summary>Şablonda ad ve soyad ayrı sütun; elimizde tek alan var.
    /// Kural: SON kelime soyad, öncesi ad. Tek kelimelik isimde soyad boş.</summary>
    public string FirstName
    {
        get
        {
            var i = FullName.LastIndexOf(' ');
            return i < 0 ? FullName : FullName[..i];
        }
    }

    public string LastName
    {
        get
        {
            var i = FullName.LastIndexOf(' ');
            return i < 0 ? "" : FullName[(i + 1)..];
        }
    }

    /// <summary>"Alıcı Ünvan/Adı" (25): şirkette (10 haneli vergi no) unvanın tamamı, ad/soyad diye bölünmez; şahıs
    /// şirketinde ve bloksuz kişide <see cref="FirstName"/>. Şahıs şirketinin unvanı, şablondaki yeri muhasebeciye
    /// sorulana dek yazılmaz (spec 2026-12-23 §8, §12).</summary>
    public string BuyerFirstName => Invoice is { IsSoleProprietor: false } company ? company.Title : FirstName;

    /// <summary>"Alıcı Soyadı" (26): şirkette boş; şahıs şirketinde ve bloksuz kişide <see cref="LastName"/>.</summary>
    public string BuyerLastName => Invoice is { IsSoleProprietor: false } ? "" : LastName;

    /// <summary>
    /// "Alıcı VKN/TCKN" (24): blokta vergi no; yoksa kişinin TCKN'si, o da yoksa <paramref name="defaultTckn"/> (bugünkü
    /// kural). Varsayılan şirket ve şahıs şirketi satırına hiçbir zaman yazılmaz. <c>AsText</c>: değer 0 ile başlıyor ya
    /// da sayıya çevrilemiyor; hücre metin yazılır (VKN 0 ile başlayabilir, sayı baştaki sıfırı yutardı), değilse sayı
    /// (örnek dosyadaki gibi). Boş değer yazılmaz.
    /// </summary>
    public (string Value, bool AsText) BuyerTaxIdCell(string defaultTckn)
    {
        var value = Invoice?.TaxNumber.Trim()
                    ?? (string.IsNullOrWhiteSpace(Tckn) ? defaultTckn.Trim() : Tckn.Trim());
        return (value, value.StartsWith('0') || !long.TryParse(value, out _));
    }

    /// <summary>"Alıcı Şehir" (28): blokta fatura adresi ayrıysa (<see cref="InvoiceBlock.AddressSameAsShipping"/>
    /// false) fatura ili, değilse kargo adresinin ili.</summary>
    public string BuyerCity => SeparateInvoiceAddress is { } b ? b.City ?? "" : City ?? "";

    /// <summary>"Alıcı İlçe" (29): <see cref="BuyerCity"/> gibi.</summary>
    public string BuyerDistrict => SeparateInvoiceAddress is { } b ? b.District ?? "" : District ?? "";

    /// <summary>"Alıcı Sokak" (30): <see cref="BuyerCity"/> gibi.</summary>
    public string BuyerStreet => SeparateInvoiceAddress is { } b ? b.Address ?? "" : Address ?? "";

    /// <summary>"Alıcı Vergi Dairesi" (35): blokta vergi dairesi, yoksa boş.</summary>
    public string BuyerTaxOffice => Invoice?.TaxOffice ?? "";

    private InvoiceBlock? SeparateInvoiceAddress => Invoice is { AddressSameAsShipping: false } b ? b : null;
}

/// <summary>
/// Dönem raporunda bir kişinin şirket adına fatura bloğu (<see cref="PeriodReportBuilder.InvoicesByPerson"/>): kişinin
/// satırları arasında <see cref="InvoiceBlockRule"/>'un kazananının bloğu. <c>Owner*</c> kazanan adayın satırının
/// kırpılmış değerleri, yani bloğu yazan formun satırınınki (form Ad Soyad'ı, kargo adresini ve e-postayı aynı satırlara
/// yazar): <see cref="OwnerFullName"/> Ad Soyad (spec 2026-12-23 §6: faturadaki ad formun Ad Soyad'ı); kargo adresinin üç
/// parçası ve <see cref="OwnerEmail"/> (spec §6: e-Arşiv formdaki e-postayla iletilir). Dönem satırlarında ad, adres ya da
/// e-posta yoksa kişinin değeri bunlardır (spec §8 örneği: alışveriş formu hiç görmemiş, gruba telefonla ya da elle
/// bağlanmış TikTok hesabından).
/// </summary>
public sealed record PersonInvoice(
    InvoiceBlock Block,
    string? OwnerFullName,
    string? OwnerAddress = null,
    string? OwnerCity = null,
    string? OwnerDistrict = null,
    string? OwnerEmail = null);

/// <summary>
/// Hesap+gün bazlı ham satırları iki görünüme indirger. Veritabanından ayrı
/// tutuldu: gruplama kuralı faturayı doğrudan etkilediği için DB'siz test
/// edilebilmeli.
///
/// <para>Şirket adına fatura (spec 2026-12-23 §8): kişinin bloğu <see cref="InvoicesByPerson"/>'tan gelir (kişi
/// düzeyinde, alan alan değil) ve iki yapıcıya aynı sözlük verilir. Bloğu olmayan kişide her şey bugünkü gibidir.</para>
/// </summary>
public static class PeriodReportBuilder
{
    /// <summary>Dönemin tamamı için kişi bazlı özet (ekran + Detay sayfası). <paramref name="invoices"/>: kişilerin
    /// şirket adına fatura blokları (<see cref="InvoicesByPerson"/>, anahtar <see cref="PersonKeyOf"/>); verilmezse ya da
    /// kişi sözlükte yoksa kişi bloksuzdur.</summary>
    public static IReadOnlyList<PeriodCustomerRow> Build(
        IEnumerable<PeriodAccountRow> rows, IReadOnlyDictionary<string, PersonInvoice>? invoices = null)
    {
        return rows
            .GroupBy(r => PersonKeyOf(r.CustomerId, r.GroupId), StringComparer.Ordinal)
            .Select(g => BuildPerson(g, InvoiceOf(invoices, g.Key)))
            .OrderByDescending(p => p.TotalAmount)
            .ThenBy(p => p.DisplayLabel, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>
    /// e-Fatura satırları: kişi × gün. Fatura kesilemeyen kişiler (<see cref="CanInvoice"/>, Detay sayfasının "Eksik"i)
    /// dışarıda bırakılır — isimsiz satır şablona yüklenemez, yüklemeyi tümden hataya düşürür; eksik şirket bilgisi de
    /// ne eksik şirket faturasına ne varsayılan TCKN'li bireysel faturaya düşer. <paramref name="invoices"/>
    /// <see cref="Build"/>'dekiyle aynı. Sıralama şablondaki gibi tarih/saat artan.
    /// <para>Bloklu kişinin gün grubunda kargo adresi ya da e-posta yoksa fatura kişinin bütün dönem satırlarından yapılan
    /// seçimi alır (Detay'ınki, <see cref="ContactOf"/>); bloğu yazan formun satırınınkine ancak hiçbir dönem satırı değer
    /// taşımıyorsa düşülür (o seçimin kendi yedeği). Gün başına yedek, aynı dışa aktarmada aynı şirkete iki ayrı fatura
    /// adresi çıkarırdı (F3 incelemesi T11 N1). Bloğu olmayan kişide gün grubu bugünkü gibi.</para>
    /// </summary>
    public static IReadOnlyList<PeriodInvoiceRow> BuildInvoices(
        IEnumerable<PeriodAccountRow> rows, IReadOnlyDictionary<string, PersonInvoice>? invoices = null)
    {
        var list = rows.ToList();
        var periodContacts = list
            .GroupBy(r => PersonKeyOf(r.CustomerId, r.GroupId), StringComparer.Ordinal)
            .Select(g => (Person: g, Invoice: InvoiceOf(invoices, g.Key)))
            .Where(p => p.Invoice is not null)
            .ToDictionary(p => p.Person.Key, p => ContactOf(p.Person, p.Invoice), StringComparer.Ordinal);
        return list
            .GroupBy(r => (Person: PersonKeyOf(r.CustomerId, r.GroupId), r.Day))
            .Select(g => BuildInvoice(g, InvoiceOf(invoices, g.Key.Person), periodContacts.GetValueOrDefault(g.Key.Person)))
            .Where(inv => inv is not null)
            .Select(inv => inv!)
            .OrderBy(inv => inv.IssuedAt)
            .ToList();
    }

    /// <summary>
    /// Kişilerin şirket adına fatura blokları (spec 2026-12-23 §8): adaylar
    /// (<c>LabelRepository.GetPeriodInvoiceCandidates</c>) raporun kişi anahtarıyla (<see cref="PersonKeyOf"/>)
    /// gruplanır, kişinin bloğu kartla aynı kuralla seçilir (<see cref="InvoiceBlockRule.PickCandidate"/>: en yeni
    /// damgalı aday, BÜTÜN). Kazananın bloğu boşsa (kaldırılmış) kişi sözlükte yoktur.
    /// <see cref="PersonInvoice"/>'ın <c>Owner*</c> değerleri kazanan adayın satırından, kırpılmış.
    /// <para>Bilinçli sınır: kart kişiyi <see cref="CustomerGroup"/> ile (ham GroupId), rapor bugünkü
    /// <see cref="PersonKeyOf"/> ile (kırpılmış) belirler; #603 bu farka bilerek dokunmadı. Kenarında boşluk olan bir
    /// GroupId'de ikisi ayrışabilir; hiçbir yazım yolu böyle değer üretmez (<c>Guid.ToString("N")</c>).</para>
    /// </summary>
    public static IReadOnlyDictionary<string, PersonInvoice> InvoicesByPerson(IEnumerable<InvoiceBlockCandidate> candidates)
    {
        var byPerson = new Dictionary<string, PersonInvoice>(StringComparer.Ordinal);
        foreach (var person in candidates.GroupBy(c => PersonKeyOf(c.CustomerId, c.GroupId), StringComparer.Ordinal))
        {
            if (InvoiceBlockRule.PickCandidate(person) is { Block: { } block } winner)
                byPerson.Add(person.Key, new PersonInvoice(block, Clean(winner.FullName),
                    Clean(winner.Address), Clean(winner.City), Clean(winner.District), Clean(winner.Email)));
        }
        return byPerson;
    }

    /// <summary>GroupId varsa kişi anahtarı odur (kırpılmış); yoksa hesap kendi
    /// başına bir kişidir. Chat'ten gelen müşterilerin çoğunda GroupId boştur.</summary>
    public static string PersonKeyOf(string customerId, string? groupId) =>
        string.IsNullOrWhiteSpace(groupId) ? customerId : groupId.Trim();

    /// <summary>
    /// Fatura kesilebilir mi — Detay sayfasının "Tam"ı (<see cref="PeriodCustomerRow.HasInvoiceInfo"/>) ve e-Fatura
    /// satırının üretilmesi için TEK yüklem. Bloğu olmayan kişide Ad Soyad dolu (bugünkü kural). Şirkette (10 haneli
    /// vergi no) blok tam (<see cref="InvoiceBlock.IsComplete"/>), ad aranmaz: faturada unvan yazılır. Şahıs şirketinde
    /// (11 hane) blok tam ve Ad Soyad dolu: faturadaki ad kişinin adıdır.
    /// </summary>
    internal static bool CanInvoice(string? fullName, InvoiceBlock? invoice) => invoice switch
    {
        null => !string.IsNullOrWhiteSpace(fullName),
        { IsSoleProprietor: true } soleProprietor => soleProprietor.IsComplete && !string.IsNullOrWhiteSpace(fullName),
        { } company => company.IsComplete,
    };

    private static PersonInvoice? InvoiceOf(IReadOnlyDictionary<string, PersonInvoice>? invoices, string personKey)
        => invoices is not null && invoices.TryGetValue(personKey, out var invoice) ? invoice : null;

    /// <summary>Kişinin dönemdeki kargo adresi ve e-postası (<see cref="ContactOf"/>).</summary>
    private sealed record Contact(string? Address, string? City, string? District, string? Email);

    /// <summary>Kişinin dönemdeki kargo adresi ve e-postası, Detay'ın kuralıyla (<see cref="BuildPerson"/>'daki gibi
    /// <see cref="ShippingAddressOf"/> ve <see cref="EmailOf"/>, kişinin bütün dönem satırlarından).</summary>
    private static Contact ContactOf(IEnumerable<PeriodAccountRow> rows, PersonInvoice? invoice)
    {
        var pick = PickerFor(rows);
        var (address, city, district) = ShippingAddressOf(rows, pick, invoice);
        return new Contact(address, city, district, EmailOf(pick, invoice));
    }

    /// <summary>Satır kargo adresinin üç parçasından (sokak, il, ilçe) en az birini taşıyor mu.</summary>
    private static bool HasShippingAddress(PeriodAccountRow r)
        => Clean(r.Address) is not null || Clean(r.City) is not null || Clean(r.District) is not null;

    /// <summary>Boş ya da yalnız boşluk → null; değilse kırpılmış değer.</summary>
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Kimlik alanları en SON görülen hesaptan alınır: aynı kişinin iki
    /// hesabında farklı bilgi varsa güncel olan kazanır. Boşsa bir alttakine
    /// düşer.</summary>
    private static Func<Func<PeriodAccountRow, string?>, string?> PickerFor(
        IEnumerable<PeriodAccountRow> rows)
    {
        var byRecency = rows.OrderByDescending(r => r.LastSeenAt).ToList();
        return field => byRecency.Select(field)
                                 .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    }

    /// <summary>Kargo adresinin üç parçası (sokak, il, ilçe). Bugünkü kural alan alan (<paramref name="pick"/>). Bloğu
    /// "kargo adresiyle aynı" olan kişide fatura adresi budur ve BÜTÜN alınır: üç parçadan en az birini taşıyan en son
    /// görülen (<see cref="PeriodAccountRow.LastSeenAt"/>) satırın üç parçası. Alan alan seçim farklı hesapların
    /// parçalarını şirket faturasında karıştırırdı. Hiçbir dönem satırı adres parçası taşımıyorsa (alışveriş formu hiç
    /// görmemiş, gruba telefonla ya da elle bağlanmış hesaptan) bloğu yazan formun satırının üç parçası, yine BÜTÜN
    /// (<see cref="PersonInvoice.OwnerAddress"/>): yoksa şirket faturası adressiz çıkardı.</summary>
    private static (string? Address, string? City, string? District) ShippingAddressOf(
        IEnumerable<PeriodAccountRow> rows, Func<Func<PeriodAccountRow, string?>, string?> pick, PersonInvoice? invoice)
    {
        if (invoice is not { Block.AddressSameAsShipping: true })
            return (pick(r => r.Address), pick(r => r.City), pick(r => r.District));

        var latest = rows
            .OrderByDescending(r => r.LastSeenAt)
            .FirstOrDefault(HasShippingAddress);
        return latest is null
            ? (invoice.OwnerAddress, invoice.OwnerCity, invoice.OwnerDistrict)
            : (Clean(latest.Address), Clean(latest.City), Clean(latest.District));
    }

    /// <summary>Ad: bugünkü kural (dönem satırlarından en son görülen dolu ad); boşsa ve kişinin bloğu varsa bloğu yazan
    /// formun satırının adı (<see cref="PersonInvoice.OwnerFullName"/>; spec 2026-12-23 §8 örneği: form Instagram'dan,
    /// alışveriş telefonla gruba düşmüş adsız TikTok hesabından).</summary>
    private static string? FullNameOf(Func<Func<PeriodAccountRow, string?>, string?> pick, PersonInvoice? invoice)
        => pick(r => r.FullName) ?? invoice?.OwnerFullName;

    /// <summary>E-posta: <see cref="FullNameOf"/> gibi, bugünkü kural; boşsa ve kişinin bloğu varsa bloğu yazan formun
    /// satırınınki (<see cref="PersonInvoice.OwnerEmail"/>; spec 2026-12-23 §6: e-Arşiv formdaki e-postayla iletilir).</summary>
    private static string? EmailOf(Func<Func<PeriodAccountRow, string?>, string?> pick, PersonInvoice? invoice)
        => pick(r => r.Email) ?? invoice?.OwnerEmail;

    private static PeriodCustomerRow BuildPerson(IGrouping<string, PeriodAccountRow> g, PersonInvoice? invoice)
    {
        var pick = PickerFor(g);
        var fullName = FullNameOf(pick, invoice);
        var shipping = ShippingAddressOf(g, pick, invoice);

        // "Platform/handle": hesap sütunu yalnız gösterimdir (kişi anahtarı GroupId/CustomerId'dir).
        // YouTube kanal kimliği yerine handle yazılır (CustomerIdentity.HandleOf).
        var accounts = g
            .Select(r => $"{r.Platform}/{CustomerIdentity.HandleOf(r.Platform, r.Username, r.DisplayName, r.FullName)}")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal);

        return new PeriodCustomerRow(
            PersonKey:    g.Key,
            FullName:     fullName,
            Tckn:         pick(r => r.Tckn),
            Phone:        pick(r => r.Phone),
            Address:      shipping.Address,
            City:         shipping.City,
            District:     shipping.District,
            Email:        EmailOf(pick, invoice),
            Accounts:     string.Join(", ", accounts),
            DisplayLabel: fullName
                          // Kanal kimliği biçimindeki görünen ad boş sayılır (kimlik bu yoldan da basılmaz).
                          ?? pick(r => CustomerIdentity.HasShownName(r.Platform, r.DisplayName) ? r.DisplayName : null)
                          ?? HandleOfLatest(g),
            AccountCount: g.Select(r => r.CustomerId).Distinct(StringComparer.Ordinal).Count(),
            DayCount:     g.Select(r => r.Day).Distinct(StringComparer.Ordinal).Count(),
            OrderCount:   g.Sum(r => r.OrderCount),
            TotalAmount:  g.Sum(r => r.TotalAmount),
            Invoice:      invoice?.Block);
    }

    /// <summary>Adı da görünen adı da olmayan kişinin etiketi: en son görülen hesabının tanıtıcısı
    /// (<see cref="CustomerIdentity.HandleOf"/>). Öbür platformlarda kullanıcı adı; YouTube kanal
    /// kimliğinde yer tutucu — kimliğin tamamı rapora basılmaz.</summary>
    private static string HandleOfLatest(IEnumerable<PeriodAccountRow> rows)
    {
        var latest = rows.OrderByDescending(r => r.LastSeenAt).First();
        return CustomerIdentity.HandleOf(latest.Platform, latest.Username, latest.DisplayName, latest.FullName);
    }

    /// <param name="periodContact">Bloklu kişinin dönem seçimi (<see cref="ContactOf"/>); bloğu olmayan kişide null.</param>
    private static PeriodInvoiceRow? BuildInvoice(
        IGrouping<(string Person, string Day), PeriodAccountRow> g, PersonInvoice? invoice, Contact? periodContact)
    {
        var pick = PickerFor(g);
        var fullName = FullNameOf(pick, invoice);
        if (!CanInvoice(fullName, invoice?.Block)) return null;

        // Fatura saati: o gün basılan son etiketin anı — satış o an tamamlanmış
        // sayılır. Yerel saate çevrilir, şablon yerel tarih/saat bekliyor.
        var lastPrinted = g.Max(r => r.LastPrintedAt);
        // Bloklu kişide gün grubunda adres ya da e-posta yoksa kişinin dönem seçimi (T11 N1; bkz. BuildInvoices).
        var shipping = periodContact is not null && !g.Any(HasShippingAddress)
            ? (periodContact.Address, periodContact.City, periodContact.District)
            : ShippingAddressOf(g, pick, invoice);

        return new PeriodInvoiceRow(
            PersonKey:   g.Key.Person,
            Day:         g.Key.Day,
            IssuedAt:    DateTimeOffset.FromUnixTimeSeconds(lastPrinted).ToLocalTime(),
            FullName:    fullName ?? "",
            Tckn:        pick(r => r.Tckn),
            OrderCount:  g.Sum(r => r.OrderCount),
            TotalAmount: g.Sum(r => r.TotalAmount),
            Address:     shipping.Address,
            City:        shipping.City,
            District:    shipping.District,
            Email:       pick(r => r.Email) ?? periodContact?.Email,
            Invoice:     invoice?.Block);
    }
}
