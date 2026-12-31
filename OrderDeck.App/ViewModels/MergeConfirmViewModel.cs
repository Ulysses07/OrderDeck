using System;
using System.Collections.Generic;
using System.Linq;
using OrderDeck.App.Formatting;
using OrderDeck.Core.Customers;

namespace OrderDeck.App.ViewModels;

/// <summary>Birleştirme onayında bir hesabın sütunu (spec 2026-12-21 §9.1). Boş alan "—"; silinmiş hesapta hesap
/// "(silinmiş hesap)", ad, telefon ve adres "—", sipariş sayısı 0 (çekmece <c>IsPurged</c>'da "—" yazar; KVKK:
/// silinmiş üyeden hiçbir alan gösterilmez, spec §9.1).</summary>
public sealed record MergeAccountColumn(
    string Account, string FullName, string Phone, string Address, int OrderCount, bool IsPurged);

/// <summary>
/// "Müşterileri birleştir" çekmecesinin modeli (spec 2026-12-21 §9.1): <c>MergeIntoGroup</c>'tan önce, seçilen kartların
/// bütün satırları sütun sütun. Canlı hesapların dolu telefonları ya da adresleri farklıysa kırmızı uyarı çıkar ve
/// varsayılan düğme Vazgeç olur — form doğrulanmamış telefonla da gruplar, yanlış birleştirme bütün ekranlarda iki
/// kişiyi tek kişi yapar.
/// </summary>
public sealed class MergeConfirmViewModel
{
    /// <summary>Çekmecenin başlığı.</summary>
    public const string Title = "Müşterileri birleştir";

    private const string Empty = "—";

    public MergeConfirmViewModel(IReadOnlyList<(Customer Customer, bool Purged)> accounts)
    {
        Columns = accounts.Select(a => ColumnOf(a.Customer, a.Purged)).ToList();

        var live = accounts.Where(a => !a.Purged).Select(a => a.Customer).ToList();
        var phoneKeys = live.Select(c => PhoneKey(c.Phone)).Where(k => k is not null).Distinct(StringComparer.Ordinal);
        PhoneWarning = phoneKeys.Skip(1).Any()
            ? "Dikkat: iki farklı telefon var. Bunlar farklı kişiler olabilir."
            : null;
        AddressWarning = AddressKey.Differ(live.Select(c => AddressKey.Of(c.Address, c.District, c.City)))
            ? "Dikkat: iki farklı adres var. Kargo yanlış adrese gidebilir."
            : null;
        BlacklistNotice = accounts.Any(a => a.Customer.IsBlacklisted)
            ? "Hesaplardan biri kara listede. Birleştirince hepsi kara listeye girer, Ayır bunu geri almaz."
            : null;
    }

    /// <summary>Hesap başına bir sütun, verilen sırayla.</summary>
    public IReadOnlyList<MergeAccountColumn> Columns { get; }

    /// <summary>Canlı hesapların dolu telefonlarının anahtarları en az iki farklı değerse kırmızı uyarı.</summary>
    public string? PhoneWarning { get; }

    /// <summary>Canlı hesapların dolu adresleri <see cref="AddressKey"/> kuralıyla farklıysa kırmızı uyarı.</summary>
    public string? AddressWarning { get; }

    /// <summary>Hesaplardan biri kara listedeyse bilgi: yayılım geri alınmaz (<c>UnmergeGroup</c> kara listeye dokunmaz).</summary>
    public string? BlacklistNotice { get; }

    /// <summary>Kırmızı uyarı varsa varsayılan düğme Vazgeç.</summary>
    public bool DefaultIsCancel => PhoneWarning is not null || AddressWarning is not null;

    public string Intro =>
        "Bu hesaplar tek kişi sayılacak. Siparişleri, kargoları, iadeleri ve bakiyesi her ekranda birlikte görünecek.";

    public string Footer => "Yanlışsa Müşteriler listesindeki Ayır düğmesiyle geri alabilirsin.";

    private static MergeAccountColumn ColumnOf(Customer c, bool purged)
    {
        if (purged)
            return new MergeAccountColumn(CustomerIdentityText.PurgedAccountText, Empty, Empty, Empty,
                OrderCount: 0, IsPurged: true);

        var address = string.Join(", ", new[] { c.Address, c.District, c.City }
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
        return new MergeAccountColumn(
            CustomerIdentityText.PlatformLabel(c.Platform) + " " + CustomerIdentityText.AtHandle(c),
            OrEmpty(c.FullName), OrEmpty(c.Phone), OrEmpty(address), c.TotalLabelsPrinted, IsPurged: false);
    }

    private static string OrEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? Empty : value.Trim();

    /// <summary>Telefonun karşılaştırma anahtarı (spec §9.1): TR cep numarası <see cref="PhoneNormalizer.NormalizeTr"/>
    /// ile; o null ise (sabit hat, yabancı numara) yalnız rakamlar, baştaki "90" ya da "0" atılarak. Yalnız
    /// <c>NormalizeTr</c> iki farklı sabit hattı ya da sabit hat + cep çiftini uyarısız bırakırdı.</summary>
    internal static string? PhoneKey(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        if (PhoneNormalizer.NormalizeTr(phone) is { } mobile) return mobile;

        var digits = new string(phone.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("90", StringComparison.Ordinal)) digits = digits[2..];
        else if (digits.StartsWith('0')) digits = digits[1..];
        return digits.Length == 0 ? null : digits;
    }
}
