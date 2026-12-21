using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Services.CustomerSync;

/// <summary>
/// Birleşik müşterinin kişi kapsamı — kill switch ve masaüstü sürüm kapısı (spec 2026-12-21 §8, §12). Bölüm
/// <c>CustomerPersonScope</c>; prod'da varsayılanlarla çalışır, geri dönüş için yalnız <see cref="Enabled"/> kapatılır.
/// </summary>
public sealed class CustomerPersonScopeOptions
{
    public const string Section = "CustomerPersonScope";

    /// <summary>Kapalıyken (<c>CustomerPersonScope:Enabled=false</c>) her yol bugünkü satır + kopya kümesini okur:
    /// <see cref="PersonScopeReader.ReadAsync"/> açılan kaydın asıl kaydını, <see cref="PersonScopeReader.RepresentativesAsync"/>
    /// her kaydı kendisine eşler. Yalnız geri dönüş içindir.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Masaüstü komut yollarının (<c>attach-shipment</c>, <c>shipment-decision</c>, Elle gir aday ucu) kişi
    /// kapsamını uygulaması için istemcinin <c>User-Agent</c> sürümünün alt sınırı. 0.9.15'te birleştirme onayı ve hesap
    /// dökümü yok; eski masaüstü bugünkü satır kapsamında kalır. Boş ya da ayrıştırılamayan değer kapıyı kapatır.</summary>
    public string? DesktopMinClientVersion { get; set; } = "0.9.16";

    /// <summary>Masaüstü komut yolu kişi kapsamını alır mı: <see cref="Enabled"/> ve istemci sürümü alt sınırı karşılıyor.
    /// Kapalı-hata (<see cref="ClientVersion.IsAtLeast"/>): sürüm bilinmiyor, UA masaüstünün değil ya da alt sınır
    /// tanımsızsa false — <c>LicensesCustomerBalanceApplyController.ClientMeetsMinimum</c> deseni.</summary>
    public bool AllowsDesktop(string? userAgent) =>
        Enabled && ClientVersion.IsAtLeast(
            ClientVersion.FromUserAgent(userAgent), ClientVersion.Parse(DesktopMinClientVersion));
}

/// <summary>
/// Bir müşteri anahtarının kişi kapsamı (spec 2026-12-21 §5, §8): okuma ve eylem yollarının <c>CustomerId IN …</c>
/// kümeleri ve temsil satırı. Yalnız <see cref="PersonScopeReader"/> kurar (yapıcı <c>internal</c>; kural testi
/// <c>new PersonScope(</c> ifadesini bu dosya dışında yasaklar): kişi metotları ham Id listesi değil bu kaydı alır.
///
/// <para><b>Anahtarlar</b> küçük harf "N" hex; GUID olmayan anahtar ham kalır. GUID olmayan ve sunucunun tanımadığı
/// (projeksiyonu olmayan) anahtar tek üyeli kapsamdır: <c>CanonicalKey = OrderKeys[0] = ActionMembers[0] =
/// Representative =</c> anahtar.</para>
/// </summary>
public sealed record PersonScope
{
    private readonly IReadOnlyDictionary<string, string> _memberOf;

    internal PersonScope(
        string canonicalKey, string? groupId, IReadOnlyList<PersonMembership.MemberRow> members,
        IReadOnlyList<string> actionMembers, IReadOnlyList<string> orderKeys, IReadOnlyList<string> actionOrderKeys,
        string representative, bool representativeHasProjection, IReadOnlyDictionary<string, string> memberOf,
        bool isRowScope)
    {
        IsRowScope = isRowScope;
        CanonicalKey = canonicalKey;
        GroupId = groupId;
        Members = members;
        ActionMembers = actionMembers;
        OrderKeys = orderKeys;
        ActionOrderKeys = actionOrderKeys;
        Representative = representative;
        RepresentativeHasProjection = representativeHasProjection;
        _memberOf = memberOf;
        MemberKey = string.Join('|', actionMembers.Order(StringComparer.Ordinal));
        ScopeKey = string.Join('|', actionOrderKeys.Order(StringComparer.Ordinal));
    }

    /// <summary>Açılan anahtarın asıl kaydı (kopya Id'si asıl kayda çözülmüş).</summary>
    public string CanonicalKey { get; }

