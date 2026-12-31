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
/// (<see cref="UsernameIdentityMap.ResolveWithNames"/>, kimlikle aynı eşleşmeden; liste ve kart onları zaten okur). Başka
/// hiçbir durumda verilenler aynen döner: takma adı olmayan kişi, takma ada eşit olmayan sipariş ve eski yazımı taşıyan başka
/// bir asıl kayıt (takma ad ona hedeflenmez; sohbetten gelen eski yazım gerçekten başka bir hesaptır, S5). Takma ad yoksa kural
/// devreye girmez.</para>
///
/// <para><b>KVKK.</b> Takma adın güncel hedefi silinmişse (<c>PurgedAt</c> dolu) kimlik <see cref="CustomerIdentity.PurgedText"/>
/// olur, görünen ad boş: kural silinmiş kişinin adını geri getirmez, ne hedefin saklı kullanıcı adını ne siparişteki eski yazımı
/// taşır (kişi satırlarının kuralı, <see cref="CustomerIdentity.HandleOrPurged"/>; kartın "eski yazım" satırı da öyle).</para>
///
/// <para><b>Sorgular.</b> Sayfa başına tek takma ad sorgusu, kiracının bütün lisansları birlikte
/// (<see cref="UsernameAliasReader.OfTargetsAsync"/>, kaldırılmışlar dahil); takma ad çıkarsa hedeflerin projeksiyonu tek
/// sorguda okunur, çıkmazsa hiç okunmaz. Anahtarlar <see cref="PersonScopeReader.LoadChunk"/>'lık parçalarla gider (SQL
/// Server'ın parametre sınırı): ad sıralı listenin bütün satırları gibi büyük bir kümede sorgular parça başınadır. Takma
/// adları kendi alanı için de okuyan çağıran (kart, <c>usernameFix</c>) onları kuralın okumasıyla bir kez okur
/// (<see cref="ReadAliasesAsync"/>, <see cref="UsernameRuleAliases"/>) ve kurala verir; kural o zaman takma ad sorgusu
/// atmaz.</para>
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
    /// Verilen asıl kayıtlara hedeflenen takma adlar, kuralın okuduğu biçimde: kaldırılmışlar dahil, tek sorguda
    /// (<see cref="UsernameAliasReader.OfTargetsAsync"/>; lisans ya da kayıt listesi boşsa sorgu yok). Takma adları kendi alanı
    /// için de okuyan çağıran (kart) bunu bir kez okur, kendi alanını kaldırılmamışları süzerek kurar ve kurala
    /// <see cref="LoadAsync(IReadOnlyCollection{Guid}, UsernameRuleAliases, CancellationToken)"/> ile verir.
    /// </summary>
    /// <param name="licenseIds">Kiracının lisansları.</param>
    /// <param name="canonicalIds">Kişilerin asıl kayıtları.</param>
    /// <param name="ct">İptal.</param>
    public Task<UsernameRuleAliases> ReadAliasesAsync(
        IReadOnlyCollection<Guid> licenseIds, IReadOnlyCollection<Guid> canonicalIds, CancellationToken ct) =>
        UsernameRuleAliases.ReadAsync(_aliases, licenseIds, canonicalIds, ct);

    /// <summary>
    /// <see cref="LoadAsync(IReadOnlyCollection{Guid}, IReadOnlyCollection{string}, CancellationToken)"/> gibi, ama takma adları
    /// önceden okunmuş bakıştan alır (<see cref="ReadAliasesAsync"/>): takma ad sorgusu atmaz, takma ad çıkarsa yalnız
    /// hedeflerin projeksiyonunu okur. Anahtarlar bakışın okunduğu asıl kayıtlardır: bakışın kaldırılmışları içermesi ve
    /// anahtarların hepsini kapsaması tipin kendisinden gelir, çağıranın sözüne kalmaz.
    /// </summary>
    /// <param name="licenseIds">Kiracının lisansları.</param>
    /// <param name="aliases">Kişilerin takma adları (<see cref="ReadAliasesAsync"/>).</param>
    /// <param name="ct">İptal.</param>
    public async Task<UsernameIdentityMap> LoadAsync(
        IReadOnlyCollection<Guid> licenseIds, UsernameRuleAliases aliases, CancellationToken ct)
    {
        var licenses = licenseIds.Distinct().ToList();
        if (licenses.Count == 0 || aliases.CanonicalIds.Count == 0) return UsernameIdentityMap.Empty;

        var targets = new Dictionary<Guid, UsernameIdentityMap.Target>();
        foreach (var chunk in aliases.CanonicalIds.Chunk(PersonScopeReader.LoadChunk).Select(c => c.ToList()))
            await AddTargetsAsync(licenses, chunk, aliases.ByTarget, targets, ct);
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
/// Kişilerin takma adları, kimlik kuralının okuduğu biçimde (<see cref="UsernameIdentityRule.ReadAliasesAsync"/>): kaldırılmışlar
/// dahil ve okunan asıl kayıtların hepsi için. Tek kurucusu o okumadır; kural
/// (<see cref="UsernameIdentityRule.LoadAsync(IReadOnlyCollection{Guid}, UsernameRuleAliases, CancellationToken)"/>)
/// anahtarlarını da buradan alır. Böylece kaldırılmışları içermeyen ya da anahtarı kapsamayan bir bakış kurala verilemez:
/// Kaldır'lanmış takma adda kural sessizce kapanmaz, eski yazım geri gelmez. Kart kendi <c>usernameFix</c> alanını aynı
/// okumadan, kaldırılmamışları süzerek kurar.
/// </summary>
public sealed class UsernameRuleAliases
{
    private UsernameRuleAliases(IReadOnlyList<Guid> canonicalIds, ILookup<Guid, CustomerUsernameAlias> byTarget)
    {
        CanonicalIds = canonicalIds;
        ByTarget = byTarget;
    }

    /// <summary>Okunan asıl kayıtlar, tekrarsız: kuralın anahtarları.</summary>
    internal IReadOnlyList<Guid> CanonicalIds { get; }

    /// <summary>Takma adlar; anahtar takma adın güncel asıl kaydıdır (<see cref="UsernameAliasReader.OfTargetsAsync"/>).
    /// Kaldırılmışlar dahil: yalnız etkinleri gösteren çağıran <c>RemovedAt == null</c> ile süzer.</summary>
    public ILookup<Guid, CustomerUsernameAlias> ByTarget { get; }

    /// <summary>Tek kurucu: kaldırılmışlar dahil okuma (<see cref="UsernameAliasReader.OfTargetsAsync"/>).</summary>
    internal static async Task<UsernameRuleAliases> ReadAsync(UsernameAliasReader reader,
        IReadOnlyCollection<Guid> licenseIds, IReadOnlyCollection<Guid> canonicalIds, CancellationToken ct)
    {
        var ids = canonicalIds.Distinct().ToList();
        return new UsernameRuleAliases(ids, await reader.OfTargetsAsync(licenseIds, ids, includeRemoved: true, ct));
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
        var (resolvedPlatform, resolvedUsername, resolvedDisplayName, _) =
            ResolveWithNames(customerKey, platform, username, displayName);
        return (resolvedPlatform, resolvedUsername, resolvedDisplayName);
    }

    /// <summary>
    /// <see cref="Resolve"/> ve, kural uygulanıyorsa, asıl kaydın tanıtıcı girdileri (görünen adı ve ad soyadı) tek eşleşmeden:
    /// kimlik ile tanıtıcının girdileri birbirinden kopamaz. Liste ve kart tanıtıcıyı asıl kaydın projeksiyonundan hesaplar
    /// (<see cref="CustomerIdentity.HandleOf"/>; YouTube kanal kimlikli asıl kayıtta <c>@handle</c>); aramada o projeksiyon
    /// yoktur, girdiler buradan gelir. Silinmiş hedefte girdilerin ikisi de null (tanıtıcı
    /// <see cref="CustomerIdentity.PurgedText"/> kalır). Kural uygulanmıyorsa verilenler aynen, girdiler null.
    /// </summary>
    /// <param name="customerKey">Kişinin asıl kayıt anahtarı ("N" hex, harf duyarsız).</param>
    /// <param name="platform">Siparişin platformu (harf duyarsız karşılaştırılır).</param>
    /// <param name="username">Siparişin kullanıcı adı.</param>
    /// <param name="displayName">Siparişin görünen adı.</param>
    public (string Platform, string Username, string? DisplayName, (string? DisplayName, string? FullName)? Canonical)
        ResolveWithNames(string customerKey, string platform, string username, string? displayName)
    {
        if (Matched(customerKey, platform, username) is not { } target)
            return (platform, username, displayName, null);
        return target.Purged
            ? (target.Platform, CustomerIdentity.PurgedText, null, (null, null))
            : (target.Platform, target.Username,
                PanelCustomersController.ResolveDisplayName(target.FullName, target.DisplayName),
                (target.DisplayName, target.FullName));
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
