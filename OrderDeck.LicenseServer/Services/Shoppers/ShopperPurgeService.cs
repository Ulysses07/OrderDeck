using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.ShopperLinking;
using OrderDeck.LicenseServer.Services.ShopperPayments;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Services.Shoppers;

/// <summary>Purge sonucunun özeti; admin paneline ve audit log'a gider.</summary>
public sealed record ShopperPurgeResult(
    int PaymentsScrubbed,
    int PdfsDeleted,
    int ProjectionsScrubbed,
    int DependentRowsDeleted,
    int PdfsPending,
    int BankTransactionsScrubbed = 0,
    int PaymentCustomersCleared = 0,
    int DecisionEventsCleared = 0)
{
    /// <summary>
    /// Kovadaki her nesne gerçekten silindi mi. <c>false</c> ise silme
    /// KAPANMAMIŞ demektir; yönetim ekranı bunu toplam başarı gibi
    /// göstermemeli.
    /// </summary>
    public bool FullyCompleted => PdfsPending == 0;

    public string ToNote()
    {
        var note =
            $"{PaymentsScrubbed} ödeme temizlendi, {PdfsDeleted} dekont silindi, "
            + $"{ProjectionsScrubbed} yayıncı kopyası temizlendi, "
            + $"{DependentRowsDeleted} bağlı satır silindi.";
        if (BankTransactionsScrubbed > 0)
            note += $" {BankTransactionsScrubbed} banka hareketinin açıklaması, gönderen adı ve ham kaydı silindi.";
        if (PaymentCustomersCleared > 0)
            note += $" Shopper'sız ya da başka shopper'a ait {PaymentCustomersCleared} ödemenin müşteri bağı boşaltıldı.";
        if (DecisionEventsCleared > 0)
            note += $" {DecisionEventsCleared} banka karar olayının müşteri alanı boşaltıldı.";
        if (PdfsPending > 0)
            note += $" {PdfsPending} dekont depodan silinemedi, "
                + "temizlik kuyruğunda yeniden denenecek.";
        return note;
    }
}

/// <summary>
/// Shopper'ın kişisel verisini kalıcı olarak siler. Admin panelinden ELLE
/// tetiklenir — zamanlanmış iş yok, silme kararı her zaman bir insanın.
///
/// İzlenen kural, <c>AdminCustomersController.Purge</c> ile aynı: bağlı
/// satırlar silinir, ana satır anonimleştirilerek BIRAKILIR. Shopper satırının
/// silinmemesinin sebebi <c>Payment.ShopperId</c> — ödeme kayıtları mali kayıt
/// olarak duruyor ve hangi kişiye ait olduğunu gösteren bağ kopmamalı; bağ
/// kopsa ödeme itirazında kaydı kimseye bağlayamayız.
///
/// Ödemelerde SİLİNMEYENLER ve gerekçesi: <c>PdfHash</c> ve
/// <c>MetadataHash</c>. Bunlar mükerrer dekont dedektörünün tek dayanağı
/// (bkz. <c>ShopperPaymentSubmissionService</c> adım 5-7); silinirlerse aynı
/// dekont yeniden yüklenip kabul edilebilir hale gelir — üstelik başka bir
/// yayıncıya karşı da. Tek yönlü özet oldukları için kimliğe geri
/// döndürülemezler; tutmanın meşru menfaati sahtekârlık önleme.
///
/// <para>Depodaki dosyalar silindikten sonra DB evresi ilişkisel sağlayıcıda açık işlemde, dokunduğu lisansların banka karar
/// kilidi sırayla ÖZEL alınarak koşar (S4 planı Karar 2; ayrıntı <see cref="PurgeAsync(Guid, string, Guid?, CancellationToken)"/>
/// içinde): silme ile karar yazımı sıraya girer. Kilit alınamazsa <see cref="BankDecisionExclusiveBusyException"/>, hiçbir satır
/// yazılmaz. InMemory'de işlem ve kilit yoktur.</para>
///
/// <para>Sözleşme (çağıran): silme çağıranın bağlamını paylaşır. Baştan denemede ve düşüşte silmenin izleyicide bıraktığı girdiler
/// ayrılır; çağrıdan önce izlenen girdiler silmenin dokunmadığı türdeyse korunur (silme talepleri sayfasının talep satırı: işlendi
/// yazımı silmeden sonra kaydedilir), silmenin türündeyse korunmaz (bayat örnek). Ayrıntı <c>PurgeAsync</c>'in açıklamasında.</para>
/// </summary>
public sealed class ShopperPurgeService
{
    private readonly LicenseDbContext _db;
    private readonly IShopperPaymentStorage _storage;
    private readonly SalesSyncOptions _salesSync;
    private readonly ILogger<ShopperPurgeService> _log;

    public ShopperPurgeService(
        LicenseDbContext db,
        IShopperPaymentStorage storage,
        IOptions<SalesSyncOptions> salesSync,
        ILogger<ShopperPurgeService> log)
    {
        _db = db;
        _storage = storage;
        _salesSync = salesSync.Value;
        _log = log;
    }

    /// <summary>Lisansların karar kilidini özel alma sınırı (S4 planı Karar 2); aşılırsa
    /// <see cref="BankDecisionExclusiveBusyException"/>, hiçbir satır yazılmaz.</summary>
    public TimeSpan DecisionLockTimeout { get; set; } = BankDecisionExclusiveLock.DefaultTimeout;

    /// <summary>Test kancası: ilk lisans kilidi alındıktan hemen sonra o lisansın Id'siyle çağrılır. Üretimde null.</summary>
    public Func<Guid, CancellationToken, Task>? AfterFirstLockForTest { get; set; }

    /// <summary>Kilitten sonra ilk kez görülen dekont dosyasının temizlik kuyruğu satırındaki hata metni (yeni anahtar kuralı: dosya
    /// bu koşunun depo adımında yoktu, <see cref="OrphanedMediaCleanupJob"/> siler).</summary>
    public const string FoundAfterLockError = "kilitten sonra bulundu";

    /// <summary>İmha kaydının ölçütü (<see cref="DataDestructionRecord.Criterion"/>).</summary>
    public const string PurgeCriterion = "silme talebi";

    /// <summary>Depodan silinen dekont nesnesinin imha kaydı hedefi; geciken silme (<see cref="OrphanedMediaCleanupJob"/>) da
    /// aynısını yazar.</summary>
    public const string MediaTarget = "ShopperPaymentMedia";

    /// <summary>Ödeme denetimindeki istemci parmak izinin imha kaydı hedefi. 90 günlük güvenlik saklama işi
    /// (<c>SecurityDataRetentionJob</c>) da bunu yazmalı: aynı sütunun imhası tek hedef adıyla gruplansın (kayıt kuralı: hedef =
    /// çoğul DbSet adı + sütunlar).</summary>
    public const string SubmissionAuditFingerprintTarget = "PaymentSubmissionAudits.IpAddress+UserAgent";

    /// <summary>Ödeme denetimindeki dekont tam metninin (<see cref="PaymentSubmissionAudit.ParserRawText"/>) imha kaydı hedefi;
    /// güvenlik saklama işi (<c>SecurityDataRetentionJob</c>, kendi süresiyle) de bunu yazar (KVKK K22).</summary>
    public const string SubmissionAuditRawTextTarget = "PaymentSubmissionAudits.ParserRawText";

    /// <summary>Yalnız müşteri kaydıyla (<see cref="Payment.WpfCustomerId"/>) bulunan ödemede, shopper'sız banka satırında ya da
    /// başka bir shopper'ın dekontunda, boşaltılan müşteri bağının imha kaydı hedefi (S4 planı Karar 8 (i), (ii)). Ad, dosya ve
    /// shopper bağı o satırlarda kalır.</summary>
    public const string PaymentCustomerTarget = "Payments.WpfCustomerId";

    // Banka hedefleri banka veri talebi aracıyla ortak (BankSubjectScrub): aynı sütunun imhası tek hedef adıyla.
    private const string IbanMemoryTarget = BankSubjectScrub.IbanMemoryTarget;
    private const string TransactionTextTarget = BankSubjectScrub.TransactionTextTarget;
    private const string PurgedName = "[Silindi]";

    /// <summary>Yapanı ve talebi verilmeyen silme: imha kaydına <see cref="DataDestruction.AdminActor"/> yazılır (silme her zaman
    /// bir yöneticinin kararıdır; kim olduğu talebin <c>HandledBy</c>'ında ve denetim satırında).</summary>
    public Task<ShopperPurgeResult?> PurgeAsync(Guid shopperId, CancellationToken ct)
        => PurgeAsync(shopperId, DataDestruction.AdminActor, null, ct);

