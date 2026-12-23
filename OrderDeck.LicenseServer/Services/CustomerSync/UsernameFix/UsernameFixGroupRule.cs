using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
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
/// "Aynı grup" <see cref="PersonMembership"/>'in kuralıdır: iki numara da gruplu ve ordinal eşit. R kopyaysa numarası sayılmaz
/// (<see cref="RealGroupOf"/>). <c>UnionGroupsAsync</c> kullanılmaz: hedefi kendisi seçer ve 3. durumda R'yi T'nin grubuna
/// yazardı. Yazım <see cref="WriteAsync"/>'tir.
/// </summary>
public static class UsernameFixGroupRule
{
    /// <summary>
    /// Hedef grup ve grubu (yani kişi anahtarı) değişecek canlı asıl üyeler. 1. durumda T'nin grubu hedef değilse T'nin
    /// grubundaki öbür üyeler hedefe taşınır; 2. durumda yalnız R taşınır (T'nin grubuna girer); 3. durumda kimse. R'nin grubu
    /// değişmiyorsa R listede yoktur. T hiç yoktur: kopya olur ve üyelikten düşer. Silinmiş üye ve kopya hedef doğurmaz,
    /// taşınmaz; R'nin numarası <see cref="RealGroupOf"/>'tur. R kopyaysa (<c>real-not-canonical</c>) hedef yok ve kimse
    /// taşınmaz: kopyanın kişisi yoktur; yoksa 2. durum kopya R'yi "taşır" ve kopyanın kendi açık isteği sahte
    /// <c>person-key-change-open-request</c> doğururdu. Kişiler öznededir (<see cref="UsernameFixSubject"/>); kural saftır,
    /// veritabanına gitmez.
    /// </summary>
    public static (string? Target, IReadOnlyList<WpfCustomerProjection> Moving) TargetOf(UsernameFixSubject s)
    {
        var (wrong, real) = (s.Wrong, s.Real);
        if (real.MergedIntoId is not null) return (null, []);
        var realGroup = RealGroupOf(real);
        var wrongOthers = s.WrongPerson
            .Where(m => m.Id != wrong.Id && m.Id != real.Id && m.PurgedAt is null && m.MergedIntoId is null)
            .ToList();

        if (PersonMembership.IsGrouped(realGroup))
        {
            IReadOnlyList<WpfCustomerProjection> moving = SameGroup(wrong.GroupId, realGroup) ? [] : wrongOthers;
            return (realGroup, moving);
        }
        if (PersonMembership.IsGrouped(wrong.GroupId) && wrongOthers.Count > 0)
            return (wrong.GroupId, [real]);
        return (null, []);
    }

