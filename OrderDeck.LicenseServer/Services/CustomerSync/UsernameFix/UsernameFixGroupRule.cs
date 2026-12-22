using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin grup kuralı (spec 2026-12-22 §8). <c>GroupId</c> açıkça yazılır, damga kuralına bırakılmaz: formun açtığı
/// T'nin numarası (grup yoksa yedek değer <c>formId</c>) her zaman damgalıdır ve damga kuralı R'yi formun grubuna taşırdı.
/// Hedef grup:
/// <list type="number">
///   <item>R'nin grubu varsa R'nin grubu;</item>
///   <item>yoksa, T'nin grubunda T dışında canlı bir asıl üye varsa T'nin grubu (form aynı anda IG ve YouTube satırı açabilir);</item>
///   <item>yoksa grup yok: R grupsuz kalır.</item>
/// </list>
/// "Aynı grup" <see cref="PersonMembership"/>'in kuralıdır: iki numara da gruplu ve ordinal eşit. <c>UnionGroupsAsync</c>
/// kullanılmaz: hedefi kendisi seçer ve 3. durumda R'yi T'nin grubuna yazardı.
/// </summary>
public static class UsernameFixGroupRule
{
    /// <summary>
    /// Hedef grup ve grubu (yani kişi anahtarı) değişecek canlı asıl üyeler. 1. durumda T'nin grubu hedef değilse T'nin
    /// grubundaki öbür üyeler hedefe taşınır; 2. durumda yalnız R taşınır (T'nin grubuna girer); 3. durumda kimse. R'nin grubu
    /// değişmiyorsa R listede yoktur. T hiç yoktur: kopya olur ve üyelikten düşer. Silinmiş üye ve kopya hedef doğurmaz,
    /// taşınmaz. Kişiler öznededir (<see cref="UsernameFixSubject"/>); kural saftır, veritabanına gitmez.
    /// </summary>
    public static (string? Target, IReadOnlyList<WpfCustomerProjection> Moving) TargetOf(UsernameFixSubject s)
    {
        var (wrong, real) = (s.Wrong, s.Real);
        var wrongOthers = s.WrongPerson
            .Where(m => m.Id != wrong.Id && m.Id != real.Id && m.PurgedAt is null && m.MergedIntoId is null)
            .ToList();

        if (PersonMembership.IsGrouped(real.GroupId))
        {
            IReadOnlyList<WpfCustomerProjection> moving = SameGroup(wrong.GroupId, real.GroupId) ? [] : wrongOthers;
            return (real.GroupId, moving);
        }
        if (PersonMembership.IsGrouped(wrong.GroupId) && wrongOthers.Count > 0)
            return (wrong.GroupId, [real]);
        return (null, []);
    }

    /// <summary>İki satır aynı grupta mı: numaraların ikisi de gruplu (<see cref="PersonMembership.IsGrouped"/>) ve ordinal
    /// eşit.</summary>
    internal static bool SameGroup(string? a, string? b) =>
        PersonMembership.IsGrouped(a) && PersonMembership.IsGrouped(b) && string.Equals(a, b, StringComparison.Ordinal);
}
