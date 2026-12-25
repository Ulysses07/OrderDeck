using System;
using System.Collections.Generic;
using System.Linq;
using OrderDeck.Core.Customers;

namespace OrderDeck.App.ViewModels;

/// <summary>
/// Müşteri kartının iletişim alanı kişi kapsamında (spec 2026-12-21 §6): açılan satır silinmemiş ve değeri doluysa o;
/// değilse sahip kuralı sırasıyla (<see cref="PaymentPerson.Members"/>) ilk canlı üyenin dolu değeri. Silinmiş üyeden
/// asla (<see cref="PaymentPerson.ContactPhone"/> ile aynı ilke). TCKN bu kuralla okunmaz: yalnız açılan satırınki.
/// </summary>
internal static class PersonFieldRule
{
    /// <returns>Değer ve başka üyeden geldiyse o üyenin Id'si; açılan satırdansa ya da değer yoksa Id null.</returns>
    internal static (string? Value, string? FromCustomerId) Pick(
        PaymentPerson person, IReadOnlyList<Customer> members, Func<Customer, string?> field)
    {
        var rows = members
            .GroupBy(c => c.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var purged = person.Members.Where(m => m.Purged).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);

        if (!purged.Contains(person.LeasedId)
            && rows.TryGetValue(person.LeasedId, out var opened)
            && field(opened) is { } own && !string.IsNullOrWhiteSpace(own))
            return (own, null);

        foreach (var member in person.Members)
        {
            if (member.Purged || string.Equals(member.Id, person.LeasedId, StringComparison.Ordinal)) continue;
            if (rows.TryGetValue(member.Id, out var row) && field(row) is { } value && !string.IsNullOrWhiteSpace(value))
                return (value, member.Id);
        }
        return (null, null);
    }
}