    /// <summary>
    /// Grup kuralını yazar (spec §8): R'ye ve taşınan üyelere, izlenen örneklerle; kaydetmez, çağıranın işleminde koşar.
    /// <c>ExecuteUpdate</c> ya da ham SQL yok (<c>GroupIdWriteConventionTests</c>): <see cref="PersonGroupSaveHook"/> yeni
    /// grubu bellekten görür. Özne kilit altında izlenerek okunmuş olmalıdır (<see cref="UsernameFixSubjectReader.ReadAsync"/>,
    /// <c>hold: true</c>). Damga <see cref="UsernameFixFieldRules.FreshStamp"/>'tir: R'nin ve T'nin damgalarının yenisinden taze.
    /// <list type="bullet">
    ///   <item>Hedef varsa R doğrudan hedefe yazılır ve damgalanır, R zaten hedefte olsa da:
    ///   <see cref="CustomerGroupUnion.MoveToGroup"/> hedefteki satırın damgasına dokunmaz, oysa T'nin daha yeni damgalı numarası
    ///   (ya da damgalı boşu) bilgisayarda yönlendirmeyle R'ye katılıp R'yi hedeften çıkarır, R'nin kendi Id'siyle gelen itiş de
    ///   bunu sunucuya yazardı. Tek istisna: R ile T'nin ikisi de zaten hedefte (ordinal); T'nin numarası R'ninkiyle aynıdır,
    ///   R'nin damgası değişmez. Öbür taşınan üyeler <see cref="CustomerGroupUnion.MoveToGroup"/> ile taşınır; sonra hedefin son
    ///   üyelerinde (T hariç: kopya olur) kara liste yayılır (<see cref="CustomerGroupUnion.PropagateBlacklist"/>). Alan kuralı
    ///   önce koşar: VEYA'lanan kara liste böylece gruba da yayılır. Yayılım R'yi listeye aldıysa R'nin damgası T'ninkinden de
    ///   tazedir (<see cref="UsernameFixFieldRules.FreshStamp"/>): yayılımın kendi damgası yalnız R'ninkine bakar, T'nin saati
    ///   ileri bir bilgisayardan gelmiş "listede değil"i yönlendirmede R'yi listeden çıkarırdı.</item>
    ///   <item>Hedef yoksa R grupsuz kalır ama damgası yine tazelenir (değer null): T'nin damgalı numarası yerelde kazanır ve
    ///   R'yi T'nin grubuna geri gönderirdi.</item>
    /// </list>
    /// <c>CustomerIdentityMergeJob.UnionGroupsAsync</c> çağrılmaz: hedefi kendisi seçer ve 3. durumda R'yi T'nin grubuna
    /// yazardı.
    /// </summary>
    /// <param name="db">Öznenin okunduğu bağlam.</param>
    /// <param name="s">Özne, kilit altında izlenerek okunmuş.</param>
    /// <param name="now">Düzeltmenin anı.</param>
    /// <param name="ct">İptal.</param>
    /// <exception cref="InvalidOperationException">R <paramref name="db"/>'de izlenmiyor (kilitsiz okunmuş özne): yazım hiçbir
    /// kayda inmez, R'nin grubu sessizce eski kalırdı.</exception>
    public static async Task WriteAsync(LicenseDbContext db, UsernameFixSubject s, DateTimeOffset now, CancellationToken ct)
    {
        var (wrong, real) = (s.Wrong, s.Real);
        if (db.Entry(real).State == EntityState.Detached)
            throw new InvalidOperationException(
                "Grup kuralı izlenen R'ye yazar: özne kilit altında izlenerek okunmalıdır (hold: true).");
        var (target, moving) = TargetOf(s);
        var stamp = UsernameFixFieldRules.FreshStamp(now, real.GroupIdChangedAt, wrong.GroupIdChangedAt);
        if (target is null)
        {
            (real.GroupId, real.GroupIdChangedAt) = (null, stamp);
            return;
        }

        if (!string.Equals(real.GroupId, target, StringComparison.Ordinal)
            || !string.Equals(wrong.GroupId, target, StringComparison.Ordinal))
            (real.GroupId, real.GroupIdChangedAt) = (target, stamp);
        var others = moving.Where(m => m.Id != real.Id).ToList();
        CustomerGroupUnion.MoveToGroup(others, target, now);

        // Hedefin veritabanındaki üyeleri (silinmişler dahil: kara liste kaynağı olabilirler) ve bu kayıtta hedefe girenler.
        // Yükleyici kırpılmış numarayla daraltır; aynı grup ham numaranın ordinal eşitliğidir (PersonMembership).
        var members = await CustomerGroupUnion.LoadGroupRowsAsync(db, s.LicenseId, [CustomerGroupUnion.KeyOf(target)!], ct);
        var (realListed, realStamp) = (real.IsBlacklisted, real.BlacklistChangedAt);
        CustomerGroupUnion.PropagateBlacklist(
            members.Concat(others).Append(real)
                .Where(m => m.Id != wrong.Id && string.Equals(m.GroupId, target, StringComparison.Ordinal))
                .DistinctBy(m => m.Id)
                .ToList(),
            now);
        if (!realListed && real.IsBlacklisted)
            real.BlacklistChangedAt = UsernameFixFieldRules.FreshStamp(now, realStamp, wrong.BlacklistChangedAt);
    }

    /// <summary>
    /// R'nin kuralda sayılan numarası: R kopyaysa (<c>MergedIntoId</c> dolu) numarası yok sayılır, null. Kopyanın numarası
    /// okumalarda etkisizdir (kişi üyeliği kopyayı almaz) ve bayat olabilir; sayılsaydı zaten <c>real-not-canonical</c> olan
    /// kopya R'ye bayat bir hedef grup, sahte taşınan üyeler ve sahte <c>person-key-change-open-request</c> doğardı. Hedef grup
    /// (<see cref="TargetOf"/>) ve ret kodlarının "aynı grup" istisnası (<see cref="UsernameFixSubjectReader.ReasonsAsync"/>)
    /// bu numarayı kullanır.
    /// </summary>
    internal static string? RealGroupOf(WpfCustomerProjection real) => real.MergedIntoId is null ? real.GroupId : null;

    /// <summary>İki satır aynı grupta mı: numaraların ikisi de gruplu (<see cref="PersonMembership.IsGrouped"/>) ve ordinal
    /// eşit.</summary>
    internal static bool SameGroup(string? a, string? b) =>
        PersonMembership.IsGrouped(a) && PersonMembership.IsGrouped(b) && string.Equals(a, b, StringComparison.Ordinal);
}