    /// <param name="actor">İmha kaydının yapanı: silmeyi işleyen yöneticinin takma kimliği
    /// (<see cref="DataDestruction.ActorOf"/>), kullanıcı adı değil (KVKK Ö-14).</param>
    /// <param name="requestId">Silmeyi doğuran <see cref="ShopperDeletionRequest"/>'in kimliği; imha kaydına yazılır (KVKK Ö-13:
    /// süresiz kayıt başvuruya birleştirme olmadan bağlanır).</param>
    /// <remarks>
    /// <b>Çağıranın izleyicisi</b> (kontrolcü kararı 28): silme çağıranın bağlamını kullanır ve başarıda çağıranın bekleyen
    /// yazımlarını da kendi kaydıyla yazar. Baştan denemede ve düşüşte (<see cref="BankDecisionExclusiveBusyException"/>) silmenin
    /// izleyicide bıraktığı her girdi ayrılır; çağrıdan ÖNCE izlenen girdiler yalnız silmenin dokunmadığı türdeyse
    /// (<see cref="PurgeEntityTypes"/> dışında ve bu denemede silmenin izlemediği türde) olduğu hâliyle korunur. Silme talepleri
    /// sayfası talebi aynı bağlamda izleyerek okur, silmeden sonra işlenmiş yazar ve kaydeder; baştan deneme onu ayırsaydı yazım
    /// kaydedilmez, talep bekleyende kalır, KVKK kanıtı olan not kaybolurdu. Silmenin türündeki önceden izlenen girdi (ör. çağıranın
    /// okuduğu shopper) korunmaz: ilk deneme onu boşaltmış olabilir, taze okuma kimlik çözümlemesiyle o bayat örneği döndürürdü.
    /// Korunan girdi silmenin türlerine gezinti taşımamalı (ayrılan örneği EF yeniden ekler).
    /// </remarks>
    public async Task<ShopperPurgeResult?> PurgeAsync(Guid shopperId, string actor, Guid? requestId, CancellationToken ct)
    {
        // Çağıranın girdileri, silme hiçbir şey okumadan önce (kontrolcü kararı 28; özetin "Çağıranın izleyicisi").
        var callerEntries = _db.ChangeTracker.Entries().Select(e => e.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
        var shopper = await _db.Shoppers.FirstOrDefaultAsync(s => s.Id == shopperId, ct);
        if (shopper is null) return null;

        var now = DateTimeOffset.UtcNow;

        // 0. Kişinin müşteri kayıtları: adım 3'ün projeksiyon anahtarları ve 3b'nin arama kümesi (kurallar ReadScopeAsync'te, adım
        //    3'te ve 3b'de). Depodan silmeden ÖNCE okunur: shopper'sız dekont (Karar 8 (iii)) müşteri kaydıyla bulunur ve dosyası 1.
        //    adımda silinir. Kilitten önceki okumalar (S4 planı Görev 7) izlemesizdir ve yalnız Id, lisans ve anahtar alır: kilit
        //    kümesini ve R2 hedeflerini verir. Kilitten SONRA hepsi yeniden okunur; kilitten önce izlenen satır kilitten sonraki izleyen
        //    sorguda kimlik çözümlemesiyle bayat örnek olarak dönerdi. İzlenenler yalnız shopper, kendi ödemeleri (kilitten sonra
        //    tazelenir) ve R2 adımının yazdığı kuyruk satırları.
        var scope = await ReadScopeAsync(shopper, ct);

        // 1. R2'deki dekont PDF'leri. Satırdaki anahtarı boşaltmadan ÖNCE
        //    silinmeli; sıra ters olsaydı nesneye giden tek referansı
        //    kaybeder, kovada yetim bırakırdık. Karar kilidinden ve işlemden ÖNCE (S4 planı Karar 2): HTTP sırasında işlem ve kilit
        //    tutulmaz. Kilit beklenirken doğan dekont ve kilitten sonra ilk kez görülen dosya yeni anahtar kuralıyla kuyruğa girer
        //    (ScrubPaymentAsync).
        var payments = await _db.Payments
            .Where(p => p.ShopperId == shopperId)
            .ToListAsync(ct);
        // Yalnız müşteri kaydıyla bulunanlar (S4 planı Karar 8; tasarım §12, §2 madde 3): shopper'sız dekont (iii) silinen kişinin
        // kendi dekontudur, 2. adımın bütün kuralını (dosyası dahil) alır; shopper'sız banka satırı (i) ve başka shopper'ın
        // ödemesi (ii) yalnız müşteri bağını kaybeder (adım 2b). Burada izlemesiz, yalnız anahtar ve lisans.
        var customerPayments = await CustomerPaymentKeysAsync(shopperId, scope.PurgedCustomers, ct);
        var paymentKeys = payments.Select(p => (p.Id, p.LicenseId, p.MediaObjectKey))
            .Concat(customerPayments.Where(p => p.LegacyReceipt).Select(p => (p.Id, p.LicenseId, p.MediaObjectKey)))
            .ToList();

        // R4-05: önceki purge'de silinemeyip kuyruğa alınmış anahtarlar da bu
        // tura dahil. Eskiden niyet yalnız log'a yazılıyordu; ödemedeki anahtar
        // koşulsuz boşaltıldığı için purge tekrarlansa bile silinecek bir şey
        // kalmıyordu — nesne kovada süresiz duruyordu.
        var queued = await _db.OrphanedMediaObjects
            .Where(o => o.ShopperId == shopperId && o.DeletedAt == null)
            .ToListAsync(ct);

        var targets = new Dictionary<string, (Guid? PaymentId, OrphanedMediaObject? Row)>(
            StringComparer.Ordinal);
        foreach (var (id, _, key) in paymentKeys.Where(p => p.MediaObjectKey is not null))
            targets[key!] = (id, null);
        foreach (var o in queued)
            targets[o.ObjectKey] = (
                targets.TryGetValue(o.ObjectKey, out var t) ? t.PaymentId ?? o.PaymentId : o.PaymentId,
                o);
        var licenseOfPayment = paymentKeys.ToDictionary(p => p.Id, p => p.LicenseId);

        var r2 = new R2Outcome();
        foreach (var (key, target) in targets)
        {
            var row = target.Row;
            try
            {
                await _storage.DeleteAsync(key, ct);
                r2.Deleted.Add(key);
                // Silinen her nesnenin lisansı (ödemesinden; ödemesi bilinmeyen kuyruk satırında null): imha kaydı lisans başına.
                r2.DeletedLicenses.Add(target.PaymentId is { } paymentId
                    && licenseOfPayment.TryGetValue(paymentId, out var paymentLicense) ? paymentLicense : null);
                if (row is not null)
                {
                    row.AttemptCount++;
                    row.LastAttemptAt = now;
                    row.LastError = null;
                    row.DeletedAt = now;   // gerçek silme onayı
                }
            }
            catch (Exception ex)
            {
                // Tek bir nesnenin silinememesi tüm purge'ü durdurmamalı;
                // kalan kişisel veriyi temizlemek daha acil. Ama niyet
                // kaybolmamalı: anahtar sınırlı erişimli temizlik kuyruğunda
                // yaşamaya devam ediyor ve OrphanedMediaCleanupJob yeniden
                // deniyor.
                _log.LogError(ex,
                    "[ShopperPurge] R2 nesnesi silinemedi: {Key} (shopper {ShopperId})",
                    key, shopperId);

                if (row is null)
                {
                    row = new OrphanedMediaObject
                    {
                        Id = Guid.NewGuid(),
                        ObjectKey = key,
                        ShopperId = shopperId,
                        PaymentId = target.PaymentId,
                        CreatedAt = now,
                    };
                    _db.OrphanedMediaObjects.Add(row);
                }
                row.AttemptCount++;
                row.LastAttemptAt = now;
                row.LastError = OrphanedMedia.TruncateError(ex.Message);
                r2.Failed.Add(key);
                if (row.PaymentId is { } pendingPayment) r2.PendingPaymentIds.Add(pendingPayment);
            }
        }
        // R2 adımının izleyicideki girdileri (yeni kuyruk satırları, DeletedAt'i ya da hatası yazılmış kuyruk satırları): baştan
        // denemede izleyicide kalan tek girdiler bunlardır (DetachAllExcept), R2 adımı tekrarlanmaz.
        var r2Entries = _db.ChangeTracker.Entries<OrphanedMediaObject>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified)
            .Select(e => e.Entity)
            .ToHashSet();

        // Karar kilidi (S4 planı Karar 2; tasarım §15 S4 satırı, S3a planı Karar 20): DB evresi ilişkisel sağlayıcıda açık işlemde
        // koşar ve dokunduğu lisansların karar kilidini (BankDecisionAppLock) lisans Id sırasıyla, tek tek ÖZEL alır. Karar yazarları
        // aynı kaynağı paylaşımlı alır: uçuştaki yazım biter ve silme onun satırını, bağını, ödemesini ve olayını görür; sonraki yazar
        // kilitten sonra okur (karar iskeleti, Karar 3) ve silmenin commit'ini görür (PurgedAt, silinmiş bağ, boş açıklama). Yazım
        // düzeltmesi ve geç yazım süpürmesi de aynı kaynağı paylaşımlı, müşteri kilidinden önce alır (bütün dal düzeltmesi W8A
        // madde 1; SalesCommandLock.CustomerResource): düzeltmenin R'ye yazdığı alanlar ve T'den taşıdığı başvurular silmenin okuması
        // ile kaydı arasına düşmez; silme ya onları kilitten sonra okur ya da düzeltme silmeden sonra okur ve reddedilir. Sıralı
        // alım iki silmeyi birbirine kilitlemez. Kilit R2'den sonra, satır okumalarından önce: kilit beklenirken satır kilidi
        // tutulmaz. Lisans kümesi = bağlantıların lisansları ∪ ödemelerin lisansları; kilitten sonra yeniden hesaplanır.
        // Kilitlenmemiş bir lisans çıkarsa, işlem kilitlenme kurbanı olursa (1205; S3b "Bilinen kalıntılar": aynı shopper'ın
        // kesmesiyle döngü) ya da kayıt projeksiyonun jetonunda düşerse (IsProjectionConflict: okunan asıl kayıt arada kopyaya
        // döndü) işlem geri alınır, izleyici R2 adımının girdileri dışında ayrılır ve bir kez baştan denenir (R2 adımı
        // tekrarlanmaz); ikincide meşgul iletisi (BankDecisionExclusiveBusyException). Kilit süresinde alınamazsa da aynı ileti,
        // hiçbir satır yazılmaz; silme yeniden uygulanabilir (R2'de silinmiş nesne çakışma düşüşüyle aynı durumdur).
        var lockSet = scope.Links.Select(l => l.LicenseId)
            .Concat(payments.Select(p => p.LicenseId))
            .Concat(customerPayments.Select(p => p.LicenseId))
            .ToHashSet();
        var relational = _db.Database.IsRelational();
        for (var attempt = 1; ; attempt++)
        {
            await using var transaction = relational ? await _db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                if (transaction is not null) await AcquireLocksAsync(lockSet, ct);
                // Kilitten sonra yeniden: ilk okumanın izlediği shopper ve ödemeler tazelenir (arada silinen ayrılır); izleyerek
                // yeniden sorgu onları tazelemezdi (kimlik çözümlemesi). Baştan denemede izleyici ayrıldı, taze okunur.
                Shopper? current = shopper;
                if (attempt == 1)
                {
                    await _db.Entry(shopper).ReloadAsync(ct);
                    if (_db.Entry(shopper).State == EntityState.Detached) current = null;
                    foreach (var p in payments) await _db.Entry(p).ReloadAsync(ct);
                }
                else
                {
                    current = await _db.Shoppers.FirstOrDefaultAsync(s => s.Id == shopperId, ct);
                }
                if (current is null) return null;
                var result = await PurgeLockedAsync(current, transaction is null ? null : lockSet, r2.ForAttempt(shopperId, now),
                    actor, requestId, now, ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
                return result;
            }
            catch (BankDecisionExclusiveBusyException)
            {
                _log.LogWarning(
                    "[ShopperPurge] Lisansların karar kilidi {Timeout} içinde alınamadı; işlem yapılmadı (lisanslar {LicenseIds})",
                    DecisionLockTimeout, string.Join(",", lockSet.OrderBy(id => id)));
                // Düşen silme izleyicide iz bırakmaz (R2 adımının girdileri dahil): kapsamın sonraki bir kaydı onu yazmasın. Çağıranın
                // silmenin dokunmadığı türdeki girdileri kalır (özetin "Çağıranın izleyicisi"); sayfa iletiyi gösterip döner.
                DetachExcept(NoR2Entries, callerEntries);
                throw;
            }
            catch (RetriedSaveConflictException conflict)
            {
                // Kontrolcü kararı 33: kaydın yeniden denemesi de jetonda düştü (SaveAsync). İşlem geri alınır (using); düşen silme
                // izleyicide iz bırakmaz, çağıranın silmenin dokunmadığı türdeki girdileri kalır (kontrolcü kararı 28). Sayfa meşgul
                // iletisini gösterir, talep açık kalır (ham istisna 500 olurdu).
                DetachExcept(NoR2Entries, callerEntries);
                _log.LogWarning(
                    "[ShopperPurge] Silmenin kaydı yeniden denemede de eşzamanlı bir yazıyla çakıştı ({ErrorType}); işlem yapılmadı "
                    + "(shopper {ShopperId})", conflict.InnerException?.GetType().Name, shopperId);
                throw new BankDecisionExclusiveBusyException(BankDecisionExclusiveLock.BusyMessage);
            }
            catch (Exception ex) when (transaction is not null && !ct.IsCancellationRequested
                && (ex is UnlockedLicensesException || PersonBalance.IsDeadlock(ex) || IsProjectionConflict(ex)))
            {
                if (ex is UnlockedLicensesException unlocked) lockSet.UnionWith(unlocked.Licenses);
                if (attempt == 2)
                {
                    DetachExcept(NoR2Entries, callerEntries);
                    _log.LogWarning(
                        "[ShopperPurge] Silme ikinci denemede de tamamlanamadı ({ErrorType}); işlem yapılmadı (shopper {ShopperId})",
                        ex.GetType().Name, shopperId);
                    throw new BankDecisionExclusiveBusyException(BankDecisionExclusiveLock.BusyMessage);
                }
                _log.LogInformation("[ShopperPurge] Silme geri alındı ({ErrorType}); bir kez baştan deneniyor (shopper {ShopperId})",
                    ex.GetType().Name, shopperId);
                // İlk denemenin girdileri (imha kayıtları, boşaltılmış ve silinmek üzere işaretlenmiş satırlar, "kilitten sonra
                // bulundu" kuyruk satırları, shopper ve ödemeler) ayrılır: izleyerek yeniden sorgu boşaltılmış örnekleri döndürür,
                // sayımlar yanlış hedefe düşer, imha kayıtları ikilenirdi. R2 adımının girdileri ve çağıranın silmenin dokunmadığı
                // türdeki girdileri (sayfanın talep satırı; özetin "Çağıranın izleyicisi") kalır.
                DetachExcept(r2Entries, callerEntries);
            }
        }
    }

