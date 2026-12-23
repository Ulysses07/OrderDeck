using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Bir etkin takma adın isabeti (spec 2026-12-22 §9). <see cref="TargetCustomerId"/> ve <see cref="TargetPhone"/>
/// takma adın yazılı hedefinden değil, ondan kopya zinciriyle çözülen GÜNCEL asıl kayıttandır: telefon kanıtı her zaman
/// R'nin bugünkü telefonuna karşı yapılır. Telefon boşsa (silinmiş R dahil) hiçbir telefon onu kanıtlamaz.
/// </summary>
public sealed record UsernameAliasHit(Guid AliasId, Guid SourceCustomerId, Guid TargetCustomerId, string? TargetPhone);

/// <summary>
/// Takma ad tablosunun okuyucusu (spec 2026-12-22 §9). Takma ada yalnız spec'teki tablonun yerleri bakar
/// (<c>UsernameAliasConventionTests</c>); sohbet yolları ve Instagram yorum işi bakmaz (S5). Kapatma anahtarından
/// bağımsızdır. Okuduğu satırları izlemez.
/// </summary>
public sealed class UsernameAliasReader
{
    private static readonly IReadOnlyDictionary<(string Platform, string IdentityKey), UsernameAliasHit> NoHits =
        new Dictionary<(string Platform, string IdentityKey), UsernameAliasHit>();

    private readonly LicenseDbContext _db;

    public UsernameAliasReader(LicenseDbContext db) => _db = db;

    /// <summary>
    /// Lisansta verilen (platform, kimlik anahtarı) çiftlerinin kaldırılmamış takma adları; çift başına en çok bir isabet
    /// (süzgeçli tekil indeks). Kaldırılmış takma ad yeni kaynağı bağlamaz, dönmez. Hedef, kopya zinciriyle
    /// (<see cref="CustomerIdResolver"/>) güncel asıl kayda çözülür; telefon onunkidir. Çift eşleşmesi ordinaldir (SQL'de
    /// anahtar BIN2, platform ayrıca bellekte birebir denetlenir).
    /// </summary>
    public async Task<IReadOnlyDictionary<(string Platform, string IdentityKey), UsernameAliasHit>> FindActiveAsync(
        Guid licenseId, IReadOnlyCollection<(string Platform, string IdentityKey)> keys, CancellationToken ct)
    {
        if (keys.Count == 0) return NoHits;
        var wanted = keys.ToHashSet();
        var platforms = wanted.Select(k => k.Platform).Distinct().ToList();
        var identityKeys = wanted.Select(k => k.IdentityKey).Distinct().ToList();

        var aliases = (await _db.CustomerUsernameAliases.AsNoTracking()
                .Where(a => a.LicenseId == licenseId && a.RemovedAt == null
                    && platforms.Contains(a.Platform) && identityKeys.Contains(a.IdentityKey))
                .Select(a => new { a.Id, a.Platform, a.IdentityKey, a.SourceCustomerId, a.TargetCustomerId })
                .ToListAsync(ct))
            .Where(a => wanted.Contains((a.Platform, a.IdentityKey)))
            .ToList();
        if (aliases.Count == 0) return NoHits;

        var canonicalOf = await new CustomerIdResolver(_db)
            .CanonicalOfAsync(licenseId, aliases.Select(a => a.TargetCustomerId), ct);
        var canonicalIds = canonicalOf.Values.Distinct().ToList();
        var phoneOf = await _db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.LicenseId == licenseId && canonicalIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Phone })
            .ToDictionaryAsync(p => p.Id, p => p.Phone, ct);

        return aliases.ToDictionary(
            a => (a.Platform, a.IdentityKey),
            a =>
            {
                var target = canonicalOf[a.TargetCustomerId];
                return new UsernameAliasHit(a.Id, a.SourceCustomerId, target, phoneOf.GetValueOrDefault(target));
            });
    }

    /// <summary>
    /// Lisansta kaldırılmamış takma ad var mı: tek parametreli EXISTS (süzgeçli takma ad indeksinin ilk kolonu lisans).
    /// Pahalı okumaların (<see cref="OfTargetsAsync"/>'in parti boyu Id listesi) önündeki ucuz bekçidir: takma adı hiç olmayan
    /// lisansta (bugün çoğu) o okuma koşmaz.
    /// </summary>
    public Task<bool> AnyActiveAsync(Guid licenseId, CancellationToken ct) =>
        _db.CustomerUsernameAliases.AnyAsync(a => a.LicenseId == licenseId && a.RemovedAt == null, ct);

    /// <summary>
    /// Verilen asıl kayıtlara hedeflenen takma adlar, bütün lisanslar tek sorguda. Anahtar takma adın GÜNCEL asıl
    /// kaydıdır: takma ad hedef satırla birleşir, hedef kopyaysa onun <c>MergedIntoId</c>'si sayılır. <paramref name="includeRemoved"/>
    /// kaldırılmışları da katar (kimlik kuralı onları da sayar).
    /// <para><b>Düz zincir varsayımı.</b> Kural tek adımdır (<c>MergedIntoId ?? Id</c>); bağlama yolları
    /// (<see cref="FindActiveAsync"/>) ve Kaldır (<see cref="UsernameFixService.RemoveAliasAsync"/>) hedefi ise
    /// <see cref="CustomerIdResolver"/> ile en çok <see cref="CustomerIdResolver.MaxHops"/> adımda çözer. İkisi düz zincirde
    /// aynı asıl kayda varır: her birleştirme zinciri düzleştirir, birleştirilen satıra yönlenmiş eski kopyalar aynı kayıtta asıl
    /// kayda yönlendirilir (<see cref="CustomerMergeCore.ApplyMergeAsync"/>; itişin devralması da öyle). Kalan zincir yalnız bir
    /// yarışın izidir (<see cref="CustomerIdentityMergeJob.ChainsSql"/> onları sayar, birleştirme aracının son koşulu sıfır
    /// ister). Düzleşmemiş bir zincirde (R → S → U) bu okuma takma adı ara kopya S'ye anahtarlar: S hiçbir kişinin üyesi değildir,
    /// etkin takma ad hiçbir kartta görünmez ve panelden Kaldır'a ulaşılamaz; bağlama yolları ise onu U'ya çözüp bağlamayı
    /// sürdürür. Kabul (teorik pencere).</para>
    /// </summary>
    public async Task<ILookup<Guid, CustomerUsernameAlias>> OfTargetsAsync(
        IReadOnlyCollection<Guid> licenseIds, IReadOnlyCollection<Guid> canonicalIds, bool includeRemoved,
        CancellationToken ct)
    {
        if (licenseIds.Count == 0 || canonicalIds.Count == 0)
            return Array.Empty<CustomerUsernameAlias>().ToLookup(a => a.TargetCustomerId);
        var licenses = licenseIds.Distinct().ToList();
        var canonical = canonicalIds.Distinct().ToList();

        var aliases = _db.CustomerUsernameAliases.AsNoTracking().Where(a => licenses.Contains(a.LicenseId));
        if (!includeRemoved) aliases = aliases.Where(a => a.RemovedAt == null);
        var rows = await (
                from alias in aliases
                join target in _db.WpfCustomerProjections.IgnoreQueryFilters()
                    on new { alias.LicenseId, Id = alias.TargetCustomerId } equals new { target.LicenseId, target.Id }
                where canonical.Contains(target.MergedIntoId ?? target.Id)
                select new { Canonical = target.MergedIntoId ?? target.Id, Alias = alias })
            .ToListAsync(ct);
        return rows.ToLookup(r => r.Canonical, r => r.Alias);
    }
}
