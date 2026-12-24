using System.Text;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Observability;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmede gerçek hesabın (R) araması (spec 2026-12-22 §3 S1, §15 Adım 1, §16-1; plan Görev 15): T'nin sayfasında
/// operatör R'yi kullanıcı adı, ad ya da telefonla arar; boş aramada T'nin grubunun üyeleri hızlı seçim olarak gelir. Salt
/// okunurdur; kesin denetim önizlemededir (<see cref="UsernameFixPreviewService"/>). T ham okunur
/// (<see cref="UsernameFixSubjectReader.ReadWrongAsync"/>): kiracının değilse ya da projeksiyonu yoksa null (uçta 404); T kopya
/// ya da KVKK ile silinmişse liste boştur.
///
/// <para><b>Terim</b> kırpılır, baştaki <c>@</c> atılır. Boşsa yalnız T'nin aynı platformdaki grup üyeleri (T asıl ve
/// grupluysa); aranabilir karakteri (<see cref="IsSearchable"/>) <see cref="MinQueryLength"/>'ten azsa boş liste. Aranabilir
/// karakter şunlardır: izin listesindeki aralıkların (<see cref="SearchableRanges"/>) harf ve rakamları, <c>_</c> ve
/// <c>.</c>; hepsi harmanda ağırlıklıdır (ilişkisel test denetler). Ağırlıklı olup listede olmayanlar sayılmaz: ör. Latin
/// Genişletilmiş Ek harfleri (U+1E00–U+1E9A, U+1EA0–U+1EF9; Vietnamca harfler dahil), İbrani, Ermeni, Gürcü ve CJK harfleri.
/// Eşleşme kullanıcı adı, görünen ad ya da ad soyadın terimi düz metin olarak içermesidir
/// (<see cref="string.Contains(string)"/>; SQL'de jokerler harf olarak aranır, harf büyüklüğü kolonun harmanına göre
/// önemsizdir); Türkçe büyük <c>İ</c> için kimlik anahtarı terimin anahtarını
/// (<see cref="WpfCustomerProjection.IdentityKeyOf"/>) içerir. Telefon tam eşleşir: terim <see cref="PhoneNormalizer.TryNormalize"/>
/// ile normalize edilip projeksiyondaki telefona eşitlenir (<c>ReturnQueries.SearchCustomersAsync</c> deseni). Süslü yazılı
/// adlar (ek düzlemin harfleri, BMP'nin küçük büyük harf süslü yazısı; <see cref="SearchableLength"/>) ve öbür yazı
/// sistemlerindeki adlar adla bulunmaz: hesap kullanıcı adıyla ya da telefonla bulunur.</para>
///
/// <para><b>Bilinen sınır:</b> Türkçe <c>İ</c>/<c>ı</c> katlaması yalnız kullanıcı adındadır (kimlik anahtarı). Ad soyad ve
/// görünen ad kolonun harmanında karşılaştırılır (sunucunun varsayılanı <c>SQL_Latin1_General_CP1_CI_AS</c>); orada <c>İ</c>
/// <c>i</c>'ye, <c>ı</c> <c>I</c>'ya eşit değildir: <c>ilik</c> araması "İlik …" adını, <c>ışık</c> araması "Işık …" adını
/// bulmaz (test kabında denendi, 23.12). İade müşteri araması (<c>ReturnQueries</c>) da aynı karşılaştırmayı kullanır.</para>
///
/// <para><b>Kapsam</b> (S1): T'nin lisansı ve platformu, asıl kayıt, silinmemiş, uygulamadan açılmamış
/// (<c>CreatedByShopper</c> değil), T değil. Sorgu kapsamı SQL'de daraltır; kesin kural <see cref="InScope"/>'tur (iki dal,
/// terimli arama ve grup üyeleri, aynı kuralı kullanır). <b>Sıra:</b> T'nin grubunun üyeleri önce (<see cref="UsernameFixGroupRule.SameGroup"/>), sonra son
/// sipariş yeniden eskiye (satışı olmayan en sonda: siparişsiz hesap da, yalnız satış dışı satırı olan hesap da; "Sayılar"),
/// sonra Id ("N" hex, ordinal); en çok <see cref="MaxCandidates"/> satır. Sıra bütün eşleşmeler üzerinden kurulur, sınır ondan
/// sonra uygulanır.</para>
///
/// <para><b>Sayılar</b> adayın asıl kaydı ve kopyaları (<see cref="CustomerIdResolver.CopiesOfAsync"/>, zincir dahil)
/// üzerindendir ve kartın satış tanımıyla sayılır (spec §16-1): basılmış, iptal edilmemiş, kargo ücreti ve onaysız yedek
/// olmayan sipariş satırları (<see cref="PanelCustomersController"/> kartının sipariş sayısı ve listenin son siparişi de
/// bunlardır). Sipariş sayısı bu satırların sayısı, son sipariş en yenisinin <c>AddedAt</c>'idir; böyle satırı olmayan aday 0
/// ve null alır. Tek hesaplı kişide sayı kartınkiyle aynıdır; gruplu kişinin kartı ise kişinin bütün üyelerini ve
/// kopyalarını sayar (<see cref="PersonScope.OrderKeys"/>), aday satırı yalnız adayı ve kopyalarını: grubun üyesi olan aday
/// (<c>sameGroup</c>, hızlı seçimler) kartında daha büyük bir sayıyla görünebilir. Id listeleri <see cref="LoadChunk"/>'lık
/// parçalarla okunur (SQL Server parametre sınırı). Telefon yalnız son 2 haneyle (<see cref="PiiMasker.PhoneLast2"/>)
/// gelir.</para>
/// </summary>
public sealed class UsernameFixCandidateReader(LicenseDbContext db, UsernameFixSubjectReader subjects)
{
    /// <summary>Aramanın en kısa terimi, aranabilir karakterle (<see cref="SearchableLength"/>); daha kısa (boş olmayan) terim
    /// boş liste alır.</summary>
    public const int MinQueryLength = 2;

