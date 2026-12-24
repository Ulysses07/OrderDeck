using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmesinin geç yazım süpürmesi (spec 2026-12-22 §10 "Geç yazım süpürmesi"; plan Görev 8). Kilit almayan bir
/// yazıcı T'yi düzeltmenin commit'inden önce asıl kayıt diye çözüp yazdıysa yazımı kopyada kalabilir: kayıt düzeltmenin
/// referans taşımasının okumasından sonra commit olduysa taşıma onu görmedi, düzeltmenin commit'inden sonra geldiyse hiç
/// görmez. Örnek panelin Bakiye Ekle'si (<c>manual-adjustment</c>, uygulama kilidi almaz): T'nin bakiye satırı yokken yeni
/// satır açar, ekleme jetonla korunmaz ve yeniden denemenin asıl kayıt çözümü
/// (<c>PanelCustomerBalanceController.ApplyTransactionAsync</c>) hiç devreye girmez. Süpürme T'nin referanslarını yeniden
/// taşır:
/// <list type="number">
///   <item>İzleyici temizlenir: aynı bağlamın izlediği bayat örnekler kimlik çözümüyle geri dönmesin.</item>
///   <item>T'nin güncel asıl kaydı zincirle çözülür (<see cref="CustomerIdResolver"/>): R sonradan başka bir kayda birleştiyse
///   onun asıl kaydı. T kopya değilse (asıl kayıt, bilinmeyen ya da başka lisansın Id'si) hiçbir şey yazılmaz.</item>
///   <item>Kendi işleminde (InMemory'de işlemsiz ve kilitsiz), ilk iş olarak, okumalardan önce lisansın banka karar kilidi
///   (<see cref="BankDecisionAppLock.Resource"/>) PAYLAŞIMLI, sonra asıl kaydın müşteri kilidi
///   (<see cref="SalesCommandLock.CustomerResource"/>) ÖZEL kipte alınır; ikisinin de bütçesi düzeltmeninkidir
///   (<see cref="CustomerUsernameFixOptions.LockTimeout"/>). İşlemin uygulama kilitleri yalnız bunlardır ve sıraları düzeltmeninkiyle
///   aynıdır: kilitlenme döngüsü doğmaz (sıra <see cref="SalesCommandLock.CustomerResource"/>'ta). Karar kilidi KVKK silmesiyle
///   (aynı kaynağı özel tutar) serileşir: süpürmenin T'den taşıdıkları silmenin okuması ile kaydı arasına düşmez (bütün dal
///   düzeltmesi W8A madde 1). Müşteri kilidiyle süpürme asıl kaydın telefonunu değiştiren itişle (paylaşımlı kilit), aynı kaydı
///   yazan düzeltmeyle (özel) ve ödeme isteğinin <c>begin</c>'i ile geri doldurmasıyla (paylaşımlı) serileşir: bağı, onu yazdığı
///   anda commit edilmiş telefona karşı kanıtlar. Kilidi tutan itiş commit edene dek süpürme bekler; süpürme kilidi tutarken de
///   hiçbir itiş asıl kaydın telefonunu değiştiremez. İki kilidin zaman aşımında
///   <see cref="SalesCommandRejection"/> çağırana çıkar, işlem geri alınır: hemen süpürmede uygulama günlüğe yazar,
///   zamanlanmış işi Hangfire yeniden dener. Ardından <see cref="CustomerIdentityMerger.RepointReferencesAsync"/>
///   (T → asıl kayıt). Taşıma projeksiyon satırına dokunmaz.</item>
///   <item>Taşınan Shopper bağları asıl kaydın güncel (kaydedilmiş) telefonuna karşı yeniden kanıtlanır, düzeltmenin kuralıyla
///   (<see cref="UsernameFixLinks.ReproveMovedAsync"/>; spec §12, B11): arada T'ye bağlanmış bağ T'nin telefonuyla kanıtlanmıştı,
///   R'nin telefonu o zamandan beri değişmiş olabilir. Kanıtlamayan bağ beklemeye düşer, müşterisini ondan almış dekont
///   müşterisiz kalır; kayıttan sonra, aynı işlemde küme UPDATE'i okumadan sonra gelen dekontu da boşaltır
///   (<see cref="CustomerIdentityMerger.ClearUnboundPaymentsAsync"/>).</item>
///   <item>Tek kayıt; commit'ten önce, aynı işlemde hedef yeniden çözülür. Hedef artık asıl kayıt değilse (çözümden sonra,
///   kilitten önce ya da kilidi beklerken başka bir kayda birleşti ya da zincir <see cref="CustomerIdResolver.MaxHops"/>'u
///   aştı ve çözüm bir kopyada durdu) iş atar, işlem geri alınır: geç yazımlar kopyaya yazılmaz, T'de kalır. Yeni asıl
///   kaydın kilidi aynı işlemde alınmaz (ikinci kilit sırayı bozardı): iş sonraki tura kalır. Zamanlanmış koşuyu Hangfire taze
///   çözümle yeniden dener; hemen koşunun hatasını uygulama günlüğe yazar ve zamanlanmış iş onu tekrarlar.</item>
/// </list>
/// Tekrarlanabilir: ikinci koşu taşınacak bir şey bulmaz, kopyanın 0'lanmış bakiye satırını yalnız damgalar. Eşzamanlı bir
/// yazımla çakışırsa (taşınan satırların jetonları: sipariş <c>SyncVersion</c>, dosya <c>Version</c>, bakiye <c>UpdatedAt</c>,
/// ödeme <c>Status</c>) kayıt bütünüyle düşer, hiçbir şey yarım yazılmaz; istisna çağırana çıkar. Uygulama
/// (<see cref="UsernameFixService"/>) commit'ten sonra işi önce <see cref="Delay"/> sonrasına Hangfire'a zamanlar (iş kendi DI
/// kapsamında koşar), sonra bir kez hemen çağırır ve hatasını günlüğe yazar.
/// <para><b>Tekrar sayısı</b> (spec §20, kurucu kararı): zamanlanmış iş düşerse Hangfire üç kez yeniden dener, sonra iş
/// başarısız olur (<see cref="AttemptsExceededAction.Fail"/>). İş idempotenttir, düşüşü jeton çakışması ya da arada birleşen
/// hedeftir; ikisi de birkaç denemede çözülür. Hangfire'ın küresel varsayılanı (10 deneme, saatlere yayılan) bilinçli olarak
/// kullanılmaz. Günlükte yalnız Id ve sayı.</para>
/// </summary>
[AutomaticRetry(Attempts = 3, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
public sealed class UsernameFixSweepJob(
    LicenseDbContext db,
    CustomerIdResolver customerIds,
    CustomerIdentityMerger merger,
    UsernameFixLinks links,
    IOptionsMonitor<CustomerUsernameFixOptions> options,
    ILogger<UsernameFixSweepJob> logger)
{
    /// <summary>Gecikmeli süpürmenin düzeltmeden sonraki süresi (spec §10, §20; karar: Claude): commit'ten hemen önce T'yi
    /// çözmüş bir yazıcının kaydına fazlasıyla yeter.</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromMinutes(5);

    /// <summary>T'nin referanslarını güncel asıl kaydına taşır (sınıf özeti).</summary>
    /// <param name="licenseId">T'nin lisansı.</param>
    /// <param name="wrongId">Düzeltilen satır (T).</param>
    /// <param name="ct">İptal.</param>
    /// <exception cref="InvalidOperationException">Hedef commit'ten önce asıl kayıt değil; işlem geri alındı.</exception>
    /// <exception cref="SalesCommandRejection">Lisansın karar kilidi ya da asıl kaydın müşteri kilidi süresinde alınamadı;
    /// işlem geri alındı.</exception>
    public async Task RunAsync(Guid licenseId, Guid wrongId, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var canonical = await customerIds.CanonicalOfAsync(licenseId, wrongId, ct);
        if (canonical == wrongId)
        {
            logger.LogInformation(
                "Geç yazım süpürmesi atlandı: T {WrongId} lisans {LicenseId} içinde kopya değil", wrongId, licenseId);
            return;
        }

        CustomerIdentityMerger.RepointCounts counts;
        int unbound;
        try
        {
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            var lockTimeout = options.CurrentValue.LockTimeout;
            await SalesCommandLock.AcquireAsync(db, BankDecisionAppLock.Resource(licenseId), lockTimeout, ct,
                SalesCommandLock.SharedMode);
            await SalesCommandLock.AcquireCustomersAsync(
                db, licenseId, [canonical], lockTimeout, ct, SalesCommandLock.ExclusiveMode);
            counts = await merger.RepointReferencesAsync(licenseId, wrongId, canonical, ct);
            // Kaydedilmiş telefon: bağı yeniden kanıtlayan, asıl kaydın şimdiki hâlidir (kopya süzgeci aşılır: zincir adım
            // sınırında bir kopyada durduysa da okunur, aşağıdaki denetim onu reddeder).
            var target = await db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(p => p.LicenseId == licenseId && p.Id == canonical, ct);
            var unboundLinks = await links.ReproveMovedAsync(licenseId, wrongId, target, ct);
            await db.SaveChangesAsync(ct);
            await merger.ClearUnboundPaymentsAsync(unboundLinks, ct);
            if (await customerIds.CanonicalOfAsync(licenseId, canonical, ct) != canonical)
                throw new InvalidOperationException(
                    $"Geç yazım süpürmesinin hedefi {canonical} commit'ten önce asıl kayıt değil (lisans {licenseId}, T {wrongId}); işlem geri alındı");
            if (transaction is not null) await transaction.CommitAsync(ct);
            unbound = unboundLinks.Count;
        }
        finally
        {
            // Düşen koşunun yarım izleri aynı bağlamın sonraki bir kaydıyla diske inmesin; başarıda da bağlam boş kalır.
            db.ChangeTracker.Clear();
        }

        if (counts.Orders + counts.Shipments + counts.Links + counts.BalanceTransactions + counts.Balances
            + counts.IbanMemories + counts.PaymentMatches + counts.WaConversations + counts.Payments == 0)
        {
            logger.LogDebug(
                "Geç yazım süpürmesi (lisans {LicenseId}, T {WrongId} → {CanonicalId}): taşınacak bir şey yok",
                licenseId, wrongId, canonical);
            return;
        }
        logger.LogInformation(
            "Geç yazım süpürmesi (lisans {LicenseId}, T {WrongId} → {CanonicalId}): {Orders} sipariş, {Shipments} kargo dosyası, {Links} uygulama bağı ({Unbound} asıl kaydı kanıtlamadı, beklemeye alındı), {Transactions} bakiye hareketi, {Balances} bakiye, {Ibans} IBAN bağı, {Matches} eşleşme, {Conversations} WhatsApp sohbeti, {Payments} ödeme taşındı",
            licenseId, wrongId, canonical, counts.Orders, counts.Shipments, counts.Links, unbound, counts.BalanceTransactions,
            counts.Balances, counts.IbanMemories, counts.PaymentMatches, counts.WaConversations, counts.Payments);
    }
}
