namespace OrderDeck.LicenseServer.Services.CustomerSync;

/// <summary>Panel müşteri listesinin kişi eşlemesi için asıl kaydın (kopya değil) satırı.</summary>
public sealed record PersonIndexRow(Guid Id, Guid LicenseId, string? GroupId, DateTimeOffset? PurgedAt, string? Phone);

/// <summary>
/// Panel müşteri listesinin bellekteki kişi eşlemesi (spec 2026-12-21 §6 "Panel müşteri listesi", §8): sipariş toplamı
/// SQL'de <c>(LicenseId, CustomerId)</c>'ye göre çıkar, kişiye eşleme burada yapılır. Saf: girdisi lisansların asıl
/// kayıtları (süzgeçsiz) ve kopya eşlemesi (<c>Id → MergedIntoId</c>).
///
/// <para><b>Kişi anahtarı</b> (LicenseId, GroupId): gruplu asıl kayıt <c>"{lisans:N}|grp:{GroupId}"</c>, grupsuz,
/// tanınmayan ya da GUID'siz anahtar <c>"{lisans:N}|id:{asıl}"</c>. Gruplu kuralı ve eşitlik
/// <see cref="PersonMembership"/>'inki (ham değer, ordinal). Kopya zinciri en çok <see cref="MaxCopySteps"/> adım
/// izlenir. "N" hex anahtarlar harf duyarsız okunur (SQL'in varsayılan harmanı); temsil satırı ve asıl kayıt küçük
/// harf "N" hex döner, GUID'siz anahtar ham.</para>
///
/// <para>Anahtar kapalıyken (<see cref="CustomerPersonScopeOptions.Enabled"/>) her asıl kayıt kendi kişisidir; kopya
/// bugünkü gibi asıl kayda çözülür.</para>
/// </summary>
public sealed class PersonIndex
{
    internal const int MaxCopySteps = 3;

    private const string IdPrefix = "|id:";
    private const string GroupPrefix = "|grp:";

    private readonly Dictionary<(Guid LicenseId, Guid Id), PersonIndexRow> _rows;
    private readonly IReadOnlyDictionary<Guid, Guid> _copyToTarget;
    private readonly bool _enabled;
    private readonly Dictionary<string, IReadOnlyList<PersonMembership.MemberRow>> _groups;

    private PersonIndex(Dictionary<(Guid, Guid), PersonIndexRow> rows, IReadOnlyDictionary<Guid, Guid> copyToTarget,
        bool enabled, Dictionary<string, IReadOnlyList<PersonMembership.MemberRow>> groups)
    {
        _rows = rows;
        _copyToTarget = copyToTarget;
        _enabled = enabled;
        _groups = groups;
    }

    /// <summary>Eşlemeyi kurar. <paramref name="rows"/> lisansların asıl kayıtlarıdır (silinmişler dahil, kopyalar
    /// hariç); gruplu kişilerin üyeleri temsil kuralı sırasına dizilir.</summary>
    public static PersonIndex Build(IEnumerable<PersonIndexRow> rows, IReadOnlyDictionary<Guid, Guid> copyToTarget,
        bool enabled)
    {
        var byId = new Dictionary<(Guid, Guid), PersonIndexRow>();
        foreach (var row in rows) byId[(row.LicenseId, row.Id)] = row;

        var groups = new Dictionary<string, List<PersonMembership.MemberRow>>(StringComparer.Ordinal);
        if (enabled)
            foreach (var row in byId.Values)
            {
                if (!PersonMembership.IsGrouped(row.GroupId)) continue;
                var key = GroupKey(row.LicenseId, row.GroupId!);
                if (!groups.TryGetValue(key, out var members)) groups[key] = members = [];
                members.Add(new PersonMembership.MemberRow(row.Id, row.PurgedAt is not null, row.Phone));
            }

        return new PersonIndex(byId, copyToTarget, enabled,
            groups.ToDictionary(g => g.Key, g => PersonRepresentativeRule.Order(g.Value), StringComparer.Ordinal));
    }

    /// <summary>Sipariş anahtarının (<c>Orders.CustomerId</c>) ya da asıl kaydın kişi anahtarı.</summary>
    public string KeyOf(Guid licenseId, string customerKey)
    {
        ArgumentNullException.ThrowIfNull(customerKey);
        if (!Guid.TryParseExact(customerKey, "N", out var id))
            return $"{licenseId:N}{IdPrefix}{customerKey}";

        var canonical = id;
        for (var step = 0; step < MaxCopySteps && _copyToTarget.TryGetValue(canonical, out var target); step++)
            canonical = target;

        if (_enabled && _rows.TryGetValue((licenseId, canonical), out var row) && PersonMembership.IsGrouped(row.GroupId))
            return GroupKey(licenseId, row.GroupId!);
        return $"{licenseId:N}{IdPrefix}{canonical:N}";
    }

    /// <summary>Kişinin temsil satırı (<see cref="PersonRepresentativeRule"/>): gruplu kişide sıranın ilki, öbür
    /// kişide asıl kaydın kendisi.</summary>
    public string RepresentativeOf(string personKey)
        => _groups.TryGetValue(personKey, out var members) ? members[0].Id.ToString("N") : IdOf(personKey);

    /// <summary>Kişinin üye sayısı (silinmişler dahil); gruplu olmayan kişide 1.</summary>
    public int MemberCountOf(string personKey)
        => _groups.TryGetValue(personKey, out var members) ? members.Count : 1;

    /// <summary>Kişinin üyeleri, temsil kuralı sırasında (ilki temsil satırı). Gruplu olmayan kişide asıl kayıt;
    /// GUID'siz anahtarda boş.</summary>
    public IReadOnlyList<Guid> MembersOf(string personKey)
    {
        if (_groups.TryGetValue(personKey, out var members)) return members.Select(m => m.Id).ToList();
        return Guid.TryParseExact(IdOf(personKey), "N", out var id) ? [id] : [];
    }

    private static string GroupKey(Guid licenseId, string groupId) => $"{licenseId:N}{GroupPrefix}{groupId}";

    // Lisans "N" hex'i 32 karakter: anahtarın geri kalanı ön ek ve asıl kayıt (GUID'siz anahtar '|' taşıyabilir).
    private static string IdOf(string personKey)
        => personKey.Length > 32 && string.CompareOrdinal(personKey, 32, IdPrefix, 0, IdPrefix.Length) == 0
            ? personKey[(32 + IdPrefix.Length)..]
            : throw new ArgumentException("Kişi anahtarı tanınmıyor.", nameof(personKey));
}