    /// <summary>Yanıtın en çok satırı.</summary>
    public const int MaxCandidates = 20;

    /// <summary>Tek sorguya giren en çok Id (SQL Server'ın 2100 parametre sınırının altında; <c>ReturnQueries</c> deseni).</summary>
    private const int LoadChunk = 1000;

    /// <summary>Bir adayın okunan alanları.</summary>
    private sealed record CandidateRow(
        Guid Id, Guid LicenseId, Guid? MergedIntoId, DateTimeOffset? PurgedAt, bool CreatedByShopper, string Platform,
        string Username, string? DisplayName, string? FullName, string? GroupId, string? Phone);

    /// <summary>Adayın asıl kaydı ve kopyaları üzerinden, kartın satış tanımıyla, sipariş sayısı ve son siparişin anı.</summary>
    private readonly record struct OrderStats(int Count, DateTimeOffset? LastOrderAt);

    /// <summary>T'nin gerçek hesap adayları; T bu kiracının değilse ya da projeksiyonu yoksa null (uçta 404).</summary>
    /// <param name="tenantCustomerId">Kiracı (yayıncı hesabı).</param>
    /// <param name="wrongId">T: kartın hesabı ya da gruplu kartta "Bağlı hesaplar"da seçilen hesap.</param>
    /// <param name="q">Aranan metin; boşsa T'nin grubunun üyeleri.</param>
    /// <param name="ct">İptal.</param>
    public async Task<UsernameFixCandidatesDto?> SearchAsync(
        Guid tenantCustomerId, Guid wrongId, string? q, CancellationToken ct)
    {
        var read = await subjects.ReadWrongAsync(tenantCustomerId, wrongId, ct);
        if (read is null) return null;
        var wrong = read.Wrong;
        if (wrong.MergedIntoId is not null || wrong.PurgedAt is not null) return new UsernameFixCandidatesDto([]);

        var term = q?.Trim().TrimStart('@').TrimStart() ?? "";
        IReadOnlyList<CandidateRow> found;
        if (term.Length == 0)
            found = read.Person.Select(RowOf).ToList();
        else if (SearchableLength(term) < MinQueryLength)
            return new UsernameFixCandidatesDto([]);
        else
            found = await MatchingAsync(wrong, term, ct);

        var rows = found.Where(r => InScope(r, wrong)).ToList();
        var stats = await OrderStatsAsync(wrong.LicenseId, rows.Select(r => r.Id).ToList(), ct);
        var items = rows
            .Select(r => (Row: r, SameGroup: UsernameFixGroupRule.SameGroup(wrong.GroupId, r.GroupId),
                Stats: stats.GetValueOrDefault(r.Id)))
            .OrderByDescending(x => x.SameGroup)
            .ThenByDescending(x => x.Stats.LastOrderAt)
            .ThenBy(x => N(x.Row.Id), StringComparer.Ordinal)
            .Take(MaxCandidates)
            .Select(x => new UsernameFixCandidateDto(
                CustomerId: N(x.Row.Id),
                Platform: x.Row.Platform,
                Handle: CustomerIdentity.HandleOf(
                    x.Row.Platform, x.Row.Username, x.Row.DisplayName, x.Row.DisplayName, x.Row.FullName),
                DisplayName: CustomerHandle.ReadableName(
                    PanelCustomersController.ResolveDisplayName(x.Row.FullName, x.Row.DisplayName)),
                OrderCount: x.Stats.Count,
                LastOrderAt: x.Stats.LastOrderAt,
                PhoneMasked: PiiMasker.PhoneLast2(x.Row.Phone),
                SameGroup: x.SameGroup))
            .ToList();
        return new UsernameFixCandidatesDto(items);
    }

