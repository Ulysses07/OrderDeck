using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Stock;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Services.Returns;

/// <summary>
/// İade ekranının okumaları. Her sorgu çağıranın çözdüğü TEK lisansla başlar: sahipte ilk etkin lisans, elemanda bu
/// istekte doğrulanan bağlı lisans (<c>PanelLicenseScope.ResolveAsync</c>). Lisans burada seçilmez, istemciden alınmaz;
/// sorgular kişi bilgisini, arama metnini veya sonucu günlüğe yazmaz.
/// </summary>
public sealed class ReturnQueries
{
    /// <summary>Daha kısa arama sorguya girmez, boş sonuç döner.</summary>
    public const int MinQueryLength = 2;

    /// <summary>Aramanın en çok döndürdüğü müşteri sayısı.</summary>
    public const int MaxCustomers = 10;

    /// <summary>
    /// Her kaynaktan alınan aday sayısı. Bir kişinin birleşmiş kopyaları aynı asıl kayda düşer, silinmiş kayıtlar elenir;
    /// pencere sonucun on satırı doldurabilmesi için geniş tutulur.
    /// </summary>
    private const int CandidateWindow = MaxCustomers * 5;

    /// <summary>Tek sorguya giren en çok Id (SQL Server'ın 2100 parametre sınırının altında).</summary>
    private const int LoadChunk = 1000;

    /// <summary>Bekleyen not sayfasının varsayılan boyutu.</summary>
    public const int DefaultExchangePage = 50;

    /// <summary>Bekleyen not sayfasının en büyük boyutu; en küçüğü 1.</summary>
    public const int MaxExchangePage = 100;

    /// <summary>İmlecin yalnız bir değeri geldi (uçta 400).</summary>
    public const string CodeInvalidCursor = "invalid-cursor";

    /// <summary>Sayfa boyutu 1–<see cref="MaxExchangePage"/> dışında (uçta 400).</summary>
    public const string CodeInvalidPageSize = "invalid-page-size";

    private readonly LicenseDbContext _db;
    private readonly CustomerIdResolver _resolver;
    private readonly PersonScopeReader _people;
    private readonly IBroadcastMediaStorage _storage;
    private readonly bool _productBarcodes;

    public ReturnQueries(
        LicenseDbContext db, CustomerIdResolver resolver, PersonScopeReader people, IBroadcastMediaStorage storage,
        IOptions<ProductBarcodeOptions> productBarcodes)
    {
        _db = db;
        _resolver = resolver;
        _people = people;
        _storage = storage;
        _productBarcodes = productBarcodes.Value.Enabled;
    }

    /// <summary>
    /// Genel panel aramasının (<c>GET /api/panel/search</c>) müşteri koşulu: siparişin kullanıcı adı, takma adı veya
    /// müşteri kimliği aranan metni içerir. Lisans süzgeci çağıranındır; iade araması da aynı koşulu kullanır.
    /// </summary>
    public static Expression<Func<Order, bool>> MatchCustomer(string term) =>
        o => o.Username.Contains(term)
            || (o.DisplayName != null && o.DisplayName.Contains(term))
            || o.CustomerId.Contains(term);

    /// <summary>
    /// Verilen lisansta adı, kullanıcı adı veya telefonu aranan metne uyan kişiler (birleşik müşteri spec'i 2026-12-21
    /// §6). Genel aramanın müşteri koşulu (<see cref="MatchCustomer"/>) siparişlere uygulanır ve müşteri kaydının ad soyadı
    /// ile normalize telefonu (<see cref="PhoneNormalizer"/>, tam eşleşme) eklenir. Siparişteki kopya kimliği asıl kayda
    /// çözülür (<see cref="CustomerIdResolver"/>). Silinmiş (KVKK) aday ve kaydı bu lisansta olmayan kimlik <b>önce</b>
    /// elenir, kalan asıl kayıtlar sonra kişinin temsil satırına indirgenir (<see cref="PersonScopeReader.RepresentativesAsync"/>):
    /// sunucu silmede kullanıcı adını tutar, önce indirgemek silinmiş hesabın kullanıcı adıyla canlı kişiyi döndürürdü.
    /// Her kişi bir kez döner; kimlik ve ad temsil satırından, birden çok hesaplı kişide hesap sayısıyla. Canlı adayı olan
    /// kişinin temsil satırı canlıdır. En az <see cref="MinQueryLength"/> karakter, en çok <see cref="MaxCustomers"/> sonuç.
    /// </summary>
    public async Task<IReadOnlyList<ReturnCustomerDto>> SearchCustomersAsync(
        Guid licenseId, string? query, CancellationToken ct)
    {
        var term = query?.Trim().TrimStart('@').TrimStart() ?? "";
        if (term.Length < MinQueryLength) return [];

        // Siparişten: satırın müşteri kimliği birleşmiş bir kopyanınki olabilir; en son güncellenen müşteriler önce.
        var fromOrders = await _db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId)
            .Where(MatchCustomer(term))
            .GroupBy(o => o.CustomerId)
            .Select(g => new { CustomerId = g.Key, LastAt = g.Max(o => o.UpdatedAt) })
            .OrderByDescending(x => x.LastAt)
            .Take(CandidateWindow)
            .Select(x => x.CustomerId)
            .ToListAsync(ct);