    /// <summary>
    /// Kilitten sonraki evre: kapsam, ödemeler ve bütün satırlar kilitten sonra okunur, silme uygulanır ve kaydedilir.
    /// <paramref name="locked"/>: alınmış kilitlerin lisansları (ilişkisel sağlayıcıda); kilitten sonra hesaplanan küme onun dışına
    /// çıkarsa <see cref="UnlockedLicensesException"/> (hiçbir şey yazılmadan).
    /// </summary>
    private async Task<ShopperPurgeResult> PurgeLockedAsync(Shopper shopper, IReadOnlySet<Guid>? locked, MediaScrub media,
        string actor, Guid? requestId, DateTimeOffset now, CancellationToken ct)
    {
        var shopperId = shopper.Id;
        var scope = await ReadScopeAsync(shopper, ct);
        var projectionKeys = scope.ProjectionKeys;
        var licenseIds = scope.LicenseIds;
        var purgedCustomers = scope.PurgedCustomers;
        // Ödeme sorgusu (ShopperId ∪ Karar 8'in WpfCustomerId kümesi) izleyerek: tazelenmiş girdiler aynı örnekle, kilit beklenirken
        // doğan satırlar yeni örnekle gelir.
        var payments = await _db.Payments
            .Where(p => p.ShopperId == shopperId)
            .ToListAsync(ct);
        var customerPayments = await PaymentsOfCustomersAsync(shopperId, purgedCustomers, ct);
        payments.AddRange(customerPayments.Where(IsLegacyReceipt));
        var customerOnlyPayments = customerPayments.Where(p => !IsLegacyReceipt(p)).ToList();
        if (locked is not null)
        {
            var needed = scope.Links.Select(l => l.LicenseId)
                .Concat(payments.Select(p => p.LicenseId))
                .Concat(customerOnlyPayments.Select(p => p.LicenseId))
                .ToHashSet();
            if (!needed.IsSubsetOf(locked)) throw new UnlockedLicensesException(needed);
        }

        // 2. Ödeme satırlarındaki kişisel alanlar. Tutar, tarih, referans no
        //    ve hash'ler kalıyor (sınıf özetindeki gerekçe). İmha kaydı yapılmamış
        //    işi saymaz (hareketlerin ve ödeme denetimlerinin kuralı): tekrarlanan
        //    silmede ödemeler Payment.ShopperId bağıyla yeniden bulunur, kişisel
        //    alanı zaten boş olan sayılmaz. Sayım boşaltmadan ÖNCE.
        //    Dekontun müşterisi (WpfCustomerId) de boşalır: bağ S2a geri doldurmasıyla geldi (banka havalesi onayı, spec
        //    2026-10-10 §12) ve projeksiyon kullanıcı adını koruduğu için kişiye çözülürdü. Banka satırında da (Source = Bank,
        //    "Evet"in yazdığı ödeme) aynı kural, Source süzülmez (S3b planı Karar 22): silinen müşterinin ödemesi müşteri kaydına
        //    bağlı kalmaz, ShopperId kalır; satır Onaylananlar'da müşterisiz görünür ve geri alınabilir. Bayraktan önce prod'da
        //    banka satırı yok. Kural ShopperId'si boş dekonta da (S4 planı Karar 8 (iii), müşteri kaydıyla bulunur): eski
        //    akışın dekontu, tek kişisi silinen müşteridir. ShopperId'si boş banka satırı ve başka shopper'ın ödemesi bu kuralı
        //    almaz, yalnız müşteri bağını kaybeder (adım 2b).
        //    Okunan değer boş olsa da yazılır (IsModified): EF değişmeyen boş değeri UPDATE'e koymaz, oysa bu okumadan sonra
        //    commit olan bir yeniden yazım (geriye dönük eşleştirme, telefon doğrulaması:
        //    ShopperCustomerResolver.RederivePaymentsAsync) müşteriyi dekonta geri yazmış olabilir; zorunlu yazım onu da
        //    boşaltır (S2b planı Karar 11). İmha kaydının sayımı yine okunan değerdendir. Ödemelerin UpdatedAt'i kayıt anında
        //    basılır (StampPaymentsAtSave).
        var paymentsWithPersonal = payments.Where(HasPersonalFields).ToList();
        foreach (var p in payments) await ScrubPaymentAsync(p, media, ct);
        // 2b. Yalnız müşteri kaydıyla bulunan shopper'sız banka satırı (i) ve başka shopper'ın ödemesi (ii) (S4 planı Karar 8):
        //     yalnız müşteri bağı boşalır. Bağlantı tablosunda (LicenseId, WpfCustomerId) tekili yok; başka shopper'ın dekontu
        //     silinen müşteriyi gösterebilir, adı, alıcı alanları, dosyası, PdfPurgedAt'i ve shopper bağı onun verisidir, dokunulmaz.
        //     Silinmiş müşteri kaydını gösteren bağ anlamsızdır (S3b planı Karar 22). Banka satırında zaten ad yok (tasarım §12).
        //     Arama dolu bağı bulur: tekrarlanan silme boşalmış bağı saymaz. Sayım boşaltmadan önce (hepsi dolu).
        foreach (var p in customerOnlyPayments) ClearPaymentCustomer(p);

        // 3. Yayıncıya açık olan sunucu kopyası. PurgedAt damgası şart:
        //    yayıncının KENDİ bilgisayarındaki SQLite satırı bu işlemle
        //    silinmiyor (WPF ingest'i var olan kaydı atlıyor, yalnız yeni
        //    ekliyor — ShopperRegistrationIngestService), dolayısıyla oradaki
        //    veri bir sonraki push'ta buraya geri akardı ve temizlik sessizce
        //    geri alınırdı. Damga o kapıyı kapatıyor
        //    (LicensesWpfCustomersSyncController).
        //
        //    Yayıncının diskindeki kopya bu PR'ın kapsamı dışında; WPF
        //    tarafında ayrı bir temizleme dalı gerekiyor ve o ancak yeni
        //    sürüm yayınıyla sahaya iner.
        //    Projeksiyon anahtarları kilitten sonra okundu (ReadScopeAsync).
        var projections = licenseIds.Count == 0
            ? new List<WpfCustomerProjection>()
            : (await _db.WpfCustomerProjections
                    .Where(c => licenseIds.Contains(c.LicenseId))
                    .ToListAsync(ct))
                .Where(c => projectionKeys.Contains((c.LicenseId, c.Id)))
                .ToList();

        // 3b'nin kullanıcı adı anahtarları (named satırlar) boşaltmadan ÖNCE alınır: kullanıcı adının da boşaltılması avukat
        // kararıdır (ScrubPersonal'da tek satır); o satır eklenince arama sessizce durmasın.
        var usernames = projections.ToDictionary(c => c.Id, c => c.Username);

        // Tek boşaltma listesi WpfCustomerProjection'da yaşıyor (ScrubPersonal)
        // ve WPF'teki aynı KVKK politikasını yansıtıyor: Notes ve kara liste
        // alanları BİLEREK kalır. MarkPurged ayrıca PurgedAt'ı İLK silme
        // tarihinde sabitler (??=) — elle yazılan önceki satır bunu her
        // çağrıda ezip adli kaydı bozuyordu.
        // Boşaltılan sütunlar okunan değer boş olsa da yazılır (ödemelerin kuralı, adım 2; ForceScrubbedColumns): EF
        // değişmeyen boş değeri UPDATE'e koymaz, oysa bu okumadan sonra commit olan bir yazım (karar kilidi almayan senkron
        // itişi) satırın boş kişisel alanlarını doldurmuş olabilir; jetonlar (PurgedAt, MergedIntoId) değişmediği için kayıt
        // çakışmaz ve "silindi" damgalı satırda kişisel veri kalırdı. Yazım düzeltmesi ve süpürmesi karar kilidini paylaşımlı
        // aldığı için bu pencereye düşmez (kilit paragrafı yukarıda).
        foreach (var c in projections)
        {
            c.MarkPurged(now);
            ForceScrubbedColumns(c);
        }

        // 3a. Satış kayıtlarındaki metin (yayın ve etiket senkronu, spec 2026-10-13 §9). Ayar KAPATILMIŞSA sipariş
        //     satırlarına dokunulmaz; akış asıl kaydı silinmiş müşterinin siparişini okuma anında maskeler. AÇIKKEN
        //     (varsayılan, sahip kararı 8, 2026-10-23) silinen asıl kayda ve kopyalarına (eski Id'yle kalmış geç sipariş) bağlı
        //     siparişlerde takma ad ve yorum aynı kayıtta boşaltılır. Kullanıcı adı, kod ve fiyat mali kayıt olarak kalır.
        //     Bilgisayarlara satış akışıyla İNMEZ: akış var olan etiketin metnini güncellemez (SalesFeedRepository.WriteUnitsSql
        //     yalnız birimleri yazar) ve yalnız mod On'da çekilir. Bilgisayardaki etiketleri müşteri akışındaki silme kararı
        //     boşaltır (CustomerRepository.RecordPurge → ScrubPurgedLabelTextSql): v0.9.11+ masaüstünde, yerel
        //     SalesSyncState.ScrubOrderText = 1 iken (sales/state'ten öğrenilir). Ayar açılmadan önceki silmelere geriye
        //     dönük uygulanmaz.
        var scrubbedOrders = _salesSync.ScrubOrderTextOnPurge
            ? await OrdersWithTextAsync(projections, ct)
            : new List<Order>();
        foreach (var o in scrubbedOrders) ScrubOrderText(o, now);
        if (scrubbedOrders.Count > 0)
            _log.LogInformation("[ShopperPurge] {Count} siparişin metni boşaltıldı (ScrubOrderTextOnPurge)",
                scrubbedOrders.Count);

        // 3b. Gölge banka eşleştirmesinin izi (Obifin) — KVKK K-7: silme talebi banka verisinde de, ilk periyodik imhayı
        //     beklemeden uygulanır. Kurallar BankSubjectScrub'da (IBAN ile banka veri talebi aracıyla ortak).
        //     - IBAN hafızası "bu IBAN bu kişiyle ilişkili" bağıdır: silinir.
        //     - Kişiye bağlı eşleşme satırında (öneri ya da gerçek müşteri) müşteri kimliği ve kanıt boşaltılır; satır ölçüm
        //       kaydı olarak kalır, sonucu durumdan okunur (BankSubjectScrub.MatchForCustomer).
        //     - Kullanıcı adı anahtarı yalnız kanıtında geçen, başka müşteriye bağlı ya da önerisiz satırda (named) yalnız
        //       kanıt boşaltılır, başka müşterinin kimliği ve kararı kalır. Anahtar kanıtta TAM aranır (EvidenceNamesKey): PaymentMatcher'ın
        //       biçimleri "username={key}", "username={key};iban-memory" ve "conflict:username={key},iban-memory" (yeniden
        //       değerlendirmede sonuna ";reeval" eklenir); anahtar yalnız [a-z0-9], ardından son, ';' ya da ',' gelir. Önek araması ("ali" → "username=alican") başka müşterinin
        //       hareketinin metnini geri dönüşsüz siler, imha kaydında da onu bu kişiye yazardı.
        //     - Bu satırların hareketlerinin ve silinen hafıza özetinden gelen hareketlerin açıklaması, gönderen adı ve ham
        //       kaydı silinir; tutar, tarih, maske ve özet kalır (özet avukat kararı, plan karar 6). named satırın hareketi de:
        //       kanıtın kaynağı o açıklamadır ve silinen kişinin kullanıcı adını taşır; yalnız kanıt boşaltılsaydı açıklama,
        //       satır başka müşteriye bağlı olduğu için 180 güne kadar kalırdı.
        //     - Silinen hafıza özetinden gelen hareketin satırında IBAN'dan türeyen öneri de boşalır
        //       (BankSubjectScrub.IbanDerivedProposal; S2b planı Karar 7, sahip kararı 27.11.2026). Kişi düzeyi eşleştirici bağı
        //       kişinin öbür satırına (aynı GroupId) ve kopyadaki bağı asıl kayda sayar: bağ TT satırında, kullanıcı adı IG
        //       satırındaysa öneri IG'yi "IBAN destekli" gösterir. Satır silinen kimliklere ve kullanıcı adı anahtarına bakmadığı
        //       için yukarıdaki kurallara takılmaz; hareketin metni silindiğinden tarama da onu yeniden hesaplamaz, öneri kalırdı.
        //       Kural kimlik kuralından SONRA, özetin kalan bağının kişisine giden öneriye dokunmadan (kişi düzeyi, S3b planı
        //       Karar 22: kalan bağ kişinin öbür satırında ya da olağan kopyasında olabilir; BankSubjectScrub.IbanDerivedProposalsAsync,
        //       IbanBondPersons'ın sayım kuralıyla): kararsız satırda öneri,
        //       kararlı satırda (kişinin dekontu havaleyi TT'ye ya da IG'ye bağlamış; başka bir kişiye karar da) yalnız öneri
        //       alanları boşalır, karar ve ölçüm kalır. Açıklama silindiği için yeniden hesap yok. Karar katmanındaki satırda da
        //       (madde 11, S3a): soru kalır, önerisiz sorulur; nedenler önerisiz alt kümeye iner, revizyon bir artar. Kuralın
        //       tetiği satırın okunduğu hâlidir (S4 planı Karar 6, madde 11'in istisnası): önerisiz sorunun izi yalnız kanıttadır
        //       ve kanıtı kimlik kuralı (ScrubMatch) kuraldan önce boşaltmış olabilir (silinen kişinin kullanıcı adı anahtarı
        //       kanıtta geçen satır), kural yine uygular. Kimlik kuralı da önerisi silinen kişi olan soruyu aynı kuralla önerisiz
        //       bırakır; iki kural aynı satıra dokunsa da revizyon kayıtta bir kez artar, yeniden denemede tazelenen satıra da.
        //     - Dışlanan hareket (kod ya da TL/TRY dışı para birimi, PaymentMatcher.IsExcluded) kullanıcı adı aramasına girmez:
        //       eşleştirici ona öneri ve kullanıcı adı kanıtı yazmaz ("excluded:{neden}"). Açıklaması yalnız silinen bir bağın
        //       özetinden geliyorsa burada gider, yoksa eşleşmeyen açıklamanın saklamasıyla (BankDataRetentionJob 3. adım,
        //       30. gün). S2b'den önce TL dışı havale kullanıcı adı önerisi alır ve burada bulunurdu; K-7'nin anlıklığını oraya
        //       genişletmek sahip kararıdır (S2b planı, PR gövdesi). S4'ten sonra da böyledir (S4 planı Karar 8: prod'da yalnız TL var).
        //     Projeksiyon anahtarları (adım 0; tasarım §2.5, §12): bağlantının Id'si (K) birleştirmeden sonra kopyada
        //     kalmış olabilir ve S2b göçü kopyadaki bağı onu gösteren kararla birlikte asıl kayda (C) taşır. Yalnız K ile
        //     aransaydı kişinin asıl kaydı silinmez, taşınan bağ ve karar bulunmazdı. Her bağlantı için {K} ∪ {C}; C,
        //     ShopperCustomerResolver.ResolveLinkAsync'in kanıt kuralıyla çözülür. K her zaman kalır (taşınmamış bağ ve karar,
        //     geçici kopyanın satırları). Kanıtsız geçici (CreatedByShopper) kopyada C eklenmez: bağlantı sahte bir hesabın
        //     olabilir, silmesi gerçek müşterinin bağını ve kararını silerdi. MarkPurged varsayılan süzgeçli projeksiyonlara
        //     uygulanır (C dahil, kopya K hariç). 3a bu anahtarlarla (ve kendi, sınırsız kopya aramasıyla); 3c aşağıdaki arama
        //     kümesiyle.
        //     Arama kümesi (SearchCustomersAsync; S4 planı Karar 8): anahtarlar ve onlara birleştirilmiş kopyalar. Birleştirme
        //     taşımadan önce yazılmış satırı, geçici kopyanın bağını ve kararını (Karar 9) eski Id'de bırakır. Geçici kopya
        //     sınırı: CreatedByShopper kopya yalnız silinen shopper'ın açtığı kopyaysa girer, yani (Platform, IdentityKey)'i
        //     shopper'ın o lisanstaki müşterili bir bağlantısınınki ve lisansta başka bir shopper'ın aynı anahtarlı bağlantısı
        //     (durumu ne olursa olsun) yok. Kanıtsız devralmadan sonra başka shopper'ın geçici kopyası asıl kayda birleşmiş kalır;
        //     bağı, kararı ve dekont bağı onundur. Beklemedeki bağlantı ölçüte girmez (sahte hesap başkasının adını beyan edebilir).
        //     Bedel: anahtarı başka bir shopper da beyan ettiyse silinen shopper'ın kendi geçici kopyası da girmez (güvenli yön;
        //     bağ saklamayla gider). IBAN ve eşleşme aramaları, geç bağ taraması, ödeme aramasının müşteri kolu, elle eşleme
        //     denetimi (3c, geç denetim dahil) ve olaylar (3d) bu kümeyle.
        //     Kişinin aynı lisansta birden çok bağı olabilir (Instagram + TikTok) ve bir satır ikisini birden taşıyabilir:
        //     kural satırın lisansındaki her kimliğe uygulanır (ScrubMatch). UpdatedAt eşleşmenin eşzamanlılık jetonudur;
        //     çakışma (arada silinen hareket ya da hafıza dahil) SaveAsync'te bir kez yeniden denenir. Kullanıcı adı
        //     (ScrubPersonal) ve Payment.ShopperId bağı avukat
        //     kararına kadar BİLEREK kalır (dekontun müşterisi, Payment.WpfCustomerId, adım 2'de boşaldı); anahtarlar o
        //     yüzden boşaltmadan önce alındı (usernames, adım 3).
        var ibanMemories = new List<CustomerIbanMemory>();
        var scrubbedMatches = new HashSet<PaymentMatch>();
        var scrubbedTransactions = new HashSet<BankTransaction>();
        foreach (var (licenseId, wpfCustomerId) in purgedCustomers.SelectMany(g => g.Select(id => (g.Key, id))))
        {
            var memories = await _db.CustomerIbanMemories
                .Where(m => m.LicenseId == licenseId && m.WpfCustomerId == wpfCustomerId)
                .ToListAsync(ct);
            ibanMemories.AddRange(memories);

            Guid? id = wpfCustomerId;
            var key = usernames.TryGetValue(wpfCustomerId, out var username)
                ? BankTextNormalizer.UsernameKey(username)
                : "";
            // Kişiye bağlı satırlar ve anahtarı kanıtında TAM taşıyanlar (EvidenceNamesKey) tek sorguda. Hepsi SQL'e çevrilir.
            Expression<Func<PaymentMatch, bool>> linked = m => m.ProposedWpfCustomerId == id || m.ActualWpfCustomerId == id;
            var matches = await _db.PaymentMatches
                .Where(m => m.LicenseId == licenseId)
                .Where(key.Length > 0 ? OrElse(linked, EvidenceNamesKey(key)) : linked)
                .ToListAsync(ct);
            scrubbedMatches.UnionWith(matches);

            var matchedTxIds = matches.Select(m => m.BankTransactionId).ToList();
            var hashes = memories.Select(m => m.IbanHash).ToList();
            if (matchedTxIds.Count == 0 && hashes.Count == 0) continue;
            var txs = await _db.BankTransactions
                .Where(t => t.LicenseId == licenseId
                    && (matchedTxIds.Contains(t.Id)
                        || (t.CounterpartyIbanHash != null && hashes.Contains(t.CounterpartyIbanHash))))
                .ToListAsync(ct);
            // Saklama kuralının çoktan boşalttığı hareket "silindi" diye sayılmaz.
            scrubbedTransactions.UnionWith(txs.Where(BankSubjectScrub.HasText));
        }
        // 3b'nin yazım düzeltmesi işaretleri (spec 2026-12-22 §9 #8, §13; S5 kural 6): düzeltmede T, R'nin kopyası oldu; T'nin
        // eski yazımı kanıtlarda kalır, kopyanın anahtarı yukarıdaki aramaya girmez. Arama kümesine düşen her düzeltme kaydı
        // (gerçek tarafı silinen asıl kayda kopya zinciriyle çözülür) T'nin anahtarını ek işaret olarak verir (AliasMarkersAsync).
        // Biçimler ve tam arama yukarıdakiyle aynı.
        // Anahtar lisansta silme kümesi dışında da taşınıyorsa (HeldElsewhere) ek işaret yalnız düzeltmeden ÖNCE yazılmış
        // eşleşmelere bakar (CreatedAt): o ana kadar anahtar yalnız T'deydi, sonra eşleştirici kopyaları aday almaz ve aynı işaret
        // başka kişiden de gelebilir. Satırın UpdatedAt'i de düzeltmeden önce olmalı: CreatedAt bir kez yazılır, kararsız eski satır
        // düzeltmeden sonra yeniden hesaplanıp o kişinin işaretini almış olabilir (her hesap UpdatedAt'i ilerletir); bu koşullar
        // olmasa silme başkasının kanıtını ve hareket metnini geri dönüşsüz boşaltırdı. Koşullar yalnız bu işarete; önerilen ya da
        // karar verilen müşterisi silinen satır yukarıdaki gibi bulunur. Ek işaret o durumda yalnız kimseye bağlı olmayan satıra
        // bakar (öneri ve gerçek müşteri boş). Arama kümesine bağlı satırı yukarıdaki arama zaten bulur (birleştirici T'nin
        // satırlarını R'ye taşır, taşınmayan T'de kalır, T de kümededir). Kümenin dışındaki bir müşteriye bağlı satır onundur:
        // eşleştirici önerili biçime önerilen satırın kendi anahtarını yazar (PaymentMatcher.ComputeAsync), karar onun üstüne
        // verilir. Anahtarı T'den önce de taşıyan başka bir asıl kaydın eski satırları an süzgecinden de UpdatedAt süzgecinden de
        // geçerdi. Kalan pencereler (kabul): önerisiz ve kararsız satırın sahibi satır verisinden ayırt edilemez; anahtar lisansta
        // T'den önce başka bir asıl kayıttaysa onun düzeltmeden önceki böyle satırı da boşalır. Ters yönde, an (kaydın At'i)
        // düzeltmenin ikinci kaydından ve commit'inden önce alınır ve eşleştiricinin aday önbelleği kapsamı boyunca yaşar (banka
        // çekiminin koşusu tek kapsam açar): commit'ten önce adayları yüklemiş bir koşu T'yi T'nin anahtarıyla commit'ten sonra da
        // aday sayar, o önerisiz satırların CreatedAt'i anın ardındadır ve bu kolda R silinince boşalmaz (w8 incelemesi R1-3;
        // tetikleyici çok seyrek, kalıntı saklama işleriyle gider: 30/180 gün).
        // Anahtar başkasında yoksa ne an ne bağlılık süzgeci vardır (bütün dal düzeltmesi W8A madde 4): anahtarı yalnız arama kümesi
        // taşır ve projeksiyon tek tek silinmez (yalnız lisansıyla), işaretin sahibi yalnız silinen kişi olabilir. Düzeltmeden sonra
        // yazılmış önerisiz satır da onundur (eskimiş aday önbelleği, kaydın anı ile commit arası); fazla boşaltma KVKK'da güvenli
        // yöndür, kümenin anahtarlarını yukarıdaki arama da ansız arar. Kümenin dışına bağlı ve T'nin anahtarını taşıyan tek satır
        // türü T'yi adlandıran önerisiz çakışma satırıdır (öneri satırın kendi anahtarını taşır), elle ya da dekontla anahtarı
        // başka bir ödeyene bağlanmış; açıklaması silinen kişinin eski yazımıdır, kanıtı ve hareketinin metni hemen boşalır (K-7).
        // Ödeyenin kimliği ve kararı kalır.
        // Bulunan satıra yukarıdakilerin kuralı uygulanır: silinen kişiye bağlı olmadığı için yalnız kanıtı boşalır, hareketinin
        // metni silinir.
        foreach (var alias in await AliasMarkersAsync(purgedCustomers, usernames, ct))
        {
            var (licenseId, at) = (alias.LicenseId, alias.At);
            var query = _db.PaymentMatches
                .Where(m => m.LicenseId == licenseId)
                .Where(EvidenceNamesKey(alias.Key));
            if (alias.HeldElsewhere)
                query = query.Where(m => m.CreatedAt < at && m.UpdatedAt < at
                    && m.ProposedWpfCustomerId == null && m.ActualWpfCustomerId == null);
            var matches = await query.ToListAsync(ct);
            if (matches.Count == 0) continue;
            scrubbedMatches.UnionWith(matches);

            var matchedTxIds = matches.Select(m => m.BankTransactionId).ToList();
            var txs = await _db.BankTransactions
                .Where(t => t.LicenseId == licenseId && matchedTxIds.Contains(t.Id))
                .ToListAsync(ct);
            scrubbedTransactions.UnionWith(txs.Where(BankSubjectScrub.HasText));
        }
        // Sayım kuraldan ÖNCE: kural kimlikleri boşaltır, satırın kişiye bağlı olduğu ondan sonra görünmez.
        var linkedMatches = scrubbedMatches.Where(m => IsLinked(m, purgedCustomers)).ToHashSet();
        _db.CustomerIbanMemories.RemoveRange(ibanMemories);
        foreach (var m in scrubbedMatches) ScrubMatch(_db, m, purgedCustomers, now);
        foreach (var t in scrubbedTransactions) BankSubjectScrub.Transaction(t, now);
        // IBAN'dan türeyen öneri (yukarıdaki madde) kimlik kuralından SONRA. Önerisi boşalan satır kimlik ve kanıt kaydına geçer,
        // yalnız kanıtı boşalan kanıt kaydındadır; satır bir kez sayılır.
        var ibanDerived = await BankSubjectScrub.IbanDerivedProposalsAsync(_db, ibanMemories, now, ct);
        linkedMatches.UnionWith(ibanDerived.Where(x => x.Target == BankSubjectScrub.LinkedMatchTarget).Select(x => x.Match));
        var evidenceOnlyMatches = scrubbedMatches.Concat(ibanDerived.Select(x => x.Match)).Where(m => !linkedMatches.Contains(m))
            .ToHashSet();

        // 3c. Elle eşleme denetimi (KVKK Ö-14, K-7). bank.match.manual ayrıntısı kişinin kayıt numarasını taşır
        //     ({"wpfCustomerId":…}, Görev 16) ve 24 ay durur. 3b eşleşme satırında kimliği boşaltarak "bu kişi bu havaleyi
        //     ödedi" bağını koparır; denetim satırı onu taşımaya devam etmesin: hareketin tutarı, tarihi ve maskeli IBAN'ı
        //     kalır, projeksiyon kullanıcı adını korur (avukat kararı), kimlik kişiye çözülürdü. Ayrıntı boşalır; satır (hangi
        //     yöneticinin hangi havaleyi elle eşlediği) kalır. Aranan kimlikler 3b'nin arama kümesi (purgedCustomers): kişinin
        //     bu lisanstaki kayıtları VE onlara birleştirilmiş kopyalar, geçici kopya sınırıyla (S4 planı Karar 8, kontrolcü
        //     kararı 27). Elle eşleme o günkü asıl kaydı yazar, birleştirme eşleşmeyi taşır, denetim satırını taşımaz. Başka
        //     shopper'ın asıl kayda birleşmiş geçici kopyasını gösteren denetim satırı onun verisidir, kalır. Görev 16'dan önceki
        //     {"username":…} satırlarını bank-data-cleanup çevirir (silinmiş müşteriye çevirmez, boşaltır). Satır yeniden
        //     denemede tazelenir (SaveAsync); sayım boşaltmadan ÖNCE, lisans ayrıntıdan.
        var auditCustomers = new Dictionary<Guid, Guid>();   // kimlik → lisans
        foreach (var group in purgedCustomers)
            foreach (var id in group)
                auditCustomers[id] = group.Key;
        var manualMatchAudits = auditCustomers.Count == 0
            ? new List<AuditLogEntry>()
            : await BankSubjectScrub.ManualMatchAudits(_db.AuditLogs, auditCustomers.Keys).ToListAsync(ct);
        var auditLicenses = LicensesOf(manualMatchAudits, auditCustomers);
        foreach (var a in manualMatchAudits) BankSubjectScrub.ManualMatchAudit(a);

        // 3d. Karar olaylarının kişi alanı (S4 planı Karar 7; S3a planı satır 623, S3b planı satır 503). Olay silinmez: silmek
        //     ölçümü ve geri almanın kaybeden ayrımını bozar; ölçüm önerili soruyu olayın "proposed" anahtarından okur. Müşteri
        //     (BankDecisionEvent.WpfCustomerId) arama kümesinde olan olayın kişi alanı boşalır; eylem, an, hareket, ödeme ve
        //     ayrıntı kalır. Kargo olayları müşteri taşımaz. Arama dolu alanı bulur: tekrarlanan silme boşalmış olayı saymaz.
        //     Kontrolcü kararı 31: 3b'nin öneri kuralının önerisini boşalttığı satırın (silinen bağın özetinden gelen havale; öneri
        //     kişinin öbür kaydını, silinen shopper'a bağlı olmayan bir satırı gösterebilir) Evaluated, Reevaluated ve Declined
        //     olayları o anki öneriyi kişi alanında taşır; arama kümesi onu bulmaz. Kişi alanı satırın okunan (boşaltmadan önceki)
        //     önerisine eşit olan bu olayların kişi alanı da boşalır (IbanDerivedProposalEventsAsync). Confirmed (kararın müşterisi,
        //     kural satırda kararı bırakır), SameAsBankPayment ve kargo olayları bu kurala girmez. Sayım tek: iki kuralın bulduğu olay
        //     bir kez.
        var decisionEvents = new List<BankDecisionEvent>();
        foreach (var group in purgedCustomers)
            decisionEvents.AddRange(await BankSubjectScrub.DecisionEventsOf(_db.BankDecisionEvents, group.Key, group.ToList())
                .ToListAsync(ct));
        foreach (var e in await IbanDerivedProposalEventsAsync(
                     ibanDerived.Where(x => x.Target == BankSubjectScrub.LinkedMatchTarget).Select(x => x.Match), ct))
            if (!decisionEvents.Contains(e)) decisionEvents.Add(e);
        foreach (var e in decisionEvents) BankSubjectScrub.DecisionEvent(e);

        // 4. Bağlı satırlar. Hepsi ya doğrudan kişisel veri taşıyor
        //    (kullanıcı adı, cihaz kimliği, IP) ya da yalnızca oturum
        //    açmaya yarıyor; hiçbirinin mali kayıt değeri yok.
        var devices = await _db.ShopperPushDevices.Where(d => d.ShopperId == shopperId).ToListAsync(ct);
        var tokens = await _db.ShopperRefreshTokens.Where(t => t.ShopperId == shopperId).ToListAsync(ct);
        var resetCodes = await _db.ShopperPasswordResetCodes.Where(r => r.ShopperId == shopperId).ToListAsync(ct);
        var supportRequests = await _db.ShopperSupportRequests.Where(r => r.ShopperId == shopperId).ToListAsync(ct);
        var linkRows = await _db.ShopperBroadcasterLinks.Where(l => l.ShopperId == shopperId).ToListAsync(ct);

        _db.ShopperPushDevices.RemoveRange(devices);
        _db.ShopperRefreshTokens.RemoveRange(tokens);
        _db.ShopperPasswordResetCodes.RemoveRange(resetCodes);
        _db.ShopperSupportRequests.RemoveRange(supportRequests);
        _db.ShopperBroadcasterLinks.RemoveRange(linkRows);

        var dependents = devices.Count + tokens.Count + resetCodes.Count
            + supportRequests.Count + linkRows.Count + ibanMemories.Count;

        // 5. Ödeme denetim kayıtları: satır mali izin parçası (oran sınırının
        //    defteri, karar gerekçesi), istemci parmak izi ve dekontun okunan
        //    tam metni gidiyor. Metin (ParserRawText) gönderen adını, gönderen
        //    ve alıcı IBAN'ının açık hâlini, referansı ve dekontta yazıyorsa
        //    kimlik numarasını taşır: adım 2'nin sildiği ad ve IBAN'ın kaynağıdır,
        //    kalsaydı silme talebi uygulanmamış olurdu (KVKK K22). Güvenlik
        //    saklama işi ikisini kendi süreleriyle boşaltır; burada hemen.
        var submissionAudits = await _db.PaymentSubmissionAudits
            .Where(a => a.ShopperId == shopperId)
            .ToListAsync(ct);
        // Saklama işi çoktan boşalttıysa kayıt yapılmamış işi söylemesin (o işin kendi ölçütü). Sayım boşaltmadan ÖNCE.
        var fingerprintedAudits = submissionAudits.Where(a => a.IpAddress != "" || a.UserAgent != "").ToList();
        var rawTextAudits = submissionAudits.Where(a => a.ParserRawText is not null).ToList();
        foreach (var a in submissionAudits)
        {
            a.IpAddress = "";
            a.UserAgent = "";
            a.ParserRawText = null;
        }

        // 6. Shopper satırının kendisi. Telefon boşaltılıyor: kimliğin en
        //    güçlü tekil alanı o, ve boşaltılınca kişi isterse aynı numarayla
        //    sıfırdan kayıt olabiliyor. PasswordHash hiçbir doğrulamanın
        //    eşleyemeyeceği bir değere çekiliyor — bu hesaba bir daha
        //    girilemez. Kayıt yalnız silinecek kişisel alan kaldıysa (adım 2'nin
        //    kuralı); DeletedAt ölçüt DEĞİL: hesabını uygulamadan silen kişide
        //    talep anında dolar (ShopperMeController.DeleteMe), veri ise burada gider.
        var shopperHadPersonal = HasPersonalFields(shopper);
        shopper.FullName = PurgedName;
        shopper.Phone = "";
        shopper.Address = "";
        shopper.Email = null;
        shopper.TcProtected = null;
        shopper.PasswordHash = "PURGED";
        shopper.SmsConsent = false;
        shopper.DeletedAt ??= now;
        shopper.UpdatedAt = now;

        // 7. KVKK Ö-13: kişisel veri İÇERMEYEN kalıcı imha kaydı, silmeyle aynı SaveChanges'te. Banka verisi olmayan kişinin
        //    silmesi de yazılır (Ö-12: veritabanı dışındaki saatlik özet yalnız bu tablodan beslenir). SubjectId = ShopperId:
        //    geri yüklemeden sonra silme bununla yeniden uygulanır (deploy/README "Geri yükleme"); RequestId = silme talebi.
        //    Lisansa ait satırların kaydı satırın lisansı başına, sayımlar yüklenen kümelerden (Görev 9 kuralı). IBAN hafızası
        //    DependentRowsDeleted'e de girer; kayıtta yalnız kendi satırında sayılır.
        void Record(Guid? license, string target, string action, int count) => DataDestruction.Record(_db, license, target,
            action, count, PurgeCriterion, DataDestruction.Triggers.ShopperPurge, actor, requestId, shopperId);
        void RecordPerLicense<T>(IEnumerable<T> rows, Func<T, Guid?> license, string target, string action)
        {
            foreach (var g in rows.GroupBy(license)) Record(g.Key, target, action, g.Count());
        }
        const string nulled = DataDestruction.Actions.Nulled, deleted = DataDestruction.Actions.Deleted;
        Record(null, "Shoppers.FullName+Phone+Address+Email+TcProtected", nulled, shopperHadPersonal ? 1 : 0);
        RecordPerLicense(paymentsWithPersonal, p => p.LicenseId, "Payments.PersonalFields", nulled);
        RecordPerLicense(customerOnlyPayments, p => p.LicenseId, PaymentCustomerTarget, nulled);
        RecordPerLicense(media.R2.DeletedLicenses, l => l, MediaTarget, deleted);
        RecordPerLicense(fingerprintedAudits, a => a.LicenseId, SubmissionAuditFingerprintTarget, nulled);
        RecordPerLicense(rawTextAudits, a => a.LicenseId, SubmissionAuditRawTextTarget, nulled);
        RecordPerLicense(projections, c => c.LicenseId, "WpfCustomerProjections.PersonalFields", nulled);
        RecordPerLicense(scrubbedOrders, o => o.LicenseId, "Orders.DisplayName+MessageText", nulled);
        RecordPerLicense(linkRows, l => l.LicenseId, "ShopperBroadcasterLinks", deleted);
        Record(null, "ShopperPushDevices", deleted, devices.Count);
        Record(null, "ShopperRefreshTokens", deleted, tokens.Count);
        Record(null, "ShopperPasswordResetCodes", deleted, resetCodes.Count);
        Record(null, "ShopperSupportRequests", deleted, supportRequests.Count);
        RecordPerLicense(ibanMemories, m => m.LicenseId, IbanMemoryTarget, deleted);
        RecordPerLicense(linkedMatches, m => m.LicenseId, BankSubjectScrub.LinkedMatchTarget, nulled);
        RecordPerLicense(evidenceOnlyMatches, m => m.LicenseId, BankSubjectScrub.MatchEvidenceTarget, nulled);
        RecordPerLicense(scrubbedTransactions, t => t.LicenseId, TransactionTextTarget, nulled);
        RecordPerLicense(auditLicenses, l => l, BankSubjectScrub.ManualMatchAuditTarget, nulled);
        RecordPerLicense(decisionEvents, e => e.LicenseId, BankSubjectScrub.DecisionEventCustomerTarget, nulled);

        var late = await SaveAsync(new PendingBankScrub(scrubbedMatches, scrubbedTransactions, ibanMemories, purgedCustomers,
                manualMatchAudits, auditCustomers, [.. ibanDerived.Select(x => x.Match)], payments, customerOnlyPayments,
                decisionEvents),
            scrubbedOrders, media, Record, now, ct);

        return new ShopperPurgeResult(
            PaymentsScrubbed: payments.Count,
            PdfsDeleted: media.R2.Deleted.Count,
            ProjectionsScrubbed: projections.Count,
            DependentRowsDeleted: dependents + late.Memories,
            PdfsPending: media.PendingKeys.Count,
            BankTransactionsScrubbed: scrubbedTransactions.Count + late.Transactions,
            PaymentCustomersCleared: customerOnlyPayments.Count,
            DecisionEventsCleared: decisionEvents.Count);
    }

