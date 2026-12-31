using System.Security.Claims;
using System.Text.Json.Serialization;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Mobile Panel app için Shipment (kümülatif kargo dosyası) sorgulama.
/// Read-only — kararlar WPF tarafında verilir, Panel sadece görüntüler.
///
/// Filter desteği:
/// <list type="bullet">
///   <item>status=pending|held|recipientpays|shipped</item>
///   <item>customerId=&lt;guid hex&gt; — tek müşterinin kargo geçmişi</item>
/// </list>
///
/// Pattern: <see cref="PanelPaymentsController"/>. Auth: Bearer-Customer +
/// kullanıcının lisansına ait Shipment'lar.
/// </summary>
[ApiController]
[Route("api/panel/shipments")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelShipmentsController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly CustomerIdResolver _customerIds;
    private readonly IOptionsMonitor<CustomerPersonScopeOptions> _personOptions;

    public PanelShipmentsController(LicenseDbContext db, CustomerIdResolver customerIds,
        IOptionsMonitor<CustomerPersonScopeOptions> personOptions)
    {
        _db = db;
        _customerIds = customerIds;
        _personOptions = personOptions;
    }

    /// <param name="CustomerUsername">Müşterinin asıl kaydındaki kullanıcı adı.
    /// Bu ve sonraki iki alan yalnız ad içindir (panel listesi müşteriyi Id
    /// yerine adıyla gösterir); projeksiyonu bulunmayan, Id'si GUID olmayan ya
    /// da KVKK ile silinmiş müşteride üçü de null. Sona eklendi: eski panel
    /// görmezden gelir.</param>
    /// <param name="CustomerDisplayName">Müşteri detayındaki görünen adla aynı
    /// kural: form adı (FullName) doluysa o, değilse platform takma adı; ikisi
    /// de boşsa null (panel kullanıcı adına, o da yoksa Id'ye düşer). Telefon,
    /// adres vb. kişisel alanlar verilmez.</param>
    /// <param name="CustomerPlatform">Asıl kaydın platformu (küçük harf).</param>
    /// <param name="CustomerHandle">Gösterilecek tanıtıcı (<see cref="Domain.CustomerHandle.For"/>; ortak sözleşme
    /// 2026-12-19), asıl kaydın platformu, kullanıcı adı, takma adı ve ad soyadıyla: kullanıcı adı, YouTube kanal
    /// kimliğiyle (<c>UC…</c>) kayıtlı müşteride ise takma ad (<c>@handle</c>; başına <c>@</c> eklenmez). Görünen ad form
    /// adı olabildiği için panel handle'ı ondan türetemez. Kullanıcı adı yoksa (öbür üç ad alanı gibi) null. Sona
    /// eklendi: eski panel görmezden gelir.</param>
    /// <param name="CustomerId">WPF müşteri kimliği; panelin müşteri detayına giden bağ. Sahipte ve
    /// <c>customers</c> bölümü açık elemanda dolar; bölüm kapalıysa (ya da erişim okunamadıysa) JSON'a hiç
    /// yazılmaz (Y12). Ad alanları her durumda aynı kalır.</param>
    /// <param name="PersonFiles">Birleşik müşteri (spec 2026-12-21 §6 "Panel kargo dosyası kartları"): bekleyen ya da
    /// bekletilen dosyada, kişinin (aynı <c>GroupId</c>'li hesapların, silinmişler dahil) etiketi olan açık dosyaları
    /// birden çok hesaptan geliyorsa hepsi (bu dosya dahil; spec §9.2); yoksa null ve JSON'a hiç yazılmaz. Sona eklendi: eski panel görmezden
    /// gelir. Bkz. <see cref="PersonFilesAsync"/>.</param>
    /// <param name="PersonAddressDiffers">Kırmızı adres satırı (spec 2026-12-21 §9.2, A5): yalnız
    /// <paramref name="PersonFiles"/> doluyken ve dosyası olan (etiketi &gt; 0) canlı hesapların adresleri
    /// <see cref="AddressKey"/> kuralıyla farklıyken true; değilse null ve JSON'a hiç yazılmaz. Adresin kendisi yanıta
    /// taşınmaz; silinmiş üyenin adresi karşılaştırmaya girmez. Sona eklendi: eski panel görmezden gelir.</param>
    public sealed record ShipmentDto(
        Guid Id,
        Guid LicenseId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CustomerId,
        string Status,
        decimal CumulativeAmount,
        DateTimeOffset CreatedAt,
        DateTimeOffset? HeldAt,
        DateTimeOffset? ShippedAt,
        DateTimeOffset UpdatedAt,
        string? CustomerUsername,
        string? CustomerDisplayName,
        string? CustomerPlatform,
        string? CustomerHandle,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PersonFileDto>? PersonFiles = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PersonAddressDiffers = null);

    /// <summary>Kişinin açık kargo dosyalarından biri: dosya, sahibi olan hesabın tanıtıcısı
    /// (<see cref="CustomerIdentity.HandleOrPurged"/>; silinmiş hesapta "(silinmiş hesap)", projeksiyonu olmayan ya da
    /// GUID'siz hesapta null) ve dosyaya bağlı, iptal edilmemiş, kargo ücreti olmayan sipariş sayısı.</summary>
    public sealed record PersonFileDto(Guid ShipmentId, string? Handle, int LabelCount);

    /// <summary>
    /// GET /api/panel/shipments?status=held&amp;customerId=...&amp;take=50.
    /// Default sıralama: en yeni (UpdatedAt DESC).
    /// </summary>
    [HttpGet]
    [PanelAccess(PanelSection.Orders)]
    public async Task<IActionResult> List(
        [FromQuery] string? status,
        [FromQuery] string? customerId,
        [FromQuery] int take = 50,
        CancellationToken ct = default)
    {
        var ownerCustomerId = User.GetTenantCustomerId();
        take = Math.Clamp(take, 1, 200);

        var query = _db.Shipments
            .Where(s => s.License.CustomerId == ownerCustomerId);

        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!TryParseStatus(status, out var parsed))
                return Problem(title: "invalid-status", statusCode: 400);
            query = query.Where(s => s.Status == parsed);
        }

        if (!string.IsNullOrWhiteSpace(customerId))
        {
            var cid = customerId.Trim();
            query = query.Where(s => s.CustomerId == cid);
        }

        var rows = await query
            .OrderByDescending(s => s.UpdatedAt)
            .Take(take)
            .Select(s => new ShipmentDto(
                s.Id, s.LicenseId, s.CustomerId,
                s.Status.ToString().ToLowerInvariant(),
                s.CumulativeAmount,
                s.CreatedAt, s.HeldAt, s.ShippedAt, s.UpdatedAt,
                null, null, null, null, null))
            .ToListAsync(ct);

        // Müşteri adları sayfa kesildikten SONRA, toplu (satır başına sorgu
        // yok): önce her lisansın Id'leri müşteri detayıyla aynı çözücüyle asıl
        // kayda çevrilir (birleştirme zinciri varsa en çok üç ek okuma), sonra
        // asıl kayıtlar tek sorguda okunur. Müşteri yalnız kargo dosyasının
        // KENDİ lisansında aranır — aynı Id'li başka lisansın kaydı kullanılmaz.
        var canonicalOf = new Dictionary<(Guid LicenseId, string CustomerId), Guid>();
        foreach (var license in rows.GroupBy(r => r.LicenseId))
        {
            var hexes = await _customerIds.CanonicalHexOfAsync(
                license.Key, license.Select(r => r.CustomerId!), ct);
            foreach (var (raw, hex) in hexes)
                if (Guid.TryParseExact(hex, "N", out var id))
                    canonicalOf[(license.Key, raw)] = id;
        }

        var ids = canonicalOf.Values.Distinct().ToList();
        var licenseIds = canonicalOf.Keys.Select(k => k.LicenseId).Distinct().ToList();
        var customers = ids.Count == 0
            ? new Dictionary<Guid, CustomerNameRow>()
            : await _db.WpfCustomerProjections.AsNoTracking()
                .Where(p => ids.Contains(p.Id) && licenseIds.Contains(p.LicenseId))
                .Select(p => new CustomerNameRow(
                    p.Id, p.LicenseId, p.Platform, p.Username, p.FullName, p.DisplayName, p.PurgedAt, p.GroupId,
                    p.Address, p.District, p.City))
                .ToDictionaryAsync(p => p.Id, ct);

        var personFiles = await PersonFilesAsync(rows, canonicalOf, customers, ct);

        // Müşteri bağı bu istekte veritabanından okunan erişimden (SessionOrderDto ile aynı kural); okunamadıysa gizli.
        var withCustomerId = PanelAccess.Current(HttpContext)?.Allows(PanelSection.Customers) == true;
        return Ok(rows
            .Select(r => WithCustomer(r, canonicalOf, customers))
            .Select(r => personFiles.TryGetValue(r.Id, out var person)
                ? r with { PersonFiles = person.Files, PersonAddressDiffers = person.AddressDiffers ? true : null }
                : r)
            .Select(r => withCustomerId ? r : r with { CustomerId = null })
            .ToList());
    }

    /// <summary>Kargo satırına adı yazılan asıl müşteri kaydının okunan alanları. <c>GroupId</c> ve adres alanları yalnız
    /// kişinin öbür dosyaları ve kırmızı adres satırı içindir (<see cref="PersonFilesAsync"/>); adres yanıta taşınmaz.</summary>
    private sealed record CustomerNameRow(
        Guid Id, Guid LicenseId, string Platform, string Username,
        string? FullName, string? DisplayName, DateTimeOffset? PurgedAt, string? GroupId,
        string? Address, string? District, string? City);

    /// <summary>SQL Server parametre sınırı için Id listelerinin parça boyu (<c>ReturnQueries.LoadChunk</c> deseni).</summary>
    private const int LoadChunk = 1000;

    /// <summary>Kişinin bir hesabı: kişi anahtarı, hesap anahtarı (lisans önekli asıl kayıt Id'si ya da GUID'siz ham Id;
    /// kopyalar sahibininkini taşır), dosya dökümündeki tanıtıcısı ve adres anahtarı (<see cref="AddressKey.Of"/>;
    /// silinmiş, projeksiyonu olmayan ya da GUID'siz hesapta null).</summary>
    private sealed record PersonMemberRef(string PersonKey, string Account, string? Handle, string? Address);

    /// <summary>
    /// Sayfadaki bekleyen/bekletilen dosyaların kişi dökümü (birleşik müşteri spec 2026-12-21 §6 "Panel kargo dosyası
    /// kartları", plan Görev 7): kişinin eylem üyelerinin (A3: gruplu kişide bütün üyeler, silinmişler dahil; tek üyeli
    /// kişide asıl kayıt) etiketi olan açık dosyaları birden çok HESAPTAN geliyorsa (spec §9.2: "Döküm yalnız havuzdaki
    /// etiketler birden çok hesaptan geldiğinde görünür"), kişinin sayfadaki her açık satırına hepsi. Tek hesabın iki
    /// dosyası (bekleyen + bekletilen, ya da biri kopyanın Id'siyle açılmış) dökümü açmaz.
    ///
    /// <para><b>Kişi</b> satırın asıl kaydından (kopya <paramref name="canonicalOf"/> ile çözülmüş): gruplu asıl kayıtta
    /// (lisans, ham <c>GroupId</c>; eşitlik <see cref="PersonMembership"/>'inki, ordinal), öbüründe asıl kaydın kendisi,
    /// GUID'siz anahtarda ham anahtar. Kopya anahtarlı dosya kopyanın asıl kaydına sayılır (zincir kişi kapsamındaki gibi
    /// en çok <see cref="CustomerIdResolver.MaxHops"/> adım, <see cref="CustomerIdResolver.CopiesOfAsync"/>). "N" hex
    /// anahtarlar harf duyarsız eşlenir (SQL'in varsayılan harmanı).</para>
    ///
    /// <para><b>Sorgular</b> sayfa başına sabit: gruplu kişilerin üyeleri, üyelerin kopyaları (adım başına bir, en çok
    /// <see cref="CustomerIdResolver.MaxHops"/>), açık dosyalar ile etiket sayıları (tek sorgu); satır başına sorgu yok. Id listeleri <see cref="LoadChunk"/>'lık parçalarla.</para>
    ///
    /// <para><b>Adres farkı</b> (kırmızı adres satırı, spec §9.2, A5): kişinin dökümdeki dosyalarının sahibi olan
    /// hesapların adres anahtarları (<see cref="AddressKey"/>) farklıysa true. Adresler aynı projeksiyon sorgularından
    /// okunur; sorgu sayısı artmaz.</para>
    ///
    /// <para><b>Silinmiş üye</b>nin dosyasında tanıtıcı <see cref="CustomerIdentity.PurgedText"/>; ad, kullanıcı adı ve
    /// adres yanıta taşınmaz, adresi karşılaştırmaya girmez. Kişi kapsamı kapalıyken (<see cref="CustomerPersonScopeOptions.Enabled"/>) döküm yok (bugünkü
    /// yanıt).</para>
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, (IReadOnlyList<PersonFileDto> Files, bool AddressDiffers)>> PersonFilesAsync(
        IReadOnlyList<ShipmentDto> rows,
        IReadOnlyDictionary<(Guid LicenseId, string CustomerId), Guid> canonicalOf,
        IReadOnlyDictionary<Guid, CustomerNameRow> customers,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, (IReadOnlyList<PersonFileDto> Files, bool AddressDiffers)>();
        var open = rows.Where(r => r.Status is "pending" or "held").ToList();
        if (open.Count == 0 || !_personOptions.CurrentValue.Enabled) return result;

        static string AccountKey(Guid licenseId, string customerKey) => $"{licenseId:N}|{customerKey}";
        static string? HandleOf(CustomerNameRow c) => CustomerIdentity.HandleOrPurged(
            c.PurgedAt is not null, c.Platform, c.Username, null, c.DisplayName, c.FullName);
        static string? AddressOf(CustomerNameRow c)
            => c.PurgedAt is not null ? null : AddressKey.Of(c.Address, c.District, c.City);

        // Hesap anahtarı → kişi (lisans önekli; "N" hex harf duyarsız).
        var memberOf = new Dictionary<string, PersonMemberRef>(StringComparer.OrdinalIgnoreCase);
        var personOfRow = new Dictionary<Guid, string>();
        var groupHeads = new Dictionary<string, CustomerNameRow>(StringComparer.Ordinal);
        foreach (var row in open)
        {
            var raw = row.CustomerId!;
            if (!canonicalOf.TryGetValue((row.LicenseId, raw), out var id))
            {
                // GUID'siz yerel anahtar: tek üyeli kişi, tanıtıcı yok.
                var rawKey = AccountKey(row.LicenseId, raw);
                personOfRow[row.Id] = "id:" + rawKey;
                memberOf.TryAdd(rawKey, new PersonMemberRef("id:" + rawKey, rawKey, null, null));
                continue;
            }

            var head = customers.TryGetValue(id, out var c) && c.LicenseId == row.LicenseId ? c : null;
            var personKey = head is not null && PersonMembership.IsGrouped(head.GroupId)
                ? $"grp:{row.LicenseId:N}|{head.GroupId}"
                : "id:" + AccountKey(row.LicenseId, id.ToString("N"));
            personOfRow[row.Id] = personKey;
            if (personKey.StartsWith("grp:", StringComparison.Ordinal)) groupHeads.TryAdd(personKey, head!);
            var member = new PersonMemberRef(personKey, AccountKey(row.LicenseId, id.ToString("N")),
                head is null ? null : HandleOf(head), head is null ? null : AddressOf(head));
            memberOf.TryAdd(AccountKey(row.LicenseId, id.ToString("N")), member);
            memberOf.TryAdd(AccountKey(row.LicenseId, raw), member);
        }

        // Gruplu kişilerin üyeleri (asıl kayıtlar, silinmişler dahil; kopyalar sorgu süzgecinde gizli). SQL adayı
        // daraltır, kesin eşitlik (lisans + ham GroupId) kişi anahtarında ordinal.
        var licenseIds = open.Select(r => r.LicenseId).Distinct().ToList();
        var groupIds = groupHeads.Values.Select(h => h.GroupId!).Distinct(StringComparer.Ordinal).ToList();
        foreach (var chunk in groupIds.Chunk(LoadChunk).Select(c => c.ToList()))
            foreach (var p in await _db.WpfCustomerProjections.AsNoTracking()
                         .Where(p => licenseIds.Contains(p.LicenseId) && p.MergedIntoId == null
                                     && p.GroupId != null && chunk.Contains(p.GroupId))
                         .Select(p => new CustomerNameRow(
                             p.Id, p.LicenseId, p.Platform, p.Username, p.FullName, p.DisplayName, p.PurgedAt, p.GroupId,
                             p.Address, p.District, p.City))
                         .ToListAsync(ct))
            {
                var personKey = $"grp:{p.LicenseId:N}|{p.GroupId}";
                if (!groupHeads.ContainsKey(personKey)) continue;
                var account = AccountKey(p.LicenseId, p.Id.ToString("N"));
                memberOf.TryAdd(account, new PersonMemberRef(personKey, account, HandleOf(p), AddressOf(p)));
            }

        // Üyelerin kopyaları: eski bilgisayar dosyayı kopyanın Id'siyle açmış olabilir. Zincir kişi kapsamındaki gibi
        // (CustomerIdResolver.CopiesOfAsync) en çok MaxHops adım geriye izlenir; her turun yeni kopyaları sonrakinin
        // sınırı, her kopya yönlendiği kaydın sahibine sayılır.
        var frontier = memberOf.Keys
            .Select(k => Guid.TryParseExact(k[(k.IndexOf('|') + 1)..], "N", out var g) ? g : (Guid?)null)
            .Where(g => g is not null).Select(g => g!.Value).Distinct().ToList();
        for (var hop = 0; hop < CustomerIdResolver.MaxHops && frontier.Count > 0; hop++)
        {
            var next = new List<Guid>();
            foreach (var chunk in frontier.Chunk(LoadChunk).Select(c => c.ToList()))
                foreach (var copy in await _db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
                             .Where(p => licenseIds.Contains(p.LicenseId) && p.MergedIntoId != null
                                         && chunk.Contains(p.MergedIntoId.Value))
                             .Select(p => new { p.Id, p.LicenseId, Target = p.MergedIntoId!.Value })
                             .ToListAsync(ct))
                    if (memberOf.TryGetValue(AccountKey(copy.LicenseId, copy.Target.ToString("N")), out var owner)
                        && memberOf.TryAdd(AccountKey(copy.LicenseId, copy.Id.ToString("N")), owner))
                        next.Add(copy.Id);
            frontier = next.Distinct().ToList();
        }

        // Kişilerin açık dosyaları ve etiket sayıları (dosyaya bağlı, iptal edilmemiş, kargo ücreti olmayan sipariş).
        var keys = memberOf.Keys.Select(k => k[(k.IndexOf('|') + 1)..]).Distinct().ToList();
        var files = new Dictionary<Guid,
            (string PersonKey, string Account, PersonFileDto File, DateTimeOffset CreatedAt, string? Address)>();
        foreach (var chunk in keys.Chunk(LoadChunk).Select(c => c.ToList()))
            foreach (var s in await _db.Shipments.AsNoTracking()
                         .Where(s => licenseIds.Contains(s.LicenseId)
                                     && (s.Status == ShipmentStatus.Pending || s.Status == ShipmentStatus.Held)
                                     && chunk.Contains(s.CustomerId))
                         .Select(s => new
                         {
                             s.Id, s.LicenseId, s.CustomerId, s.CreatedAt,
                             LabelCount = _db.Orders.Count(o => o.LicenseId == s.LicenseId && o.ShipmentId == s.Id
                                                                && o.CancelledAt == null && !o.IsShippingFee),
                         })
                         .ToListAsync(ct))
            {
                if (s.LabelCount == 0
                    || !memberOf.TryGetValue(AccountKey(s.LicenseId, s.CustomerId), out var owner)) continue;
                files[s.Id] = (owner.PersonKey, owner.Account, new PersonFileDto(s.Id, owner.Handle, s.LabelCount),
                    s.CreatedAt, owner.Address);
            }

        // Döküm yalnız etiketli dosyalar birden çok hesaptan geliyorsa (spec §9.2); dosya sayısı yetmez.
        var byPerson = files.Values
            .GroupBy(f => f.PersonKey, StringComparer.Ordinal)
            .Where(g => g.Select(f => f.Account).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .ToDictionary(
                g => g.Key,
                g => ((IReadOnlyList<PersonFileDto>)g
                    .OrderByDescending(f => f.File.LabelCount).ThenBy(f => f.CreatedAt).ThenBy(f => f.File.ShipmentId)
                    .Select(f => f.File).ToList(),
                    AddressKey.Differ(g.Select(f => f.Address))),
                StringComparer.Ordinal);
        foreach (var (rowId, personKey) in personOfRow)
            if (byPerson.TryGetValue(personKey, out var list)) result[rowId] = list;
        return result;
    }

    /// <summary>
    /// Satıra müşterinin adını ekler. Id asıl kayda çözülmüştür (birleştirmeden
    /// sonra eski bir bilgisayar dosyayı kopyanın Id'siyle göndermiş olabilir;
    /// kopyanın kişisel alanları boştur). Görünen ad müşteri detayıyla aynı
    /// kuraldan gelir (<see cref="PanelCustomersController.ResolveDisplayName"/>);
    /// tanıtıcı (<c>customerHandle</c>) asıl kaydın ham alanlarından, satırlar
    /// okunduktan sonra bellekte (<see cref="Domain.CustomerHandle.For"/>).
    /// Asıl kayıt yoksa, başka lisansınsa ya da KVKK ile silinmişse satır adsız
    /// kalır. Satırın <c>CustomerId</c>'si değişmez.
    /// </summary>
    private static ShipmentDto WithCustomer(
        ShipmentDto row,
        IReadOnlyDictionary<(Guid LicenseId, string CustomerId), Guid> canonicalOf,
        IReadOnlyDictionary<Guid, CustomerNameRow> customers)
    {
        if (!canonicalOf.TryGetValue((row.LicenseId, row.CustomerId!), out var id)
            || !customers.TryGetValue(id, out var customer)
            || customer.LicenseId != row.LicenseId
            || customer.PurgedAt is not null)
            return row;
        return row with
        {
            CustomerUsername = NullIfBlank(customer.Username),
            CustomerDisplayName = NullIfBlank(
                PanelCustomersController.ResolveDisplayName(customer.FullName, customer.DisplayName)),
            CustomerPlatform = NullIfBlank(customer.Platform),
            CustomerHandle = string.IsNullOrWhiteSpace(customer.Username)
                ? null
                : Domain.CustomerHandle.For(customer.Platform, customer.Username, customer.DisplayName, customer.FullName),
        };
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool TryParseStatus(string raw, out ShipmentStatus result)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "pending": result = ShipmentStatus.Pending; return true;
            case "held": result = ShipmentStatus.Held; return true;
            case "recipientpays": result = ShipmentStatus.RecipientPays; return true;
            case "shipped": result = ShipmentStatus.Shipped; return true;
            default: result = ShipmentStatus.Pending; return false;
        }
    }

}