    /// <summary>Asıl kaydın ham numarası (gruplu olmasa da olduğu gibi); projeksiyon yoksa null.</summary>
    public string? GroupId { get; }

    /// <summary>Kişinin üyeleri (asıl kayıtlar, silinmişler işaretli), <see cref="PersonRepresentativeRule.Order"/>
    /// sırasında. Kapalı anahtarda ya da sürüm kapısında yalnız asıl kayıt. GUID olmayan anahtarda boş (üye satırı
    /// yok); tanınmayan GUID'de tek, silinmemiş sayılan satır.</summary>
    public IReadOnlyList<PersonMembership.MemberRow> Members { get; }

    /// <summary>Kargo bağlama, eşik ve karar havuzu, Elle gir, iade ve iptalin üyeleri (A3): gruplu kişide bütün üyeler,
    /// silinmişler dahil; tek üyeli kişide üyenin kendisi (silinmiş olsa da). A3'ten sonra her durumda
    /// <see cref="Members"/>'a eşittir; ad, kuralın tek yeri olarak korunur.</summary>
    public IReadOnlyList<string> ActionMembers { get; }

    /// <summary>Sipariş anahtarları: üyeler ve onların <c>MergedIntoId</c> kopyaları.</summary>
    public IReadOnlyList<string> OrderKeys { get; }

    /// <summary><see cref="ActionMembers"/> ∪ onların kopyaları (A3'ten sonra <see cref="OrderKeys"/>'e eşit).</summary>
    public IReadOnlyList<string> ActionOrderKeys { get; }

    /// <summary>Temsil satırı (§5, masaüstü <c>PaymentPerson.OwnerId</c>'nin aynası): canlı üye varsa canlıdır. Para
    /// yazımı (Bakiye Ekle, iade alacağı, değişim notu, paket çapası) buraya gider.</summary>
    public string Representative { get; }

    /// <summary>Temsil satırının sunucuda projeksiyonu var mı. Tanınmayan GUID'de ve GUID olmayan anahtarda false
    /// (panel kartının bakiye anahtarı o zaman null kalır).</summary>
    public bool RepresentativeHasProjection { get; }

    /// <summary><see cref="ActionMembers"/>'ın ordinal sıralı birleşimi (<c>|</c>): kilit altındaki yeniden okumada
    /// üye kümesinin değişip değişmediği.</summary>
    public string MemberKey { get; }

    /// <summary><see cref="ActionOrderKeys"/>'in ordinal sıralı birleşimi: <see cref="MemberKey"/>'in kaçırdığı, arada
    /// açılan kopyayı da yakalar.</summary>
    public string ScopeKey { get; }

    /// <summary>Kişi kapsamı uygulanmadı: anahtar kapalı (<see cref="CustomerPersonScopeOptions.Enabled"/>) ya da
    /// masaüstü sürüm kapısı (<see cref="CustomerPersonScopeOptions.AllowsDesktop"/>). Kümeler o zaman açılan kaydın asıl
    /// kaydı ve kopyalarıdır; bugün kopyasız okuyan yollar (<c>attach-shipment</c> adayları) bunu görüp bugünkü tek
    /// anahtarlı süzgeçte kalır (plan Görev 2).</summary>
    public bool IsRowScope { get; }

    /// <summary>Kişi birden çok üyeden mi oluşuyor (masaüstü <c>PaymentPerson.IsGrouped</c>: üye &gt; 1).</summary>
    public bool IsGrouped => Members.Count > 1;

    /// <summary>Sipariş anahtarının (<c>Orders.CustomerId</c>) üyesi: üyenin "N" hex'i; kopya anahtarı asıl kaydına
    /// eşlenir. Karşılaştırma <see cref="StringComparer.OrdinalIgnoreCase"/> (SQL'in varsayılan harmanı harf duyarsız).
    /// Kişide olmayan anahtarda null.</summary>
    public string? MemberOf(string orderCustomerId) =>
        _memberOf.TryGetValue(orderCustomerId, out var member) ? member : null;
}