    /// <summary>Shopper bağlantısının adım 0'da okunan alanları: lisans, müşteri (kanıtlı bağlantıda dolu), platform ve kullanıcı
    /// adı (geçici kopya sınırının anahtarı).</summary>
    private sealed record ShopperLinkKey(Guid LicenseId, Guid? WpfCustomerId, string Platform, string Username);

    /// <summary>Silmenin kapsamı: bağlantılar, projeksiyon anahtarları, onların lisansları ve 3b'nin arama kümesi.</summary>
    private sealed record PurgeScope(
        List<ShopperLinkKey> Links,
        HashSet<(Guid LicenseId, Guid WpfCustomerId)> ProjectionKeys,
        List<Guid> LicenseIds,
        ILookup<Guid, Guid> PurgedCustomers);

    /// <summary>
    /// Kişinin müşteri kayıtları (adım 0): adım 3'ün projeksiyon anahtarları ve 3b'nin arama kümesi (kurallar adım 3'te ve 3b'de).
    /// Kilitten önce (kilit kümesi, R2 hedefleri) ve kilitten sonra (silmenin kendisi) okunur; okumalar izlemesizdir (Select).
    /// Yalnız sahipliği daha önce kanıtlanmış WPF kimliği purge kapsamıdır. Pending linkin platform+kullanıcı adı herkese açık
    /// olabilir; onu fallback kimlik saymak başka bir kişinin projeksiyonunu sildirebilir. Telefon da purge tarafından boşaltıldığı
    /// için retry anahtarı olamaz. Anahtarlar bağlantının Id'si ve kanıt kuralıyla çözülen asıl kaydıdır (kural ve dayanağı 3b'de);
    /// shopper'ın telefonu adım 6 boşaltmadan önce okunur.
    /// </summary>
    private async Task<PurgeScope> ReadScopeAsync(Shopper shopper, CancellationToken ct)
    {
        var links = await _db.ShopperBroadcasterLinks
            .Where(l => l.ShopperId == shopper.Id)
            .Select(l => new ShopperLinkKey(l.LicenseId, l.WpfCustomerId, l.Platform, l.Username))
            .ToListAsync(ct);
        var projectionKeys = new HashSet<(Guid LicenseId, Guid WpfCustomerId)>();
        foreach (var l in links.Where(l => l.WpfCustomerId is not null))
        {
            var linkCustomer = l.WpfCustomerId!.Value;
            projectionKeys.Add((l.LicenseId, linkCustomer));
            if (await ShopperCustomerResolver.ResolveLinkAsync(_db, l.LicenseId, linkCustomer, shopper.Phone,
                    shopper.PhoneVerifiedAt, ct) is { } canonical)
                projectionKeys.Add((l.LicenseId, canonical));
        }
        var licenseIds = projectionKeys
            .Select(k => k.LicenseId)
            .Distinct()
            .ToList();
        // 3b'nin, 3d'nin ve ödeme aramasının kümesi: projeksiyon anahtarları ve onlara birleştirilmiş kopyalar, geçici kopya
        // sınırıyla (3b, S4 planı Karar 8).
        var purgedCustomers = await SearchCustomersAsync(shopper.Id, projectionKeys, links, ct);
        return new PurgeScope(links, projectionKeys, licenseIds, purgedCustomers);
    }

