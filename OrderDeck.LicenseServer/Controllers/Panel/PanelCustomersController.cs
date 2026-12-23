using System.Security.Claims;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Mobile Panel "müşteri detayı" endpoint'i. Bir müşterinin tüm geçmişi:
/// toplam sipariş + toplam ciro + aktif kargo dosyaları + son N sipariş.
///
/// Customer kimliği: WPF lokal Customer entity'sinin GUID hex string'i.
/// Order ve Shipment tablolarında bu string CustomerId alanında tutuluyor.
/// LicenseServer'ın kendi Customer (Customers tablosu) entity'siyle
/// karıştırmamak gerek — bu endpoint license-customer auth altında çalışır,
/// ama "müşteri" terimini WPF'in alıcı müşterisi olarak kullanır.
///
/// <para><b>Bölüm sınırı (Y13):</b> liste ve kart <c>customers</c> ister. Kartın son siparişleri, aktif kargoları ve
/// kargo sayacı <c>orders</c> da açıksa hesaplanır; kapalıysa sorgu çalışmaz, diziler boş, sayaç null döner.
/// Müşterinin kendi özeti (sipariş sayısı, ciro, tarihler, bakiye bağı) bölümden bağımsız kalır. Kapsam X ile aynı:
/// hesabın bütün lisansları, kopya Id'si kendi lisansında asıl kayda çözülür.</para>
///
/// <para><b>Tanıtıcı (<c>handle</c>; ortak sözleşme 2026-12-19).</b> Liste ve kart, <c>username</c>'in yanında gösterilecek
/// tanıtıcıyı da verir (<see cref="CustomerHandle.For"/>): kullanıcı adı, YouTube kanal kimliğiyle (<c>UC…</c>) kayıtlı müşteride
/// ise görünen ad (<c>@handle</c>; başına <c>@</c> eklenmez). <c>username</c> saklanan kimlik olarak aynen kalır; <c>displayName</c>
/// de değişmez (kartta ad soyad olabilir, o yüzden panel handle'ı ondan türetemez). Kural satırlar okunduktan sonra bellekte
/// uygulanır; sıralama ve imleç ona bakmaz. Girdisi asıl kaydın görünen adı ve Ad Soyad'ıdır (banka ekranlarıyla aynı kaynak:
/// müşteri her ekranda aynı tanıtıcıyla görünür); asıl kaydı ya da onun görünen adı yoksa kimliğin okunduğu sipariş satırının
/// görünen adı (<see cref="CustomerIdentity.HandleOf"/>).</para>
///
/// <para><b>Kişi kapsamı (spec 2026-12-21 §6, plan Görev 5).</b> <c>GroupId</c> ile bağlı satırlar tek kişidir. Liste kişi
/// başına tek satır döner: Id temsil satırı (<see cref="PersonRepresentativeRule"/>), toplamlar kişinin, süzgeçler kişi
/// toplamına uygulanır, <c>memberCount</c> üye sayısı. Kart herhangi bir üyenin ya da kopyanın Id'siyle aynı kişiyi açar
/// (<see cref="PersonScopeReader"/>): siparişler, istatistik ve aktif kargolar kişinin bütün sipariş anahtarlarından
/// (kopyalar dahil), <c>customerId</c> ve bakiye anahtarı (<c>wpfCustomerProjectionId</c>) temsil satırı (A2b),
/// <c>identities</c> kişinin hesapları (silinmiş üyede tanıtıcı yok). Gruplu kişi temsil satırının kimliğiyle görünür;
/// tek hesaplı kişi bugünkü gibi. Anahtar kapalıyken (<see cref="CustomerPersonScopeOptions.Enabled"/>) bugünkü satır +
/// kopya kümesi.</para>
///
/// <para><b>Yazım düzeltme alanı (<c>usernameFix</c>; spec 2026-12-22 §9 #9, §15; plan Görev 13).</b> Kart, düzeltmenin
/// girişini ve kişinin "eski yazım" satırlarını taşır (<see cref="UsernameFixCardDto"/>); kural
/// <see cref="UsernameFixCard"/>'tadır. Yazım düzeltmesinin kapatma anahtarından bağımsızdır.</para>
///
/// <para><b>Kimlik kuralı (spec 2026-12-22 §7; plan Görev 14).</b> Kimliği siparişten okunan kişide (tek hesaplı, siparişli)
/// en yeni sipariş kişinin asıl kaydına hedeflenen bir takma adın yazımını taşıyorsa (düzeltmenin R'ye taşıdığı T siparişi)
/// kimlik asıl kaydınkidir (<see cref="UsernameIdentityRule"/>; liste sayfası başına tek takma ad sorgusu). Gruplu ve
/// siparişsiz kişi zaten temsil satırının projeksiyonundan okunur. Anahtardan bağımsızdır.</para>
/// </summary>
[ApiController]
[Route("api/panel/customers")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelCustomersController : ControllerBase
{
    /// <summary>SQL Server parametre sınırı için Id listelerinin parça boyu (<c>ReturnQueries.LoadChunk</c> deseni).</summary>
    private const int LoadChunk = 1000;

    private readonly LicenseDbContext _db;
    private readonly CustomerIdResolver _customerIds;
    private readonly PersonScopeReader _persons;
    private readonly IOptionsMonitor<CustomerPersonScopeOptions> _personOptions;
    private readonly UsernameAliasReader _aliases;
    private readonly IOptionsMonitor<CustomerUsernameFixOptions> _fixOptions;
    private readonly UsernameIdentityRule _identityRule;

    public PanelCustomersController(LicenseDbContext db, CustomerIdResolver customerIds, PersonScopeReader persons,
        IOptionsMonitor<CustomerPersonScopeOptions> personOptions, UsernameAliasReader aliases,
        IOptionsMonitor<CustomerUsernameFixOptions> fixOptions, UsernameIdentityRule identityRule)
    {
        _db = db;
        _customerIds = customerIds;
        _persons = persons;
        _personOptions = personOptions;
        _aliases = aliases;
        _fixOptions = fixOptions;
        _identityRule = identityRule;
    }

    public sealed record CustomerSummaryDto(
        string CustomerId,
        string? DisplayName,
        string Username,
        string Platform,
        int OrderCount,
        decimal TotalRevenue,
        // Y13: yalnız orders da açıksa sayılır; kapalıysa null (sahte sıfır değil).
        int? ActiveShipmentCount,
        DateTimeOffset FirstOrderAt,
        DateTimeOffset LastOrderAt,
        List<CustomerRecentOrderDto> RecentOrders,
        List<CustomerShipmentDto> ActiveShipments,
        // WpfCustomerProjection.Id — çözülmüş asıl kaydın Id'si (Guid olmayan
        // eski müşteri Id'sinde Platform+Username eşleşmesi). Müşteri panel
        // balance endpoint'ine bunu geçer. Projeksiyon yoksa null — bakiye
        // özelliği bu müşteri için kullanılamaz.
        Guid? WpfCustomerProjectionId,
        // Gösterilecek tanıtıcı (sınıf özeti, "Tanıtıcı"). Sona eklendi: eski panel görmezden gelir.
        string? Handle,
        // Kişinin hesapları, temsil kuralı sırasında (sınıf özeti, "Kişi kapsamı"). Sona eklendi, isteğe bağlı: eski
        // panel görmezden gelir. Kişinin sunucuda projeksiyonu yoksa (GUID'siz ya da tanınmayan anahtar) null.
        IReadOnlyList<CustomerIdentityDto>? Identities = null,
        // Yazım düzeltmenin girişi ve kişinin "eski yazım" satırları (sınıf özeti, "Yazım düzeltme alanı"). Sona eklendi,
        // isteğe bağlı: eski panel görmezden gelir. Yalnız düzeltme anahtarı kapalı ve etkin takma ad yokken null.
        UsernameFixCardDto? UsernameFix = null);

    /// <summary>Kişinin bir hesabı: "N" hex Id, platform, tanıtıcı (<see cref="CustomerIdentity.HandleOf"/>; KVKK ile
    /// silinmiş üyede null, panel "(silinmiş hesap)" yazar) ve silinmiş mi.</summary>
    public sealed record CustomerIdentityDto(string CustomerId, string Platform, string? Handle, bool Purged);

    public sealed record CustomerRecentOrderDto(
        Guid Id,
        Guid? SessionId,
        string? SessionTitle,
        string MessageText,
        string? Code,
        decimal Price,
        DateTimeOffset AddedAt,
        DateTimeOffset? PrintedAt,
        DateTimeOffset? CancelledAt,
        bool IsShippingFee);

    public sealed record CustomerShipmentDto(
        Guid Id,
        string Status,
        decimal CumulativeAmount,
        DateTimeOffset CreatedAt,
        DateTimeOffset? HeldAt);

    public sealed record CustomerListItem(
        string Id,
        string? DisplayName,
        string Username,
        string Platform,
        decimal TotalSpent,
        int OrderCount,
        DateTimeOffset LastOrderAt,
        bool IsActive,
        // Gösterilecek tanıtıcı (sınıf özeti, "Tanıtıcı"). Sona eklendi: eski panel görmezden gelir.
        string? Handle,
        // Kişinin üye sayısı (silinmişler dahil; sınıf özeti, "Kişi kapsamı"). Sona eklendi, isteğe bağlı.
        int? MemberCount = null);

    public sealed record CustomerListResponse(
        List<CustomerListItem> Customers,
        string? NextCursor);

    // Internal client-side aggregate row built from the in-memory GroupBy.
    // (The EF projection uses an anonymous type; we re-shape into this record
    // after the materialize step so the sort/cursor helpers have a stable type.)
    // Kişi satırı: CustomerId temsil satırı; OrderKeys kişinin bu listede toplanan sipariş anahtarları (ham);
    // IdentityKnown ise kimlik temsil satırının projeksiyonundan geldi, Pass 2 siparişten okumaz.
    private sealed record CustomerAggRow(
        string CustomerId,
        decimal TotalSpent,
        int OrderCount,
        DateTimeOffset LastOrderAt,
        string? DisplayName,
        string Username,
        string Platform,
        int MemberCount,
        IReadOnlyList<string> OrderKeys,
        bool IdentityKnown);

    /// <summary>Kişinin listedeki toplamları (bellekte toplanır).</summary>
    private sealed class PersonTotals
    {
        public int OrderCount;
        public decimal TotalSpent;
        public DateTimeOffset LastOrderAt = DateTimeOffset.MinValue;
        public List<string> OrderKeys { get; } = [];
    }

    /// <summary>Listenin süzgeçsiz projeksiyon okuması: grup haritası, temsil satırının kimliği ve tanıtıcı girdisi.</summary>
    private sealed record ListProjection(
        Guid Id, Guid LicenseId, string? GroupId, DateTimeOffset? PurgedAt, string? Phone,
        string? FullName, string? DisplayName, string Username, string Platform);

    /// <summary>Kartın kişi üyesi (projeksiyondan): kimlik, tanıtıcı girdisi, silinmişlik ve uygulamadan açılmış mı (yazım
    /// düzeltmenin adayı olmaz).</summary>
    private sealed record MemberNames(
        Guid Id, string Platform, string Username, string? DisplayName, string? FullName, bool Purged,
        DateTimeOffset UpdatedAt, bool CreatedByShopper);

    [HttpGet]
    [PanelAccess(PanelSection.Customers)]
    public async Task<IActionResult> List(
        [FromQuery] string? cursor,
        [FromQuery] string? sort,
        [FromQuery] int? activeWithinDays,
        [FromQuery] string? platforms,
        [FromQuery] decimal? minSpent,
        [FromQuery] decimal? maxSpent,
        [FromQuery] int? minOrders,
        [FromQuery] int? maxOrders,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        if (limit < 1 || limit > 100) limit = 50;

        var sortMode = sort?.ToLowerInvariant() switch
        {
            null or "" or "lastorder" => "lastOrder",
            "totalspent" => "totalSpent",
            "ordercount" => "orderCount",
            "name" => "name",
            _ => null
        };
        if (sortMode is null)
            return Problem(title: "invalid-sort", statusCode: 400);

        var authCustomerId = User.GetTenantCustomerId();
        var licenseIds = await _db.Licenses
            .Where(l => l.CustomerId == authCustomerId)
            .Select(l => l.Id)
            .ToListAsync(ct);

        if (licenseIds.Count == 0)
            return Ok(new CustomerListResponse(new List<CustomerListItem>(), null));

        var platformList = platforms?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant())
            .ToList();

        // ─── Pass 1: server-side aggregate over real sales ────────────────
        // Real-sale: printed + not cancelled + not shipping fee + not tentative.
        // Aggregate'i tek round-trip'te DB'de GroupBy ile çıkar. Ghost customer'lar
        // (sadece iptal/kargo/tentative satırı olanlar) zaten Where filtresinin
        // dışında kaldığı için elenir — eski "OrderCount > 0" guard'a gerek yok.
        var realSalesQuery = _db.Orders.Where(o =>
            licenseIds.Contains(o.LicenseId)
            && o.PrintedAt != null
            && o.CancelledAt == null
            && !o.IsShippingFee
            && !o.IsTentativeBackup);

        if (platformList is { Count: > 0 })
            realSalesQuery = realSalesQuery.Where(o => platformList.Contains(o.Platform.ToLower()));

        // Kişi anahtarı (LicenseId, GroupId): kiracının birden çok lisansı olabilir, toplam lisans + müşteri başına çıkar.
        var aggregates = await realSalesQuery
            .GroupBy(o => new { o.LicenseId, o.CustomerId })
            .Select(g => new
            {
                g.Key.LicenseId,
                g.Key.CustomerId,
                OrderCount = g.Count(),
                TotalSpent = g.Sum(o => o.Price),
                LastOrderAt = g.Max(o => o.AddedAt)
            })
            .ToListAsync(ct);

        // ─── Kişi eşlemesi (spec 2026-12-21 §6, §8) ───────────────────────
        // Grup haritası SÜZGEÇSİZ okunur: platform süzgeci açıkken de kişinin bütün üyeleri bilinmeli, yoksa süzgecin
        // elediği temsil satırı yüzünden kişi iki satıra bölünürdü. Aynı okuma temsil satırının kimliğini, tanıtıcı
        // girdisini ve siparişsiz kayıtlı müşterileri verir. Kopyalar (MergedIntoId dolu) varsayılan süzgeçte gizli; kopya
        // anahtarlı sipariş asıl kaydın kişisine düşsün diye eşlemeleri ayrıca okunur.
        var projections = await _db.WpfCustomerProjections
            .Where(p => licenseIds.Contains(p.LicenseId))
            .Select(p => new ListProjection(p.Id, p.LicenseId, p.GroupId, p.PurgedAt, p.Phone,
                p.FullName, p.DisplayName, p.Username, p.Platform))
            .ToListAsync(ct);
        var copies = await _db.WpfCustomerProjections.IgnoreQueryFilters()
            .Where(p => licenseIds.Contains(p.LicenseId) && p.MergedIntoId != null)
            .Select(p => new { p.Id, Target = p.MergedIntoId!.Value })
            .ToListAsync(ct);
        var personIndex = PersonIndex.Build(
            projections.Select(p => new PersonIndexRow(p.Id, p.LicenseId, p.GroupId, p.PurgedAt, p.Phone)),
            copies.ToDictionary(c => c.Id, c => c.Target),
            _personOptions.CurrentValue.Enabled);
        var projectionById = projections.ToDictionary(p => p.Id);

        // Toplamlar kişide toplanır, süzgeçlerden ÖNCE: activeWithinDays, tutar ve sipariş süzgeçleri kişi toplamına uygulanır.
        var persons = new Dictionary<string, PersonTotals>(StringComparer.Ordinal);
        foreach (var a in aggregates)
        {
            var key = personIndex.KeyOf(a.LicenseId, a.CustomerId);
            if (!persons.TryGetValue(key, out var totals)) persons[key] = totals = new PersonTotals();
            totals.OrderCount += a.OrderCount;
            totals.TotalSpent += a.TotalSpent;
            if (a.LastOrderAt > totals.LastOrderAt) totals.LastOrderAt = a.LastOrderAt;
            totals.OrderKeys.Add(a.CustomerId);
        }

        // ─── Siparişsiz kayıtlı shopper'ları ekle ─────────────────────────
        // Shopper app'ten kayıt olunca server otomatik WpfCustomerProjection
        // oluşturuyor (ShopperAuthController register step 8a). Henüz sipariş
        // vermemiş bu müşteriler Orders'ta olmadığı için yukarıdaki agregada
        // çıkmaz → yayıncı yeni müşterisini göremez. Onları zero-order satır
        // olarak merge ediyoruz. LastOrderAt = MinValue sentinel'i: lastOrder
        // sort'ta en alta düşer, activeWithinDays/minSpent/minOrders filtreleri
        // doğal olarak eler. Kişi düzeyinde: üyelerinden biri platform süzgecine
        // uyan ve hiç siparişi sayılmamış kişi bir kez eklenir.
        foreach (var p in projections)
        {
            if (platformList is { Count: > 0 } && !platformList.Contains(p.Platform.ToLowerInvariant())) continue;
            var key = personIndex.KeyOf(p.LicenseId, p.Id.ToString("N"));
            if (!persons.ContainsKey(key)) persons[key] = new PersonTotals();
        }

        // Identity (DisplayName / Username / Platform): siparişsiz ve gruplu kişide temsil satırının projeksiyonundan;
        // tek hesaplı siparişli kişide bugünkü gibi Pass 2'de en yeni siparişten.
        // Numeric sortlar için: filter + sort + cursor + limit → shortlist → identity.
        // Name sort için: identity'i tüm filtered aggregate'lar için yükle (sıralama
        // adından önce isim gerekli) → sort + cursor + limit.
        var aggregateRows = persons
            .Select(kv => ToPersonRow(kv.Key, kv.Value, personIndex, projectionById))
            .ToList();

        // Filters mirror the same predicates that would run server-side.
        IEnumerable<CustomerAggRow> filtered = aggregateRows;
        if (activeWithinDays.HasValue)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-activeWithinDays.Value);
            filtered = filtered.Where(c => c.LastOrderAt > cutoff);
        }
        if (minSpent.HasValue)
            filtered = filtered.Where(c => c.TotalSpent >= minSpent.Value);
        if (maxSpent.HasValue)
            filtered = filtered.Where(c => c.TotalSpent <= maxSpent.Value);
        if (minOrders.HasValue)
            filtered = filtered.Where(c => c.OrderCount >= minOrders.Value);
        if (maxOrders.HasValue)
            filtered = filtered.Where(c => c.OrderCount <= maxOrders.Value);

        var filteredList = filtered.ToList();

        var (cursorSortRaw, cursorCustomerId) = ParseCursor(cursor);

        List<CustomerAggRow> rows;
        if (sortMode == "name")
        {
            // ─── Pass 2 (name sort): identity for all filtered customers ──
            var withIdentity = await WithOrderIdentitiesAsync(licenseIds, filteredList, ct);
            rows = ApplySortAndCursorClient(withIdentity, sortMode, cursorSortRaw, cursorCustomerId, limit);
        }
        else
        {
            // ─── Numeric sort: shortlist first, identity for shortlist only ──
            var shortlisted = ApplySortAndCursorClient(filteredList, sortMode, cursorSortRaw, cursorCustomerId, limit);
            rows = await WithOrderIdentitiesAsync(licenseIds, shortlisted, ct);
        }

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            var last = rows[limit - 1];
            var lastSortValue = sortMode switch
            {
                "lastOrder" => last.LastOrderAt.ToString("O"),
                "totalSpent" => last.TotalSpent.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "orderCount" => last.OrderCount.ToString(),
                "name" => last.DisplayName ?? last.Username ?? "",
                _ => throw new InvalidOperationException()
            };
            nextCursor = $"{lastSortValue}|{last.CustomerId}";
            rows = rows.Take(limit).ToList();
        }

        // Tanıtıcı (sınıf özeti): asıl kayıtlar yukarıda zaten okundu, ek sorgu yok. Sıra ve imleç kesildikten sonra, bellekte.
        var canonical = projections.ToDictionary(p => p.Id.ToString("N"), p => (p.DisplayName, p.FullName), StringComparer.Ordinal);

        var activeCutoff = DateTimeOffset.UtcNow.AddDays(-30);
        var items = rows.Select(r =>
        {
            canonical.TryGetValue(r.CustomerId, out var known);
            return new CustomerListItem(
                r.CustomerId,
                r.DisplayName,
                r.Username,
                r.Platform,
                r.TotalSpent,
                r.OrderCount,
                r.LastOrderAt,
                r.LastOrderAt > activeCutoff,
                CustomerIdentity.HandleOf(r.Platform, r.Username, r.DisplayName, known.DisplayName, known.FullName),
                r.MemberCount);
        }).ToList();

        return Ok(new CustomerListResponse(items, nextCursor));
    }

    /// <summary>
    /// Kişinin liste satırı: Id temsil satırı. Siparişsiz kişi ve gruplu kişi temsil satırının kimliğiyle görünür (ad
    /// <see cref="PersonName"/>); tek hesaplı siparişli kişinin kimliği bugünkü gibi Pass 2'de siparişten okunur.
    /// </summary>
    private static CustomerAggRow ToPersonRow(string personKey, PersonTotals totals, PersonIndex index,
        IReadOnlyDictionary<Guid, ListProjection> projectionById)
    {
        var representative = index.RepresentativeOf(personKey);
        var memberCount = index.MemberCountOf(personKey);
        if ((totals.OrderCount == 0 || memberCount > 1)
            && Guid.TryParseExact(representative, "N", out var repId)
            && projectionById.TryGetValue(repId, out var rep))
        {
            var members = index.MembersOf(personKey)
                .Select(id => projectionById.TryGetValue(id, out var m) ? m : null)
                .OfType<ListProjection>()
                .Select(m => (m.PurgedAt is not null, m.FullName, m.DisplayName));
            return new CustomerAggRow(representative, totals.TotalSpent, totals.OrderCount, totals.LastOrderAt,
                PersonName(members), rep.Username, rep.Platform, memberCount, totals.OrderKeys, IdentityKnown: true);
        }

        return new CustomerAggRow(representative, totals.TotalSpent, totals.OrderCount, totals.LastOrderAt,
            DisplayName: null, Username: string.Empty, Platform: string.Empty, memberCount, totals.OrderKeys,
            IdentityKnown: false);
    }

    /// <summary>
    /// Kişinin gösterilecek adı (spec 2026-12-21 §6): üyeler temsil kuralı sırasında verilir; temsil satırının adı
    /// (<see cref="ResolveDisplayName"/>), boşsa sıradaki ilk canlı üyeninki. KVKK ile silinmiş üyeden ad alınmaz. Yazım
    /// düzeltme önizlemesi kartın düzeltmeden sonraki adını da bununla hesaplar (<c>UsernameFixPreviewService</c>).
    /// </summary>
    internal static string? PersonName(IEnumerable<(bool Purged, string? FullName, string? DisplayName)> ordered)
    {
        foreach (var (purged, fullName, displayName) in ordered)
            if (!purged && ResolveDisplayName(fullName, displayName) is { } name && !string.IsNullOrWhiteSpace(name))
                return name;
        return null;
    }

    /// <summary>Pass 2: kimliği siparişten okunacak satırların (tek hesaplı siparişli kişi) DisplayName / Username /
    /// Platform'u, kişinin sipariş anahtarlarındaki en güncel siparişten; kimlik kuralıyla (sınıf özeti, "Kimlik kuralı";
    /// anahtar satırın temsil satırı, yani kişinin asıl kaydı).</summary>
    private async Task<List<CustomerAggRow>> WithOrderIdentitiesAsync(
        List<Guid> licenseIds, List<CustomerAggRow> rows, CancellationToken ct)
    {
        var keys = rows.Where(r => !r.IdentityKnown)
            .SelectMany(r => r.OrderKeys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var identities = await LoadLatestIdentitiesAsync(licenseIds, keys, ct);
        var rule = await _identityRule.LoadAsync(
            licenseIds, rows.Where(r => !r.IdentityKnown).Select(r => r.CustomerId).ToList(), ct);
        return rows.Select(r =>
        {
            if (r.IdentityKnown) return r;
            (string? DisplayName, string Username, string Platform, DateTimeOffset UpdatedAt)? latest = null;
            foreach (var key in r.OrderKeys)
                if (identities.TryGetValue(key, out var id) && (latest is null || id.UpdatedAt > latest.Value.UpdatedAt))
                    latest = id;
            if (latest is not { } l) return r;
            var (platform, username, displayName) = rule.Resolve(r.CustomerId, l.Platform, l.Username, l.DisplayName);
            return r with { DisplayName = displayName, Username = username, Platform = platform };
        }).ToList();
    }

    /// <summary>
    /// Pass 2: Verilen müşteri ID listesi için identity bilgisi
    /// (DisplayName / Username / Platform) yükler. Her müşteri için en güncel
    /// UpdatedAt'li sipariş satırını "kimlik kaynağı" olarak seçer. Liste
    /// <see cref="LoadChunk"/>'lık parçalarla okunur; in-memory grouplama ile
    /// her müşteri için tek kayıt çıkar (anahtar harf duyarsız, SQL harmanı gibi).
    /// </summary>
    private async Task<Dictionary<string, (string? DisplayName, string Username, string Platform, DateTimeOffset UpdatedAt)>>
        LoadLatestIdentitiesAsync(List<Guid> licenseIds, List<string> customerIds, CancellationToken ct)
    {
        var result = new Dictionary<string, (string?, string, string, DateTimeOffset)>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in customerIds.Chunk(LoadChunk).Select(c => c.ToList()))
        {
            var rows = await _db.Orders
                .Where(o => licenseIds.Contains(o.LicenseId) && chunk.Contains(o.CustomerId))
                .Select(o => new { o.CustomerId, o.UpdatedAt, o.DisplayName, o.Username, o.Platform })
                .ToListAsync(ct);
            foreach (var row in rows)
                if (!result.TryGetValue(row.CustomerId, out var known) || row.UpdatedAt > known.Item4)
                    result[row.CustomerId] = (row.DisplayName, row.Username, row.Platform, row.UpdatedAt);
        }
        return result;
    }

    /// <summary>
    /// Görüntülenecek ad: FullName boş/boşluksa DisplayName'e (platform takma
    /// adı) düşer. Masaüstünün eski "R3-02" yedeği (form adı yoksa FullName'e
    /// takma adı yazma) PR-3 ile kalkıyor — yeni istemciden gelen, form adı
    /// girilmemiş müşteride FullName gerçekten boş olacak ve DisplayName ayrı
    /// alanda gelecek. Bu düşüş olmasa panel o müşteriyi @kullanıcı adıyla
    /// gösterirdi. Eski satırlarda FullName zaten takma adı taşıdığı için
    /// davranış değişmez.
    ///
    /// <para>Panelin kargo listesi de (<see cref="PanelShipmentsController"/>)
    /// aynı adı göstermek için bu kuralı kullanır.</para>
    /// </summary>
    internal static string? ResolveDisplayName(string? fullName, string? displayName)
        => string.IsNullOrWhiteSpace(fullName) ? displayName : fullName;

    private static (string? sortValue, string? customerId) ParseCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return (null, null);
        var parts = cursor.Split('|', 2);
        if (parts.Length != 2) return (null, null);
        return (parts[0], parts[1]);
    }

    private static List<CustomerAggRow> ApplySortAndCursorClient(
        List<CustomerAggRow> rows, string sortMode, string? cursorSortRaw,
        string? cursorCustomerId, int limit)
    {
        IEnumerable<CustomerAggRow> seq = rows;
        switch (sortMode)
        {
            case "lastOrder":
                if (cursorSortRaw != null && cursorCustomerId != null
                    && DateTimeOffset.TryParse(cursorSortRaw, out var lvCv))
                {
                    seq = seq.Where(c =>
                        c.LastOrderAt < lvCv ||
                        (c.LastOrderAt == lvCv && string.Compare(c.CustomerId, cursorCustomerId, StringComparison.Ordinal) < 0));
                }
                return seq
                    .OrderByDescending(c => c.LastOrderAt)
                    .ThenByDescending(c => c.CustomerId, StringComparer.Ordinal)
                    .Take(limit + 1)
                    .ToList();
            case "totalSpent":
                if (cursorSortRaw != null && cursorCustomerId != null
                    && decimal.TryParse(cursorSortRaw, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var tsCv))
                {
                    seq = seq.Where(c =>
                        c.TotalSpent < tsCv ||
                        (c.TotalSpent == tsCv && string.Compare(c.CustomerId, cursorCustomerId, StringComparison.Ordinal) < 0));
                }
                return seq
                    .OrderByDescending(c => c.TotalSpent)
                    .ThenByDescending(c => c.CustomerId, StringComparer.Ordinal)
                    .Take(limit + 1)
                    .ToList();
            case "orderCount":
                if (cursorSortRaw != null && cursorCustomerId != null
                    && int.TryParse(cursorSortRaw, out var ocCv))
                {
                    seq = seq.Where(c =>
                        c.OrderCount < ocCv ||
                        (c.OrderCount == ocCv && string.Compare(c.CustomerId, cursorCustomerId, StringComparison.Ordinal) < 0));
                }
                return seq
                    .OrderByDescending(c => c.OrderCount)
                    .ThenByDescending(c => c.CustomerId, StringComparer.Ordinal)
                    .Take(limit + 1)
                    .ToList();
            case "name":
                if (cursorSortRaw != null && cursorCustomerId != null)
                {
                    var cv = cursorSortRaw;
                    seq = seq.Where(c =>
                        string.Compare(c.DisplayName ?? c.Username ?? "", cv, StringComparison.Ordinal) > 0 ||
                        (string.Compare(c.DisplayName ?? c.Username ?? "", cv, StringComparison.Ordinal) == 0
                            && string.Compare(c.CustomerId, cursorCustomerId, StringComparison.Ordinal) > 0));
                }
                return seq
                    .OrderBy(c => c.DisplayName ?? c.Username ?? "", StringComparer.Ordinal)
                    .ThenBy(c => c.CustomerId, StringComparer.Ordinal)
                    .Take(limit + 1)
                    .ToList();
            default:
                throw new InvalidOperationException($"Unsupported sortMode: {sortMode}");
        }
    }

    [HttpGet("{customerId}")]
    [PanelAccess(PanelSection.Customers)]
    public async Task<IActionResult> Get(string customerId, CancellationToken ct)
    {
        var authCustomerId = User.GetTenantCustomerId();

        // Bu istekte veritabanından okunan erişim; okunamadıysa sipariş ve kargo kapalı.
        var showOrders = PanelAccess.Current(HttpContext)?.Allows(PanelSection.Orders) == true;

        // Tenant filter: customer's licenses (1+).
        var licenseIds = await _db.Licenses
            .Where(l => l.CustomerId == authCustomerId)
            .Select(l => l.Id)
            .ToListAsync(ct);

        if (licenseIds.Count == 0) return NotFound();

        // Kişi kapsamı (sınıf özeti, "Kişi kapsamı"): herhangi bir üyenin ya da kopyanın Id'si aynı kartı açar. Eski yer
        // imi/sekme kopya Id'si taşıyabilir (A5b): Id ÖNCE kiracının lisansında asıl kayda çözülür, sipariş/kargo ve sıfır
        // siparişli yol kişinin anahtarlarıyla çalışır. Projeksiyonu olmayan GUID ve GUID'siz eski anahtar tek üyeli
        // kapsamdır (okuyucu projeksiyon bulamaz); lisans o zaman yalnız okuyucunun girdisidir.
        (Guid LicenseId, Guid CanonicalId)? located = Guid.TryParseExact(customerId, "N", out var requestedId)
            ? await _customerIds.LocateForTenantAsync(authCustomerId, requestedId, ct)
            : null;
        var person = await _persons.ReadAsync(
            located?.LicenseId ?? licenseIds[0], located?.CanonicalId.ToString("N") ?? customerId, ct);
        var orderKeys = person.OrderKeys.ToList();
        var members = located is { } at ? await LoadMembersAsync(at.LicenseId, person, ct) : new List<MemberNames>();
        var representative = members.FirstOrDefault(m =>
            string.Equals(m.Id.ToString("N"), person.Representative, StringComparison.Ordinal));
        List<CustomerIdentityDto>? identities = members.Count == 0
            ? null
            : members.Select(m => new CustomerIdentityDto(m.Id.ToString("N"), m.Platform,
                m.Purged ? null : CustomerIdentity.HandleOf(m.Platform, m.Username, m.DisplayName, m.DisplayName, m.FullName),
                m.Purged)).ToList();
        var personName = PersonName(members.Select(m => (m.Purged, m.FullName, m.DisplayName)));
        // Kişinin takma adları tek okumada: kart alanı etkinleri gösterir, kimlik kuralı kaldırılmışları da sayar.
        var aliases = await AliasesOfAsync(located?.LicenseId, members, ct);
        var usernameFix = UsernameFixCard(aliases, members);

        // Kişinin bütün order'ları (kopya anahtarlılar dahil) — display info için
        // ilkini almaya yetecek kadar projeksiyon.
        var ordersQuery = _db.Orders
            .Where(o => licenseIds.Contains(o.LicenseId) && orderKeys.Contains(o.CustomerId));

        var any = await ordersQuery.AnyAsync(ct);
        if (!any)
        {
            // Siparişsiz kayıtlı shopper — Orders'ta yok ama projeksiyonu olabilir
            // (shopper app register). Projeksiyondan zero-order özet kur ki listede
            // görünen müşteriye tıklayınca 404 olmasın. Kişinin temsil satırıyla.
            if (representative is null) return NotFound();

            return Ok(new CustomerSummaryDto(
                person.Representative,
                personName,
                representative.Username,
                representative.Platform,
                OrderCount: 0,
                TotalRevenue: 0m,
                ActiveShipmentCount: showOrders ? 0 : null,
                FirstOrderAt: representative.UpdatedAt,
                LastOrderAt: representative.UpdatedAt,
                RecentOrders: new List<CustomerRecentOrderDto>(),
                ActiveShipments: new List<CustomerShipmentDto>(),
                WpfCustomerProjectionId: representative.Id,
                Handle: CustomerIdentity.HandleOf(representative.Platform, representative.Username, null,
                    representative.DisplayName, representative.FullName),
                Identities: identities,
                UsernameFix: usernameFix));
        }

        // Display identity — order satırlarından en güncel (UpdatedAt en yeni)
        // DisplayName + Username + Platform al. Gruplu kişi listedeki gibi temsil
        // satırının kimliğiyle görünür (en yeni sipariş başka hesabın olabilir).
        // Tek hesapta kimlik kuralı (sınıf özeti): takma ada eşleşen taşınan
        // sipariş kimliği belirlemez, asıl kayıt (temsil satırı) belirler.
        var latestOrder = await ordersQuery
            .OrderByDescending(o => o.UpdatedAt)
            .Select(o => new { o.DisplayName, o.Username, o.Platform })
            .FirstAsync(ct);
        (string? DisplayName, string Username, string Platform) identity;
        if (person.IsGrouped && representative is not null)
            identity = (personName, representative.Username, representative.Platform);
        else
        {
            var (platform, username, displayName) =
                (await _identityRule.LoadAsync(licenseIds, [person.Representative], aliases, ct))
                .Resolve(person.Representative, latestOrder.Platform, latestOrder.Username, latestOrder.DisplayName);
            identity = (displayName, username, platform);
        }

        // Aggregate counts/totals — basılmış, iptal değil, kargo ücreti değil,
        // tentative değil olanları gerçek satış say.
        var stats = await ordersQuery
            .Where(o => o.PrintedAt != null
                && o.CancelledAt == null
                && !o.IsShippingFee
                && !o.IsTentativeBackup)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.Count(),
                Total = g.Sum(o => o.Price)
            })
            .FirstOrDefaultAsync(ct);

        var firstLast = await ordersQuery
            .GroupBy(_ => 1)
            .Select(g => new
            {
                First = g.Min(o => o.AddedAt),
                Last = g.Max(o => o.AddedAt)
            })
            .FirstAsync(ct);

        // Son 20 sipariş (tüm satırlar — UI iptal/kargo badge'lerini gösterir). Yalnız orders açıksa.
        var recent = showOrders
            ? await ordersQuery
                .OrderByDescending(o => o.AddedAt)
                .Take(20)
                .Select(o => new CustomerRecentOrderDto(
                    o.Id,
                    o.SessionId,
                    o.Session != null ? o.Session.Title : null,
                    o.MessageText,
                    o.Code,
                    o.Price,
                    o.AddedAt,
                    o.PrintedAt,
                    o.CancelledAt,
                    o.IsShippingFee))
                .ToListAsync(ct)
            : new List<CustomerRecentOrderDto>();

        // Aktif kargo dosyaları (held + recipientpays). Yalnız orders açıksa.
        var activeShipments = showOrders
            ? await _db.Shipments
                .Where(s => licenseIds.Contains(s.LicenseId)
                    && orderKeys.Contains(s.CustomerId)
                    && (s.Status == Domain.ShipmentStatus.Held
                        || s.Status == Domain.ShipmentStatus.RecipientPays))
                .OrderByDescending(s => s.CreatedAt)
                .Select(s => new CustomerShipmentDto(
                    s.Id,
                    s.Status.ToString().ToLowerInvariant(),
                    s.CumulativeAmount,
                    s.CreatedAt,
                    s.HeldAt))
                .ToListAsync(ct)
            : new List<CustomerShipmentDto>();

        // WpfCustomerProjection Id'si — bakiye uçlarının anahtarı: kişinin
        // TEMSİL SATIRI (A2b; kart hangi üyeden ya da kopyadan açılırsa açılsın
        // okuma ve Bakiye ekle oraya gider). Kişi asıl kayıttan kuruldu,
        // kullanıcı adıyla değil: Bölüm B'nin tekil indeksinden önce aynı
        // platform + kullanıcı adında birden çok asıl kayıt olabilir ve arama
        // başka birinin kaydını seçerdi. Temsil satırının projeksiyonu yoksa
        // (müşteri senkronu siparişlerin gerisinde) null — bakiye açılmaz.
        // Guid olmayan eski müşteri Id'si için eski platform + kullanıcı adı
        // araması kalır; bulunan projeksiyon kişinin temsil satırına çevrilir,
        // yoksa panel gruptaki başka bir satıra yazardı. Tanıtıcının girdisi
        // (görünen ad ve Ad Soyad; sınıf özeti, "Tanıtıcı") aynı kayıttan.
        CanonicalNames? canonical = null;
        Guid? balanceKey = null;
        if (representative is not null)
        {
            canonical = new CanonicalNames(representative.Id, representative.DisplayName, representative.FullName);
            balanceKey = representative.Id;
        }
        else if (!Guid.TryParseExact(customerId, "N", out _))
        {
            var platformLower = latestOrder.Platform.ToLowerInvariant();
            var found = await _db.WpfCustomerProjections
                .Where(p => licenseIds.Contains(p.LicenseId)
                    && p.Platform == platformLower
                    && p.Username == latestOrder.Username)
                .Select(p => new { p.Id, p.LicenseId, p.DisplayName, p.FullName })
                .FirstOrDefaultAsync(ct);
            if (found is not null)
            {
                canonical = new CanonicalNames(found.Id, found.DisplayName, found.FullName);
                var representatives = await _persons.RepresentativesAsync(found.LicenseId, [found.Id], ct);
                balanceKey = representatives.TryGetValue(found.Id, out var rep) ? rep : found.Id;
            }
        }

        return Ok(new CustomerSummaryDto(
            person.Representative,
            identity.DisplayName,
            identity.Username,
            identity.Platform,
            stats?.Count ?? 0,
            stats?.Total ?? 0m,
            showOrders ? activeShipments.Count : null,
            firstLast.First,
            firstLast.Last,
            recent,
            activeShipments,
            balanceKey,
            CustomerIdentity.HandleOf(identity.Platform, identity.Username, identity.DisplayName, canonical?.DisplayName, canonical?.FullName),
            identities,
            usernameFix));
    }

    /// <summary>Hiç takma adı olmayan kişinin bakışı.</summary>
    private static readonly ILookup<Guid, CustomerUsernameAlias> NoAliases =
        Array.Empty<CustomerUsernameAlias>().ToLookup(a => a.TargetCustomerId);

    /// <summary>
    /// Kişinin üyelerine hedeflenen takma adlar, kaldırılmışlar dahil, tek sorguda (<see cref="UsernameAliasReader.OfTargetsAsync"/>;
    /// anahtar takma adın güncel asıl kaydıdır). Kartın iki okuyucusu bunu paylaşır: <see cref="UsernameFixCard"/> yalnız
    /// kaldırılmamışları gösterir, kimlik kuralı (<see cref="UsernameIdentityRule"/>) hepsini sayar. Kişinin projeksiyonu yoksa
    /// (GUID'siz ya da tanınmayan anahtar) üye yoktur, sorgu da atılmaz.
    /// </summary>
    /// <param name="licenseId">Kişinin lisansı; kart kiracının lisansında bir projeksiyona çözülmediyse null.</param>
    /// <param name="members">Kişinin üyeleri (<see cref="LoadMembersAsync"/>).</param>
    /// <param name="ct">İptal.</param>
    private async Task<ILookup<Guid, CustomerUsernameAlias>> AliasesOfAsync(
        Guid? licenseId, List<MemberNames> members, CancellationToken ct) =>
        licenseId is { } license && members.Count > 0
            ? await _aliases.OfTargetsAsync([license], members.Select(m => m.Id).ToList(), includeRemoved: true, ct)
            : NoAliases;

    /// <summary>
    /// Kartın <c>usernameFix</c> alanı (spec 2026-12-22 §15 "Giriş", §9 #9; plan Görev 13). Yazım düzeltmesinin kapatma
    /// anahtarından (<see cref="CustomerUsernameFixOptions.Enabled"/>, her istekte) bağımsız döner: anahtar kapalıyken düzeltme
    /// girişi yoktur (<c>fixEnabled</c> false, aday yok) ama kişinin "eski yazım" satırları gelir; alan yalnız anahtar kapalı ve
    /// etkin takma ad yokken null. Adaylar kişinin zaten okunmuş üyelerinden çıkar (üyeler asıl kayıttır: canlı ve
    /// <c>CreatedByShopper</c> olmayanlar); tek ek sorgu takma adlardır (<see cref="AliasesOfAsync"/>, kimlik kuralıyla ortak
    /// okuma): satırlar yalnız kaldırılmamışlardır, anahtar takma adın güncel asıl kaydıdır. O asıl kayıt kişinin bir üyesidir:
    /// hedefin tanıtıcısı üyenin projeksiyonundan, kartın tanıtıcı kuralıyla. KVKK ile silinmiş hedefte iki tanıtıcı da
    /// <see cref="CustomerIdentity.PurgedText"/>'tir: silinmiş üyenin hesabı karta taşınmaz, eski yazımı da onun adının bir
    /// biçimidir. Kişinin projeksiyonu yoksa (GUID'siz ya da tanınmayan anahtar) üye yoktur: aday ve takma ad da yok.
    /// </summary>
    /// <param name="byTarget">Kişinin takma adları, kaldırılmışlar dahil (<see cref="AliasesOfAsync"/>).</param>
    /// <param name="members">Kişinin üyeleri, temsil kuralı sırasında (<see cref="LoadMembersAsync"/>).</param>
    private UsernameFixCardDto? UsernameFixCard(ILookup<Guid, CustomerUsernameAlias> byTarget, List<MemberNames> members)
    {
        var enabled = _fixOptions.CurrentValue.Enabled;
        var aliases = members
            .SelectMany(target => byTarget[target.Id]
                .Where(alias => alias.RemovedAt == null)
                .Select(alias => AliasRow(alias, target)))
            .OrderBy(a => a.CreatedAt)
            .ThenBy(a => a.AliasId)
            .ToList();

        if (!enabled && aliases.Count == 0) return null;
        var candidates = enabled
            ? members.Where(m => !m.Purged && !m.CreatedByShopper).Select(m => m.Id.ToString("N")).ToList()
            : new List<string>();
        return new UsernameFixCardDto(enabled, candidates, aliases);
    }

    /// <summary>Bir "eski yazım" satırı: <paramref name="target"/> takma adın güncel asıl kaydıdır (kişinin üyesi).</summary>
    private static UsernameAliasDto AliasRow(CustomerUsernameAlias alias, MemberNames target) => new(
        alias.Id,
        alias.Platform,
        target.Purged ? CustomerIdentity.PurgedText : CustomerHandle.For(alias.Platform, alias.Username, displayName: null),
        alias.CreatedAt,
        alias.ConflictSeenAt,
        target.Id.ToString("N"),
        CustomerIdentity.HandleOrPurged(target.Purged, target.Platform, target.Username, target.DisplayName,
            target.DisplayName, target.FullName));

    /// <summary>Kişinin üyelerinin projeksiyonları, temsil kuralı sırasında (<see cref="PersonScope.Members"/>; ilki
    /// temsil satırı). Silinmiş üyeler dahil; <see cref="LoadChunk"/>'lık parçalarla okunur.</summary>
    private async Task<List<MemberNames>> LoadMembersAsync(Guid licenseId, PersonScope person, CancellationToken ct)
    {
        var rows = new List<MemberNames>();
        foreach (var chunk in person.Members.Select(m => m.Id).Chunk(LoadChunk).Select(c => c.ToList()))
            rows.AddRange(await _db.WpfCustomerProjections.AsNoTracking()
                .Where(p => p.LicenseId == licenseId && chunk.Contains(p.Id))
                .Select(p => new MemberNames(p.Id, p.Platform, p.Username, p.DisplayName, p.FullName,
                    p.PurgedAt != null, p.UpdatedAt, p.CreatedByShopper))
                .ToListAsync(ct));
        var position = person.Members.Select((m, i) => (m.Id, i)).ToDictionary(x => x.Id, x => x.i);
        return rows.OrderBy(r => position[r.Id]).ToList();
    }

    /// <summary>Tanıtıcının girdileri: kişinin temsil satırının (ya da GUID'siz anahtarda bulunan kaydın) Id'si,
    /// görünen adı ve Ad Soyad'ı.</summary>
    private sealed record CanonicalNames(Guid Id, string? DisplayName, string? FullName);

}
