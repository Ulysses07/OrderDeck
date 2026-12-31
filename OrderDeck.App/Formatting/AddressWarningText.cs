using System;
using System.Collections.Generic;
using System.Linq;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage.Repositories;

namespace OrderDeck.App.Formatting;

/// <summary>
/// Kargo ekranlarının kırmızı adres satırı (spec 2026-12-21 §9.2, A5; sahip onayladı): eşik çekmecesi, Dekont Ekle
/// çekmecesi, Elle gir ve banka seçim listesi hesap dökümünün altında bunu gösterir. Yalnız havuza katkı veren (etiketi
/// &gt; 0) hesapların adresleri §9.1 kuralıyla (<see cref="AddressKey"/>) farklıysa görünür; aynıysa, tek hesap varsa ya
/// da adreslerden yalnız biri doluysa görünmez. Silinmiş üyenin adresi yoktur ve karşılaştırmaya girmez.
/// </summary>
public static class AddressWarningText
{
    /// <summary>Satırın metni (sahibin onayladığı metin).</summary>
    public const string Text = "Dikkat: hesapların adresleri farklı. Göndermeden önce adresi kontrol et.";

    /// <summary>Havuz hesapları (<see cref="PoolAccount.AddressKey"/>): etiketi olan, silinmemiş hesapların dolu
    /// anahtarları farklıysa <see cref="Text"/>, değilse null.</summary>
    public static string? Of(IReadOnlyList<PoolAccount> accounts)
        => AddressKey.Differ(accounts.Where(a => a.LabelCount > 0 && !a.Purged).Select(a => a.AddressKey))
            ? Text
            : null;

    /// <summary>
    /// Seçim listesi için: (müşteri anahtarı, listelenen satır sayısı) çiftleri
    /// (<c>ShipmentSelectionOrder.CustomerId</c>). Adres anahtarı <paramref name="localAddressKey"/>'den okunur
    /// (<see cref="LocalAddressKey"/>); <c>CustomerId</c>'si boş ya da sayısı 0 olan çift karşılaştırmaya girmez.
    /// </summary>
    public static string? Of(IReadOnlyList<(string? CustomerId, int Count)> accounts,
        Func<string, string?> localAddressKey)
        => AddressKey.Differ(accounts
            .Where(a => a.Count > 0 && !string.IsNullOrEmpty(a.CustomerId))
            .Select(a => localAddressKey(a.CustomerId!)))
            ? Text
            : null;

    /// <summary>
    /// Yerel müşterinin adres anahtarı (<see cref="CustomerIdentityText.AccountText(CustomerRepository, string)"/> ile
    /// aynı çözüm: anahtar asıl kayda çözülür). Yerelde silinmiş (<c>PurgedAt</c> dolu) ya da yerelde olmayan müşteride
    /// null; adres alanları hiç okunmaz.
    /// </summary>
    public static string? LocalAddressKey(CustomerRepository customers, string customerId)
    {
        var person = customers.GetPerson(customerId);
        var member = person.Members.FirstOrDefault(m => string.Equals(m.Id, person.LeasedId, StringComparison.Ordinal));
        if (member is { Purged: true }) return null;
        return customers.GetById(person.LeasedId) is { } c ? AddressKey.Of(c.Address, c.District, c.City) : null;
    }
}