        // Müşteri kaydından: ad soyad ve normalize telefon. Kopyalar sorgu filtresiyle gizli, kişisel alanları boş.
        var phone = PhoneNormalizer.TryNormalize(term, out var normalized) ? normalized : null;
        var fromCustomers = await _db.WpfCustomerProjections.AsNoTracking()
            .Where(p => p.LicenseId == licenseId
                && (p.Username.Contains(term) || (p.DisplayName != null && p.DisplayName.Contains(term))
                    || (p.FullName != null && p.FullName.Contains(term)) || (phone != null && p.Phone == phone)))
            .OrderByDescending(p => p.UpdatedAt)
            .Take(CandidateWindow)
            .Select(p => p.Id)
            .ToListAsync(ct);

        var candidates = fromOrders
            .Select(hex => Guid.TryParseExact(hex, "N", out var id) ? id : (Guid?)null)
            .OfType<Guid>()
            .Concat(fromCustomers)
            .Distinct()
            .ToList();
        if (candidates.Count == 0) return [];

        var canonical = (await _resolver.CanonicalOfAsync(licenseId, candidates, ct)).Values.Distinct().ToList();
        // Önce silinmiş süzgeci (aday asıl kayıtlara), sonra kişiye indirgeme: sıra KVKK gereği.
        var live = await _db.WpfCustomerProjections.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && canonical.Contains(p.Id) && p.PurgedAt == null)
            .Select(p => p.Id)
            .ToListAsync(ct);
        if (live.Count == 0) return [];

        var representatives = (await _people.RepresentativesAsync(licenseId, live, ct)).Values.Distinct().ToList();
        var rows = await _db.WpfCustomerProjections.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && representatives.Contains(p.Id) && p.PurgedAt == null)
            .Select(p => new { p.Id, p.Platform, p.FullName, p.DisplayName, p.Username })
            .ToListAsync(ct);

        var found = rows
            .Select(r => Customer(r.Id, r.Platform, r.Username, r.DisplayName, r.FullName))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.CustomerId)
            .Take(MaxCustomers)
            .ToList();

        // Hesap sayısı yalnız dönen (en çok on) kişi için; birden çok hesaplı kişide dolu.
        for (var i = 0; i < found.Count; i++)
        {
            var person = await _people.ReadAsync(licenseId, found[i].CustomerId.ToString("N"), ct);
            if (person.Members.Count > 1) found[i] = found[i] with { MemberCount = person.Members.Count };
        }
        return found;
    }

    /// <summary>
    /// Kişinin iade edilebilir satırları ve lisansın dönüş ücreti (iade planı G23; birleşik müşteri spec'i 2026-12-21 §6).
    /// Müşteri kimliğinin kişisi okunur (<see cref="PersonScopeReader"/>; birleşmiş kopyanın kimliği de gelebilir). Kişide
    /// canlı üye yoksa liste boştur (iade çapası canlı olamaz). Değilse kişinin eylem sipariş anahtarlarının
    /// (<see cref="PersonScope.ActionOrderKeys"/>: bütün üyeler, gruplu kişide silinmişler dahil, A3, ve kopyaları) bu
    /// lisanstaki siparişleri taranır; yanıtın müşterisi temsil satırıdır (kayıtta çapa da odur). Kişinin birden çok hesabı
    /// varsa her satır sahibi hesabın tanıtıcısını taşır (silinmiş hesapta <see cref="CustomerIdentity.PurgedText"/>). Her
    /// satıra kayıtla aynı kural uygulanır (<see cref="ReturnEligibility.Allows"/>); aslı doğrulanmamış kesin yedek
    /// (<see cref="ReturnEligibility.RequiresBackupProduct"/>) listelenmez, doğrulanan yedek asılın ürünüyle gösterilir.
    /// Matrahı <see cref="ReturnPricing.EligibleAmount"/> belirler.
    ///
    /// <para>Salt okuma: siparişe, sürüme, deftere ve yedek bağına yazmaz. Kayıt (G28) aynı koşulları S10 kilidi altında
    /// yeniden doğrular.</para>
    /// </summary>
    public async Task<ReturnOptionsDto> OptionsAsync(Guid licenseId, Guid customerId, CancellationToken ct)
    {
        var settings = await LicenseShippingSettingsStore.ReadAsync(_db, licenseId, ct);

        var person = await _people.ReadAsync(licenseId, customerId.ToString("N"), ct);
        if (!person.RepresentativeHasProjection || person.Members.All(m => m.Purged))
            return new ReturnOptionsDto(settings.Fee, settings.Version, []);
        var representative = Guid.ParseExact(person.Representative, "N");

        // Ön süzgeç yalnız hacmi daraltır; karar her satırda ReturnEligibility.Allows'tadır.
        var rows = new List<Order>();
        foreach (var chunk in person.ActionOrderKeys.Chunk(LoadChunk).Select(c => c.ToList()))
            rows.AddRange(await _db.Orders.AsNoTracking()
                .Where(o => o.LicenseId == licenseId && chunk.Contains(o.CustomerId)
                            && o.ShipmentId != null && o.ReturnBatchId == null)
                .ToListAsync(ct));
        rows = rows.DistinctBy(o => o.Id).ToList();

        var shipments = new Dictionary<Guid, Shipment>();
        foreach (var chunk in rows.Select(o => o.ShipmentId!.Value).Distinct().Chunk(LoadChunk))
            foreach (var shipment in await _db.Shipments.AsNoTracking()
                         .Where(s => s.LicenseId == licenseId && chunk.Contains(s.Id))
                         .ToListAsync(ct))
                shipments[shipment.Id] = shipment;

        var allowed = rows
            .Where(o => ReturnEligibility.Allows(o, shipments.GetValueOrDefault(o.ShipmentId!.Value)))
            .ToList();
        var backupParents = await VerifiedBackupParentsAsync(
            licenseId, allowed.Where(ReturnEligibility.RequiresBackupProduct).ToList(), ct);
        var listed = allowed
            .Where(o => !ReturnEligibility.RequiresBackupProduct(o) || backupParents.ContainsKey(o.Id))
            .ToList();
        if (listed.Count == 0) return new ReturnOptionsDto(settings.Fee, settings.Version, [], representative);

        // Doğrulanan yedeğin ürünü asılınkidir; liste bu bağı siparişe yazmaz.
        var links = listed.ToDictionary(o => o.Id, o => backupParents.TryGetValue(o.Id, out var parent)
            ? new CatalogLink(parent.ProductId, parent.ProductVariantId)
            : new CatalogLink(o.ProductId, o.ProductVariantId));
        var catalog = await CatalogAsync(
            licenseId, links.Values.Select(l => l.ProductId).OfType<Guid>().Distinct().ToList(), ct);
        // Birden çok hesaplı kişide satırın hesabı; tek hesapta tel biçimi bugünkü gibi (alan yok).
        var handles = person.ActionMembers.Count > 1 ? await HandlesAsync(licenseId, person, ct) : null;

        var orders = listed
            .Select(o => (Order: o, Shipment: shipments[o.ShipmentId!.Value]))
            .OrderByDescending(x => x.Shipment.ShippedAt)
            .ThenByDescending(x => x.Order.AddedAt)
            .ThenBy(x => x.Order.Id)
            .Select(x => ToDto(x.Order, x.Shipment, links[x.Order.Id], catalog) with
            {
                Handle = handles is not null && person.MemberOf(x.Order.CustomerId) is { } owner
                    ? handles.GetValueOrDefault(owner)
                    : null,
            })
            .ToArray();
        return new ReturnOptionsDto(settings.Fee, settings.Version, orders, representative);
    }

    /// <summary>
    /// Kişinin eylem üyelerinin tanıtıcıları, üyenin "N" hex'iyle (<see cref="PersonScope.MemberOf"/>'un değeri).
    /// Silinmiş üyede <see cref="CustomerIdentity.PurgedText"/>: kimlik alanları okunsa da taşınmaz.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string?>> HandlesAsync(
        Guid licenseId, PersonScope person, CancellationToken ct)
    {
        var ids = person.ActionMembers
            .Select(k => Guid.TryParseExact(k, "N", out var id) ? id : (Guid?)null)
            .OfType<Guid>()
            .ToList();
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in ids.Chunk(LoadChunk).Select(c => c.ToList()))
            foreach (var p in await _db.WpfCustomerProjections.AsNoTracking()
                         .Where(p => p.LicenseId == licenseId && chunk.Contains(p.Id))
                         .Select(p => new { p.Id, p.Platform, p.Username, p.DisplayName, p.FullName, p.PurgedAt })
                         .ToListAsync(ct))
                result[p.Id.ToString("N")] = CustomerIdentity.HandleOrPurged(
                    p.PurgedAt is not null, p.Platform, p.Username, null, p.DisplayName, p.FullName);
        return result;
    }

    /// <summary>
    /// Lisansın açık değişim notları (iade planı G27): <c>(CreatedAt, Id)</c> artan sırada, imleçten sonraki en çok
    /// <paramref name="take"/> not. Lisans, açık durum ve varsa müşteri süzgeci sayfalamadan önce uygulanır. Müşteri
    /// verilirse kimliğin kişisi okunur (kopyanınki de gelebilir; birleşik müşteri spec'i 2026-12-21 §6); kişinin bütün
    /// hesaplarının ve birleşmiş kopyalarının notları taranır (<see cref="PersonScope.OrderKeys"/>): not açıldığı andaki
    /// çapanın kimliğini taşır, o kayıt sonradan başkasına birleşmiş olabilir.
    ///
    /// <para>İmleç son dönen notun iki değeridir, notun kendisi değil: arada kapanan not sonrakini atlatmaz. Devamı
    /// varsa yalnız o zaman dolar (bir fazla satır okunur). Satırın müşterisi ve adı asıl kayıttandır, ad yoksa kaynak
    /// satırın takma ya da kullanıcı adı; kod kaynak satırındır. Beden, renk ve hedef kayıt anındaki değerlerdir. Telefon,
    /// tutar ve kaynak satış kimliği dönmez. Salt okuma.</para>
    /// </summary>
    /// <param name="licenseId">Çağıranın çözdüğü lisans.</param>
    /// <param name="customerId">Süzülecek müşteri; boşsa lisansın bütün açık notları.</param>
    /// <param name="afterAt">İmlecin anı; <paramref name="afterId"/> ile birlikte verilir ya da ikisi de boş kalır.</param>
    /// <param name="afterId">İmlecin not kimliği.</param>
    /// <param name="take">Sayfa boyutu, 1–<see cref="MaxExchangePage"/>.</param>
    /// <param name="ct">İptal jetonu.</param>
    /// <exception cref="InvalidReturnException"><see cref="CodeInvalidCursor"/>: imlecin yalnız bir değeri var;
    /// <see cref="CodeInvalidPageSize"/>: sayfa boyutu aralık dışında. Sorgu çalışmaz.</exception>
    public async Task<PendingExchangePage> PendingExchangesAsync(
        Guid licenseId, Guid? customerId, DateTimeOffset? afterAt, Guid? afterId, int take, CancellationToken ct)
    {
        if ((afterAt is null) != (afterId is null)) throw new InvalidReturnException(CodeInvalidCursor);
        if (take is < 1 or > MaxExchangePage) throw new InvalidReturnException(CodeInvalidPageSize);

        var notes = _db.PendingExchanges.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && p.Status == PendingExchangeStatus.Open);
        if (customerId is { } selected)
        {
            // Kişinin bütün hesapları ve kopyaları: not açıldığı andaki çapayı (temsil satırı ya da eski asıl kayıt) taşır.
            var scope = await _people.ReadAsync(licenseId, selected.ToString("N"), ct);
            var person = scope.OrderKeys
                .Select(k => Guid.TryParseExact(k, "N", out var id) ? id : (Guid?)null)
                .OfType<Guid>()
                .ToList();
            notes = notes.Where(p => person.Contains(p.WpfCustomerId));
        }
        if (afterAt is { } at && afterId is { } after)
            notes = notes.Where(p => p.CreatedAt > at || (p.CreatedAt == at && p.Id.CompareTo(after) > 0));

        var rows = await notes
            .OrderBy(p => p.CreatedAt).ThenBy(p => p.Id)
            .Take(take + 1)
            .Select(p => new { p.Id, p.WpfCustomerId, p.SourceOrderId, p.ProductVariantId, p.Size, p.Color, p.CreatedAt })
            .ToListAsync(ct);
        var more = rows.Count > take;
        if (more) rows.RemoveAt(take);
        if (rows.Count == 0) return new PendingExchangePage([], null, null);

        var sourceIds = rows.Select(r => r.SourceOrderId).ToList();
        var sources = await _db.Orders.AsNoTracking()
            .Where(o => o.LicenseId == licenseId && sourceIds.Contains(o.Id))
            .Select(o => new { o.Id, o.Code, o.Platform, o.DisplayName, o.Username })
            .ToDictionaryAsync(o => o.Id, ct);
        var canonicalOf = await _resolver.CanonicalOfAsync(licenseId, rows.Select(r => r.WpfCustomerId), ct);
        var canonicalIds = canonicalOf.Values.Distinct().ToList();
        var customers = await _db.WpfCustomerProjections.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && canonicalIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Platform, p.FullName, p.DisplayName, p.Username, p.PurgedAt })
            .ToDictionaryAsync(p => p.Id, p => p.PurgedAt is not null
                ? new ReturnCustomerDto(p.Id, "Silinmiş müşteri", null)
                : Customer(p.Id, p.Platform, p.Username, p.DisplayName, p.FullName), ct);

        var items = rows
            .Select(r =>
            {
                var customer = canonicalOf[r.WpfCustomerId];
                var source = sources.GetValueOrDefault(r.SourceOrderId);
                var person = customers.GetValueOrDefault(customer);
                // Silinmiş kaydın etiketi doludur. Kaynak satışın eski kimliği bu durumda kullanılmaz.
                if (person is null || string.IsNullOrWhiteSpace(person.Name))
                    person = Customer(customer, source?.Platform, source?.Username, source?.DisplayName, null);
                return new PendingExchangeDto(
                    r.Id, customer, person.Name, source?.Code ?? "", r.ProductVariantId, r.Size, r.Color, r.CreatedAt,
                    person.Platform, person.Handle);
            })
            .ToArray();
        var last = rows[^1];
        return more
            ? new PendingExchangePage(items, last.CreatedAt, last.Id)
            : new PendingExchangePage(items, null, null);
    }

    /// <summary>
    /// Kesin yedeklerden kayıtlı ebeveyni aynı lisans ve yayında geçerli asıl satış olanlar, yedek Id'sine göre asılla.
    /// S02'nin (<c>BackupProductLink</c>) koşullarını salt okunur uygular: ebeveyn kimliği yalnız kayıttan gelir
    /// (<see cref="ReturnEligibility.RecordedParentOf"/>), asıl <see cref="ReturnEligibility.IsBackupParent"/> olmalı ve
    /// ürünü lisansta bulunmalı; varsa varyantı aynı lisansta o ürünün varyantı olmalı. Kilit almaz, bağ kurmaz.
    /// </summary>
    private async Task<Dictionary<Guid, Order>> VerifiedBackupParentsAsync(
        Guid licenseId, List<Order> backups, CancellationToken ct)
    {
        var recorded = backups
            .Select(b => (Backup: b, ParentId: ReturnEligibility.RecordedParentOf(b)))
            .Where(x => x.ParentId is not null)
            .ToList();
        if (recorded.Count == 0) return [];

        var parents = new Dictionary<Guid, Order>();
        foreach (var chunk in recorded.Select(x => x.ParentId!.Value).Distinct().Chunk(LoadChunk))
            foreach (var parent in await _db.Orders.AsNoTracking()
                         .Where(o => o.LicenseId == licenseId && chunk.Contains(o.Id))
                         .ToListAsync(ct))
                parents[parent.Id] = parent;

        var matched = recorded
            .Where(x => parents.TryGetValue(x.ParentId!.Value, out var parent)
                        && ReturnEligibility.IsBackupParent(x.Backup, parent))
            .Select(x => (x.Backup, Parent: parents[x.ParentId!.Value]))
            .ToList();
        if (matched.Count == 0) return [];

        // Siparişte katalog FK'si yok: yabancı veya başka ürünün varyantı yanlış bağ kurar.
        var productIds = matched.Select(x => x.Parent.ProductId!.Value).Distinct().ToList();
        var products = await _db.Products.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && productIds.Contains(p.Id))
            .Select(p => p.Id)
            .ToHashSetAsync(ct);
        var variantIds = matched
            .Where(x => x.Parent.ProductVariantId is not null)
            .Select(x => x.Parent.ProductVariantId!.Value)
            .Distinct()
            .ToList();
        var variants = variantIds.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await _db.ProductVariants.AsNoTracking()
                .Where(v => v.LicenseId == licenseId && variantIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, v => v.ProductId, ct);

        return matched
            .Where(x => products.Contains(x.Parent.ProductId!.Value)
                        && (x.Parent.ProductVariantId is not { } variantId
                            || (variants.TryGetValue(variantId, out var owner) && owner == x.Parent.ProductId)))
            .ToDictionary(x => x.Backup.Id, x => x.Parent);
    }

    /// <summary>Ürünler (lisansta olanlar), eksensizlikleri (<see cref="StockKeyPolicy"/>), pasifler dahil bütün varyantları,
    /// kapak adresleri (<see cref="ProductSearch.CoverUrlsAsync"/>: en küçük fotoğraf sırası) ve ürün barkodu bayrağı
    /// açıksa ürünlerin bütün hedef satırları (canlılık <see cref="ToDto"/>'da süzülür; kapalıyken okunmaz).</summary>
    private async Task<CatalogView> CatalogAsync(Guid licenseId, List<Guid> productIds, CancellationToken ct)
    {
        var products = new Dictionary<Guid, ProductRow>();
        var axisless = new Dictionary<Guid, bool>();
        var variants = new List<VariantRow>();
        var targets = _productBarcodes ? new List<ProductTargetBarcode>() : null;
        foreach (var chunk in productIds.Chunk(LoadChunk))
        {
            var owned = _db.Products.AsNoTracking().Where(p => p.LicenseId == licenseId && chunk.Contains(p.Id));
            foreach (var product in await owned
                         .Select(p => new ProductRow(
                             p.Id, p.IsArchived, p.Axis1Name, p.Axis1Role, p.Axis2Name, p.Axis2Role))
                         .ToListAsync(ct))
                products[product.Id] = product;
            foreach (var policy in await StockKeyPolicy.ForProducts(owned).ToListAsync(ct))
                axisless[policy.ProductId] = policy.Axisless;
            variants.AddRange(await _db.ProductVariants.AsNoTracking()
                .Where(v => v.LicenseId == licenseId && chunk.Contains(v.ProductId))
                .Select(v => new VariantRow(
                    v.Id, v.ProductId, v.Axis1Value, v.Axis2Value, v.Axis1ValueNorm, v.Axis2ValueNorm, v.Barcode,
                    v.IsActive))
                .ToListAsync(ct));
            if (targets is not null)
                targets.AddRange(await _db.ProductTargetBarcodes.AsNoTracking()
                    .Where(t => t.LicenseId == licenseId && chunk.Contains(t.ProductId))
                    .ToListAsync(ct));
        }

        var covers = await ProductSearch.CoverUrlsAsync(_db, _storage, products.Keys.ToList(), ct);
        return new CatalogView(
            products, axisless, variants.ToLookup(v => v.ProductId), covers, targets?.ToLookup(t => t.ProductId));
    }

    /// <summary>
    /// Satırın tel biçimi. Eksenli üründe siparişin kendi varyantı (pasif olsa da) beden, renk ve barkodu verir; varyant
    /// bağı yoksa ya da başka ürüne aitse bunlar boş kalır, bağ tahmin edilmez. Seçenekler yalnız arşivlenmemiş üründe,
    /// etkin ve siparişinkinden farklı varyantlardır. Eksensiz üründe seçenek üretilmez; barkod yalnız aynı ürünün tek
    /// otomatik varyantınınkidir (S07/S08), ürün geneli satır o varyanta bağlanmaz.
    ///
    /// <para>Ürün barkodu (bayrak açıkken; ürün barkodu tasarımı §5.6): değer siparişin ürününün ve varyantının satıcı
    /// değerinin canlı hedefidir (<see cref="ProductBarcodeRules"/>'un <c>Live</c> kuralı; pasif varyantlar ve arşivdeki
    /// ürün dahil). Satıcı ekseni yoksa ürünün <c>''</c> hedefi; satıcı ekseni varsa
    /// <paramref name="link"/>'in varyantının satıcı değeri. Varyant bağı yoksa alan yok: <c>order.ProductVariantId</c>
    /// okunmaz, doğrulanmış kesin yedekte boştur ve bağ asıl satıştan <paramref name="link"/>'e gelir.</para>
    /// </summary>
    private static ReturnOrderDto ToDto(
        Order order, Shipment shipment, CatalogLink link, CatalogView catalog)
    {
        string? photo = null, size = null, color = null, barcode = null, productBarcode = null;
        VariantOptionDto[] options = [];
        if (link.ProductId is { } productId && catalog.Products.TryGetValue(productId, out var product))
        {
            photo = catalog.Covers.GetValueOrDefault(productId);
            var own = catalog.Variants[productId].ToList();
            var live = catalog.Targets is { } targets
                ? ProductBarcodeRules.Live(product.Axis1Name, product.Axis1Role, product.Axis2Name, product.Axis2Role,
                    own.Select(v => (v.Axis1Value, v.Axis2Value)), targets[productId])
                : null;
            var sellerAxis = Product.SellerAxisOf(product.Axis1Name, product.Axis1Role, product.Axis2Name, product.Axis2Role);
            if (live is not null && sellerAxis == 0) productBarcode = ProductBarcodeRules.BarcodeOf(live, null);
            if (catalog.Axisless.GetValueOrDefault(productId))
            {
                var autos = own.Where(v => v.Axis1Norm.Length == 0 && v.Axis2Norm.Length == 0).ToList();
                if (autos.Count == 1 && (link.VariantId is null || link.VariantId == autos[0].Id))
                    barcode = Filled(autos[0].Barcode);
            }
            else
            {
                if (link.VariantId is { } variantId && own.FirstOrDefault(v => v.Id == variantId) is { } current)
                {
                    (size, color) = AxesOf(product, current);
                    barcode = Filled(current.Barcode);
                    if (live is not null && sellerAxis != 0)
                        productBarcode = ProductBarcodeRules.BarcodeOf(
                            live, sellerAxis == 1 ? current.Axis1Value : current.Axis2Value);
                }

                if (!product.IsArchived)
                    options = own
                        .Where(v => IsExchangeTarget(product.IsArchived, axisless: false, v.IsActive, v.Id, link.VariantId))
                        .OrderBy(v => v.Axis1Norm, StringComparer.Ordinal)
                        .ThenBy(v => v.Axis2Norm, StringComparer.Ordinal)
                        .Select(v =>
                        {
                            var (optionSize, optionColor) = AxesOf(product, v);
                            return new VariantOptionDto(v.Id, optionSize, optionColor);
                        })
                        .ToArray();
            }
        }

        return new ReturnOrderDto(
            order.Id, order.SyncVersion, order.Code, order.Price, shipment.ShippedAt, photo, size, color, barcode,
            order.CancelledAt is not null, ReturnPricing.EligibleAmount(order), options, ProductBarcode: productBarcode);
    }

    /// <summary>
    /// Değişim hedefinin tek kuralı: liste seçenekleri (<see cref="ToDto"/>) ve kayıt (G28, S10 kilidi altında
    /// <c>ReturnService</c>) aynı koşulu kullanır. Ürün arşivlenmemiş ve eksenli, varyant etkin ve siparişin varyantından
    /// farklı olmalı. Varyantın aynı lisansta aynı ürüne ait olduğunu çağıran ayrıca doğrular.
    /// </summary>
    internal static bool IsExchangeTarget(
        bool productArchived, bool axisless, bool variantActive, Guid variantId, Guid? currentVariantId) =>
        !productArchived && !axisless && variantActive && variantId != currentVariantId;

    /// <summary>Eksen rolüne göre beden ve renk (<see cref="SizeAndColor"/>).</summary>
    private static (string? Size, string? Color) AxesOf(ProductRow product, VariantRow variant) =>
        SizeAndColor(product.Axis1Name, product.Axis1Role, variant.Axis1Value,
            product.Axis2Name, product.Axis2Role, variant.Axis2Value);

    /// <summary>
    /// Eksen rolüne göre beden (izleyici ekseni) ve renk (satıcı ekseni); <see cref="AxisRole"/>. Adsız eksen ya da boş
    /// değer boş kalır. İade listesinin seçenekleri (<see cref="VariantOptionDto"/>) ve değişim notunun sakladığı beden ve
    /// renk (<see cref="PendingExchangeService.Create"/>) bu tek kuralı kullanır: panelin sunduğu seçenek notta aynı
    /// yazılır.
    /// </summary>
    internal static (string? Size, string? Color) SizeAndColor(
        string? axis1Name, AxisRole? axis1Role, string? axis1Value,
        string? axis2Name, AxisRole? axis2Role, string? axis2Value)
    {
        string? size = null, color = null;
        Place(axis1Name, axis1Role, axis1Value);
        Place(axis2Name, axis2Role, axis2Value);
        return (size, color);

        void Place(string? axis, AxisRole? role, string? value)
        {
            if (axis is null || string.IsNullOrWhiteSpace(value)) return;
            if (role == AxisRole.Viewer) size = value;
            else if (role == AxisRole.Seller) color = value;
        }
    }

    // Kimlik eşleştirmesi için username korunur. Kanal kimliğini görünen ad
    // veya ad soyad üzerinden de ekrana taşımayalım.
    private static ReturnCustomerDto Customer(
        Guid id, string? platform, string? username, string? displayName, string? fullName)
    {
        static bool Channel(string? value) => value?.Trim() is { Length: 24 } text
            && text.StartsWith("UC", StringComparison.Ordinal)
            && text.AsSpan(2).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-") < 0;

        var user = Filled(username);
        if (Channel(user) && (string.IsNullOrWhiteSpace(platform)
                             || string.Equals(platform.Trim(), "youtube", StringComparison.OrdinalIgnoreCase)))
        {
            var full = Channel(fullName) ? null : Filled(fullName);
            var display = Channel(displayName) ? null : Filled(displayName);
            var handle = display ?? full ?? "YouTube …" + user!.Trim()[^4..];
            return new ReturnCustomerDto(id, full ?? handle, user, handle, Filled(platform));
        }

        return new ReturnCustomerDto(id, FirstFilled(fullName, displayName, user) ?? "", user, user, Filled(platform));
    }

    private static string? Filled(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? FirstFilled(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private readonly record struct CatalogLink(Guid? ProductId, Guid? VariantId);

    private sealed record ProductRow(
        Guid Id, bool IsArchived, string? Axis1Name, AxisRole? Axis1Role, string? Axis2Name, AxisRole? Axis2Role);

    private sealed record VariantRow(
        Guid Id, Guid ProductId, string? Axis1Value, string? Axis2Value, string Axis1Norm, string Axis2Norm, string Barcode,
        bool IsActive);

    /// <summary><paramref name="Targets"/> ürünlerin bütün ürün barkodu satırları (süzgeçsiz); bayrak kapalıyken
    /// <c>null</c>.</summary>
    private sealed record CatalogView(
        IReadOnlyDictionary<Guid, ProductRow> Products,
        IReadOnlyDictionary<Guid, bool> Axisless,
        ILookup<Guid, VariantRow> Variants,
        IReadOnlyDictionary<Guid, string> Covers,
        ILookup<Guid, ProductTargetBarcode>? Targets);
}