/// <summary>
/// Sunucunun temsil satırı kuralı — masaüstü <c>PaymentOwnerRule</c>'un aynası (spec 2026-12-21 §5): silinmemiş önce,
/// sonra geçerli TR cep telefonu olan, sonra küçük harf "N" Id (ordinal). Sunucudaki her satır GUID'dir ve
/// gönderilebilirdir; masaüstü sırasının ilk anahtarı ("GUID + gönderilebilir") burada hep doğrudur, iki kural senkron
/// yakınsayınca aynı satırı seçer. Ortak vektörlerle sınanır (<c>PaymentOwnerRuleVectors.json</c>).
/// </summary>
public static class PersonRepresentativeRule
{
    /// <summary>E.164 TR cep: "+90" + 10 hane, abone 5 ile başlar. Masaüstü <c>OrderDeck.Core.Customers.PhoneNormalizer.IsValidTr</c>'nin
    /// BİREBİR kopyası; kayıt formunun normalizer'ı (<c>Services/IntakeForm/PhoneNormalizer</c>) 5'i istemez ve sabit
    /// hattı geçerli sayardı, o yüzden kullanılmaz (iki taraf farklı temsil satırı seçerdi).</summary>
    public static bool IsValidTrMobile(string? e164)
        => !string.IsNullOrEmpty(e164)
           && e164.StartsWith("+90", StringComparison.Ordinal)
           && e164.Length == 13
           && e164[3] == '5'
           && e164.Substring(1).All(char.IsDigit);

    /// <summary>Üyeleri temsil kuralı sırasına dizer (aynı Id bir kez).</summary>
    public static IReadOnlyList<PersonMembership.MemberRow> Order(IEnumerable<PersonMembership.MemberRow> members)
        => members
            .GroupBy(m => m.Id).Select(g => g.First())
            .OrderBy(m => m.Purged ? 1 : 0)
            .ThenBy(m => IsValidTrMobile(m.Phone) ? 0 : 1)
            .ThenBy(m => m.Id.ToString("N"), StringComparer.Ordinal)
            .ToList();

    /// <summary>Temsil satırı: sıranın ilki. Canlı üye yoksa silinmiş bir üyedir (§5 istisnası). Boş kişi hatadır.</summary>
    public static Guid Pick(IEnumerable<PersonMembership.MemberRow> members)
    {
        var ordered = Order(members);
        if (ordered.Count == 0) throw new ArgumentException("Kişinin üyesi yok.", nameof(members));
        return ordered[0].Id;
    }
}

/// <summary>
/// Kişi kapsamının tek okuyucusu (spec 2026-12-21 §8). Üyelik <see cref="PersonMembership"/>'ten (ödeme isteği kirası
/// ve ortak bakiyeyle aynı kaynak), kopyalar <see cref="CustomerIdResolver"/>'dan. Kapsamlı servis: anahtarı
/// yapılandırmadan her çağrıda okur (<see cref="CustomerPersonScopeOptions"/>).
///
/// <para><b>SQL.</b> Yalnız <c>List.Contains</c>; <c>GroupId</c> SQL'de BIN2 ile daraltılır, kesin eşitlik bellekte
/// ordinal. 1000'i aşan Id listeleri <see cref="LoadChunk"/>'lık parçalarla okunur (SQL Server'ın 2100 parametre
/// sınırı). Üye sayısı <see cref="LargePerson"/>'u aşan kişi günlüğe yalnız sayıyla yazılır.</para>
/// </summary>
public sealed class PersonScopeReader
{
    internal const int LoadChunk = 1000;
    internal const int LargePerson = 20;

    private readonly LicenseDbContext _db;
    private readonly CustomerIdResolver _ids;
    private readonly IOptionsMonitor<CustomerPersonScopeOptions> _options;
    private readonly ILogger<PersonScopeReader> _log;

    public PersonScopeReader(LicenseDbContext db, CustomerIdResolver ids,
        IOptionsMonitor<CustomerPersonScopeOptions> options, ILogger<PersonScopeReader> log)
    {
        _db = db;
        _ids = ids;
        _options = options;
        _log = log;
    }

    private static string N(Guid id) => id.ToString("N");