    /// <summary>
    /// Aranabilir sayılan yazı sistemleri, kod noktası aralıklarıyla (izin listesi); aralıkların yalnız harf ve rakamları (ve
    /// <c>_</c>, <c>.</c>) sayılır. Hepsi kullanıcı adı, görünen ad ve ad soyad kolonlarının harmanında (veritabanının
    /// varsayılanı <c>SQL_Latin1_General_CP1_CI_AS</c>; bu kolonlara harman verilmez) ağırlık taşır ve her sayılan karakter
    /// gerçek SQL Server'da denetlenir (<c>UsernameFixCandidateRelationalTests</c>). Liste, harmanın ağırlık verdiği harflerin
    /// yalnız bir alt kümesidir: ağırlıklı olup listede olmayanlar sayılmaz (ör. Latin Genişletilmiş Ek harfleri
    /// (U+1E00–U+1E9A, U+1EA0–U+1EF9; Vietnamca harfler dahil), İbrani, Ermeni, Gürcü ve CJK harfleri) ve yalnız onlardan
    /// oluşan terim boş liste alır. Bu bloklarda da sonradan eklenmiş harflerin ağırlığı yoktur (ör. U+01F6, U+0218, U+040D,
    /// U+04D8); aralıklar onları dışarıda bırakır.
    /// </summary>
    private static readonly (int First, int Last)[] SearchableRanges =
    [
        (0x0000, 0x01F5), // Latin: Temel Latin, Latin-1 eki, Latin Genişletilmiş-A, B'nin başı (Türkçe harfler, Azerice Ə)
        (0x0250, 0x02A8), // IPA genişletmeleri (Azerice ə)
        (0x0386, 0x03CE), // Yunan
        (0x0401, 0x040C), (0x040E, 0x044F), (0x0451, 0x045C), (0x045E, 0x0481), (0x0490, 0x04CC), // Kiril
        (0x0621, 0x063A), (0x0641, 0x0669), (0x0671, 0x06D5), (0x06F0, 0x06F9), // Arap (Farsça harfler dahil)
        (0xFF10, 0xFF5A), // tam genişlikli rakam ve Latin harfleri (harman genişlik duyarsızdır)
    ];

    /// <summary>
    /// Karakter aranabilir mi: <see cref="SearchableRanges"/>'deki bir harf ya da rakam, ya da <c>_</c>, <c>.</c>. Gerçek SQL
    /// testi her sayılan karakteri harmanda denetlediği için açıktır (sunucu projesinde <c>InternalsVisibleTo</c> yok).
    /// </summary>
    public static bool IsSearchable(Rune rune) =>
        (Rune.IsLetterOrDigit(rune) || rune.Value == '_' || rune.Value == '.')
        && SearchableRanges.Any(range => rune.Value >= range.First && rune.Value <= range.Last);

    /// <summary>
    /// Terimin aranabilir karakter sayısı, kod noktası olarak (<see cref="IsSearchable"/>). Harmanda ağırlığı olmayan karakteri
    /// <c>LIKE</c> yok sayar: yalnız onlardan oluşan terim lisansın o platformdaki bütün satırlarına, bir harfle gelen terim o
    /// harfi içeren her satıra uyardı. Ağırlıksızlar emoji ve sıfır genişlikli birleştiriciyle sınırlı değildir: ek düzlemin
    /// süslü yazı harfleri (Mathematical Alphanumeric, ör. U+1D4D0) ve BMP'nin küçük büyük harf süslü yazısı (Phonetic
    /// Extensions U+1D00–U+1DBF, Latin Genişletilmiş-C ve D; ör. U+1D00, U+A731) da Unicode'da harf sayılır ama ağırlık taşımaz.
    /// Bu yüzden sayım bir izin listesidir, yasak listesi değil. <see cref="MinQueryLength"/> bu sayıya uygulanır.
    /// </summary>
    private static int SearchableLength(string term) => term.EnumerateRunes().Count(IsSearchable);

