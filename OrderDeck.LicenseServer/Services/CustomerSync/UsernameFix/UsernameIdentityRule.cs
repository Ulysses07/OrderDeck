using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Kimlik kuralı: taşınan sipariş tanıtıcıyı belirlemez (spec 2026-12-22 §7, §9 #9; plan Görev 14). Panel listesi ve kartı
/// tek hesaplı siparişli kişinin, genel arama da müşteri isabetinin kimliğini (platform, kullanıcı adı, görünen ad) en son
/// güncellenen siparişten okur. Düzeltme T'nin siparişlerini R'ye <c>UpdatedAt = now</c> ile taşır; kural olmasa R'nin satırı,
/// kartı ve isabeti eski yazımı gösterirdi, T'nin siparişleri gerçekten daha yeniyse taşımasız da.
///
/// <para><b>Kural</b> (<see cref="UsernameIdentityMap.Resolve"/>): okunan siparişin (platform,
/// <see cref="WpfCustomerProjection.IdentityKeyOf"/>(kullanıcı adı)) çifti kişinin asıl kaydına hedeflenen bir takma ada,
/// kaldırılmış olsa da, eşitse kimlik asıl kaydın projeksiyonundan gelir: platformu, kullanıcı adı ve
/// <see cref="PanelCustomersController.ResolveDisplayName"/>(ad soyad, görünen ad); liste, kart ve aramada aynı ad. Platform iki
/// tarafta da harf duyarsız karşılaştırılır. Tanıtıcının girdileri de asıl kaydınkidir
/// (<see cref="UsernameIdentityMap.CanonicalNamesOf"/>; liste ve kart onları zaten okur). Başka hiçbir durumda verilenler aynen
/// döner: takma adı olmayan kişi, takma ada eşit olmayan sipariş ve eski yazımı taşıyan başka bir asıl kayıt (takma ad ona
/// hedeflenmez; sohbetten gelen eski yazım gerçekten başka bir hesaptır, S5). Takma ad yoksa kural devreye girmez.</para>
///
/// <para><b>KVKK.</b> Takma adın güncel hedefi silinmişse (<c>PurgedAt</c> dolu) kimlik <see cref="CustomerIdentity.PurgedText"/>
/// olur, görünen ad boş: kural silinmiş kişinin adını geri getirmez, ne hedefin saklı kullanıcı adını ne siparişteki eski yazımı
/// taşır (kişi satırlarının kuralı, <see cref="CustomerIdentity.HandleOrPurged"/>; kartın "eski yazım" satırı da öyle).</para>
///
/// <para><b>Sorgular.</b> Sayfa başına tek takma ad sorgusu, kiracının bütün lisansları birlikte
/// (<see cref="UsernameAliasReader.OfTargetsAsync"/>, kaldırılmışlar dahil); takma ad çıkarsa hedeflerin projeksiyonu tek
/// sorguda okunur, çıkmazsa hiç okunmaz. Anahtarlar <see cref="PersonScopeReader.LoadChunk"/>'lık parçalarla gider (SQL
/// Server'ın parametre sınırı): ad sıralı listenin bütün satırları gibi büyük bir kümede sorgular parça başınadır. Takma
/// adları zaten okumuş çağıran (kart, kendi <c>usernameFix</c> alanı için) onları aşırı yüklemeyle verir; kural o zaman takma ad
/// sorgusu atmaz.</para>
///
/// <para><b>Varsayımlar.</b> Anahtar kişinin asıl kaydıdır: liste ve kart temsil satırını, arama siparişin müşteri kimliğini
/// verir (sipariş asıl kaydın hex'iyle yazılır; düzeltme T'nin siparişlerini R'ye taşır, geç yazımları süpürme taşır). Kopya
/// anahtarı ve GUID olmayan anahtar kuralı tetiklemez. Takma ad kişiye tek adımda bağlanır (<c>target.MergedIntoId ??
/// target.Id</c>, <see cref="UsernameAliasReader.OfTargetsAsync"/>): zincirin düz olduğu varsayılır, çünkü birleştirme çekirdeği
/// (<see cref="CustomerMergeCore"/>) kopyanın eski kopyalarını yeni asıl kayda düzleştirir. R sonradan S'ye birleşirse T'nin
/// takma adı doğrudan S'yi izler.</para>
///
/// <para>Kapatma anahtarından (<see cref="CustomerUsernameFixOptions.Enabled"/>) bağımsızdır (spec §9, §17). Okuduğu satırları
/// izlemez.</para>
/// </summary>
public sealed class UsernameIdentityRule
{
    private readonly LicenseDbContext _db;
    private readonly UsernameAliasReader _aliases;

    public UsernameIdentityRule(LicenseDbContext db, UsernameAliasReader aliases)
    {
        _db = db;
        _aliases = aliases;
    }

    /// <summary>
    /// Verilen anahtarların asıl kayıtlarına hedeflenen takma adlar ve o kayıtların kimliği. Anahtar "N" hex'tir (harf
    /// duyarsız); GUID olmayan anahtar atlanır. Hiç takma ad yoksa harita boştur ve projeksiyon okunmaz.
    /// </summary>
    /// <param name="licenseIds">Kiracının lisansları (hepsi tek sorguda).</param>
    /// <param name="customerKeys">Kişilerin asıl kayıt anahtarları (liste ve kartta temsil satırı, aramada siparişin müşteri
    /// kimliği).</param>
    /// <param name="ct">İptal.</param>
    public async Task<UsernameIdentityMap> LoadAsync(
        IReadOnlyCollection<Guid> licenseIds, IReadOnlyCollection<string> customerKeys, CancellationToken ct)
    {
        var licenses = licenseIds.Distinct().ToList();
        var keys = KeysOf(customerKeys);
        if (licenses.Count == 0 || keys.Count == 0) return UsernameIdentityMap.Empty;

        var targets = new Dictionary<Guid, UsernameIdentityMap.Target>();
        foreach (var chunk in keys.Chunk(PersonScopeReader.LoadChunk).Select(c => c.ToList()))
            await AddTargetsAsync(licenses, chunk,
                await _aliases.OfTargetsAsync(licenses, chunk, includeRemoved: true, ct), targets, ct);
        return targets.Count == 0 ? UsernameIdentityMap.Empty : new UsernameIdentityMap(targets);
    }

    /// <summary>
    /// <see cref="LoadAsync(IReadOnlyCollection{Guid}, IReadOnlyCollection{string}, CancellationToken)"/> gibi, ama takma adları
    /// çağıranın önceden okuduğu bakıştan alır: takma ad sorgusu atmaz, takma ad çıkarsa yalnız hedeflerin projeksiyonunu okur.
    /// Kart takma adları kendi <c>usernameFix</c> alanı için zaten okur; iki okuma tek olur.
    /// </summary>
    /// <param name="licenseIds">Kiracının lisansları.</param>
    /// <param name="customerKeys">Kişilerin asıl kayıt anahtarları.</param>
    /// <param name="aliasesByTarget"><see cref="UsernameAliasReader.OfTargetsAsync"/>'ın sonucu, kaldırılmışlar dahil
    /// (<c>includeRemoved: true</c>: kural onları da sayar) ve <paramref name="customerKeys"/>'in hepsini kapsayan; bakışta
    /// olmayan anahtar takma adsız sayılır.</param>
    /// <param name="ct">İptal.</param>
    public async Task<UsernameIdentityMap> LoadAsync(
        IReadOnlyCollection<Guid> licenseIds, IReadOnlyCollection<string> customerKeys,
        ILookup<Guid, CustomerUsernameAlias> aliasesByTarget, CancellationToken ct)
    {
        var licenses = licenseIds.Distinct().ToList();
        var keys = KeysOf(customerKeys);
        if (licenses.Count == 0 || keys.Count == 0) return UsernameIdentityMap.Empty;

        var targets = new Dictionary<Guid, UsernameIdentityMap.Target>();
        foreach (var chunk in keys.Chunk(PersonScopeReader.LoadChunk).Select(c => c.ToList()))
            await AddTargetsAsync(licenses, chunk, aliasesByTarget, targets, ct);
        return targets.Count == 0 ? UsernameIdentityMap.Empty : new UsernameIdentityMap(targets);
    }

    /// <summary>"N" hex anahtarlar (harf duyarsız), tekrarsız; GUID olmayan anahtar atlanır.</summary>
    private static List<Guid> KeysOf(IReadOnlyCollection<string> customerKeys) => customerKeys
        .Select(key => Guid.TryParseExact(key, "N", out var id) ? id : (Guid?)null)
        .OfType<Guid>()
        .Distinct()
        .ToList();

    /// <summary>
    /// Parçanın takma adlı anahtarlarının kimliği: hedeflerin projeksiyonu tek sorguda okunur, takma ad yoksa hiç okunmaz.
    /// Takma adın platformu küçük harfe indirilir (<see cref="UsernameIdentityMap.Resolve"/> siparişinkini de indirir).
    /// </summary>
    private async Task AddTargetsAsync(List<Guid> licenses, List<Guid> chunk, ILookup<Guid, CustomerUsernameAlias> byTarget,
        Dictionary<Guid, UsernameIdentityMap.Target> targets, CancellationToken ct)
    {
        var aliased = chunk.Where(byTarget.Contains).ToList();
        if (aliased.Count == 0) return;
        var rows = await _db.WpfCustomerProjections.AsNoTracking()
            .Where(p => licenses.Contains(p.LicenseId) && aliased.Contains(p.Id))
            .Select(p => new { p.Id, p.Platform, p.Username, p.FullName, p.DisplayName, p.PurgedAt })
            .ToListAsync(ct);
        foreach (var row in rows)
            targets[row.Id] = new UsernameIdentityMap.Target(
                row.Platform, row.Username, row.FullName, row.DisplayName, row.PurgedAt is not null,
                byTarget[row.Id].Select(a => (a.Platform.ToLowerInvariant(), a.IdentityKey)).ToHashSet());
    }
}

/// <summary>
/// <see cref="UsernameIdentityRule.LoadAsync(IReadOnlyCollection{Guid}, IReadOnlyCollection{string}, CancellationToken)"/>'in
/// (ve aşırı yüklemesinin) sonucu: takma adı olan asıl kayıtların kimliği ve takma adlarının (platform, kimlik anahtarı)
/// çiftleri. Bellekte uygulanır, sorgu atmaz.
/// </summary>
public sealed class UsernameIdentityMap
{
    /// <summary>Takma adsız harita: <see cref="Resolve"/> verilenleri aynen döner.</summary>
    public static readonly UsernameIdentityMap Empty = new(new Dictionary<Guid, Target>());

    private readonly IReadOnlyDictionary<Guid, Target> _targets;

    internal UsernameIdentityMap(IReadOnlyDictionary<Guid, Target> targets) => _targets = targets;

    /// <summary>
    /// Okunan sipariş kimliği kişinin asıl kaydına hedeflenen bir takma ada eşitse asıl kaydın kimliği (silinmişse
    /// <see cref="CustomerIdentity.PurgedText"/>, görünen ad boş); değilse verilenler aynen.
    /// </summary>
    /// <param name="customerKey">Kişinin asıl kayıt anahtarı ("N" hex, harf duyarsız).</param>
    /// <param name="platform">Siparişin platformu (harf duyarsız karşılaştırılır).</param>
    /// <param name="username">Siparişin kullanıcı adı.</param>
    /// <param name="displayName">Siparişin görünen adı.</param>
    public (string Platform, string Username, string? DisplayName) Resolve(
        string customerKey, string platform, string username, string? displayName)
    {
        if (Matched(customerKey, platform, username) is not { } target)
            return (platform, username, displayName);
        return target.Purged
            ? (target.Platform, CustomerIdentity.PurgedText, null)
            : (target.Platform, target.Username, PanelCustomersController.ResolveDisplayName(target.FullName, target.DisplayName));
    }

    /// <summary>
    /// Kural bu siparişe uygulanıyorsa (<see cref="Resolve"/> asıl kaydın kimliğini döndürüyorsa) asıl kaydın tanıtıcı
    /// girdileri: görünen adı ve ad soyadı. Liste ve kart tanıtıcıyı bunlarla hesaplar
    /// (<see cref="CustomerIdentity.HandleOf"/>; YouTube kanal kimlikli asıl kayıtta <c>@handle</c>); aramada asıl kaydın
    /// projeksiyonu yoktur, girdiler buradan gelir. Silinmiş hedefte ikisi de null (tanıtıcı
    /// <see cref="CustomerIdentity.PurgedText"/> kalır). Kural uygulanmıyorsa null.
    /// </summary>
    /// <param name="customerKey">Kişinin asıl kayıt anahtarı ("N" hex, harf duyarsız).</param>
    /// <param name="platform">Siparişin platformu (harf duyarsız karşılaştırılır).</param>
    /// <param name="username">Siparişin kullanıcı adı.</param>
    public (string? DisplayName, string? FullName)? CanonicalNamesOf(string customerKey, string platform, string username)
    {
        if (Matched(customerKey, platform, username) is not { } target) return null;
        return target.Purged ? (null, null) : (target.DisplayName, target.FullName);
    }

    /// <summary>Siparişin (platform, kimlik anahtarı) çiftinin eşit olduğu takma adın asıl kaydı; yoksa null. Platform iki
    /// tarafta da küçük harftir.</summary>
    private Target? Matched(string customerKey, string platform, string username) =>
        _targets.Count > 0
        && Guid.TryParseExact(customerKey, "N", out var id)
        && _targets.TryGetValue(id, out var target)
        && target.AliasKeys.Contains((platform.ToLowerInvariant(), WpfCustomerProjection.IdentityKeyOf(username)))
            ? target
            : null;

    /// <summary>Takma adı olan bir asıl kayıt: kimliği, silinmiş mi ve takma adlarının (platform, anahtar) çiftleri.</summary>
    internal sealed record Target(
        string Platform, string Username, string? FullName, string? DisplayName, bool Purged,
        IReadOnlySet<(string Platform, string IdentityKey)> AliasKeys);
}
