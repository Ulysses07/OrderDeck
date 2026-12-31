using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Lisans başına banka karar kilidi (S3a planı Karar 2): <c>sp_getapplock 'bank-decisions:{lisans}'</c>, işlem sahipli
/// (<see cref="SalesCommandLock"/>; commit ya da geri alma bırakır, elle bırakma yok). <c>Decision</c> yazan her yol
/// (değerlendirme, <c>Unmatched → Awaiting</c>, decline/dismiss/restore) satırı izleyerek, açık işlemde ve bu kaynağı
/// <b>paylaşımlı</b> alarak yazar: karar yazarları birbirini beklemez, aynı satırda hakem satır jetonudur. Gölge sıfırlaması
/// (kimlik değişimi) aynı kaynağı <b>özel</b> alır; denetim, yükleme ve silme aynı işlemde koşar. Böylece S2b'nin üç deliği
/// kapanır: denetimle yükleme arasında commit olan karar, yüklemeden sonra doğup kaskadla jetonsuz silinen satır ve RCSI'da
/// görünmeyen uçuştaki karar (sıfırlama onun işlemi bitene dek bekler, sonra denetim kararı görür).
/// <para>Yazım düzeltmesi ve geç yazım süpürmesi karar yazmaz ama aynı kaynağı paylaşımlı, işlemlerinin ilk kilidi olarak
/// (müşteri kilidinden önce) alır: KVKK silmesinin özel kilidiyle serileşirler (bütün dal düzeltmesi W8A madde 1; sıra
/// <see cref="SalesCommandLock.CustomerResource"/>'ta). Zaman aşımları kendi bütçeleriyle <see cref="SalesCommandRejection"/>'dır.
/// Kabul edilen bedel: silme özel kilitte kuyruktayken düzeltmenin ya da süpürmenin paylaşımlı tutma süresi boyunca o lisansın
/// banka karar yazarları da bekler (<c>sp_getapplock</c> istekleri sırayla verir); seyrek ve bütçeli olduğu için kabul.</para>
/// <para>Seçilmeyenler: <c>ObifinConnections</c> satırını kilitlemek (çekim her turda yazar), <c>UPDLOCK, HOLDLOCK</c> aralığı
/// (<c>Payments (LicenseId, Source)</c> indeksi yok) ve yalnız <c>READCOMMITTEDLOCK</c> (okumadan sonra doğan satırı görmez).</para>
/// <para>Zaman aşımı, iptal ya da kilitlenme kurbanı <see cref="BankDecisionBusyException"/>'dır (içinde
/// <see cref="SalesCommandRejection"/>): değerlendirme bir kez yeniden dener, uçlar 409 döner (Karar 3). InMemory'de işlem ve
/// kilit yoktur, yardımcı hiçbir şey yapmaz; etkisi gerçek SQL Server'da sınanır.</para>
/// </summary>
public static class BankDecisionAppLock
{
    /// <summary>Lisansın karar kilidinin adı.</summary>
    public static string Resource(Guid licenseId) => $"bank-decisions:{licenseId:N}";

    /// <summary>Karar yazarlarının paylaşımlı kilidi; bekleme sınırı <see cref="SalesCommandLock.DefaultTimeout"/>.</summary>
    /// <exception cref="BankDecisionBusyException">Kilit süresinde alınamadı (özel kilit tutuluyor).</exception>
    public static Task AcquireSharedAsync(LicenseDbContext db, Guid licenseId, CancellationToken ct) =>
        AcquireAsync(db, licenseId, SalesCommandLock.DefaultTimeout, SalesCommandLock.SharedMode, ct);

    /// <summary>Gölge sıfırlamasının özel kilidi: uçuştaki karar yazımlarının işlemlerini bekler.</summary>
    /// <exception cref="BankDecisionBusyException">Kilit <paramref name="timeout"/> içinde alınamadı.</exception>
    public static Task AcquireExclusiveAsync(LicenseDbContext db, Guid licenseId, TimeSpan timeout, CancellationToken ct) =>
        AcquireAsync(db, licenseId, timeout, SalesCommandLock.ExclusiveMode, ct);

    private static async Task AcquireAsync(LicenseDbContext db, Guid licenseId, TimeSpan timeout, string lockMode,
        CancellationToken ct)
    {
        try
        {
            await SalesCommandLock.AcquireAsync(db, Resource(licenseId), timeout, ct, lockMode);
        }
        catch (SalesCommandRejection rejection)
        {
            throw new BankDecisionBusyException(rejection);
        }
    }
}

/// <summary>Lisansın banka karar kilidi süresinde alınamadı (<see cref="BankDecisionAppLock"/>; zaman aşımı, iptal ya da
/// kilitlenme kurbanı). İç istisna <see cref="SalesCommandRejection"/>'dır. Hiçbir şey yazılmamıştır; çağıran işlemi geri
/// alır.</summary>
public sealed class BankDecisionBusyException(SalesCommandRejection inner)
    : Exception("Lisansın banka karar kilidi alınamadı: başka bir karar yazımı ya da gölge sıfırlaması sürüyor.", inner);
