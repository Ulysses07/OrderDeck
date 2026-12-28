using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Sync;

/// <summary>
/// Yayın dışı satışın açılış kapısı (plan 2026-12-18 D05, tasarım §6 "Eski masaüstü uyumu"). Sunucu ve panel masaüstünden
/// önce çıkar; "Ürün ekle" bir lisansta ancak bütün bilgisayarları yayın dışı oturumu tanıyan sürüme geçtikten sonra
/// açılır (<c>sales-sync off-broadcast enable</c> damgayı yazar). Böylece eski masaüstü yayın dışı oturumu hiç görmez.
/// Toplu iptal (<c>cancel-unshipped</c>) bu kapıya bakmaz: eski masaüstüyle de çalışır.
///
/// <para>Kapı kapalıyken nedeni de söylenir (<see cref="NotReadyReasonAsync"/>): panel kartı "Ürün ekle"nin altına
/// gerçek nedeni yazar. Kodlar panel sözleşmesidir; değişirse panelin cümle tablosu da değişir, bilinmeyen kodu panel
/// nötr cümleyle gösterir.</para>
/// </summary>
public static class OffBroadcastGate
{
    /// <summary>Satış senkronu On değil (lisans bulunamadıysa da): satışın yazıcısı sunucu değil.</summary>
    public const string SalesSyncOff = "sales-sync-off";

    /// <summary>
    /// <see cref="OffBroadcastOptions.MinClientVersion"/> boş ya da bozuk: yayın dışı oturumu tanıyan masaüstü sürümü
    /// henüz yazılmadı. Açılış damgası da boşken bu kod döner: alt sınır yazılmadan <c>enable</c> damgayı yazmaz.
    /// </summary>
    public const string DesktopVersionPending = "desktop-version-pending";

    /// <summary>
    /// Açılış damgası (<see cref="License.OffBroadcastSalesEnabledAt"/>) boş: <c>sales-sync off-broadcast enable</c> bu
    /// lisansta uygulanmadı. Bilgisayarların sürümü ayrıca okunmaz; onu <c>off-broadcast status</c> gösterir.
    /// </summary>
    public const string NotEnabledForLicense = "not-enabled-for-license";

    /// <summary>
    /// Lisansta "Ürün ekle" açık mı: satış senkronu On, açılış damgası
    /// (<see cref="License.OffBroadcastSalesEnabledAt"/>) dolu ve <see cref="OffBroadcastOptions.MinClientVersion"/>
    /// ayrıştırılabilir. Kapalı-hata: alt sürüm boş ya da bozuksa, lisans yoksa false. Salt okunur. Hükmü
    /// <see cref="NotReadyReasonAsync"/> verir; alt sürüm tanımsızken veritabanına gidilmez (<c>sales/state</c> kalp
    /// atışının yolu).
    /// </summary>
    public static async Task<bool> IsReadyAsync(
        LicenseDbContext db, Guid licenseId, OffBroadcastOptions options, CancellationToken ct)
    {
        if (options.ParseMinClientVersion() is null) return false;
        return await NotReadyReasonAsync(db, licenseId, options, ct) is null;
    }

    /// <summary>
    /// Kapı kapalıysa açılış sırasında İLK tutmayan koşulun kodu, açıksa null: satış senkronu On değil
    /// (<see cref="SalesSyncOff"/>), alt sürüm tanımsız (<see cref="DesktopVersionPending"/>), açılış damgası boş
    /// (<see cref="NotEnabledForLicense"/>). Salt okunur.
    /// </summary>
    public static async Task<string?> NotReadyReasonAsync(
        LicenseDbContext db, Guid licenseId, OffBroadcastOptions options, CancellationToken ct)
    {
        var license = await db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => new { l.SalesSyncMode, l.OffBroadcastSalesEnabledAt })
            .SingleOrDefaultAsync(ct);
        if (license is not { SalesSyncMode: SalesSyncMode.On }) return SalesSyncOff;
        if (options.ParseMinClientVersion() is null) return DesktopVersionPending;
        return license.OffBroadcastSalesEnabledAt is null ? NotEnabledForLicense : null;
    }
}