    /// <summary>Kapsam (S1): T'nin lisansı ve platformu (harf duyarsız, kimlik indeksinin harmanı gibi), asıl kayıt, silinmemiş,
    /// uygulamadan açılmamış, T değil.</summary>
    private static bool InScope(CandidateRow row, WpfCustomerProjection wrong) =>
        row.Id != wrong.Id
        && row.LicenseId == wrong.LicenseId
        && row.MergedIntoId is null
        && row.PurgedAt is null
        && !row.CreatedByShopper
        && string.Equals(row.Platform, wrong.Platform, StringComparison.OrdinalIgnoreCase);

    /// <summary>Terime uyan satırlar; kapsam SQL'de daraltılır (kopyalar varsayılan sorgu süzgecinde de gizli).</summary>
    private async Task<IReadOnlyList<CandidateRow>> MatchingAsync(
        WpfCustomerProjection wrong, string term, CancellationToken ct)
    {
        var key = WpfCustomerProjection.IdentityKeyOf(term);
        var phone = PhoneNormalizer.TryNormalize(term, out var normalized) ? normalized : null;
        return await db.WpfCustomerProjections.AsNoTracking()
            .Where(p => p.LicenseId == wrong.LicenseId && p.Platform == wrong.Platform && p.MergedIntoId == null
                && p.PurgedAt == null && !p.CreatedByShopper && p.Id != wrong.Id)
            .Where(p => p.Username.Contains(term)
                || p.IdentityKey.Contains(key)
                || (p.DisplayName != null && p.DisplayName.Contains(term))
                || (p.FullName != null && p.FullName.Contains(term))
                || (phone != null && p.Phone == phone))
            .Select(p => new CandidateRow(p.Id, p.LicenseId, p.MergedIntoId, p.PurgedAt, p.CreatedByShopper, p.Platform,
                p.Username, p.DisplayName, p.FullName, p.GroupId, p.Phone))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Adayların sipariş sayısı ve son siparişi, asıl kayıt ve kopyaları üzerinden, kartın satış tanımıyla (basılmış, iptal
    /// edilmemiş, kargo ücreti ve onaysız yedek olmayan; <c>PanelCustomersController.Get</c>'in sayımı). Kopyalar zincirle bulunur
    /// (<see cref="CustomerIdResolver.CopiesOfAsync"/>) ve yine onunla adayına bağlanır
    /// (<see cref="CustomerIdResolver.CanonicalOfAsync(Guid, IEnumerable{Guid}, CancellationToken)"/>): zincir kuralı tek yerde
    /// kalır. Siparişin müşteri anahtarı "N" hex'tir; harf büyüklüğü SQL harmanında olduğu gibi önemsizdir (Guid ayrıştırması).
    /// </summary>
    private async Task<Dictionary<Guid, OrderStats>> OrderStatsAsync(
        Guid licenseId, IReadOnlyList<Guid> candidates, CancellationToken ct)
    {
        var stats = new Dictionary<Guid, OrderStats>();
        if (candidates.Count == 0) return stats;

        var resolver = new CustomerIdResolver(db);
        var candidateSet = candidates.ToHashSet();
        var ownerOf = candidates.ToDictionary(id => id, id => id);
        foreach (var chunk in candidates.Chunk(LoadChunk))
        {
            var copies = await resolver.CopiesOfAsync(licenseId, chunk, ct);
            foreach (var part in copies.Chunk(LoadChunk))
                foreach (var (copy, canonical) in await resolver.CanonicalOfAsync(licenseId, part, ct))
                    if (candidateSet.Contains(canonical)) ownerOf.TryAdd(copy, canonical);
        }

        foreach (var chunk in ownerOf.Keys.Select(N).Chunk(LoadChunk))
        {
            var keys = chunk.ToList();
            var rows = await db.Orders.AsNoTracking()
                .Where(o => o.LicenseId == licenseId && keys.Contains(o.CustomerId)
                    && o.PrintedAt != null && o.CancelledAt == null && !o.IsShippingFee && !o.IsTentativeBackup)
                .GroupBy(o => o.CustomerId)
                .Select(g => new { CustomerId = g.Key, Count = g.Count(), LastAt = g.Max(o => o.AddedAt) })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                if (!Guid.TryParseExact(row.CustomerId, "N", out var id) || !ownerOf.TryGetValue(id, out var owner)) continue;
                var known = stats.GetValueOrDefault(owner);
                stats[owner] = new OrderStats(
                    known.Count + row.Count,
                    known.LastOrderAt is { } last && last >= row.LastAt ? last : row.LastAt);
            }
        }
        return stats;
    }

    private static CandidateRow RowOf(WpfCustomerProjection p) => new(
        p.Id, p.LicenseId, p.MergedIntoId, p.PurgedAt, p.CreatedByShopper, p.Platform, p.Username, p.DisplayName,
        p.FullName, p.GroupId, p.Phone);

    private static string N(Guid id) => id.ToString("N");
}