    /// <summary>Lisansların karar kilidini Id sırasıyla özel alır (<see cref="BankDecisionExclusiveLock"/>); ilk kilitten sonra test
    /// kancası (<see cref="AfterFirstLockForTest"/>).</summary>
    private async Task AcquireLocksAsync(IEnumerable<Guid> licenses, CancellationToken ct)
    {
        var ordered = licenses.Distinct().OrderBy(id => id).ToList();
        if (ordered.Count == 0) return;
        await BankDecisionExclusiveLock.AcquireOrderedAsync(_db, [ordered[0]], DecisionLockTimeout, ct);
        if (AfterFirstLockForTest is { } hook) await hook(ordered[0], ct);
        await BankDecisionExclusiveLock.AcquireOrderedAsync(_db, ordered.Skip(1), DecisionLockTimeout, ct);
    }

    /// <summary>
    /// Silmenin okuyup yazdığı varlık türleri (adım 0-7, <see cref="SaveAsync"/> ve <see cref="BankSubjectScrub"/>'ın yardımcıları;
    /// kilit kümesi okumaları izlemesiz olsa da türü burada). Çağıranın bu türlerdeki önceden izlenen girdisi baştan denemede
    /// korunmaz (<see cref="DetachExcept"/>): silme aynı satırı okuyabilir, kimlik çözümlemesi bayat örneği döndürürdü. Silmeye yeni
    /// bir tür eklenirse buraya da; unutulursa <see cref="DetachExcept"/> o türü denemede izlendiyse yine korumaz.
    /// </summary>
    private static readonly IReadOnlySet<Type> PurgeEntityTypes = new HashSet<Type>
    {
        typeof(Shopper), typeof(Payment), typeof(OrphanedMediaObject), typeof(ShopperBroadcasterLink), typeof(WpfCustomerProjection),
        typeof(Order), typeof(CustomerIbanMemory), typeof(PaymentMatch), typeof(BankTransaction), typeof(AuditLogEntry),
        typeof(BankDecisionEvent), typeof(ShopperPushDevice), typeof(ShopperRefreshToken), typeof(ShopperPasswordResetCode),
        typeof(ShopperSupportRequest), typeof(PaymentSubmissionAudit), typeof(DataDestructionRecord),
        typeof(CustomerUsernameFixRecord),
    };

    /// <summary>Düşüşte R2 adımının girdileri de ayrılır (bugünkü kural: düşen silme hiçbir satır yazmaz).</summary>
    private static readonly IReadOnlySet<OrphanedMediaObject> NoR2Entries = new HashSet<OrphanedMediaObject>();

    /// <summary>
    /// Baştan denemeden ya da düşüşten önce izleyicideki her girdiyi ayırır; kalanlar: R2 adımının kuyruk satırları
    /// (<paramref name="r2Entries"/>) ve çağıranın silmeden önce izlediği, silmenin dokunmadığı türdeki girdiler
    /// (<paramref name="callerEntries"/>; tür <see cref="PurgeEntityTypes"/> dışında ve bu denemede silmenin izlediği bir girdinin
    /// türü değil). Korunan girdi olduğu hâliyle (durumu ve bekleyen yazımı) kalır.
    /// </summary>
    private void DetachExcept(IReadOnlySet<OrphanedMediaObject> r2Entries, IReadOnlySet<object> callerEntries)
    {
        var entries = _db.ChangeTracker.Entries().ToList();
        var purgeTracked = entries.Where(e => !callerEntries.Contains(e.Entity)).Select(e => e.Metadata.ClrType).ToHashSet();
        foreach (var entry in entries)
        {
            var keep = entry.Entity is OrphanedMediaObject row && r2Entries.Contains(row)
                || (callerEntries.Contains(entry.Entity)
                    && !PurgeEntityTypes.Contains(entry.Metadata.ClrType)
                    && !purgeTracked.Contains(entry.Metadata.ClrType));
            if (!keep) entry.State = EntityState.Detached;
        }
    }

    /// <summary>Kilitten sonra hesaplanan lisans kümesi alınmış kilitlerin dışına çıktı: işlem geri alınır, bir kez baştan.</summary>
    private sealed class UnlockedLicensesException(IReadOnlySet<Guid> licenses)
        : Exception("Silmenin lisans kümesi kilitten sonra genişledi.")
    {
        public IReadOnlySet<Guid> Licenses { get; } = licenses;
    }

    /// <summary>
    /// Kayıt bir projeksiyonun jetonunda düştü (<see cref="WpfCustomerProjection.MergedIntoId"/>, <c>PurgedAt</c>): adım 3'ün
    /// asıl kayıt diye okuduğu satır kilitten sonra ve kayıttan önce kopyaya döndü (birleştirme işi ya da itişin devralması;
    /// spec 2026-12-22 §10 adım 4) ya da arada başka bir yazım onu silinmiş damgaladı. Bu projeksiyon yazarları karar kilidini
    /// almaz (yazım düzeltmesi ve süpürmesi alır, bu pencereye düşmez); kaydın yeniden denemesi (<see cref="SaveAsync"/>) yalnız
    /// banka satırlarını, ödemeleri ve siparişleri tazeler, silmenin kapsamını değil. Çağıran işlemi geri alıp bir kez baştan dener
    /// (<see cref="PurgeAsync"/>): taze okuma bağlantının kaydını kopya zinciriyle güncel asıl kayda çözer. Girdilerden biri
    /// yeter (EF ilk çakışan komutta durur).
    /// </summary>
    private static bool IsProjectionConflict(Exception ex)
        => ex is DbUpdateConcurrencyException conflict && conflict.Entries.Any(e => e.Entity is WpfCustomerProjection);

    /// <summary>Müşteri kaydıyla bulunan ödemenin kilitten önce okunan değerleri (kilit kümesi, R2 hedefi).</summary>
    private sealed record CustomerPaymentKey(Guid Id, Guid LicenseId, bool LegacyReceipt, string? MediaObjectKey);

    /// <summary>R2 adımının sonucu; denemeler boyunca değişmez.</summary>
    private sealed class R2Outcome
    {
        /// <summary>Bu koşuda depodan silinen anahtarlar.</summary>
        public HashSet<string> Deleted { get; } = new(StringComparer.Ordinal);

        /// <summary>Silinen her nesnenin lisansı (imha kaydı lisans başına).</summary>
        public List<Guid?> DeletedLicenses { get; } = [];

        /// <summary>Silinemeyen anahtarlar: kuyruk satırları R2 adımının girdilerinde.</summary>
        public HashSet<string> Failed { get; } = new(StringComparer.Ordinal);

        /// <summary>Silinemeyen nesnelerin ödemeleri: PdfPurgedAt basılmaz.</summary>
        public HashSet<Guid> PendingPaymentIds { get; } = [];

        public MediaScrub ForAttempt(Guid shopperId, DateTimeOffset now) => new(this, shopperId, now);
    }

    /// <summary>Bir denemenin dosya durumu: R2 adımının sonucu ve kilitten sonra kuyruğa alınanlar (yeni anahtar kuralı).</summary>
    private sealed class MediaScrub(R2Outcome r2, Guid shopperId, DateTimeOffset now)
    {
        public R2Outcome R2 { get; } = r2;
        public Guid ShopperId { get; } = shopperId;
        public DateTimeOffset Now { get; } = now;

        /// <summary>Dosyası kovada kalan ödemeler (R2'si düşen ve kilitten sonra kuyruğa alınan): PdfPurgedAt basılmaz.</summary>
        public HashSet<Guid> PendingPaymentIds { get; } = [.. r2.PendingPaymentIds];

        /// <summary>Kuyrukta bekleyen anahtarlar (sonucun <see cref="ShopperPurgeResult.PdfsPending"/>'i).</summary>
        public HashSet<string> PendingKeys { get; } = new(r2.Failed, StringComparer.Ordinal);
    }

    /// <summary>
    /// Adım 2'nin bütün kuralı (<c>ShopperId</c>'li ödeme ve shopper'sız dekont, Karar 8 (iii)). Yeniden denemede tazelenen satıra da
    /// uygulanır. <b>Yeni anahtar kuralı</b> (S4 planı Görev 7): dosyası bu koşunun R2 adımında silindiyse bugünkü kural (anahtar
    /// boşalır, PdfPurgedAt basılır). Silinmediyse (R2'si düştü, ya da kilit beklenirken doğan dekont ve sonradan birleşmiş kopyanın
    /// dekontu: kilitten sonra ilk kez görülen anahtar) anahtar yine boşalır, PdfPurgedAt basılmaz, ödeme bekleyenlere girer; anahtar
    /// R2 adımının kuyruğunda, izleyicide eklenmiş ya da değişmiş bir kuyruk satırında ya da veritabanında bir kuyruk satırında
    /// değilse yeni bekleyen satır açılır (<see cref="OrphanedMediaCleanupJob"/> nesneyi siler ve damgayı basar). Neden:
    /// <c>ObjectKey</c> tekildir; R2'si düşen anahtara ikinci satır SQL Server'da 2601 ile düşer ve jeton çakışması olmadığı için
    /// yeniden denenmez.
    /// </summary>
    private async Task ScrubPaymentAsync(Payment p, MediaScrub media, CancellationToken ct)
    {
        if (p.MediaObjectKey is { } key && !media.R2.Deleted.Contains(key))
        {
            media.PendingPaymentIds.Add(p.Id);
            media.PendingKeys.Add(key);
            var queued = media.R2.Failed.Contains(key)
                || _db.ChangeTracker.Entries<OrphanedMediaObject>().Any(e =>
                    e.State is EntityState.Added or EntityState.Modified && e.Entity.ObjectKey == key)
                || await _db.OrphanedMediaObjects.AnyAsync(o => o.ObjectKey == key, ct);
            if (!queued)
                _db.OrphanedMediaObjects.Add(new OrphanedMediaObject
                {
                    Id = Guid.NewGuid(),
                    ObjectKey = key,
                    ShopperId = media.ShopperId,
                    PaymentId = p.Id,
                    CreatedAt = media.Now,
                    LastAttemptAt = media.Now,
                    LastError = FoundAfterLockError,
                });
        }
        p.PayerName = "";
        p.RecipientIban = null;
        p.RecipientName = null;
        p.MediaObjectKey = null;
        p.MediaContentType = null;
        p.WpfCustomerId = null;
        _db.Entry(p).Property(x => x.WpfCustomerId).IsModified = true;

        // Damga YALNIZCA silinecek bir şey kalmadığında. Dosya hâlâ
        // kovadayken "dekont silindi" demek, kimsenin bir daha
        // sorgulamayacağı kalıcı bir yalan üretiyordu.
        if (!media.PendingPaymentIds.Contains(p.Id))
            p.PdfPurgedAt = media.Now;
    }

    /// <summary>Adım 2b: yalnız müşteri bağı (Karar 8 (i), (ii)); ad, alıcı ve medya alanları, PdfPurgedAt ve shopper bağı asla
    /// yazılmaz. Okunan değer boş olsa da yazılır (yeniden denemede tazelenen satır).</summary>
    private void ClearPaymentCustomer(Payment p)
    {
        p.WpfCustomerId = null;
        _db.Entry(p).Property(x => x.WpfCustomerId).IsModified = true;
    }

