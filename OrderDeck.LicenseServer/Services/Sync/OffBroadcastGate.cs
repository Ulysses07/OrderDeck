using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Sync;

/// <summary>
/// Yayın dışı satışın açılış kapısı (plan 2026-12-18 D05, tasarım §6 "Eski masaüstü uyumu"). Sunucu ve panel masaüstünden
/// önce çıkar; "Ürün ekle" bir lisansta ancak bütün bilgisayarları yayın dışı oturumu tanıyan sürüme geçtikten sonra
/// açılır (<c>sales-sync off-broadcast enable</c> damgayı yazar). Böylece eski masaüstü yayın dışı oturumu hiç görmez.
/// Toplu iptal (<c>cancel-unshipped</c>) bu kapıya bakmaz: eski masaüstüyle de çalışır.
/// </summary>
public static class OffBroadcastGate
{
    /// <summary>
    /// Lisansta "Ürün ekle" açık mı: satış senkronu On, açılış damgası
    /// (<see cref="License.OffBroadcastSalesEnabledAt"/>) dolu ve <see cref="OffBroadcastOptions.MinClientVersion"/>
    /// ayrıştırılabilir. Kapalı-hata: alt sürüm boş ya da bozuksa, lisans yoksa false. Salt okunur.
    /// </summary>
    public static async Task<bool> IsReadyAsync(
        LicenseDbContext db, Guid licenseId, OffBroadcastOptions options, CancellationToken ct)
    {
        if (options.ParseMinClientVersion() is null) return false;

        var license = await db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => new { l.SalesSyncMode, l.OffBroadcastSalesEnabledAt })
            .SingleOrDefaultAsync(ct);
        return license is { SalesSyncMode: SalesSyncMode.On, OffBroadcastSalesEnabledAt: not null };
    }
}
