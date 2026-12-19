using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync;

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

    private readonly LicenseDbContext _db;
    private readonly CustomerIdResolver _resolver;

    public ReturnQueries(LicenseDbContext db, CustomerIdResolver resolver)
    {
        _db = db;
        _resolver = resolver;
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
    /// Verilen lisansta adı, kullanıcı adı veya telefonu aranan metne uyan asıl müşteriler. Genel aramanın müşteri
    /// koşulu (<see cref="MatchCustomer"/>) siparişlere uygulanır ve müşteri kaydının ad soyadı ile normalize telefonu
    /// (<see cref="PhoneNormalizer"/>, tam eşleşme) eklenir. Siparişteki kopya kimliği asıl kayda çözülür
    /// (<see cref="CustomerIdResolver"/>); her asıl müşteri bir kez döner. Silinmiş (KVKK) kayıt ve kaydı bu lisansta
    /// olmayan kimlik dönmez. En az <see cref="MinQueryLength"/> karakter, en çok <see cref="MaxCustomers"/> sonuç.
    /// </summary>
    public async Task<IReadOnlyList<ReturnCustomerDto>> SearchCustomersAsync(
        Guid licenseId, string? query, CancellationToken ct)
    {
        var term = query?.Trim() ?? "";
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
                && ((p.FullName != null && p.FullName.Contains(term)) || (phone != null && p.Phone == phone)))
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
        var rows = await _db.WpfCustomerProjections.AsNoTracking()
            .Where(p => p.LicenseId == licenseId && canonical.Contains(p.Id) && p.PurgedAt == null)
            .Select(p => new { p.Id, p.FullName, p.DisplayName, p.Username })
            .ToListAsync(ct);

        return rows
            .Select(r => new ReturnCustomerDto(
                r.Id,
                FirstFilled(r.FullName, r.DisplayName) ?? r.Username,
                string.IsNullOrWhiteSpace(r.Username) ? null : r.Username))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.CustomerId)
            .Take(MaxCustomers)
            .ToList();
    }

    private static string? FirstFilled(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
