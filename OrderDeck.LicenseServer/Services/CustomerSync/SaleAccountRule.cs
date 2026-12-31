using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;

namespace OrderDeck.LicenseServer.Services.CustomerSync;

/// <summary>
/// Yayın dışı satışın yazılacağı hesap — kişinin <b>satış hesabı</b> (spec 2026-12-21 §7.2; masaüstü aynası Core
/// <c>SaleAccountRule</c>, plan Görev 9; iki ayna aynı vakalarla sınanır). Adaylar kişinin eylem üyelerinin
/// (<see cref="PersonScope.ActionMembers"/>) <b>canlı</b> olanlarıdır: A3 silinmiş üyenin var olan siparişlerini havuza
/// katar ama satış hesabı yapmaz, yoksa yeni etikete silinmiş hesabın kullanıcı adı basılırdı. Sunucudaki her satır GUID
/// ve gönderilebilirdir; masaüstündeki "gönderilebilir" koşulu burada hep doğrudur.
/// <list type="number">
///   <item>Son siparişi (<c>AddedAt</c>) en yeni aday; eşitlikte <see cref="PersonRepresentativeRule.Order"/> sırası
///   (<see cref="PersonScope.Members"/> o sıradadır).</item>
///   <item>Adayların hiç siparişi yoksa açılan üye (aday ise).</item>
///   <item>O da değilse temsil satırı (<see cref="PersonScope.Representative"/>; kişide canlı üye yoksa silinmiş olabilir,
///   satış komutu o zaman bugünkü gibi reddeder).</item>
/// </list>
/// Yalnız panel kullanır (<c>sales-actions</c>'ın <c>saleCustomerId</c>'si); masaüstü satış hesabını yerelde seçer.
/// </summary>
public static class SaleAccountRule
{
    /// <summary>Satış hesabı ("N" hex üye anahtarı).</summary>
    /// <param name="scope">Kişi kapsamı.</param>
    /// <param name="lastOrderAtByMember">Üye ("N" hex) → sayılan son siparişinin anı
    /// (<see cref="LastOrderAtByMemberAsync"/>). Siparişsiz üye sözlükte yoktur.</param>
    /// <param name="openedMember">Kartın açıldığı üye (asıl kayıt).</param>
    public static string Pick(PersonScope scope, IReadOnlyDictionary<string, DateTimeOffset> lastOrderAtByMember,
        string openedMember)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(lastOrderAtByMember);

        var purged = scope.Members.Where(m => m.Purged).Select(m => m.Id.ToString("N"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (member, index) in scope.Members.Select((m, i) => (m.Id.ToString("N"), i)))
            rank.TryAdd(member, index);
        var candidates = scope.ActionMembers
            .Where(m => !purged.Contains(m))
            .OrderBy(m => rank.GetValueOrDefault(m, int.MaxValue))
            .ToList();

        string? best = null;
        var bestAt = DateTimeOffset.MinValue;
        foreach (var candidate in candidates)
            if (lastOrderAtByMember.TryGetValue(candidate, out var at) && (best is null || at > bestAt))
            {
                best = candidate;
                bestAt = at;
            }
        if (best is not null) return best;

        return candidates.FirstOrDefault(c => string.Equals(c, openedMember, StringComparison.OrdinalIgnoreCase))
               ?? scope.Representative;
    }

    /// <summary>
    /// Kişinin eylem sipariş anahtarlarındaki (<see cref="PersonScope.ActionOrderKeys"/>) siparişlerin üye başına son anı:
    /// sipariş anahtarı <see cref="PersonScope.MemberOf"/> ile üyeye toplanır (kopya anahtarı asıl kaydına). İptal edilmiş,
    /// geçici yedek ve kargo ücreti siparişleri sayılmaz (WPF aynasıyla aynı süzgeç). Anahtarlar
    /// <see cref="PersonScopeReader.LoadChunk"/>'lık parçalarla, SQL'de gruplanarak okunur.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, DateTimeOffset>> LastOrderAtByMemberAsync(
        LicenseDbContext db, Guid licenseId, PersonScope scope, CancellationToken ct)
    {
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in scope.ActionOrderKeys.Chunk(PersonScopeReader.LoadChunk).Select(c => c.ToList()))
            foreach (var row in await db.Orders.AsNoTracking()
                         .Where(o => o.LicenseId == licenseId && chunk.Contains(o.CustomerId)
                                     && o.CancelledAt == null && !o.IsTentativeBackup && !o.IsShippingFee)
                         .GroupBy(o => o.CustomerId)
                         .Select(g => new { CustomerId = g.Key, Last = g.Max(o => o.AddedAt) })
                         .ToListAsync(ct))
            {
                if (scope.MemberOf(row.CustomerId) is not { } member) continue;
                if (!result.TryGetValue(member, out var at) || row.Last > at) result[member] = row.Last;
            }
        return result;
    }
}