    /// <summary>Adım 3: <see cref="WpfCustomerProjection.ScrubPersonal"/>'ın boşalttığı her sütun okunan değer boş olsa da
    /// yazılır (bütün dal düzeltmesi W8A madde 1 a; gerekçe adım 3'te). Liste ScrubPersonal'ınkiyle birebirdir: oraya eklenen
    /// alan buraya da eklenir (SQL testi her alanı ScrubPersonal'dan yansımayla bulur:
    /// <c>ShopperPurgeServiceConcurrencyTests.Silmenin_okumasindan_sonra_projeksiyona_yazilan_kisisel_alanlar_da_bosalir</c>).</summary>
    private void ForceScrubbedColumns(WpfCustomerProjection c)
    {
        var entry = _db.Entry(c);
        entry.Property(x => x.FullName).IsModified = true;
        entry.Property(x => x.DisplayName).IsModified = true;
        entry.Property(x => x.Phone).IsModified = true;
        entry.Property(x => x.Email).IsModified = true;
        entry.Property(x => x.TcknProtected).IsModified = true;
        entry.Property(x => x.Address).IsModified = true;
        entry.Property(x => x.City).IsModified = true;
        entry.Property(x => x.District).IsModified = true;
        entry.Property(x => x.WhatsAppConsent).IsModified = true;
        entry.Property(x => x.SmsConsent).IsModified = true;
        entry.Property(x => x.InvoiceTitle).IsModified = true;
        entry.Property(x => x.InvoiceTaxNumberProtected).IsModified = true;
        entry.Property(x => x.InvoiceTaxOffice).IsModified = true;
        entry.Property(x => x.InvoiceEInvoiceDeclared).IsModified = true;
        entry.Property(x => x.InvoiceAddressSameAsShipping).IsModified = true;
        entry.Property(x => x.InvoiceCity).IsModified = true;
        entry.Property(x => x.InvoiceDistrict).IsModified = true;
        entry.Property(x => x.InvoiceAddress).IsModified = true;
    }

    /// <summary>Ödemelerin güncelleme anı kayıt anında: <c>max(tazelenen değer, kayıt anı)</c>. İşin başındaki an kilit beklemesi
    /// (lisans başına en çok 30 sn) ve yeniden deneme kadar geride kalır; uçuştaki dekont kararı ödemeyi kayıt anı damgasıyla yazmışsa
    /// geri çekilen damga WPF'in <c>payments/since</c> imlecinin gerisine düşer, değişiklik masaüstüne inmezdi
    /// (<see cref="ReverseSyncCursor"/>).</summary>
    private void StampPaymentsAtSave()
    {
        var at = DateTimeOffset.UtcNow;
        foreach (var entry in _db.ChangeTracker.Entries<Payment>())
            if (entry.State == EntityState.Modified)
            {
                var read = entry.Property(x => x.UpdatedAt).OriginalValue;
                entry.Entity.UpdatedAt = read > at ? read : at;
            }
    }

    /// <summary>
    /// 3b'nin arama kümesi (S4 planı Karar 8): lisans başına projeksiyon anahtarları ve onlara birleştirilmiş kopyalar
    /// (<c>BankSubjectScrub.WithMergedCopiesAsync</c>'in geçici kopya süzgeçli eşi), geçici kopya sınırıyla. İzinli
    /// anahtarlar: silinen shopper'ın o lisanstaki müşterili (<c>WpfCustomerId</c> dolu, yani projeksiyon anahtarı veren)
    /// bağlantılarının (<c>Platform</c>, <see cref="WpfCustomerProjection.IdentityKeyOf"/>(kullanıcı adı)) çiftleri, eksi
    /// lisansta başka bir shopper'ın aynı çiftli bağlantıları (durumu ne olursa olsun: müşterili, beklemede, kanıt kaybıyla
    /// boşalmış, ayrılmış). Geçici kayıt bağlantının normalleştirilmiş platformu ve kullanıcı adıyla açılır; devralma,
    /// birleştirme ve yazım düzeltmesi ikisini de değiştirmez (düzeltme bağın kullanıcı adını da yazmaz, spec 2026-12-22 §12).
    /// Karşılaştırılan geçici kopyanın KENDİ anahtarıdır, asıl kaydınki değil: kopyanın anahtarı asılınkinden farklı olabilir
    /// (yazım düzeltmesinde T'nin yazımıyla düzleşen geçici kopya, "@" ikizi) ve kural bundan etkilenmez. Yazım düzeltmesinin
    /// T'si hiç geçici değildir (<c>wrong-shopper-created</c> reddi): olağan kopya olarak, anahtarına bakılmadan kümeye girer.
    /// <para>Öbür bağlantılar tembel okunur: yalnız aramanın sınırına anahtarı izinli adaylardan olan bir geçici kopya
    /// geldiğinde ve yalnız o kopyaların henüz okunmamış platformları için, izlemesiz; lisans başına önbelleklenir. Çoğu
    /// silmede (geçici kopya yok) hiç okunmaz. Kullanıcı adıyla SQL'de ön süzme yapılmaz: anahtar bellekte
    /// <see cref="WpfCustomerProjection.IdentityKeyOf"/> ile hesaplanır (C# işlevi; SQL karşılaştırması collation'a bağlı,
    /// anahtarla birebir tutmaz).</para>
    /// </summary>
    private async Task<ILookup<Guid, Guid>> SearchCustomersAsync(Guid shopperId,
        IReadOnlyCollection<(Guid LicenseId, Guid WpfCustomerId)> projectionKeys, IReadOnlyCollection<ShopperLinkKey> links,
        CancellationToken ct)
    {
        var customers = new List<(Guid LicenseId, Guid WpfCustomerId)>();
        foreach (var group in projectionKeys.GroupBy(k => k.LicenseId))
        {
            var licenseId = group.Key;
            var own = links
                .Where(l => l.LicenseId == licenseId && l.WpfCustomerId is not null)
                .Select(l => (l.Platform, WpfCustomerProjection.IdentityKeyOf(l.Username)))
                .ToHashSet();
            // Lisansın önbelleği: okunmuş platformlar ve onlarda başka shopper'ların bağlantı anahtarları.
            var readPlatforms = new HashSet<string>(StringComparer.Ordinal);
            var others = new HashSet<(string Platform, string IdentityKey)>();

            async Task<IReadOnlySet<(string Platform, string IdentityKey)>> AllowedAsync(
                IReadOnlyCollection<(string Platform, string IdentityKey)> reached, CancellationToken token)
            {
                var candidates = reached.Where(own.Contains).ToList();
                var unread = candidates.Select(k => k.Platform).Where(p => !readPlatforms.Contains(p)).Distinct().ToList();
                if (unread.Count > 0)
                {
                    var rows = await _db.ShopperBroadcasterLinks.AsNoTracking()
                        .Where(l => l.LicenseId == licenseId && l.ShopperId != shopperId && unread.Contains(l.Platform))
                        .Select(l => new { l.Platform, l.Username })
                        .ToListAsync(token);
                    others.UnionWith(rows.Select(o => (o.Platform, WpfCustomerProjection.IdentityKeyOf(o.Username))));
                    readPlatforms.UnionWith(unread);
                }
                return candidates.Where(k => !others.Contains(k)).ToHashSet();
            }

            foreach (var id in await BankSubjectScrub.WithMergedCopiesAsync(_db, licenseId, group.Select(k => k.WpfCustomerId),
                         AllowedAsync, ct))
                customers.Add((licenseId, id));
        }
        return customers.ToLookup(k => k.LicenseId, k => k.WpfCustomerId);
    }

    /// <summary>3b'nin bir yazım düzeltmesi işareti: lisans, T'nin kullanıcı adı anahtarı (<see cref="BankTextNormalizer.UsernameKey"/>),
    /// düzeltmenin anı ve anahtarın lisansta silme kümesi dışında da taşınıp taşınmadığı. An yalnız o durumda (HeldElsewhere)
    /// sınırdır (3b).</summary>
    private sealed record AliasMarker(Guid LicenseId, string Key, DateTimeOffset At, bool HeldElsewhere);

    /// <summary>
    /// 3b'nin yazım düzeltmesi işaretleri (spec 2026-12-22 §9 #8, §13; S5 kural 6; kural 3b'de). Kanıt düzeltme kaydından okunur,
    /// takma ad satırından değil: "Kaldır" yalnız yeni kaynakların bağlanmasını durdurur, düzeltmeden önceki kanıtın kapsamını
    /// değil. Lisans başına: gerçek tarafı arama kümesinde olan düzeltme kayıtları; arama kümesi silinen asıl kayıtları ve onlara
    /// birleştirilmiş kopyaları taşıdığı için bunlar silinen bir asıl kayda kopya zinciriyle çözülenlerdir. Eski anahtar kaydın
    /// yanlış tarafının satırından (kopya kullanıcı adını korur, IgnoreQueryFilters). Anahtar boşsa ya da lisansta bugünkü aramanın
    /// zaten aradığı bir anahtarsa (T ile R'nin anahtarı yalnız '_' ya da '.' farkıyla eşittir, en sık durum) işaret yok: bugünkü
    /// arama zaten kapsar. Aynı anahtarın birden çok kaydı varsa en yeni an (iki koşul da ana göre tekdüze; birleşim odur).
    /// <see cref="AliasMarker.HeldElsewhere"/>: lisansta arama kümesi dışında o anahtarı taşıyan bir kayıt var mı (asıl, kopya ya
    /// da silinmiş; platform fark etmez, işaret platform taşımaz). Kolonu yok: kullanıcı adından bellekte hesaplanır, yalnız
    /// işaret çıkan lisansta. İzlemez.
    /// </summary>
    private async Task<List<AliasMarker>> AliasMarkersAsync(ILookup<Guid, Guid> purgedCustomers,
        IReadOnlyDictionary<Guid, string> usernames, CancellationToken ct)
    {
        var markers = new List<AliasMarker>();
        foreach (var group in purgedCustomers)
        {
            var licenseId = group.Key;
            var searchSet = group.ToHashSet();
            var ids = searchSet.ToList();
            var records = await _db.CustomerUsernameFixRecords.AsNoTracking()
                .Where(r => r.LicenseId == licenseId && ids.Contains(r.RealCustomerId))
                .Select(r => new { r.WrongCustomerId, r.At })
                .ToListAsync(ct);
            if (records.Count == 0) continue;

            var wrongIds = records.Select(r => r.WrongCustomerId).Distinct().ToList();
            var wrongNames = await _db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.LicenseId == licenseId && wrongIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Username })
                .ToDictionaryAsync(p => p.Id, p => p.Username, ct);
            var searched = ids.Where(usernames.ContainsKey)
                .Select(id => BankTextNormalizer.UsernameKey(usernames[id]))
                .ToHashSet(StringComparer.Ordinal);
            var wanted = records
                .Where(r => wrongNames.ContainsKey(r.WrongCustomerId))
                .Select(r => (Key: BankTextNormalizer.UsernameKey(wrongNames[r.WrongCustomerId]), r.At))
                .Where(r => r.Key.Length > 0 && !searched.Contains(r.Key))
                .GroupBy(r => r.Key, StringComparer.Ordinal)
                .Select(g => (Key: g.Key, At: g.Max(r => r.At)))
                .ToList();
            if (wanted.Count == 0) continue;

