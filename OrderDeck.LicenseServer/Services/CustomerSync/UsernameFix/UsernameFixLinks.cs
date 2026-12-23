using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.ShopperLinking;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// <see cref="UsernameFixLinks.ReproveAsync"/>'in sonucu (spec 2026-12-22 §12).
/// </summary>
/// <param name="BoundShopperIds">Bekleyen bağı R'ye bağlanan Shopper'lar, birer kez: commit'ten sonra dekontları türetme
/// kuralıyla yeniden yazılır (<see cref="ShopperCustomerResolver.TryRederivePaymentsAsync"/>).</param>
/// <param name="UnboundLinks">Kanıtı düşen bağların küme boşaltma anahtarları: ikinci kayıttan sonra, commit'ten önce, aynı
/// işlemde <see cref="CustomerIdentityMerger.ClearUnboundPaymentsAsync"/>'e verilir.</param>
public sealed record UsernameFixLinkResult(IReadOnlyList<Guid> BoundShopperIds, IReadOnlyList<UnboundLink> UnboundLinks);

/// <summary>
/// Yazım düzeltmede Shopper bağları (spec 2026-12-22 §12; S5 kural 5). Kural her yerde
/// <see cref="WpfCustomerLinkMatcher.PhoneProves"/>'tur: Shopper'ın OTP ile doğrulanmış telefonu R'nin düzeltmeden sonraki
/// telefonuna eşit. Desen müşteri senkronunun yeniden kanıtı (<c>LicensesWpfCustomersSyncController.ReproveLinksAsync</c>)
/// ve geriye dönük bağ eşleştirmesidir.
/// </summary>
public sealed class UsernameFixLinks(LicenseDbContext db, CustomerIdentityMerger merger)
{
    /// <summary>
    /// İki adım; kaydetmez, değişiklikler izleyicide düzeltmenin ikinci kaydını bekler.
    /// <list type="number">
    ///   <item><b>Taşınan bağlar.</b> T'den taşınan bağ veritabanında hâlâ <c>WpfCustomerId == wrongId</c> olandır, ayrılmışlar
    ///   dahil: birleştirme çekirdeği (<see cref="CustomerIdentityMerger.RepointReferencesAsync"/>) onları izleyicide R'ye
    ///   çevirdi, kimlik çözümü o örnekleri döndürür. Taşımanın okumasından sonra T'ye commit olan bağ taze örnek olarak döner,
    ///   değeri T'dir. Her biri R'ye karşı yeniden kanıtlanır, form satırı geçici kopya olmasa da (B11): kanıtlayan R'ye yazılır
    ///   (çekirdeğin taşıdığında değer zaten R'dir, arada commit olan bağ burada çevrilir, süpürmeye kalmaz); kanıtlamayan
    ///   beklemeye düşer ve müşterisini o bağdan almış dekont müşterisiz kalır
    ///   (<see cref="CustomerIdentityMerger.UnbindPaymentsAsync"/>; birleştirici onları da R'ye çevirmişti). Banka satırı
    ///   kalır. Ayrılmış bağ da boşaltılır: KVKK silmesi ayrılmış bağdan da projeksiyona ulaşır.</item>
    ///   <item><b>Bekleyen bağlar.</b> R'nin anahtarıyla ya da eski yazımın anahtarıyla (<paramref name="aliasKey"/>) R'nin
    ///   platformunda bekleyen, ayrılmamış bağ R'yi kanıtlarsa R'ye bağlanır. Geriye dönük eşleştirme yalnız itişteki Id'ler için
    ///   koşar; burada bağlanmasaydı doğru adla kayıtlı Shopper beklemede kalırdı. Eşleşme anahtarladır: Shopper adını kendi
    ///   yazdığı gibi tutar. Eski yazımla bekleyen bağ yalnız eski yazımla asıl kayıt yokken ele alınır (S5 kural 5); bu
    ///   işlemde koşul hep tutar: o anahtarın tek asıl kaydı T'ydi (kimlik indeksi) ve T kopya oluyor. Bağlarda anahtar kolonu
    ///   yoktur, adaylar lisansın R'nin platformundaki bütün bekleyen bağlarıdır: izlenmeden okunur, anahtar ve kanıt bellekte
    ///   süzülür, yalnız tutanlar Id ile izlenerek yüklenir. Kilit altında izleyici ve ikinci kaydın değişiklik taraması küçük
    ///   kalır.</item>
    /// </list>
    /// <para><b>Sıra.</b> Çekirdeğin taşımasından sonra ve düzeltmenin ikinci kaydından önce çağrılır: süzgeç bağın
    /// veritabanındaki değerine bakar, karar R'nin izlenen (yeni) telefonuna göre verilir. Kanıt kaybının okuma→kayıt penceresi
    /// açıktır: bu okumadan sonra, kesmenin kaydından önce commit olan dekont izleyicide yoktur; onu çağıranın ikinci kayıttan
    /// sonraki küme UPDATE'i yakalar (<see cref="UsernameFixLinkResult.UnboundLinks"/>).</para>
    /// </summary>
    /// <param name="licenseId">T ile R'nin lisansı.</param>
    /// <param name="wrongId">T.</param>
    /// <param name="real">İzlenen R, alanları düzeltmenin yazdığı hâliyle (telefonu T'den gelmiş olabilir); asıl kayıt.</param>
    /// <param name="aliasKey">Eski yazımın kimlik anahtarı: <c>IdentityKeyOf(T.Username)</c>.</param>
    /// <param name="ct">İptal.</param>
    public async Task<UsernameFixLinkResult> ReproveAsync(
        Guid licenseId, Guid wrongId, WpfCustomerProjection real, string aliasKey, CancellationToken ct)
    {
        var moved = await db.ShopperBroadcasterLinks
            .Where(l => l.LicenseId == licenseId && l.WpfCustomerId == wrongId)
            .Select(l => new { Link = l, l.Shopper.Phone, l.Shopper.PhoneVerifiedAt })
            .ToListAsync(ct);
        var unboundLinks = new List<UnboundLink>();
        foreach (var row in moved)
        {
            if (WpfCustomerLinkMatcher.PhoneProves(real.Phone, row.Phone, row.PhoneVerifiedAt))
            {
                // Çekirdeğin taşıdığında değer zaten R'dir; taşımanın okumasından sonra T'ye commit olan bağ burada çevrilir.
                row.Link.WpfCustomerId = real.Id;
                continue;
            }
            row.Link.WpfCustomerId = null;
            if (await merger.UnbindPaymentsAsync(row.Link, real.Id, ct) is { } unbound) unboundLinks.Add(unbound);
        }

        // Anahtar kolonu yok: adaylar izlenmeden okunur, bellekte süzülür; yalnız tutanlar izlenerek yüklenir.
        var candidates = await db.ShopperBroadcasterLinks.AsNoTracking()
            .Where(l => l.LicenseId == licenseId && l.WpfCustomerId == null && l.LeftAt == null
                        && l.Platform == real.Platform)
            .Select(l => new { l.Id, l.Username, l.Shopper.Phone, l.Shopper.PhoneVerifiedAt })
            .ToListAsync(ct);
        var proving = new List<Guid>();
        foreach (var row in candidates)
        {
            var key = WpfCustomerProjection.IdentityKeyOf(row.Username);
            if (key != real.IdentityKey && key != aliasKey) continue;
            if (!WpfCustomerLinkMatcher.PhoneProves(real.Phone, row.Phone, row.PhoneVerifiedAt)) continue;
            proving.Add(row.Id);
        }
        var boundShopperIds = new List<Guid>();
        if (proving.Count == 0) return new UsernameFixLinkResult(boundShopperIds, unboundLinks);
        foreach (var link in await db.ShopperBroadcasterLinks
                     .Where(l => proving.Contains(l.Id) && l.WpfCustomerId == null && l.LeftAt == null)
                     .ToListAsync(ct))
        {
            // İzlenen değer: bu bağlamda bağlanmış bağa dokunulmaz.
            if (link.WpfCustomerId is not null) continue;
            link.WpfCustomerId = real.Id;
            if (!boundShopperIds.Contains(link.ShopperId)) boundShopperIds.Add(link.ShopperId);
        }
        return new UsernameFixLinkResult(boundShopperIds, unboundLinks);
    }
}