    /// <summary>
    /// <paramref name="anyKey"/>'in kişi kapsamı. Adımlar (GUID anahtarda): kopya asıl kayda çözülür; asıl kaydın
    /// <c>GroupId</c>'si okunur (<paramref name="hold"/> ile <c>HOLDLOCK</c>); gruplu ise üyeler
    /// (<see cref="PersonMembership.GroupMembersAsync"/>, silinmişler dahil); üyelerin kopyaları ve kopyadan asıl kayda
    /// eşleme; temsil satırı <see cref="PersonRepresentativeRule"/>.
    /// </summary>
    /// <param name="licenseId">Lisans.</param>
    /// <param name="anyKey">Müşteri anahtarı: "N" hex (asıl kayıt ya da kopya, harf duyarsız) ya da GUID'siz yerel Id.</param>
    /// <param name="ct">İptal.</param>
    /// <param name="hold">Kilit altındaki yeniden okuma: projeksiyon okumaları <c>HOLDLOCK</c> ile.</param>
    /// <param name="desktopUserAgent">Masaüstü komut yolunda istemcinin <c>User-Agent</c>'ı: kişi kapsamı yalnız
    /// <see cref="CustomerPersonScopeOptions.AllowsDesktop"/> ise (boş metin bilinmeyen sürümdür, satır kapsamı). Panel
    /// yolları null verir ve yalnız <see cref="CustomerPersonScopeOptions.Enabled"/>'a bakılır.</param>
    public async Task<PersonScope> ReadAsync(Guid licenseId, string anyKey, CancellationToken ct, bool hold = false,
        string? desktopUserAgent = null)
    {
        ArgumentNullException.ThrowIfNull(anyKey);
        var options = _options.CurrentValue;
        var personMode = desktopUserAgent is null ? options.Enabled : options.AllowsDesktop(desktopUserAgent);

        if (!Guid.TryParseExact(anyKey, "N", out var anyId))
            return Single(anyKey, members: [], hasProjection: false, rowScope: !personMode);

        var canonical = await _ids.CanonicalOfAsync(licenseId, anyId, ct);
        var head = await _db.WpfCustomerProjections.WithHoldLock(hold).AsNoTracking()
            .Where(p => p.LicenseId == licenseId && p.Id == canonical)
            .Select(p => new { p.GroupId, p.PurgedAt, p.Phone })
            .FirstOrDefaultAsync(ct);
        if (head is null)
            return Single(N(canonical), members: [new PersonMembership.MemberRow(canonical, false)], hasProjection: false,
                rowScope: !personMode);

        var self = new PersonMembership.MemberRow(canonical, head.PurgedAt is not null, head.Phone);
        IReadOnlyList<PersonMembership.MemberRow> rows = personMode && PersonMembership.IsGrouped(head.GroupId)
            ? await PersonMembership.GroupMembersAsync(_db, licenseId, head.GroupId!, ct, hold)
            : [self];
        if (rows.All(r => r.Id != canonical)) rows = [.. rows, self]; // savunma: asıl kayıt kendi kişisindedir

        var members = PersonRepresentativeRule.Order(rows);
        if (members.Count > LargePerson) _log.LogInformation("Büyük kişi: {Count} üye", members.Count);
        var memberIds = members.Select(m => m.Id).ToList();
        var memberSet = memberIds.ToHashSet();

        // Kopyalar ve kopyadan asıl kayda eşleme: kopya anahtarlı sipariş o üyenin (asıl kaydın) dosyasına bağlanır.
        var copies = new HashSet<Guid>();
        foreach (var chunk in memberIds.Chunk(LoadChunk))
            copies.UnionWith(await _ids.CopiesOfAsync(licenseId, chunk, ct));
        copies.ExceptWith(memberSet);
        var ownerOfCopy = new Dictionary<Guid, Guid>();
        foreach (var chunk in copies.Chunk(LoadChunk))
            foreach (var (copy, target) in await _ids.CanonicalOfAsync(licenseId, chunk, ct))
                if (memberSet.Contains(target)) ownerOfCopy[copy] = target;

        // A3: eylem kümesi bütün üyelerdir (gruplu kişide silinmişler dahil, tek üyeli kişide kendisi).
        var actionMembers = members;
        var actionSet = actionMembers.Select(m => m.Id).ToHashSet();
        var actionKeys = actionMembers.Select(m => N(m.Id)).ToList();
        var copyKeys = ownerOfCopy.Keys.Select(N).Order(StringComparer.Ordinal).ToList();
        var actionCopyKeys = ownerOfCopy.Where(kv => actionSet.Contains(kv.Value)).Select(kv => N(kv.Key))
            .Order(StringComparer.Ordinal);

        var memberOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in memberIds) memberOf[N(id)] = N(id);
        foreach (var (copy, owner) in ownerOfCopy) memberOf[N(copy)] = N(owner);

