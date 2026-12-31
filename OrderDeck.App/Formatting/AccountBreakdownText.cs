using System;
using System.Collections.Generic;
using System.Linq;
using OrderDeck.Core.Sales;

namespace OrderDeck.App.Formatting;

/// <summary>
/// Kargo ekranlarının hesap dökümü (spec 2026-12-21 §9.2) — tek metin kurucusu: eşik çekmecesi, Dekont Ekle çekmecesi,
/// Elle gir ve banka seçim listesi bunu kullanır. Döküm yalnız havuzdaki etiketler birden çok hesaptan geldiğinde
/// görünür; etiketi 0 olan hesap yer almaz; metin noktayla biter.
/// </summary>
public static class AccountBreakdownText
{
    /// <summary>"Bu kolide {n} hesabın etiketi var: {hesap} {adet} · {hesap} {adet}." — etiketi olan hesap sayısı 2'den
    /// azsa null. Hesap metni <see cref="CustomerIdentityText.AccountText"/>.</summary>
    public static string? Of(IReadOnlyList<PoolAccount> accounts)
        => Of(accounts
            .Where(a => a.LabelCount > 0)
            .Select(a => (CustomerIdentityText.AccountText(a), a.LabelCount))
            .ToList());

    /// <summary>Seçim listesi için: hazır (hesap metni, adet) çiftleri. Sıra adete göre azalan, eşitlikte hesap metni
    /// (ordinal).</summary>
    public static string? Of(IReadOnlyList<(string Account, int Count)> accounts)
    {
        var shown = accounts
            .Where(a => a.Count > 0)
            .OrderByDescending(a => a.Count)
            .ThenBy(a => a.Account, StringComparer.Ordinal)
            .ToList();
        if (shown.Count < 2) return null;
        return $"Bu kolide {shown.Count} hesabın etiketi var: "
               + string.Join(" · ", shown.Select(a => $"{a.Account} {a.Count}"))
               + ".";
    }
}
