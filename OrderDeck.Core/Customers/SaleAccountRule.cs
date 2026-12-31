using System;
using System.Collections.Generic;
using System.Linq;

namespace OrderDeck.Core.Customers;

/// <summary>
/// Yayın dışı satışın yazıldığı hesap — kişinin <b>satış hesabı</b> (spec 2026-12-21 §7.2). Saf ve belirlenimli:
/// <list type="number">
/// <item>Kişinin bir üyesinde sonucu bilinmeyen satış niyeti varsa o üye (<c>OffBroadcastSalePending</c> koruması
///   aynı satırda bulsun; yoksa aynı satış ikinci kez gidebilirdi).</item>
/// <item>Adaylar: <see cref="PaymentPerson.ActionMemberIds"/> ∩ <see cref="PaymentOwnerRule.IsOwnerCandidate"/> ∩
///   silinmemiş. Silinmiş üye satış hesabı olmaz (A3'ün sınırı): yeni etikete silinmiş hesabın adı basılmaz.</item>
/// <item>Adaylar arasında son etiketi (<c>AddedAt</c>) en yeni olan; eşitlikte sahip sırası
///   (<see cref="PaymentOwnerRule.Order"/>).</item>
/// <item>Adayların hiç etiketi yoksa açılan satır (aday ise); değilse sahip satırı, o da yoksa açılan satır.</item>
/// </list>
/// Sunucu aynası (<c>OrderDeck.LicenseServer/Services/CustomerSync/SaleAccountRule.cs</c>) aynı vakalarla sınanır;
/// bekleyen satış vakası yalnız masaüstündedir.
/// </summary>
public static class SaleAccountRule
{
    /// <param name="person">Satışın açıldığı kişi.</param>
    /// <param name="lastLabelAtByMember">Üye başına son etiketin <c>AddedAt</c>'i; iptal edilmiş, geçici yedek ve
    /// kargo ücreti satırları sayılmaz (<c>LabelRepository.GetLastAddedAtByCustomer</c>).</param>
    /// <param name="pendingSaleCustomerId">Sonucu bilinmeyen <c>add-sale</c> niyetinin müşteri Id'si, varsa.</param>
    public static string Pick(
        PaymentPerson person,
        IReadOnlyDictionary<string, long> lastLabelAtByMember,
        string? pendingSaleCustomerId = null)
    {
        if (pendingSaleCustomerId is not null
            && person.ActionMemberIds.Contains(pendingSaleCustomerId, StringComparer.Ordinal))
            return pendingSaleCustomerId;

        var action = new HashSet<string>(person.ActionMemberIds, StringComparer.Ordinal);
        // Members sahip sırasıyla dizili: sıradaki ilk en yeni, eşitlikte sahip sırası demektir.
        var candidates = person.Members
            .Where(m => action.Contains(m.Id) && !m.Purged && PaymentOwnerRule.IsOwnerCandidate(m))
            .ToList();

        string? best = null;
        long bestAt = long.MinValue;
        foreach (var member in candidates)
        {
            if (!lastLabelAtByMember.TryGetValue(member.Id, out var at)) continue;
            if (best is null || at > bestAt)
            {
                best = member.Id;
                bestAt = at;
            }
        }
        if (best is not null) return best;

        if (candidates.Any(m => string.Equals(m.Id, person.LeasedId, StringComparison.Ordinal)))
            return person.LeasedId;
        return person.OwnerId ?? person.LeasedId;
    }
}