        return new PersonScope(
            canonicalKey: N(canonical),
            groupId: head.GroupId,
            members: members,
            actionMembers: actionKeys,
            orderKeys: memberIds.Select(N).Concat(copyKeys).ToList(),
            actionOrderKeys: actionKeys.Concat(actionCopyKeys).ToList(),
            representative: N(PersonRepresentativeRule.Pick(members)),
            representativeHasProjection: true,
            memberOf: memberOf,
            isRowScope: !personMode);
    }

    /// <summary>Tek üyeli kapsam: GUID olmayan anahtar ya da sunucunun tanımadığı GUID (henüz itilmemiş taze satır).
    /// İstisna yok; bütün kümeler yalnız anahtardır.</summary>
    private static PersonScope Single(string key, IReadOnlyList<PersonMembership.MemberRow> members, bool hasProjection,
        bool rowScope) =>
        new(
            canonicalKey: key,
            groupId: null,
            members: members,
            actionMembers: [key],
            orderKeys: [key],
            actionOrderKeys: [key],
            representative: key,
            representativeHasProjection: hasProjection,
            memberOf: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = key },
            isRowScope: rowScope);

    /// <summary>
    /// Asıl kayıt → kişinin temsil satırı, toplu (kayıt başına sorgu yok): kanonikler tek sorguda <c>GroupId</c> ile,
    /// gruplu olanların üyeleri tek <c>GroupId IN</c> sorgusuyla (bellekte ordinal), sonra
    /// <see cref="PersonRepresentativeRule.Pick"/>. Grupsuz, tanınmayan ya da anahtar kapalıyken
    /// (<see cref="CustomerPersonScopeOptions.Enabled"/>) kayıt kendisine eşlenir. Yalnız istenen kayıtlar döner.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, Guid>> RepresentativesAsync(
        Guid licenseId, IReadOnlyCollection<Guid> canonicalIds, CancellationToken ct)
    {
        var distinct = canonicalIds.Distinct().ToList();
        var result = distinct.ToDictionary(id => id, id => id);
        if (distinct.Count == 0 || !_options.CurrentValue.Enabled) return result;

        var groupOf = new Dictionary<Guid, string>();
        foreach (var chunk in distinct.Chunk(LoadChunk).Select(c => c.ToList()))
            foreach (var head in await _db.WpfCustomerProjections.AsNoTracking()
                         .Where(p => p.LicenseId == licenseId && chunk.Contains(p.Id))
                         .Select(p => new { p.Id, p.GroupId })
                         .ToListAsync(ct))
                if (PersonMembership.IsGrouped(head.GroupId)) groupOf[head.Id] = head.GroupId!;
        if (groupOf.Count == 0) return result;

        var groups = groupOf.Values.ToHashSet(StringComparer.Ordinal);
        var membersOf = new Dictionary<string, List<PersonMembership.MemberRow>>(StringComparer.Ordinal);
        foreach (var chunk in groups.Chunk(LoadChunk).Select(c => c.ToList()))
            foreach (var row in await _db.WpfCustomerProjections.AsNoTracking()
                         .Where(p => p.LicenseId == licenseId && p.MergedIntoId == null && p.GroupId != null && chunk.Contains(p.GroupId))
                         .Select(p => new { p.Id, p.GroupId, p.PurgedAt, p.Phone })
                         .ToListAsync(ct))
            {
                // SQL '=' sondaki boşluğu yutar: kesin eşitlik burada ordinal.
                if (row.GroupId is null || !groups.Contains(row.GroupId)) continue;
                if (!membersOf.TryGetValue(row.GroupId, out var list)) membersOf[row.GroupId] = list = [];
                list.Add(new PersonMembership.MemberRow(row.Id, row.PurgedAt is not null, row.Phone));
            }

        foreach (var (id, groupId) in groupOf)
            if (membersOf.TryGetValue(groupId, out var members) && members.Count > 0)
                result[id] = PersonRepresentativeRule.Pick(members);
        return result;
    }
}
