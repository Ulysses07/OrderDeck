using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;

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
///   <item>Kendi işleminde (InMemory'de işlemsiz) <see cref="CustomerIdentityMerger.RepointReferencesAsync"/> (T → asıl kayıt)
///   ve tek kayıt. Taşıma projeksiyon satırına dokunmaz. Bağları birleştirici gibi yeniden kanıtlamadan taşır: düzeltme T'nin
///   o ana kadarki bağlarını R'ye karşı zaten ayırdı (<see cref="UsernameFixLinks.ReproveAsync"/>), süpürme yalnız arada T'ye
///   bağlanmış bağı bulur.</item>
/// </list>
/// Tekrarlanabilir: ikinci koşu taşınacak bir şey bulmaz, kopyanın 0'lanmış bakiye satırını yalnız damgalar. Eşzamanlı bir
/// yazımla çakışırsa (taşınan satırların jetonları: sipariş <c>SyncVersion</c>, dosya <c>Version</c>, bakiye <c>UpdatedAt</c>,
/// ödeme <c>Status</c>) kayıt bütünüyle düşer, hiçbir şey yarım yazılmaz; istisna çağırana çıkar. Uygulama
/// (<see cref="UsernameFixService"/>) commit'ten sonra bir kez hemen çağırır ve hatasını günlüğe yazar, bir kez de
/// <see cref="Delay"/> sonrasına Hangfire'a zamanlar (iş kendi DI kapsamında koşar, düşerse Hangfire yeniden dener). Günlükte
/// yalnız Id ve sayı.
/// </summary>
public sealed class UsernameFixSweepJob(
    LicenseDbContext db,
    CustomerIdResolver customerIds,
    CustomerIdentityMerger merger,
    ILogger<UsernameFixSweepJob> logger)
{
    /// <summary>Gecikmeli süpürmenin düzeltmeden sonraki süresi (spec §10, §20; karar: Claude): commit'ten hemen önce T'yi
    /// çözmüş bir yazıcının kaydına fazlasıyla yeter.</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromMinutes(5);

    /// <summary>T'nin referanslarını güncel asıl kaydına taşır (sınıf özeti).</summary>
    /// <param name="licenseId">T'nin lisansı.</param>
    /// <param name="wrongId">Düzeltilen satır (T).</param>
    /// <param name="ct">İptal.</param>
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
        try
        {
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            counts = await merger.RepointReferencesAsync(licenseId, wrongId, canonical, ct);
            await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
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
            "Geç yazım süpürmesi (lisans {LicenseId}, T {WrongId} → {CanonicalId}): {Orders} sipariş, {Shipments} kargo dosyası, {Links} uygulama bağı, {Transactions} bakiye hareketi, {Balances} bakiye, {Ibans} IBAN bağı, {Matches} eşleşme, {Conversations} WhatsApp sohbeti, {Payments} ödeme taşındı",
            licenseId, wrongId, canonical, counts.Orders, counts.Shipments, counts.Links, counts.BalanceTransactions,
            counts.Balances, counts.IbanMemories, counts.PaymentMatches, counts.WaConversations, counts.Payments);
    }
}