            var keys = wanted.Select(w => w.Key).ToHashSet(StringComparer.Ordinal);
            var heldElsewhere = (await _db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
                    .Where(p => p.LicenseId == licenseId)
                    .Select(p => new { p.Id, p.Username })
                    .ToListAsync(ct))
                .Where(p => !searchSet.Contains(p.Id))
                .Select(p => BankTextNormalizer.UsernameKey(p.Username))
                .Where(keys.Contains)
                .ToHashSet(StringComparer.Ordinal);
            markers.AddRange(wanted.Select(w => new AliasMarker(licenseId, w.Key, w.At, heldElsewhere.Contains(w.Key))));
        }
        return markers;
    }

    /// <summary>Arama kümesindeki müşterilerden birini gösteren ve silinen shopper'ın olmayan ödemeler (Karar 8): shopper'sız
    /// satırlar ve başka shopper'ların satırları. Shopper'ın kendi satırları <c>ShopperId</c> ile ayrıca okunur. Boş müşteri
    /// bağı aranmaz. Kilitten sonra, izleyerek.</summary>
    private async Task<List<Payment>> PaymentsOfCustomersAsync(Guid shopperId, ILookup<Guid, Guid> customers,
        CancellationToken ct)
    {
        var payments = new List<Payment>();
        foreach (var group in customers)
            payments.AddRange(await PaymentsOfCustomers(shopperId, group.Key, group.ToList()).ToListAsync(ct));
        return payments;
    }

    /// <summary><see cref="PaymentsOfCustomersAsync"/>'in kilitten önceki eşi: izlemesiz, yalnız Id, lisans, sınıf ve dosya anahtarı
    /// (kilit kümesi ve shopper'sız dekontun R2 hedefi).</summary>
    private async Task<List<CustomerPaymentKey>> CustomerPaymentKeysAsync(Guid shopperId, ILookup<Guid, Guid> customers,
        CancellationToken ct)
    {
        var keys = new List<CustomerPaymentKey>();
        foreach (var group in customers)
            keys.AddRange(await PaymentsOfCustomers(shopperId, group.Key, group.ToList())
                .Select(p => new CustomerPaymentKey(p.Id, p.LicenseId, p.ShopperId == null && p.Source == PaymentSource.Receipt,
                    p.MediaObjectKey))
                .ToListAsync(ct));
        return keys;
    }

    private IQueryable<Payment> PaymentsOfCustomers(Guid shopperId, Guid licenseId, List<Guid> ids) =>
        _db.Payments.Where(p => p.LicenseId == licenseId && p.WpfCustomerId != null && ids.Contains(p.WpfCustomerId.Value)
            && (p.ShopperId == null || p.ShopperId != shopperId));

    /// <summary>Karar 8 (iii): shopper'sız dekont (eski WhatsApp akışı). Tek kişisi silinen müşteridir: 2. adımın bütün kuralı.
    /// Shopper'sız banka satırı (i) ve başka shopper'ın ödemesi (ii) değildir.</summary>
    private static bool IsLegacyReceipt(Payment p) => p.ShopperId is null && p.Source == PaymentSource.Receipt;

    /// <summary>Ödemede adım 2'nin silecek kişisel alanı kaldı mı.</summary>
    private static bool HasPersonalFields(Payment p)
        => !string.IsNullOrEmpty(p.PayerName) || p.RecipientIban is not null || p.RecipientName is not null
            || p.MediaObjectKey is not null || p.MediaContentType is not null || p.WpfCustomerId is not null;

    /// <summary>Shopper satırında adım 6'nın silecek kişisel alanı (kaydın hedefindeki alanlar) kaldı mı.</summary>
    private static bool HasPersonalFields(Shopper s)
        => s.FullName != PurgedName || !string.IsNullOrEmpty(s.Phone) || !string.IsNullOrEmpty(s.Address)
            || s.Email is not null || s.TcProtected is not null;

    /// <summary>
    /// Kanıt <paramref name="key"/> kullanıcı adı anahtarını TAM taşıyor mu (adım 3b'deki madde): eşleştiricinin
    /// biçimlerinde (<c>PaymentMatcher.ComputeAsync</c>: <c>username={key}</c>, <c>username={key};iban-memory</c>,
    /// <c>conflict:username={key},iban-memory</c>; yeniden değerlendirmede sonuna <c>;reeval</c>) anahtardan sonra son, ';' ya da
    /// ',' gelir. Önek araması ("ali" → "username=alican") başka müşterinin kanıtını ve hareketinin metnini geri dönüşsüz silerdi.
    /// 3b'nin iki araması (silinen kayıtların anahtarları ve yazım düzeltmesi işaretleri) bunu kullanır: biçim değişirse
    /// eşleştiriciyle birlikte yalnız burası değişir. SQL'e çevrilir.
    /// </summary>
    private static Expression<Func<PaymentMatch, bool>> EvidenceNamesKey(string key)
    {
        var marker = "username=" + key;
        var markerThenSemicolon = marker + ";";
        var markerThenComma = marker + ",";
        return m => m.Evidence != null
            && (m.Evidence.EndsWith(marker) || m.Evidence.Contains(markerThenSemicolon) || m.Evidence.Contains(markerThenComma));
    }

    /// <summary>İki yüklemin VEYA'sı tek yüklem olarak: sağdakinin parametresi soldakine bağlanır, EF ikisini aynı sorguda
    /// çevirir.</summary>
    private static Expression<Func<PaymentMatch, bool>> OrElse(Expression<Func<PaymentMatch, bool>> left,
        Expression<Func<PaymentMatch, bool>> right)
    {
        var parameter = left.Parameters[0];
        var rightBody = new ParameterRebinder(right.Parameters[0], parameter).Visit(right.Body);
        return Expression.Lambda<Func<PaymentMatch, bool>>(Expression.OrElse(left.Body, rightBody), parameter);
    }

    /// <summary>İfadedeki bir lambda parametresini başkasıyla değiştirir (<see cref="OrElse"/>).</summary>
    private sealed class ParameterRebinder(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }

    /// <summary>Satır silinen kişinin bu lisanstaki müşteri kimliklerinden birine bağlı mı (öneri ya da gerçek müşteri).</summary>
    private static bool IsLinked(PaymentMatch match, ILookup<Guid, Guid> purgedCustomers)
        => purgedCustomers[match.LicenseId].Any(id => BankSubjectScrub.References(match, id));

    /// <summary>Denetim satırlarının lisansları (satır başına bir; imha kaydı lisans başına): ayrıntının gösterdiği kimliğin
    /// lisansı, AuditLogs'ta lisans sütunu yok. Ayrıntı boşaltılmadan ÖNCE çağrılır.</summary>
    private static List<Guid?> LicensesOf(IEnumerable<AuditLogEntry> audits, IReadOnlyDictionary<Guid, Guid> customers)
    {
        var byDetails = customers.ToDictionary(kv => BankSubjectScrub.ManualMatchAuditDetails(kv.Key), kv => kv.Value,
            StringComparer.OrdinalIgnoreCase);
        return audits.Select(a => a.Details is { } d && byDetails.TryGetValue(d, out var l) ? (Guid?)l : null).ToList();
    }

    /// <summary>Eşleşme satırına 3b kuralını uygular: satırın lisansındaki silinen her kimlik için
    /// <see cref="BankSubjectScrub.MatchForCustomer"/>. Kişiye bağlı satırda kimlik ve kanıt, bağlı olmayan (named) satırda
    /// yalnız kanıt boşalır; önerisi silinen kişi olan soru önerisiz kalır (S4 planı Karar 6). Yeniden uygulanabilir: yeniden
    /// denemede tazelenen satıra da aynısı (tazeleme revizyonun özgün değerini de tazeler).</summary>
    private static void ScrubMatch(LicenseDbContext db, PaymentMatch match, ILookup<Guid, Guid> purgedCustomers, DateTimeOffset now)
    {
        var ids = purgedCustomers[match.LicenseId];
        if (!ids.Any())
        {
            BankSubjectScrub.MatchEvidence(match, now);
            return;
        }
        foreach (var id in ids) BankSubjectScrub.MatchForCustomer(db, match, id, now);
    }

    /// <summary>Öneriyi kişi alanında taşıyan karar olayları (kontrolcü kararı 31): ilk değerlendirme, yeniden değerlendirme ve
    /// "Hayır". <see cref="BankDecisionActions.Confirmed"/> kararın müşterisini taşır, bu kurala girmez.</summary>
    private static readonly string[] ProposalEventActions =
        [BankDecisionActions.Evaluated, BankDecisionActions.Reevaluated, BankDecisionActions.Declined];

    /// <summary>
    /// Adım 3d'nin ek kuralı (kontrolcü kararı 31): 3b'nin öneri kuralının önerisini boşalttığı satırların
    /// (<see cref="BankSubjectScrub.IbanDerivedProposal"/>'ın <see cref="BankSubjectScrub.LinkedMatchTarget"/> döndürdükleri)
    /// hareketlerinde, kişi alanı satırın okunan önerisine (izlenen satırın özgün değeri: kural alanı az önce boşalttı) eşit olan
    /// <see cref="ProposalEventActions"/> olayları. Satırın lisansıyla süzülür. Kişi alanı DOLU olanları döner: bu silmenin henüz
    /// boşaltmadığı olaylar (çağıran boşaltmadan ÖNCE çağırır). İzlenerek okur, yazmaz.
    /// </summary>
    private async Task<List<BankDecisionEvent>> IbanDerivedProposalEventsAsync(IEnumerable<PaymentMatch> rows,
        CancellationToken ct)
    {
        var events = new List<BankDecisionEvent>();
        foreach (var license in rows.GroupBy(m => m.LicenseId))
        {
            var licenseId = license.Key;
            var proposals = new HashSet<(Guid TxId, Guid Customer)>();
            foreach (var m in license)
                if (_db.Entry(m).Property(x => x.ProposedWpfCustomerId).OriginalValue is { } proposed)
                    proposals.Add((m.BankTransactionId, proposed));
            if (proposals.Count == 0) continue;
            var txIds = proposals.Select(p => p.TxId).Distinct().ToList();
            var candidates = await _db.BankDecisionEvents
                .Where(e => e.LicenseId == licenseId && e.TxId != null && txIds.Contains(e.TxId.Value) && e.WpfCustomerId != null
                    && ProposalEventActions.Contains(e.Action))
                .ToListAsync(ct);
            events.AddRange(candidates.Where(e => e is { TxId: { } tx, WpfCustomerId: { } customer }
                && proposals.Contains((tx, customer))));
        }
        return events;
    }

    /// <summary>
    /// Silmeyi tek SaveChanges'te kaydeder. <see cref="PaymentMatch.UpdatedAt"/>
    /// eşzamanlılık jetonudur: kanıt boşaltmasının UPDATE'i
    /// <c>WHERE UpdatedAt = özgün</c> taşır. Eşleşme okunduktan sonra gölge
    /// eşleştirme ona yazdıysa (çekimin eşleştiricisi, telafi taraması, dekont
    /// bağdaştırması, admin kararı) kayıt DbUpdateConcurrencyException'la düşer
    /// ve bütün silme geri alınır — R2'deki dekontlar ise çoktan silinmiştir.
    /// Çakışan girdilerin HEPSİ boşaltılan eşleşme, hareket ya da sipariş ise
    /// boşaltılan eşleşmeler DB'den tazelenir (eşzamanlı yazanın değerleri kalır),
    /// 3b kuralı yeniden uygulanır (kişinin kimliği ve kanıt) ve BİR kez daha
    /// kaydedilir; ikinci çakışma <see cref="RetriedSaveConflictException"/> olur, <see cref="PurgeAsync"/> izleyiciyi ayırıp
    /// meşgul iletisine çevirir (kontrolcü kararı 33). Başka bir varlığın çakışması
    /// eskisi gibi doğrudan yukarı gider; projeksiyonunki <see cref="PurgeAsync"/>'te
    /// bir kez baştan denenir (<see cref="IsProjectionConflict"/>).
    ///
    /// <para>Hareketin jetonu yoktur, ama metni boşaltılan hareket okunduktan sonra
    /// başka bir yoldan silinebilir (saklama işi, hesap reddi, "Kaldır ve sil";
    /// eşleşmesi FK kaskadıyla gider): UPDATE 0 satır etkiler. Aynı yollar kişinin
    /// IBAN hafızasını da siler: DELETE 0 satır etkiler. Hareketler ve hafızalar
    /// da tazelenir; silinmiş olan ayrılır, kalan hareketin metni yeniden
    /// boşaltılır, kalan hafıza yeniden silinir. İmha kaydının sayısı ilk
    /// okumadandır: bu yarışta arada silinen satır iki kayıtta (bu ve silen
    /// yolunki) sayılabilir.</para>
    ///
    /// <para>Ters yön: tazelenen eşleşmeyi eşzamanlı yazan (dekont bağdaştırması,
    /// elle eşleme) silinen kişiye bağlamışsa havalenin IBAN'ını da öğretmiş
    /// olabilir. Kimliği 3b kuralı boşaltır; o bağ da
    /// <see cref="ScrubLateIbanMemoriesAsync"/> ile silinir, kaydı ayrıca yazılır.</para>
    ///
    /// <para>3b'nin IBAN'dan türeyen öneri kuralının yazdığı satırlar da tazelenir
    /// ve kimlik kuralı onlara da uygulanır: eşzamanlı yazan onları silinen kişiye
    /// bağlamış olabilir (ters yön). İlk denemenin okuyup yazmadığı eşleşme
    /// satırları izleyiciden ayrılır, yeniden sorgu onları taze okur. Kural ilk
    /// okumanın ve geç bağların özetlerinden gelen hareketlerin satırlarına yeniden
    /// uygulanır (<see cref="ScrubIbanDerivedProposalsAsync"/>), yalnız yeni bulunan
    /// satırın kaydı ayrıca yazılır.</para>
    ///
    /// <para>Aynısı sipariş metni boşaltması için (ayar açıkken, adım 3a):
    /// <see cref="Order.SyncVersion"/> jetondur ve eşzamanlı bir
    /// <c>orders/sync</c> güncellemesi onu ilerletir. Sipariş tazelenir (eşzamanlı
    /// yazanın birimleri kalır; o yol metne dokunmaz), metin yeniden boşaltılır.
    /// Çakışan girdiler eşleşme, hareket, hafıza, sipariş ya da denetim satırı
    /// olabilir; hepsi her zaman birlikte tazelenir.</para>
    ///
    /// <para>Elle eşleme denetim satırının (adım 3c) jetonu yok, ama okunduktan sonra
    /// 24 aylık denetim budaması onu silebilir: UPDATE 0 satır etkiler. Tazelenir,
    /// silinmiş olan ayrılır, kalanın ayrıntısı yeniden boşaltılır. Tazelenen eşleşmeyi
    /// eşzamanlı bir elle eşleme silinen kişiye bağladıysa sayfa kararın ardından
    /// denetim satırını yazar: kişinin denetim satırları yeniden sorgulanır
    /// (<see cref="ScrubLateManualMatchAuditsAsync"/>), yeni bulunan ayrı kayıtla
    /// boşaltılır. Bu silmenin kaydından SONRA yazılan satırı yakalamaz: elle eşleme
    /// silinmiş müşteriyi reddeder (<c>PurgedAt</c>); kalan pencere, eşlemenin müşteri
    /// denetimiyle sayfanın denetim satırını yazması arasıdır.</para>
    ///
    /// <para>Ödemeler (S4 planı Karar 2 "Kilitsiz kalanlar", Karar 8): kilitsiz bir dekont kararı (ret, düz onay) ya da gölge yolu
    /// ödemeyi okunduktan sonra yazabilir (<see cref="Payment.Status"/> jetonu). Ödemeler sınıfına göre tazelenir: 2. adımın bütün
    /// kuralını alanlara (<c>ShopperId</c>'li ve shopper'sız dekont) kural ve yeni anahtar kuralı yeniden uygulanır; yalnız müşteri
    /// kaydıyla bulunan shopper'sız banka satırına ve başka shopper'ın ödemesine YALNIZ müşteri bağının boşaltması: onların adı, alıcı
    /// ve medya alanları ve PdfPurgedAt'i asla yazılmaz. Karar olayları (adım 3d) da: saklama işi (kilitsiz) olayı arada silebilir,
    /// UPDATE 0 satır etkiler; tazelenir, silinmiş olan ayrılır, kalanın kişi alanı yeniden boşalır (sayım ilk okumadandır).
    /// Ödemelerin güncelleme anı her kayıttan hemen önce basılır (<see cref="StampPaymentsAtSave"/>).</para>
    ///
    /// <para>Açık işlemde (ilişkisel sağlayıcı) düşen kayıt EF'in kayıt noktasına geri sarılır; yeniden deneme aynı işlemde ve
    /// kilitler tutulurken koşar.</para>
    /// </summary>
    /// <returns>Yalnız yeniden denemenin bulduğu, eşzamanlı öğrenilmiş hafızalar ve onların hareketleri (sonuca eklenir).</returns>
    private async Task<(int Memories, int Transactions)> SaveAsync(
        PendingBankScrub bank,
        IReadOnlyCollection<Order> scrubbedOrders,
        MediaScrub media,
        Action<Guid?, string, string, int> record,
        DateTimeOffset now,
        CancellationToken ct)
    {
        try
        {
            StampPaymentsAtSave();
            await _db.SaveChangesAsync(ct);
            return (0, 0);
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0
            && ex.Entries.All(e => (e.Entity is PaymentMatch && (bank.Matches.Count > 0 || bank.IbanDerived.Count > 0))
                || (e.Entity is BankTransaction && bank.Transactions.Count > 0)
                || (e.Entity is CustomerIbanMemory && bank.IbanMemories.Count > 0)
                || (e.Entity is AuditLogEntry && bank.ManualMatchAudits.Count > 0)
                || (e.Entity is Order && scrubbedOrders.Count > 0)
                || (e.Entity is Payment p && (bank.FullScrubPayments.Contains(p) || bank.CustomerOnlyPayments.Contains(p)))
                || (e.Entity is BankDecisionEvent && bank.DecisionEvents.Count > 0)))
        {
            _log.LogInformation(
                "[ShopperPurge] Banka eşleşmesi, hareket metni, IBAN hafızası, elle eşleme denetimi, sipariş metni, ödeme ya da karar "
                + "olayı boşaltılırken eşzamanlı bir yazıyla çakıştı; satırlar tazelenip bir kez yeniden deneniyor");
            foreach (var p in bank.FullScrubPayments)
            {
                var entry = _db.Entry(p);
                await entry.ReloadAsync(ct);
                if (entry.State == EntityState.Detached) continue;
                await ScrubPaymentAsync(p, media, ct);
            }
            foreach (var p in bank.CustomerOnlyPayments)
            {
                var entry = _db.Entry(p);
                await entry.ReloadAsync(ct);
                if (entry.State == EntityState.Detached) continue;
                // Kontrolcü kararı 29: eşzamanlı yazar satırı silinen küme dışındaki bir müşteriye bağladıysa o, başka kişinin geçerli
                // bağıdır; koparılmaz. Boş ya da silinen kümeyi gösteren bağ yine boşalır (boşken de: IsModified, yukarıdaki kural).
                // Sayım ilk okumadandır (bu yöntemin sözleşmesi; kayıt SaveAsync'ten önce eklendi, azaltılmaz): atlanan satır imha
                // kaydında ve sonucun PaymentCustomersCleared'inde sayılı kalır. Kayıt yine doğrudur: o satırda silinen kişiye giden
                // bağ kalmadı; yalnız onu boşaltan bu silme değil, eşzamanlı yazardır.
                if (p.WpfCustomerId is { } current && !bank.PurgedCustomers[p.LicenseId].Contains(current)) continue;
                ClearPaymentCustomer(p);
            }
            foreach (var e in bank.DecisionEvents)
            {
                var entry = _db.Entry(e);
                await entry.ReloadAsync(ct);
                // Saklama işi arada sildi (ayrıldı); kalanın kişi alanı yeniden boşalır.
                if (entry.State == EntityState.Detached) continue;
                BankSubjectScrub.DecisionEvent(e);
            }
            // Yalnız bildirilen girdi değil, boşaltılan her satır tazelenir:
            // SQL Server'da EF ilk çakışan komutta durur, sonraki çakışan satırı
            // bildirmez. Küme tek kişinin satırları, küçük.
            foreach (var m in bank.Matches)
            {
                var entry = _db.Entry(m);
                await entry.ReloadAsync(ct);
                // Arada silinmiş (ayrıldı). Tazelenen satıra kural yeniden uygulanır (idempotent).
                if (entry.State == EntityState.Detached)
                    continue;
                ScrubMatch(_db, m, bank.PurgedCustomers, now);
            }
            // IBAN'dan türeyen öneri kuralının satırları da tazelenir ve 3b kuralı onlara da uygulanır: eşzamanlı yazan (dekont
            // bağdaştırması, elle eşleme) satırı silinen kişiye bağlamış olabilir ("Ters yön"); kural yeniden uygulanabilir, bu
            // özetlerin açıklaması zaten siliniyor. Öneri kuralı aşağıda yeniden uygulanır (ScrubIbanDerivedProposalsAsync).
            // Kimlik kuralının satırı yukarıda tazelendi, ikinci kez tazelenmez.
            foreach (var m in bank.IbanDerived.Where(m => !bank.Matches.Contains(m)))
            {
                var entry = _db.Entry(m);
                await entry.ReloadAsync(ct);
                if (entry.State == EntityState.Detached) continue;
                ScrubMatch(_db, m, bank.PurgedCustomers, now);
            }
            foreach (var t in bank.Transactions)
            {
                var entry = _db.Entry(t);
                await entry.ReloadAsync(ct);
                if (entry.State == EntityState.Detached) continue;
                BankSubjectScrub.Transaction(t, now);
            }
            foreach (var memory in bank.IbanMemories)
            {
                var entry = _db.Entry(memory);
                await entry.ReloadAsync(ct);
                // Arada silinmiş (ayrıldı). Tazeleme kalanı Unchanged'e çeker: silme yeniden işaretlenir.
                if (entry.State == EntityState.Detached) continue;
                _db.CustomerIbanMemories.Remove(memory);
            }
            foreach (var o in scrubbedOrders)
            {
                var entry = _db.Entry(o);
                await entry.ReloadAsync(ct);
                if (entry.State == EntityState.Detached) continue;
                ScrubOrderText(o, now);
            }
            foreach (var a in bank.ManualMatchAudits)
            {
                var entry = _db.Entry(a);
                await entry.ReloadAsync(ct);
                // Denetim budaması arada sildi (ayrıldı); kalanın ayrıntısı yeniden boşaltılır.
                if (entry.State == EntityState.Detached) continue;
                BankSubjectScrub.ManualMatchAudit(a);
            }
            // İlk denemenin okuyup yazmadığı eşleşme satırları izleyicide okundukları hâliyle durur; öneri kuralının yeniden sorgusu
            // onları DB'den tazelemezdi (kimlik çözümlemesi), arada IBAN'dan türeyen öneri almış satır bayat görünürdü. Bekleyen
            // yazısı olmayan bu girdiler ayrılır, sorgu taze okur (PaymentMatchReconciler.ReevaluateUndecidedAsync deseni).
            // Yukarıda tazelenen satırlar ayrılmaz: değerleri tazedir ve yeniden sorgu onları aynı örnekle döndürür (kayıt bir kez).
            var refreshed = bank.Matches.Concat(bank.IbanDerived).ToHashSet();
            foreach (var entry in _db.ChangeTracker.Entries<PaymentMatch>()
                         .Where(e => e.State == EntityState.Unchanged && !refreshed.Contains(e.Entity)).ToList())
                entry.State = EntityState.Detached;
            var late = await ScrubLateIbanMemoriesAsync(bank, record, now, ct);
            await ScrubIbanDerivedProposalsAsync(bank, late.Bonds, record, now, ct);
            await ScrubLateManualMatchAuditsAsync(bank, record, ct);
            StampPaymentsAtSave();
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException second)
            {
                // Kontrolcü kararı 33: ikinci çakışma ham istisna olarak sayfaya çıkmaz (500); çağıran izleyiciyi ayırıp meşgul
                // iletisine çevirir (PurgeAsync).
                throw new RetriedSaveConflictException(second);
            }
            return (late.Bonds.Count, late.Transactions);
        }
    }

    /// <summary>Yeniden denenen kaydın ikinci jeton çakışması (<see cref="SaveAsync"/>; kontrolcü kararı 33): <see cref="PurgeAsync"/>
    /// izleyiciyi ayırır ve <see cref="BankDecisionExclusiveBusyException"/> fırlatır. İç istisna çakışmanın kendisidir.</summary>
    private sealed class RetriedSaveConflictException(DbUpdateConcurrencyException inner)
        : Exception("Silmenin kaydı yeniden denemede de eşzamanlı bir yazıyla çakıştı.", inner);

    /// <summary>2.-3d. adımların kaydedilmeyi bekleyen işi; yeniden deneme bunları tazeler. <paramref name="AuditCustomers"/>:
    /// 3c'nin aradığı kimlikler (3b'nin arama kümesi, <c>PurgedCustomers</c>) → lisans. <paramref name="IbanDerived"/>: 3b'nin
    /// IBAN'dan türeyen öneri kuralının yazdığı satırlar (<see cref="BankSubjectScrub.IbanDerivedProposal"/>).
    /// <paramref name="FullScrubPayments"/>: 2. adımın bütün kuralını alan ödemeler (<c>ShopperId</c>'li ve shopper'sız dekont,
    /// Karar 8 (iii)); <paramref name="CustomerOnlyPayments"/>: yalnız müşteri bağı boşalan ödemeler (Karar 8 (i), (ii));
    /// <paramref name="DecisionEvents"/>: kişi alanı boşalan karar olayları (adım 3d; öneri kuralının satırlarının olayları da,
    /// kontrolcü kararı 31: yeniden deneme onları da tazeler, süzgeç onların çakışmasını da kabul eder).</summary>
    private sealed record PendingBankScrub(
        IReadOnlyCollection<PaymentMatch> Matches,
        IReadOnlyCollection<BankTransaction> Transactions,
        IReadOnlyCollection<CustomerIbanMemory> IbanMemories,
        ILookup<Guid, Guid> PurgedCustomers,
        IReadOnlyCollection<AuditLogEntry> ManualMatchAudits,
        IReadOnlyDictionary<Guid, Guid> AuditCustomers,
        IReadOnlyCollection<PaymentMatch> IbanDerived,
        IReadOnlyCollection<Payment> FullScrubPayments,
        IReadOnlyCollection<Payment> CustomerOnlyPayments,
        IReadOnlyCollection<BankDecisionEvent> DecisionEvents);

    /// <summary>
    /// Yeniden denemede, ilk okumadan sonra yazılmış elle eşleme denetim satırı: eşzamanlı bir elle eşleme tazelenen eşleşmeyi
    /// silinen kişiye bağladıysa sayfa kararın ardından denetim satırını yazar. 3b kimliği eşleşmede boşaltır; denetim satırı
    /// kalsaydı bağ orada dururdu. Ayrıntı boşaltılır; ilk okumanın kaydı zaten eklendi, bunların kaydı ayrı satırdır.
    /// </summary>
    private async Task ScrubLateManualMatchAuditsAsync(
        PendingBankScrub bank, Action<Guid?, string, string, int> record, CancellationToken ct)
    {
        if (bank.AuditCustomers.Count == 0) return;
        var known = bank.ManualMatchAudits.Select(a => a.Id).ToHashSet();
        // İlk okumanın satırları veritabanında henüz dolu: sorguya yeniden girer (izlenen örnek döner), known ayırır.
        var late = (await BankSubjectScrub.ManualMatchAudits(_db.AuditLogs, bank.AuditCustomers.Keys).ToListAsync(ct))
            .Where(a => !known.Contains(a.Id))
            .ToList();
        if (late.Count == 0) return;
        var licenses = LicensesOf(late, bank.AuditCustomers);
        foreach (var a in late) BankSubjectScrub.ManualMatchAudit(a);
        foreach (var g in licenses.GroupBy(l => l))
            record(g.Key, BankSubjectScrub.ManualMatchAuditTarget, DataDestruction.Actions.Nulled, g.Count());
    }

    /// <summary>
    /// Yeniden denemede, ilk okumadan sonra silinen kişi adına öğrenilmiş IBAN hafızası: eşzamanlı yazan tazelenen eşleşmeyi
    /// ona bağlarken havalenin IBAN'ını öğretmiş olabilir (<c>PaymentMatchReconciler.LearnIbanAsync</c>). Kimliği 3b kuralı
    /// boşaltır; bağ kalsaydı IBAN ile kişi arasındaki ilişki KVKK silmesinden sonra da dururdu. Bağ silinir, özetinden gelen
    /// hareketlerin metni de (3b kuralı; saklama kuralının boşalttığı sayılmaz); o hareketlerin IBAN'dan türeyen önerisini
    /// <see cref="ScrubIbanDerivedProposalsAsync"/> boşaltır. İlk okumanın kaydı zaten eklendi: bunların kaydı ayrı satırdır,
    /// sayısı yalnız yeni bulunanlar.
    /// </summary>
    /// <returns>Yeni bulunan bağlar ve metni boşaltılan hareket sayısı.</returns>
    private async Task<(List<CustomerIbanMemory> Bonds, int Transactions)> ScrubLateIbanMemoriesAsync(
        PendingBankScrub bank, Action<Guid?, string, string, int> record, DateTimeOffset now, CancellationToken ct)
    {
        var known = bank.IbanMemories.Select(m => m.Id).ToHashSet();
        var bonds = new List<CustomerIbanMemory>();
        var transactions = 0;
        foreach (var group in bank.PurgedCustomers)
        {
            var licenseId = group.Key;
            var customers = group.ToList();
            var late = (await _db.CustomerIbanMemories
                    .Where(m => m.LicenseId == licenseId && customers.Contains(m.WpfCustomerId))
                    .ToListAsync(ct))
                .Where(m => !known.Contains(m.Id))
                .ToList();
            if (late.Count == 0) continue;
            _db.CustomerIbanMemories.RemoveRange(late);

            var hashes = late.Select(m => m.IbanHash).ToList();
            // İzlenen hareketler (3b'de okunmuş) izleyicideki değeriyle döner: yeniden boşaltılmış olanın metni zaten yok.
            var txs = (await _db.BankTransactions
                    .Where(t => t.LicenseId == licenseId && t.CounterpartyIbanHash != null
                        && hashes.Contains(t.CounterpartyIbanHash))
                    .ToListAsync(ct))
                .Where(BankSubjectScrub.HasText)
                .ToList();
            foreach (var t in txs) BankSubjectScrub.Transaction(t, now);

            record(licenseId, IbanMemoryTarget, DataDestruction.Actions.Deleted, late.Count);
            record(licenseId, TransactionTextTarget, DataDestruction.Actions.Nulled, txs.Count);
            bonds.AddRange(late);
            transactions += txs.Count;
        }
        return (bonds, transactions);
    }

    /// <summary>
    /// Yeniden denemede 3b'nin IBAN'dan türeyen öneri kuralı (<see cref="BankSubjectScrub.IbanDerivedProposalsAsync"/>): ilk
    /// okumanın bağlarına ve geç bağlara (<paramref name="lateBonds"/>, <see cref="ScrubLateIbanMemoriesAsync"/>). Tazelenen
    /// satırlara kural yeniden uygulanır; geç bağın özetinden gelen hareketin satırı ilk kez bulunur. İlk okumanın kaydı zaten
    /// eklendi: kaydı yalnız yeni bulunan satırların, ayrı satırda.
    /// </summary>
    private async Task ScrubIbanDerivedProposalsAsync(PendingBankScrub bank, IReadOnlyCollection<CustomerIbanMemory> lateBonds,
        Action<Guid?, string, string, int> record, DateTimeOffset now, CancellationToken ct)
    {
        var known = bank.Matches.Concat(bank.IbanDerived).ToHashSet();
        var written = await BankSubjectScrub.IbanDerivedProposalsAsync(_db, bank.IbanMemories.Concat(lateBonds), now, ct);
        foreach (var g in written.Where(x => !known.Contains(x.Match)).GroupBy(x => (x.Match.LicenseId, x.Target)))
            record(g.Key.LicenseId, g.Key.Target, DataDestruction.Actions.Nulled, g.Count());
    }

    /// <summary>
    /// Silinen asıl kayıtlara ve kopyalarına (<see cref="WithMergedCopiesAsync"/>)
    /// bağlı, metni henüz boşaltılmamış siparişler (adım 3a). Zaten boşaltılmış
    /// satır yeniden yazılmaz: tekrarlanan silme rowversion'ı ve akışı boşuna
    /// ilerletmez.
    /// </summary>
    private async Task<List<Order>> OrdersWithTextAsync(
        IReadOnlyCollection<WpfCustomerProjection> purged, CancellationToken ct)
    {
        var orders = new List<Order>();
        foreach (var group in purged.GroupBy(p => p.LicenseId))
        {
            var licenseId = group.Key;
            var ids = await WithMergedCopiesAsync(licenseId, group.Select(p => p.Id), ct);

            var hexes = ids.Select(id => id.ToString("N")).ToList();
            orders.AddRange(await _db.Orders
                .Where(o => o.LicenseId == licenseId
                    && hexes.Contains(o.CustomerId)
                    && (o.DisplayName != null || o.MessageText != "" || o.TextScrubbedAt == null))
                .ToListAsync(ct));
        }
        return orders;
    }

    /// <summary>
    /// Verilen asıl kayıtlar ve onlara birleştirilmiş kopyaları (eski Id'ler; asıl
    /// kayıtlar dahil). Kopyalar varsayılan sorgulardan gizli; burada açıkça istenir
    /// ve zincir <see cref="SalesCustomerDirectory.MaxHops"/> adım geriye izlenir
    /// (CustomerIdResolver'ın ileri yönde izlediği kadar). Eski Id'yle kalmış geç
    /// sipariş (3a) için; geçici kopya sınırı yok. 3c 3b'nin arama kümesini kullanır.
    /// Kural banka veri talebinin silmesiyle ortak (<see cref="BankSubjectScrub.WithMergedCopiesAsync"/>).
    /// </summary>
    private Task<HashSet<Guid>> WithMergedCopiesAsync(
        Guid licenseId, IEnumerable<Guid> canonical, CancellationToken ct)
        => BankSubjectScrub.WithMergedCopiesAsync(_db, licenseId, canonical, ct);

    /// <summary>Sipariş metnini boşaltır (<see cref="OrderTextScrub.Apply"/>);
    /// satır değiştiği için <see cref="Order.UpdatedAt"/> ilerler.
    /// <see cref="Order.SyncVersion"/> ilerlemez: metin birim değil, komutların
    /// beklenen sürümü değişmemeli (CustomerIdentityMerger'ın CustomerId
    /// taşımasıyla aynı gerekçe).</summary>
    private static void ScrubOrderText(Order order, DateTimeOffset now)
    {
        OrderTextScrub.Apply(order, now);
        order.UpdatedAt = now;
    }
}
