using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.Privacy;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Kaldırmanın sonucu. Yerel silme her durumda yapılmıştır. Obifin tarafı: <see cref="ObifinRemoved"/> kaldırıldı,
/// <see cref="ObifinFailed"/> kaldırılamadı, <see cref="ObifinUnowned"/> Obifin listesinde var ama bu lisansa ait olduğu
/// doğrulanamadı (dokunulmadı), <see cref="SharedObifinUser"/> Obifin kullanıcısı başka lisansta da kayıtlı (Obifin'e hiç
/// gidilmedi), <see cref="ObifinNotAttempted"/> yalnız yerel silme (otomatik hizmet sonu işi; Obifin'e gidilmedi).
/// <see cref="ObifinCopyDeletionId"/>: "Kaldır ve sil"in açtığı, Obifin'den yazılı silme teyidi bekleyen kayıt
/// (<c>ObifinCopyDeletions</c>); yalnız yerel silmede null. <see cref="Accounts"/> silinen hesap satırı;
/// <see cref="AccountsScrubbed"/> yalnız yerel silmede IBAN alanları boşaltılıp sahiplik kanıtı olarak bırakılan onaylı hesap.
/// <see cref="SubjectRequestsClosed"/>: silmenin kapattığı açık banka veri talebi sayısı — talep açık listeden ve son tarih
/// takibinden düşer ama başvurana yanıt yükümlülüğü sürer (KVKK m. 13/2); yönetici bildirimi ve hizmet sonu e-postası
/// (<see cref="SubjectRequestsNotice"/>) onu söyler. <see cref="IbanStates"/>: silinen IBAN durumu satırı (S4 planı Karar 17).</summary>
public sealed record BankRemovalResult(IReadOnlyList<long> ObifinRemoved, IReadOnlyList<long> ObifinFailed,
    IReadOnlyList<long> ObifinUnowned, bool ObifinUnreachable, bool SharedObifinUser, bool ObifinNotAttempted,
    int Transactions, int Matches, int Memories, int Gaps, int Accounts, int AccountsScrubbed, int BankConnections,
    Guid? ObifinCopyDeletionId, int SubjectRequestsClosed, int IbanStates)
{
    /// <summary>Kapanan talepler için yöneticiye not (sayı, kişisel veri yok); talep yoksa boş.</summary>
    public string SubjectRequestsNotice() => SubjectRequestsClosed == 0 ? ""
        : $"{SubjectRequestsClosed} açık banka veri talebi kapatıldı — başvurana yanıt verin (KVKK m. 13/2; sonuç metni talepte).";

    public bool NeedsManualObifinAction => ObifinNotAttempted || ObifinUnreachable || SharedObifinUser
        || ObifinFailed.Count > 0 || ObifinUnowned.Count > 0;

    /// <summary>Yöneticinin Obifin'de elle yapacağı iş (admin bildirimi, hizmet sonu e-postası ve "Kaldır ve sil"in teyit kaydı,
    /// <c>ObifinCopyDeletion.ManualAction</c>); kimlik bilgisi içermez. Elle iş yoksa boş.</summary>
    public string ManualActionText()
        => DescribeManualAction(ObifinNotAttempted, SharedObifinUser, ObifinUnreachable, ObifinFailed, ObifinUnowned);

    /// <summary><see cref="ManualActionText"/>'in tek tanımı: sonuç kurulmadan önce de (Obifin tarafı bilinince, teyit kaydı
    /// yazılırken) aynı metin üretilsin.</summary>
    internal static string DescribeManualAction(bool notAttempted, bool shared, bool unreachable, IReadOnlyList<long> failed,
        IReadOnlyList<long> unowned)
    {
        if (notAttempted)
            return "Obifin'e gidilmedi (yalnız yerel silme): admin/obifin'de bu lisans için 'Kaldır ve sil'e basın.";
        if (shared)
            return "Bu Obifin kullanıcısı başka bir lisansta da kayıtlı; Obifin'e hiç gidilmedi. Obifin panelinden YALNIZ bu " +
                "lisansın banka bağlantısını elle kaldırın, diğer lisansınkine dokunmayın.";
        if (unreachable)
            return "Obifin'e ulaşılamadı: Obifin panelinden bu lisansın banka bağlantılarını elle kaldırın.";
        var parts = new List<string>();
        if (failed.Count > 0)
            parts.Add($"kaldırılamayan banka bağlantıları #{string.Join(", #", failed)}: Obifin panelinden elle kaldırın");
        if (unowned.Count > 0)
            parts.Add($"bu lisansa ait olduğu doğrulanamayan #{string.Join(", #", unowned)}: elle kontrol edin, başka " +
                "lisansınsa dokunmayın");
        return parts.Count == 0 ? "" : "Obifin'de " + string.Join("; ", parts) + ".";
    }
}

/// <summary>Silme yeniden denemede de eşzamanlı bir eşleştirme yazısıyla çakıştı ve yarıda kaldı (kaydedilmiş partiler gitti,
/// imha kayıtları onları sayar; düşen partinin izi atıldı). İlk adım kalır: "Kaldır ve sil"de bağlantı durdurulmuş, hesap reddinde
/// onay kaldırılmıştır. Yönetici sayfası mesajı gösterir; yeniden basmak kalanı siler. Mesajda kimlik yok.</summary>
public sealed class BankDeletionIncompleteException : ObifinValidationException
{
    public BankDeletionIncompleteException(string message) : base(message) { }
}

/// <summary>Hesap reddinin sonucu (KVKK Ö-10): silinen hareket, eşleşme ve IBAN bağı (öğrettiği bağlar ve kalan doğrulaması
/// kalmadığı için silinen bağlar); açılan dekont gap'i; silinen IBAN durumu satırı (<see cref="IbanStates"/>; S4 planı Karar 16).</summary>
public sealed record BankAccountRejectionResult(int Transactions, int Matches, int Memories, int GapsReopened, int IbanStates);

/// <summary>
/// Banka bağlantısının durdurulması, yeniden etkinleştirilmesi, kaldırılıp verisinin silinmesi ve hizmet sonunda yalnız yerel
/// verisinin silinmesi (KVKK K-6, Ö-9); Obifin'in yazılı silme teyidinin kaydı; onaysız hesabın reddi (Ö-10).
/// <see cref="BankHasher"/> İSTEMEZ: banka modülü anahtarsız kapalıyken de durdurma ve silme çalışır (silme KVKK yükümlülüğü).
/// Bağdaştırıcı (<see cref="PaymentMatchReconciler"/>) da hasher istemez; hesap reddinde IBAN bağı süre kuralı oradan uygulanır.
/// <para><b>Kaldır ve sil</b> (<see cref="RemoveAndDeleteAsync"/>, yalnız yöneticinin eylemi — <c>bankaapi/sil</c>'i çağıran
/// TEK yol): önce bağlantı tek SaveChanges'le durdurulur (partiler sürerken çekim ve eşleştirme yazmasın). Obifin tarafı lisansa
/// özgüdür, bkz. <see cref="RemoveFromObifinAsync"/>. Sonra lisansın bütün banka verisi ve Obifin kimliği silinir, imha kaydı
/// aynı işlemde yazılır. Obifin API'sinde hareket silme ucu yok: Obifin'deki kopyanın silinmesi yazılı istenir ve
/// <c>ObifinCopyDeletions</c> kaydıyla izlenir. Obifin'e ulaşılamazsa ya da kaldırma düşerse yerel silme yine yapılır.</para>
/// <para><b>Yalnız yerel silme</b> (<see cref="PurgeLocalDataAsync"/>, otomatik hizmet sonu işi; yalnız durdurulmuş bağlantıda,
/// durum başta ve son adımda taze okunur): Obifin'e gidilmez; banka verisi silinir, "Kaldır ve sil"in sahiplik kanıtı kalır — Obifin kimliği, yerel <c>BankConnections</c> (yalnız
/// <c>BankaApiId</c>) ve ONAYLI hesap satırları (kişisel veri taşıyabilen alanları boşaltılmış; onaysız hesaplar silinir).
/// <c>BankDataPurgedAt</c> yazılır — yönetici Obifin tarafını sonra "Kaldır ve sil" ile kapatır.</para>
/// <para>Yerel silme <see cref="BatchSize"/>'lık partilerle yapılır (saklama işinin kalıbı): lisansın bütün satırları bir
/// kerede yüklenmez, her parti imha kaydını aynı SaveChanges'te yazar; bağlantının kendisi ya da <c>BankDataPurgedAt</c>
/// işareti EN SON. Eşzamanlı bir eşleştirme yazısıyla (jeton) çakışırsa bütün silme bir kez baştan yeniden denenir (her parti
/// sorgusu baştan koşar; sayılar birikir, düşen partinin izi ve imha kaydı izleyiciden atılır); ikinci çakışmada izleyici boşalır
/// ve yönetici sayfasının gösterdiği <see cref="BankDeletionIncompleteException"/> fırlar. Günlüğe kimlik bilgisi yazılmaz;
/// yalnız lisans kimliği, sayılar ve istisna türü.</para>
/// <para><b>Obifin teyidi</b> (<see cref="ConfirmObifinCopyDeletedAsync"/>): "Kaldır ve sil"in açtığı <c>ObifinCopyDeletions</c>
/// kaydı yöneticinin "Teyit alındı"sıyla kapanır, imha kaydı yazılır. <b>Hesap reddi</b> (<see cref="RejectAccountAsync"/>):
/// onay kaldırılır, hesabın verisi partilerle silinir.</para>
/// <para><b>Karar kilidi</b> (S4 planı Karar 4): üç yönetici eyleminin ilk adımı — durdurma (<see cref="StopAsync"/>), "Kaldır ve
/// sil"in durdurması ve hesap reddinin onay kaldırması — açık işlemde lisansın banka karar kilidini özel alır
/// (<see cref="BankDecisionExclusiveLock"/>). Uçuştaki karar yazımı biter; sonrakiler kilit altı kapıda durdurmayı ya da reddi görür.
/// Partiler kilitsiz kalır. Otomatik hizmet sonu durdurması (<see cref="ObifinConnectionService.DisableEndedLicensesAsync"/>) kilitsizdir:
/// tam o anda uçuşta olan tek karar yazılabilir, sonrakileri kilit altı kapı durdurur (bilinen kalıntı).</para>
/// </summary>
public sealed class BankConnectionTerminator
{
    /// <summary>Tek SaveChanges'te en fazla bu kadar satır (BankDataRetentionJob ile aynı); partiler arasında izleyici boşalır.</summary>
    public const int BatchSize = 500;
    /// <summary>Obifin tarafındaki bekleyen işin (Kaldır ve sil, yazılı silme teyidi) "GECİKTİ" sayıldığı süre (plan karar 21).</summary>
    public static readonly TimeSpan ObifinFollowUpOverdue = TimeSpan.FromDays(14);
    /// <summary>Obifin teyidinin imha kaydındaki hedef.</summary>
    public const string ObifinCopyTarget = "Obifin.HareketKopyasi";
    /// <summary>Yerel silmede sahiplik kanıtı olarak bırakılan onaylı hesabın boşaltılan alanları (imha kaydı hedefi, eylem
    /// <c>nulled</c>).</summary>
    public const string ScrubbedAccountTarget = "BankAccounts.IbanMasked+IbanHash+NotificationNote";
    /// <summary>Reddedilen (ya da onayı geri alınan) hesabın boşaltılan alanları (<see cref="RejectAccountAsync"/>; eylem
    /// <c>nulled</c>). Maske yer tutucunun tanınması ve yeniden onay kararı için kalır.</summary>
    public const string RejectedAccountTarget = "BankAccounts.IbanHash+NotificationNote";

    public const string StoppedByAdminMessage = "Yönetici çekimi durdurdu.";
    public const string LicenseStillEndedMessage = "Lisans sona ermiş ya da iptal edilmiş; bağlantı etkinleştirilemez.";
    public const string NoConnectionMessage = "Bu lisansın Obifin bağlantısı yok.";
    public const string CopyDeletionNotFoundMessage = "Obifin silme teyidi kaydı bulunamadı.";
    public const string AlreadyConfirmedMessage = "Bu Obifin silme teyidi zaten kaydedilmiş.";
    public const string AccountNotFoundMessage = "Hesap bulunamadı.";
    /// <summary>Yalnız yerel silme durdurulmamış bağlantıda (ör. hizmet sonu işi seçtikten sonra yönetici Etkinleştir'e bastı):
    /// silme yapılmadı ya da son adım (işaret, onaylı hesabın boşaltılması) yazılmadı.</summary>
    public const string NotStoppedMessage = "Bağlantı durdurulmuş değil (yeniden etkinleştirilmiş olabilir); yerel silme yapılmadı.";
    /// <summary>Banka verisinin silinmesi yeniden denemede de çakıştı (<see cref="BankDeletionIncompleteException"/>).</summary>
    public const string DeleteIncompleteMessage = "Banka verisi silinirken eşzamanlı bir eşleştirme yazımıyla iki kez çakışıldı; silme yarıda kaldı. Bağlantı durduruldu; yeniden deneyin.";
    /// <summary>Hesap reddinin silmesi yeniden denemede de çakıştı (<see cref="BankDeletionIncompleteException"/>).</summary>
    public const string RejectIncompleteMessage = "Hesabın verisi silinirken eşzamanlı bir eşleştirme yazımıyla iki kez çakışıldı; silme yarıda kaldı. Onay kaldırıldı; yeniden deneyin.";
    // Silmenin kapattığı açık banka veri talebinin sonuç metni (BankSubjectRequest.Outcome, 500 karakter). Yönetici başvurana bu
    // metne göre yanıt verir: yalnız OrderDeck'teki veri silindi, Obifin'deki kopya için ne beklendiği de yazılı (Ö-16 kalıbı —
    // metin kodun tutmadığı mutlak bir güvence vermesin).
    /// <summary>"Kaldır ve sil": Obifin'deki kopyanın yazılı silme teyidi <c>ObifinCopyDeletions</c>'ta bekleniyor.</summary>
    public const string RemovedRequestOutcome = "Bağlantı kaldırıldı: lisansın OrderDeck'teki banka verisi silindi; Obifin'deki " +
        "kopya için Obifin'in yazılı silme teyidi bekleniyor (admin/obifin). Talep kapatıldı — başvurana yanıt verin.";
    /// <summary>Hizmet sonu yerel silmesi: Obifin'e gidilmedi, kopya ve Obifin'in bankadan çekmesi "Kaldır ve sil"e kadar sürer.</summary>
    public const string ServiceEndRequestOutcome = "Hizmet sonu: lisansın banka verisi yalnız OrderDeck'te silindi; Obifin'deki " +
        "kopya (ve Obifin'in bankadan çekmesi) admin/obifin'deki 'Kaldır ve sil' ile Obifin'in yazılı silme teyidine kadar sürer. " +
        "Talep kapatıldı — başvurana yanıt verin.";

    private readonly LicenseDbContext _db;
    private readonly IObifinClient _client;
    private readonly IDataProtectionProvider _protection;
    private readonly PaymentMatchReconciler _reconciler;
    private readonly ILogger<BankConnectionTerminator> _log;

    public BankConnectionTerminator(LicenseDbContext db, IObifinClient client, IDataProtectionProvider protection,
        PaymentMatchReconciler reconciler, ILogger<BankConnectionTerminator> log)
    { _db = db; _client = client; _protection = protection; _reconciler = reconciler; _log = log; }

    /// <summary>İlk adımın lisans karar kilidini özel alırken bekleme sınırı (S4 planı Karar 4; <see cref="BankDecisionExclusiveLock"/>).
    /// Testler kısaltır.</summary>
    public TimeSpan DecisionLockTimeout { get; set; } = BankDecisionExclusiveLock.DefaultTimeout;

    /// <summary>Test kancası (üretimde null): <see cref="RejectAccountAsync"/>'te onay kaldırma adımı commit edildikten sonra, ilk
    /// silme partisinden önce çağrılır.</summary>
    public Func<CancellationToken, Task>? AfterApprovalRevokedForTest { get; set; }

    /// <summary>Disabled + DisabledAt (hizmet sonu sayacı) + DisabledByAdmin. Lisans bitişiyle zaten Disabled ise yalnız
    /// DisabledByAdmin yazılır (tarih değişmez): yenilenen lisans yöneticinin durdurduğu bağlantıyı açmasın. Açık işlemde ve lisansın
    /// karar kilidi özel alınarak (<see cref="BeginExclusiveStepAsync"/>; S4 planı Karar 4): uçuştaki karar yazımı biter, sonrakiler
    /// kilit altı kapıda durdurmayı görür. Kilit alınamazsa <see cref="BankDecisionExclusiveLock.BusyMessage"/>, hiçbir şey
    /// yazılmaz.</summary>
    public async Task StopAsync(Guid licenseId, CancellationToken ct)
    {
        await using var transaction = await BeginExclusiveStepAsync(licenseId, "durdurma", ct);
        var conn = await _db.ObifinConnections.FirstOrDefaultAsync(c => c.LicenseId == licenseId, ct)
            ?? throw new ObifinValidationException(NoConnectionMessage);
        if (conn.Status == ObifinConnectionStatus.Disabled && conn.DisabledByAdmin) return;
        MarkStopped(conn, DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    /// <summary>Durdurmanın, "Kaldır ve sil"in durdurma adımının ve hesap reddinin onay kaldırma adımının işlemi (S4 planı Karar 4,
    /// Karar 2'nin yardımcısı): ilişkisel sağlayıcıda işlem açılır ve lisansın karar kilidi, adımın satır okumalarından önce, özel
    /// alınır (<see cref="BankDecisionExclusiveLock"/>, en çok <see cref="DecisionLockTimeout"/>). Karar yazarları aynı kaynağı
    /// paylaşımlı alır: uçuştaki karar yazımının işlemi bitene dek beklenir, kilit tutulurken yeni karar yazılmaz; commit'ten sonra
    /// kilidi alan karar, kilit altı kapıda (<c>BankPaymentDecisionService</c>, Karar 3) durdurmayı ya da reddi görür. Alınamazsa
    /// (zaman aşımı, iptal ya da kilitlenme kurbanı) işlem geri alınır ve yönetici sayfasının gösterdiği
    /// <see cref="ObifinValidationException"/> (<see cref="BankDecisionExclusiveLock.BusyMessage"/>) fırlar. Commit'i çağıran yapar;
    /// InMemory'de işlem ve kilit yok (null). Silme partileri kilitsiz kalır: sonraki kararları kilit altı kapı durdurur.</summary>
    private async Task<IDbContextTransaction?> BeginExclusiveStepAsync(Guid licenseId, string step, CancellationToken ct)
    {
        if (!_db.Database.IsRelational()) return null;
        var transaction = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            await BankDecisionExclusiveLock.AcquireOrderedAsync(_db, [licenseId], DecisionLockTimeout, ct);
            return transaction;
        }
        catch (BankDecisionExclusiveBusyException ex)
        {
            await transaction.DisposeAsync();
            _db.ChangeTracker.Clear();
            _log.LogWarning("Banka bağlantısı ({Step}): lisansın karar kilidi {Seconds} sn içinde alınamadı (uçuştaki karar yazımı) — " +
                "lisans={LicenseId}; hiçbir şey kaydedilmedi", step, DecisionLockTimeout.TotalSeconds, licenseId);
            throw new ObifinValidationException(ex.Message);
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    /// <summary>Yönetici durdurması, kaydetmez (<see cref="StopAsync"/>, <see cref="RemoveAndDeleteAsync"/>): Disabled + DisabledAt
    /// (hizmet sonu sayacı) + LastError; zaten Disabled ise (lisans bitişi) DisabledAt ve LastError değişmez, sayaç baştan
    /// başlamaz. Her durumda DisabledByAdmin ve yeni UpdatedAt: çekimin kimlik koruması yarıdaki turun kaydını düşürür.</summary>
    private static void MarkStopped(ObifinConnection conn, DateTimeOffset now)
    {
        if (conn.Status != ObifinConnectionStatus.Disabled)
        {
            conn.Status = ObifinConnectionStatus.Disabled;
            conn.DisabledAt = now;
            conn.LastError = StoppedByAdminMessage;
        }
        conn.DisabledByAdmin = true;
        conn.UpdatedAt = now;
    }

    /// <summary>Yalnız lisans geçerliyse: Unverified'a döner (yönetici Doğrula'ya basar), hizmet sonu alanları boşalır
    /// (<see cref="ObifinConnectionService.ClearServiceEnd"/>). Yerel verisi silinmiş bağlantıda ilk çekim çapası açılış gününe
    /// çekilir (<see cref="ObifinConnectionService.ReanchorAfterLocalPurge"/>, karar 28): durdurulmuş dönemin hareketleri sonradan
    /// çekilmez. Disabled olmayan bağlantıda bir şey yapmaz.</summary>
    public async Task ResumeAsync(Guid licenseId, CancellationToken ct)
    {
        var conn = await _db.ObifinConnections.FirstOrDefaultAsync(c => c.LicenseId == licenseId, ct)
            ?? throw new ObifinValidationException(NoConnectionMessage);
        if (conn.Status != ObifinConnectionStatus.Disabled) return;
        var now = DateTimeOffset.UtcNow;
        if (!await ObifinConnectionService.IsLicenseActiveAsync(_db, licenseId, now, ct))
            throw new ObifinValidationException(LicenseStillEndedMessage);
        conn.Status = ObifinConnectionStatus.Unverified;
        ObifinConnectionService.ReanchorAfterLocalPurge(conn, now);   // ClearServiceEnd işareti boşaltmadan önce
        ObifinConnectionService.ClearServiceEnd(conn);
        conn.LastError = null;
        conn.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Yöneticinin "Kaldır ve sil"i. ÖNCE bağlantıyı tek SaveChanges'le durdurur (<see cref="MarkStopped"/>): yönetici
    /// sayfası <c>obifin-poll</c> kilidini almaz, partili silme saniyeler sürer. Bağlantı en son adıma kadar Verified kalsaydı arada
    /// koşan çekim turunun kaydı kimlik korumasından geçer (UpdatedAt değişmemiş), sink ve telafi taraması (eşleştirme kapısı açık)
    /// yeni hareket ve eşleşme yazardı; döngüden sonra yazılan satır bağlantısız lisansta kalır, imha kaydına girmezdi. Durdurmayla
    /// yarıdaki turun kaydı düşer, sonraki turlar Disabled bağlantıyı atlar, <see cref="ObifinConnectionService.MatchingActive"/>
    /// eşleştirmeyi kapatır. Durdurma adımı açık işlemde ve lisansın karar kilidi özel alınarak koşar
    /// (<see cref="BeginExclusiveStepAsync"/>; S4 planı Karar 4): uçuştaki karar yazımı commit eder ve partiler onun satırını görüp
    /// imha kaydına sayar; sonraki karar kilit altı kapıda durdurmayı görür, yazmaz. Kilit alınamazsa
    /// <see cref="BankDecisionExclusiveLock.BusyMessage"/>: hiçbir şey yazılmaz, Obifin'e gidilmez. İşlem Obifin çağrısından önce
    /// kapanır (HTTP sırasında işlem ve kilit tutulmaz); partiler kilitsizdir. Silme yarıda düşerse bağlantı Disabled kalır (güvenli
    /// yön; hizmet sonu sayacı işler). Sonra Obifin'de bu lisansa ait banka bağlantıları kaldırılır (lisansa özgü,
    /// <see cref="RemoveFromObifinAsync"/>) ve lisansın bütün banka verisi ile Obifin kimliği silinir; Obifin kopyasının yazılı silme
    /// teyidi için <c>ObifinCopyDeletions</c> kaydı açılır.</summary>
    public async Task<BankRemovalResult> RemoveAndDeleteAsync(Guid licenseId, string trigger, string actor, CancellationToken ct)
    {
        ObifinConnection conn;
        await using (var transaction = await BeginExclusiveStepAsync(licenseId, "Kaldır ve sil", ct))
        {
            conn = await _db.ObifinConnections.FirstOrDefaultAsync(c => c.LicenseId == licenseId, ct)
                ?? throw new ObifinValidationException(NoConnectionMessage);
            MarkStopped(conn, DateTimeOffset.UtcNow);
            await _db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
        }
        _db.ChangeTracker.Clear();   // conn bundan sonra yalnız okunur (kimlik, lisans)
        var obifin = await RemoveFromObifinAsync(conn, ct);
        return await DeleteLocalWithRetryAsync(licenseId, trigger, actor, keepConnection: false, obifin, ct);
    }

    /// <summary>Otomatik hizmet sonu silmesi (<see cref="BankServiceEndPurgeJob"/>): Obifin'e GİDİLMEZ. Banka verisi silinir;
    /// Obifin kimliği, yerel <c>BankConnections</c> ve onaylı hesap satırları (IBAN alanları boş) kalır, <c>BankDataPurgedAt</c>
    /// yazılır. İdempotent: ikinci koşu kalan satırları siler, boşaltılmış hesabı yeniden saymaz.
    /// <para><b>Yalnız durdurulmuş (<see cref="ObifinConnectionStatus.Disabled"/>) bağlantıda.</b> Durum burada taze okunur, çağıranın
    /// seçimine güvenilmez: iş bağlantıyı seçtikten sonra yönetici "Etkinleştir"e basabilir (sayfa <c>obifin-poll</c> kilidini
    /// almaz). Disabled değilse hiçbir şey silinmeden <see cref="NotStoppedMessage"/> fırlatılır. Son adım (işaret ve onaylı
    /// hesapların boşaltılması) aynı denetimi yeniden yapar: partiler sürerken açılan bağlantı işaretlenmez (kaydedilmiş partiler
    /// gitti, imha kayıtları onları sayar).</para></summary>
    public async Task<BankRemovalResult> PurgeLocalDataAsync(Guid licenseId, string trigger, string actor, CancellationToken ct)
    {
        var status = await _db.ObifinConnections.AsNoTracking().Where(c => c.LicenseId == licenseId)
            .Select(c => (ObifinConnectionStatus?)c.Status).FirstOrDefaultAsync(ct)
            ?? throw new ObifinValidationException(NoConnectionMessage);
        if (status != ObifinConnectionStatus.Disabled) throw new ObifinValidationException(NotStoppedMessage);
        return await DeleteLocalWithRetryAsync(licenseId, trigger, actor, keepConnection: true, ObifinOutcome.Skipped, ct);
    }

    private sealed record ObifinOutcome(List<long> Removed, List<long> Failed, List<long> Unowned, bool Unreachable, bool Shared,
        bool NotAttempted)
    {
        public static ObifinOutcome Skipped => new([], [], [], false, false, true);
        public static ObifinOutcome Unreached => new([], [], [], true, false, false);

        /// <summary>Teyit kaydına yazılan elle iş; yoksa null (<see cref="BankRemovalResult.ManualActionText"/> ile aynı metin).</summary>
        public string? ManualAction()
        {
            var text = BankRemovalResult.DescribeManualAction(NotAttempted, Shared, Unreachable, Failed, Unowned);
            if (text.Length == 0) return null;
            return text.Length <= ObifinCopyDeletion.ManualActionMaxLength
                ? text : text[..(ObifinCopyDeletion.ManualActionMaxLength - 1)] + "…";
        }
    }

    /// <summary>
    /// Obifin tarafı, LİSANSA ÖZGÜ (Faz 2 spec §13: tek paylaşılan Obifin kullanıcısı olabilir; <c>ObifinConnection</c>'da yalnız
    /// <c>LicenseId</c> tekil):
    /// <list type="number">
    /// <item>Aynı (BaseUrl, UserCode) başka bir lisansın bağlantısında da varsa Obifin'e HİÇ gidilmez: o kullanıcının altındaki
    /// bağlantıların hangisinin kime ait olduğu buradan güvenle bilinemez.</item>
    /// <item>Yalnız bu lisansın yerel <c>BankConnections</c>'ındaki ve ONAYLI hesaplarının (Görev 12; Obifin hesap listesindeki
    /// <c>BankaApiId</c>) bağlantıları kaldırılır. Obifin panelinden eklenmiş bağlantı yalnız onaylı hesaptan bilinir; hizmet
    /// sonu yerel silmesi bu yüzden onaylı hesap satırını bırakır (<see cref="DeleteLocalAsync"/>), tanıma o silmeden sonra da
    /// çalışır.</item>
    /// <item>Obifin listesindeki diğer bağlantılara dokunulmaz; "elle kontrol" diye raporlanır.</item>
    /// </list>
    /// Kimlik çözülemez ya da iki listeden biri alınamazsa hiçbir şey kaldırılmaz (ulaşılamadı). Kaldırma istek jetonuyla değil
    /// çağıranın jetonuyla koşar; yönetici sayfası <see cref="CancellationToken.None"/> geçirir.
    /// </summary>
    private async Task<ObifinOutcome> RemoveFromObifinAsync(ObifinConnection conn, CancellationToken ct)
    {
        var licenseId = conn.LicenseId;
        var sameUserCode = await _db.ObifinConnections.AsNoTracking()
            .Where(c => c.LicenseId != licenseId && c.UserCode == conn.UserCode).Select(c => c.BaseUrl).ToListAsync(ct);
        if (sameUserCode.Any(b => string.Equals(b.TrimEnd('/'), conn.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
        {
            _log.LogWarning("Obifin kaldırma: Obifin kullanıcısı başka lisansta da kayıtlı, Obifin'e gidilmedi — lisans={LicenseId}",
                licenseId);
            return new ObifinOutcome([], [], [], Unreachable: false, Shared: true, NotAttempted: false);
        }
        var creds = ObifinConnectionService.ResolveCredentials(_protection, conn);
        if (creds is null)
        {
            _log.LogWarning("Obifin kaldırma: saklı kimlik çözülemedi — lisans={LicenseId}; Obifin'de elle kaldırılmalı", licenseId);
            return ObifinOutcome.Unreached;
        }

        var owned = (await _db.BankConnections.AsNoTracking().Where(b => b.LicenseId == licenseId)
            .Select(b => b.BankaApiId).ToListAsync(ct)).ToHashSet();
        var approvedAccounts = (await _db.BankAccounts.AsNoTracking().Where(a => a.LicenseId == licenseId && a.ApprovedAt != null)
            .Select(a => a.ObifinAccountId).ToListAsync(ct)).ToHashSet();
        IReadOnlyList<ObifinBankConnectionDto> list;
        try
        {
            list = await _client.ListBankConnectionsAsync(creds, ct);
            if (approvedAccounts.Count > 0)
                foreach (var a in await _client.ListAccountsAsync(creds, ct))
                    if (approvedAccounts.Contains(a.Id) && a.BankaApiId is { } apiId) owned.Add(apiId);
        }
        catch (Exception ex) when (ObifinConnectionService.DescribeClientFailure(ex, ct) is not null)
        {
            _log.LogWarning("Obifin kaldırma: banka bağlantı ya da hesap listesi alınamadı — lisans={LicenseId}: {Type}",
                licenseId, ex.GetType().Name);
            return ObifinOutcome.Unreached;
        }

        var removed = new List<long>();
        var failed = new List<long>();
        var unowned = new List<long>();
        foreach (var bc in list)
        {
            if (!owned.Contains(bc.BankaApiId))
            {
                unowned.Add(bc.BankaApiId);
                continue;
            }
            try
            {
                await _client.RemoveBankConnectionAsync(creds, bc.BankaApiId, ct);
                removed.Add(bc.BankaApiId);
            }
            catch (Exception ex) when (ObifinConnectionService.DescribeClientFailure(ex, ct) is not null)
            {
                failed.Add(bc.BankaApiId);
                _log.LogWarning("Obifin kaldırma: banka bağlantısı #{BankaApiId} kaldırılamadı — lisans={LicenseId}: {Type}",
                    bc.BankaApiId, licenseId, ex.GetType().Name);
            }
        }
        if (unowned.Count > 0)
            _log.LogWarning("Obifin kaldırma: {Count} banka bağlantısının bu lisansa ait olduğu doğrulanamadı, dokunulmadı — " +
                "lisans={LicenseId}", unowned.Count, licenseId);
        return new ObifinOutcome(removed, failed, unowned, Unreachable: false, Shared: false, NotAttempted: false);
    }

    /// <summary>Silinen satır sayıları: partiler ayrı kaydedildiği için yeniden denemede birikir.</summary>
    private sealed class Tally
    {
        public int Transactions, Matches, Memories, Gaps, Accounts, AccountsScrubbed, BankConnections, SubjectRequestsClosed,
            IbanStates;
        public Guid? CopyDeletionId;
    }

    private async Task<BankRemovalResult> DeleteLocalWithRetryAsync(Guid licenseId, string trigger, string actor,
        bool keepConnection, ObifinOutcome obifin, CancellationToken ct)
    {
        var tally = new Tally();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await DeleteLocalAsync(licenseId, trigger, actor, keepConnection, obifin.ManualAction(), tally, ct);
                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt == 1)
            {
                // Arada bir eşleştirme yazısı jetonu ilerletti. Kaydedilmiş partiler gitti (sayıları tally'de); düşen partinin izi
                // ve imha kaydı atılır, kalan satırlar taze okunup bir kez yeniden silinir — her parti sorgusu baştan koşar,
                // yeniden deneme idempotent.
                _db.ChangeTracker.Clear();
                _log.LogInformation("Banka verisi silinirken eşzamanlı bir eşleştirme yazısıyla çakışıldı — lisans={LicenseId}; " +
                    "kalan satırlar bir kez yeniden siliniyor", licenseId);
            }
            catch (DbUpdateConcurrencyException)
            {
                // İkinci çakışma: repo kalıbı (ObifinConnectionService.SaveAsync, bağdaştırıcı) — izleyici boşalır, yönetici
                // gösterilebilir mesaj görür (500 değil). Bağlantı ilk adımda durduruldu; yeniden basmak kalanı siler.
                _db.ChangeTracker.Clear();
                _log.LogWarning("Banka verisi silinirken yeniden denemede de eşzamanlı bir eşleştirme yazısıyla çakışıldı — " +
                    "lisans={LicenseId}; silme yarıda kaldı (hareket={Transactions}, eşleşme={Matches} silindi)", licenseId,
                    tally.Transactions, tally.Matches);
                throw new BankDeletionIncompleteException(DeleteIncompleteMessage);
            }
        }
        _log.LogWarning("Banka verisi silindi — lisans={LicenseId}, tetikleyici={Trigger}, yalnız yerel={Local}: hareket={Transactions}, " +
            "eşleşme={Matches}, IBAN bağı={Memories}, IBAN durumu={IbanStates}, gap={Gaps}, silinen hesap={Accounts}, boşaltılan " +
            "onaylı hesap={Scrubbed}, banka bağlantısı={BankConnections}; Obifin'de kaldırılan={Removed}, kaldırılamayan={Failed}, " +
            "sahibi doğrulanamayan={Unowned}, ulaşılamadı={Unreachable}, paylaşılan kullanıcı={Shared}",
            licenseId, trigger, keepConnection, tally.Transactions, tally.Matches, tally.Memories, tally.IbanStates, tally.Gaps,
            tally.Accounts, tally.AccountsScrubbed, tally.BankConnections, obifin.Removed.Count, obifin.Failed.Count,
            obifin.Unowned.Count, obifin.Unreachable, obifin.Shared);
        return new BankRemovalResult(obifin.Removed, obifin.Failed, obifin.Unowned, obifin.Unreachable, obifin.Shared,
            obifin.NotAttempted, tally.Transactions, tally.Matches, tally.Memories, tally.Gaps, tally.Accounts,
            tally.AccountsScrubbed, tally.BankConnections, tally.CopyDeletionId, tally.SubjectRequestsClosed, tally.IbanStates);
    }

    /// <summary>Lisansın banka verisini <see cref="BatchSize"/>'lık partilerle siler: her parti imha kaydını AYNI SaveChanges'te
    /// yazar, partiler arasında izleyici boşalır. Bağlantının kendisi (kaldırma) ya da <c>BankDataPurgedAt</c> işareti ile onaylı
    /// hesapların boşaltılması (yerel silme), "Kaldır ve sil"in Obifin teyit kaydı ve lisansın açık banka veri taleplerinin
    /// kapanması (<see cref="BankSubjectRequestService.CloseOpenForLicensesAsync"/>, KVKK K-7) EN SON, tek SaveChanges'te: önceki
    /// bir parti düşerse bağlantı ve işaret kalır, iş ertesi gün (ya da yönetici yeniden basınca) kalanı siler.
    /// <paramref name="keepConnection"/>: "Kaldır ve sil"in sahiplik kanıtı kalır — Obifin kimliği, yerel BankConnections ve onaylı
    /// hesap satırları (kişisel veri taşıyabilen alanları son adımda boşalır); onaysız hesaplar silinir, BankDataPurgedAt
    /// yazılır. <paramref name="manualAction"/>: teyit kaydının elle iş metni (<see cref="ObifinCopyDeletion.ManualAction"/>).</summary>
    private async Task DeleteLocalAsync(Guid licenseId, string trigger, string actor, bool keepConnection, string? manualAction,
        Tally tally, CancellationToken ct)
    {
        var criterion = keepConnection
            ? $"hizmet sonu + {BankServiceEndPurgeJob.GracePeriodDays} gün (yalnız yerel)" : "bağlantı kaldırıldı";
        void Record(string target, int count) => DataDestruction.Record(_db, licenseId, target, DataDestruction.Actions.Deleted,
            count, criterion, trigger, actor);

        // Hareketler eşleşme satırlarıyla birlikte (eşleşme harekete bağlı).
        while (true)
        {
            var batch = await _db.BankTransactions.Where(t => t.LicenseId == licenseId).OrderBy(t => t.Id).Take(BatchSize)
                .ToListAsync(ct);
            if (batch.Count == 0) break;
            var ids = batch.Select(t => t.Id).ToList();
            var matches = await _db.PaymentMatches.Where(m => ids.Contains(m.BankTransactionId)).ToListAsync(ct);
            _db.PaymentMatches.RemoveRange(matches);
            _db.BankTransactions.RemoveRange(batch);
            Record("PaymentMatches", matches.Count);
            Record("BankTransactions", batch.Count);
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();
            tally.Matches += matches.Count;
            tally.Transactions += batch.Count;
            if (batch.Count < BatchSize) break;
        }
        tally.Memories += await DeleteBatchesAsync(
            _db.CustomerIbanMemories.Where(m => m.LicenseId == licenseId).OrderBy(m => m.Id), "CustomerIbanMemories", Record, ct);
        // IBAN durumu (S4 planı Karar 17; §2.5, §12 494): lisansın bütün satırları, Disputed ve Shared dahil. Karar olayları ve
        // bekçinin bildirim satırları (BankFeedAlerts) kalır (spes varsayılanı; sahip sorusu 1).
        tally.IbanStates += await DeleteBatchesAsync(
            _db.BankIbanStates.Where(s => s.LicenseId == licenseId).OrderBy(s => s.Id), BankSubjectScrub.IbanStateTarget, Record, ct);
        tally.Gaps += await DeleteBatchesAsync(
            _db.PaymentMatchGaps.Where(g => g.LicenseId == licenseId).OrderBy(g => g.Id), "PaymentMatchGaps", Record, ct);
        // Yerel silmede ONAYLI hesap satırı kalır (son adımda boşalır): "Kaldır ve sil" Obifin panelinden eklenmiş, yerelde
        // BankConnections satırı olmayan bağlantının bu lisansa ait olduğunu yalnız onaylı hesaptan bilir (RemoveFromObifinAsync).
        // Silinseydi o bağlantı "sahibi doğrulanamadı" diye Obifin'de kalır, Obifin hizmet bittiği halde bankadan çekmeyi
        // sürdürürdü (K-6). Onaysız hesap kanıt değildir, silinir.
        var accounts = _db.BankAccounts.Where(a => a.LicenseId == licenseId);
        if (keepConnection) accounts = accounts.Where(a => a.ApprovedAt == null);
        tally.Accounts += await DeleteBatchesAsync(accounts.OrderBy(a => a.Id), "BankAccounts", Record, ct);
        if (!keepConnection)
            tally.BankConnections += await DeleteBatchesAsync(
                _db.BankConnections.Where(b => b.LicenseId == licenseId).OrderBy(b => b.Id), "BankConnections", Record, ct);

        // Son adım, tek SaveChanges: bağlantı (ya da işaret ve onaylı hesapların boşaltılması), Obifin teyit kaydı ve lisansın açık
        // banka veri taleplerinin kapanması.
        var now = DateTimeOffset.UtcNow;
        var scrubbed = 0;
        int lateAccounts = 0, lateBankConnections = 0;
        Guid? copyId = null;
        var connections = await _db.ObifinConnections.Where(c => c.LicenseId == licenseId).ToListAsync(ct);
        if (keepConnection)
        {
            // PurgeLocalDataAsync'in başındaki denetim, taze satırla: partiler sürerken "Etkinleştir"e basıldıysa açılmış bağlantı
            // "yerel verisi silindi" diye işaretlenmez (eşleştirmeye kapanır, sayfanın şeridi ve hatırlatma yanlış olurdu), onaylı
            // hesabı boşaltılmaz.
            if (connections.Any(c => c.Status != ObifinConnectionStatus.Disabled))
            {
                _db.ChangeTracker.Clear();
                _log.LogWarning("Banka verisinin yerel silmesi yarıda bırakıldı: bağlantı silme sürerken etkinleştirildi — " +
                    "lisans={LicenseId}; kaydedilmiş partiler imha kayıtlarında, işaret yazılmadı", licenseId);
                throw new ObifinValidationException(NotStoppedMessage);
            }
            foreach (var c in connections) { c.BankDataPurgedAt ??= now; c.UpdatedAt = now; }
            // Onaylı hesap: kimlik (ObifinAccountId, ApprovedAt, ApprovedBy) kalır, kişisel veri taşıyabilen alanlar boşalır.
            // Lisansın onaylı hesabı birkaç tanedir, parti gerekmez. Kalan satırı "Kaldır ve sil" siler; lisans yenilenip
            // bağlantı yeniden doğrulanırsa hesap yenilemesi alanları yeniden doldurur, onay geçerli kalır.
            var approved = await _db.BankAccounts.Where(a => a.LicenseId == licenseId && a.ApprovedAt != null
                && (a.IbanMasked != "" || a.IbanHash != null || a.NotificationNote != null)).ToListAsync(ct);
            foreach (var a in approved) { a.IbanMasked = ""; a.IbanHash = null; a.NotificationNote = null; }
            DataDestruction.Record(_db, licenseId, ScrubbedAccountTarget, DataDestruction.Actions.Nulled, approved.Count,
                criterion, trigger, actor);
            scrubbed = approved.Count;
        }
        else
        {
            // Saatlik hesap yenilemesiyle yarış: yenileme bağlantıyı durdurmadan önce Verified okumuş, kaydı hesap partisinden
            // sonra düşmüş olabilir. Eklediği hesap satırı (IBAN, özet, bildirim notu) bağlantısız lisansta kalırdı: BankAccounts'un
            // ObifinConnection'a FK'si yok, saklama işi hesaplara dokunmuyor. Kalanlar bağlantıyla aynı kayıtta gider (birkaç satır).
            // Bu kayıttan sonra düşen yenileme bütünüyle geri alınır: bağlantının UPDATE'i 0 satır etkiler.
            var accountsLeft = await _db.BankAccounts.Where(a => a.LicenseId == licenseId).ToListAsync(ct);
            var bankConnectionsLeft = await _db.BankConnections.Where(b => b.LicenseId == licenseId).ToListAsync(ct);
            _db.BankAccounts.RemoveRange(accountsLeft);
            _db.BankConnections.RemoveRange(bankConnectionsLeft);
            Record("BankAccounts", accountsLeft.Count);
            Record("BankConnections", bankConnectionsLeft.Count);
            (lateAccounts, lateBankConnections) = (accountsLeft.Count, bankConnectionsLeft.Count);
            _db.ObifinConnections.RemoveRange(connections);
            Record("ObifinConnections", connections.Count);
            // KVKK Ö-9 öneri 3: Obifin'deki kopyanın yazılı silme teyidi bağlantı satırından bağımsız izlenir (FK yok, budanmaz).
            // Hatırlatma: hizmet sonu işi (BankServiceEndPurgeJob); kapatma: ConfirmObifinCopyDeletedAsync. Bağlantı satırı yoksa
            // kaydı onu silen açtı (aynı anda iki "Kaldır ve sil"): ikinci kayıt hatırlatmayı ve "Teyit alındı"yı ikilerdi.
            if (connections.Count > 0)
            {
                // Elle iş de kayda girer: Obifin kimliği ve sahiplik kanıtı burada siliniyor, bildirimi kaçıran yönetici Obifin'de
                // hâlâ çekim yapan bağlantıyı bekleyenler tablosundan ve hatırlatmadan görür.
                var copy = new ObifinCopyDeletion { Id = Guid.NewGuid(), LicenseId = licenseId, RequestedAt = now, RequestedBy = actor,
                    ManualAction = manualAction };
                _db.ObifinCopyDeletions.Add(copy);
                copyId = copy.Id;
            }
            else
                _log.LogWarning("Kaldır ve sil: bağlantı satırı bu sırada başka bir 'Kaldır ve sil'le silinmiş — lisans={LicenseId}; " +
                    "Obifin teyit kaydını o açtı", licenseId);
        }
        // KVKK K-7: veri yokken açık banka veri talebi ve IBAN özeti kalmasın; yönetici başvurana yine yanıt verir. Aynı kayıtta:
        // talebi arada kapatan başka bir istek (ClosedAt jetonu) bu kaydı düşürür, yeniden deneme taze okur.
        var closedRequests = await BankSubjectRequestService.CloseOpenForLicensesAsync(_db, [licenseId],
            keepConnection ? ServiceEndRequestOutcome : RemovedRequestOutcome, trigger, actor, now, ct);
        if (closedRequests > 0)
            _log.LogWarning("Banka verisi silindi, {Count} açık banka veri talebi kapatıldı — lisans={LicenseId}; başvurana yanıt " +
                "verilmeli", closedRequests, licenseId);
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
        // Kayıttan sonra: yeniden denemede iki kez sayılmasın, düşen denemenin kimliği dönmesin.
        tally.AccountsScrubbed += scrubbed;
        tally.Accounts += lateAccounts;
        tally.BankConnections += lateBankConnections;
        tally.SubjectRequestsClosed += closedRequests;
        tally.CopyDeletionId = copyId ?? tally.CopyDeletionId;
    }

    /// <summary>Sıralı sorgunun seçtiği satırları <see cref="BatchSize"/>'lık partilerle siler, her partinin imha kaydını aynı
    /// SaveChanges'te yazar. Silinen satır sorgudan düşer: her parti baştan sorgulanır.</summary>
    private async Task<int> DeleteBatchesAsync<T>(IQueryable<T> rows, string target, Action<string, int> record,
        CancellationToken ct) where T : class
    {
        var total = 0;
        while (true)
        {
            var batch = await rows.Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0) return total;
            _db.RemoveRange(batch);
            record(target, batch.Count);
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();
            total += batch.Count;
            if (batch.Count < BatchSize) return total;
        }
    }

    /// <summary>Obifin'in hareket kopyasını sildiğine dair yazılı teyit alındı (KVKK Ö-9 öneri 3; plan karar 21): kayıt kapanır,
    /// imha kaydı (<see cref="ObifinCopyTarget"/>, tetikleyici <c>processor-confirmation</c>) aynı SaveChanges'te yazılır. Teyit
    /// yazısının kendisi sistemde saklanmaz (repo dışı KVKK klasörü). Kişisel veri yok. Kaydın lisansını döner (denetim).
    /// <c>ConfirmedAt</c> eşzamanlılık jetonudur: aynı anda iki "Teyit alındı" (çift tık, iki yönetici) olursa ikincisi
    /// <see cref="AlreadyConfirmedMessage"/> alır, imha kaydı teyitle aynı işlemde geri alınır.</summary>
    public async Task<Guid> ConfirmObifinCopyDeletedAsync(Guid copyDeletionId, string actor, CancellationToken ct)
    {
        var row = await _db.ObifinCopyDeletions.FirstOrDefaultAsync(d => d.Id == copyDeletionId, ct)
            ?? throw new ObifinValidationException(CopyDeletionNotFoundMessage);
        if (row.ConfirmedAt is not null) throw new ObifinValidationException(AlreadyConfirmedMessage);
        row.ConfirmedAt = DateTimeOffset.UtcNow;
        row.ConfirmedBy = actor;
        DataDestruction.Record(_db, row.LicenseId, ObifinCopyTarget, DataDestruction.Actions.Deleted, 1,
            "Obifin yazılı silme teyidi", DataDestruction.Triggers.ProcessorConfirmation, actor);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // ConfirmedAt jetondur: arada başka bir "Teyit alındı" (çift tık, iki yönetici) kaydı kapattı. İkinci imha kaydı
            // teyitle birlikte düşer; izi kapsamın sonraki kaydına taşınmasın.
            _db.ChangeTracker.Clear();
            throw new ObifinValidationException(AlreadyConfirmedMessage);
        }
        return row.LicenseId;
    }

    /// <summary>
    /// KVKK Ö-10: hesabı reddeder ya da onayını geri alır ve o hesabın bu lisanstaki hareketlerini, eşleşmelerini ve bu
    /// hareketlerden öğrenilmiş IBAN bağlarını (<c>SourceBankTransactionId</c>) <see cref="BatchSize"/>'lık partilerle siler; imha
    /// kaydı tetikleyici <c>account-rejected</c>, yapan <paramref name="actor"/>. Onay EN ÖNCE kaldırılır: arada koşan çekim turu
    /// o hesabın yeni hareketini yazmaz (çekim onayı sayfa başına taze okur; yazarsa yeniden basmak yeter, idempotent). Onay kaldırma
    /// adımı açık işlemde ve lisansın karar kilidi özel alınarak koşar (<see cref="BeginExclusiveStepAsync"/>; S4 planı Karar 4):
    /// uçuştaki karar yazımı biter, sonraki karar kilit altı kapıda onayı kaldırılmış hesabı görür ve yazmaz; kilit alınamazsa
    /// <see cref="BankDecisionExclusiveLock.BusyMessage"/>, hiçbir şey yazılmaz. Silme partileri kilitsizdir. Dekont
    /// bağı silinen ödemenin gap'i açılır: bağdaştırıcının kaldırma kuralı, tek yerde
    /// (<see cref="PaymentMatchReconciler.ReturnPaymentsToGapsAsync"/>).
    /// <para>Başka hareketten gelen bağ kalır (Görev 10'un sonraki görev kuralı): reddedilen hesabın havalesi o bağı tazelemişse
    /// (kararı <c>IbanConfirmedAt</c> işaretli) başlangıç reddedilen hesap dışındaki kalan doğrulamalardan yeniden hesaplanır; kalan
    /// yoksa bağ silinir ve partiyle aynı SaveChanges'te imha kaydına girer (ölçüt <c>…, reddedilen hesap #N (Ö-10), kalan
    /// doğrulama yok</c>). Kural bağdaştırıcıda (<see cref="PaymentMatchReconciler.RewindIbanConfirmationsAsync"/>), kaldırmayla
    /// ortak.</para>
    /// <para>Bütün imha kayıtlarının ölçütü hesabın Obifin numarasını taşır (<see cref="RejectionCriterion"/>): kayıt tek başına
    /// yeniden uygulanabilir olmalı. Geri yüklemeden sonra silmelerin dayanağı veritabanı dışındaki saatlik özettir (Görev 9) ve
    /// yedek, reddedilmiş hesabın onayını da geri getirir; numara olmasaydı hangi hesabın yeniden reddedileceği bilinmez, çekim
    /// o hesabın hareketini yeniden yazardı.</para>
    /// <para>Hesap satırı kalır: yer tutucudur, Obifin'den geldikçe onaysız sayılır. IBAN özeti ve Obifin bildirim notu onayla
    /// birlikte boşalır (<see cref="RejectedAccountTarget"/>; saatlik yenileme onaysız hesapta onları yazmaz), maske yeniden onay
    /// kararı için kalır (plan karar 32). Eşzamanlı eşleştirme yazısıyla çakışırsa bir
    /// kez yeniden denenir (düşen partinin izi ve imha kaydı atılır); ikinci çakışma <see cref="BankDeletionIncompleteException"/>
    /// (<see cref="RejectIncompleteMessage"/>). <see cref="BankHasher"/> istemez.</para>
    /// <para>IBAN durumu (S4 planı Karar 16, <see cref="RejectIbanStatesAsync"/>): her partinin özetlerinde, hareketi ve bağı
    /// kalmayan özetin satırı partiyle aynı SaveChanges'te imha kaydıyla silinir; kalanın son havalesi yalnız geri çekilir.</para>
    /// </summary>
    public async Task<BankAccountRejectionResult> RejectAccountAsync(Guid accountId, string actor, CancellationToken ct)
    {
        // Lisans ve Obifin numarası kilitten önce (kilit lisans başınadır; ikisi de hesap satırında değişmez); onay kaldırma adımı
        // satırı kilitten sonra taze okur.
        var key = await _db.BankAccounts.AsNoTracking().Where(a => a.Id == accountId)
                .Select(a => new { a.LicenseId, a.ObifinAccountId }).FirstOrDefaultAsync(ct)
            ?? throw new ObifinValidationException(AccountNotFoundMessage);
        var (licenseId, obifinAccountId) = (key.LicenseId, key.ObifinAccountId);
        var criterion = RejectionCriterion(obifinAccountId);
        // Onay kaldırma adımı açık işlemde ve lisansın karar kilidi özel alınarak (S4 planı Karar 4): uçuştaki karar yazımı biter,
        // sonrakiler kilit altı kapıda onayı kaldırılmış hesabı görür (409 matching-stopped; değerlendirme yazmaz).
        await using (var transaction = await BeginExclusiveStepAsync(licenseId, "hesap reddi", ct))
        {
            var account = await _db.BankAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct)
                ?? throw new ObifinValidationException(AccountNotFoundMessage);
            // Onayla birlikte hesabın IBAN özeti ve Obifin bildirim notu da gider (KVKK Ö-6, Ö-10): saatlik yenileme onaysız hesapta
            // onları yazmaz (ObifinConnectionService.UpsertAccountsAsync), maske yer tutucu için kalır. Boşaltma kaydıyla aynı işlemde.
            var hadDetails = account.IbanHash is not null || account.NotificationNote is not null;
            if (account.ApprovedAt is not null || hadDetails)
            {
                account.ApprovedAt = null;
                account.ApprovedBy = null;
                account.IbanHash = null;
                account.NotificationNote = null;
                if (hadDetails)
                    DataDestruction.Record(_db, licenseId, RejectedAccountTarget, DataDestruction.Actions.Nulled, 1, criterion,
                        DataDestruction.Triggers.AccountRejected, actor);
                await _db.SaveChangesAsync(ct);
            }
            if (transaction is not null) await transaction.CommitAsync(ct);
        }
        _db.ChangeTracker.Clear();
        if (AfterApprovalRevokedForTest is { } afterRevoked) await afterRevoked(ct);

        void Record(string target, int count) => DataDestruction.Record(_db, licenseId, target, DataDestruction.Actions.Deleted,
            count, criterion, DataDestruction.Triggers.AccountRejected, actor);
        int transactions = 0, matches = 0, memories = 0, gaps = 0, ibanStates = 0;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                while (true)
                {
                    var batch = await _db.BankTransactions
                        .Where(t => t.LicenseId == licenseId && t.ObifinAccountId == obifinAccountId)
                        .OrderBy(t => t.Id).Take(BatchSize).ToListAsync(ct);
                    if (batch.Count == 0) break;
                    var ids = batch.Select(t => t.Id).ToList();
                    var batchMatches = await _db.PaymentMatches.Where(m => ids.Contains(m.BankTransactionId)).ToListAsync(ct);
                    // Görev 10 kuralı: bu partinin kararlarının tazelediği, başka havalenin öğrettiği bağlar. Silinen küme hesabın
                    // BÜTÜN hareketleri: sonraki partide silinecek havale kalan doğrulama sayılmaz.
                    var byId = batch.ToDictionary(t => t.Id);
                    var rewound = await _reconciler.RewindIbanConfirmationsAsync(
                        batchMatches.Select(m => (m, byId[m.BankTransactionId])).ToList(),
                        t => t.LicenseId == licenseId && t.ObifinAccountId == obifinAccountId, criterion,
                        DataDestruction.Triggers.AccountRejected, actor, ct);
                    var batchMemories = await _db.CustomerIbanMemories
                        .Where(m => m.LicenseId == licenseId && m.SourceBankTransactionId != null
                            && ids.Contains(m.SourceBankTransactionId.Value))
                        .ToListAsync(ct);
                    var reopened = await _reconciler.ReturnPaymentsToGapsAsync(licenseId,
                        batchMatches.Where(m => m.PaymentId != null).Select(m => m.PaymentId!.Value).ToList(), ct);
                    _db.PaymentMatches.RemoveRange(batchMatches);
                    _db.CustomerIbanMemories.RemoveRange(batchMemories);
                    _db.BankTransactions.RemoveRange(batch);
                    // Bağ silmesinden SONRA, aynı izleyicide: silinmek üzere işaretlenmiş bağ kalan sayılmaz.
                    var states = await RejectIbanStatesAsync(licenseId, obifinAccountId, batch, ct);
                    Record("PaymentMatches", batchMatches.Count);
                    Record("CustomerIbanMemories", batchMemories.Count);
                    Record("BankTransactions", batch.Count);
                    Record(BankSubjectScrub.IbanStateTarget, states);
                    await _db.SaveChangesAsync(ct);
                    _db.ChangeTracker.Clear();
                    transactions += batch.Count; matches += batchMatches.Count;
                    memories += batchMemories.Count + rewound; gaps += reopened; ibanStates += states;
                    if (batch.Count < BatchSize) break;
                }
                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt == 1)
            {
                // Düşen partinin izi (silmeler, açılan gap, geri çekilen bağ ve imha kayıtları) atılır; kaydedilmiş partiler gitti.
                _db.ChangeTracker.Clear();
            }
            catch (DbUpdateConcurrencyException)
            {
                // İkinci çakışma: kaldırma yolundaki gibi gösterilebilir hata (onay kaldırıldı; yeniden basmak kalanı siler).
                _db.ChangeTracker.Clear();
                _log.LogWarning("Hesap reddinin silmesi yeniden denemede de eşzamanlı bir eşleştirme yazısıyla çakıştı — " +
                    "lisans={LicenseId}, hesap={ObifinAccountId}; yarıda kaldı (hareket={Transactions} silindi)", licenseId,
                    obifinAccountId, transactions);
                throw new BankDeletionIncompleteException(RejectIncompleteMessage);
            }
        }
        _log.LogWarning("Banka hesabı reddedildi, verisi silindi — lisans={LicenseId}, hesap={ObifinAccountId}: hareket={Transactions}, " +
            "eşleşme={Matches}, IBAN bağı={Memories}, IBAN durumu={IbanStates}, açılan gap={Gaps}", licenseId, obifinAccountId,
            transactions, matches, memories, ibanStates, gaps);
        return new BankAccountRejectionResult(transactions, matches, memories, gaps, ibanStates);
    }

    /// <summary>Hesap reddinde partinin özetlerinin IBAN durumu (S4 planı Karar 16): satır lisans × özet başınadır, başka hesaptan
    /// gelen havalenin durumu reddedilen hesabın verisi değildir. Lisansın başka hesabında o özetle hareketi kalmayan VE lisansta o
    /// özetin bağı kalmayan satır silinir (sayısı döner; imha kaydını çağıran yazar). Kalan satırın <c>LastTransferAt</c>'i kalan
    /// hareketlerin en yenisine çekilir, yalnız geri (son havaleyi yalnız karar katmanı ilerletir); <c>Disputed</c> ve
    /// <c>Shared</c> kalır. Hareketi kalmayıp bağı kalan satır değişmez, bağla birlikte saklamanın 12 ayında gider: bağ yaşarken
    /// iki bayrak (otomatik onayın freni) düşmesin. Kalan hareket reddedilen hesabın BÜTÜN hareketlerini dışlar (sonraki partide
    /// silinecek havale kalan sayılmaz); kalan bağ bu partinin bağ silmesinden sonra, aynı izleyicide hesaplanır (silinmek üzere
    /// işaretlenmiş bağ kalan sayılmaz). Kaydetmez.</summary>
    private async Task<int> RejectIbanStatesAsync(Guid licenseId, long obifinAccountId, IReadOnlyList<BankTransaction> batch,
        CancellationToken ct)
    {
        var hashes = batch.Select(t => t.CounterpartyIbanHash).OfType<string>().Distinct().ToList();
        if (hashes.Count == 0) return 0;
        var states = await _db.BankIbanStates.Where(s => s.LicenseId == licenseId && hashes.Contains(s.IbanHash)).ToListAsync(ct);
        if (states.Count == 0) return 0;
        var stateHashes = states.Select(s => s.IbanHash).ToList();
        var lastRemaining = (await _db.BankTransactions.AsNoTracking()
                .Where(t => t.LicenseId == licenseId && t.ObifinAccountId != obifinAccountId && t.CounterpartyIbanHash != null
                    && stateHashes.Contains(t.CounterpartyIbanHash))
                .GroupBy(t => t.CounterpartyIbanHash!)
                .Select(g => new { Hash = g.Key, Last = g.Max(t => t.OccurredAt) })
                .ToListAsync(ct))
            .ToDictionary(x => x.Hash, x => x.Last);
        var deletedMemories = _db.ChangeTracker.Entries<CustomerIbanMemory>().Where(e => e.State == EntityState.Deleted)
            .Select(e => e.Entity.Id).ToHashSet();
        var bonded = (await _db.CustomerIbanMemories.AsNoTracking()
                .Where(m => m.LicenseId == licenseId && stateHashes.Contains(m.IbanHash))
                .Select(m => new { m.Id, m.IbanHash }).ToListAsync(ct))
            .Where(m => !deletedMemories.Contains(m.Id)).Select(m => m.IbanHash).ToHashSet();
        var deleted = 0;
        foreach (var state in states)
        {
            if (lastRemaining.TryGetValue(state.IbanHash, out var last))
            {
                if (last < state.LastTransferAt) state.LastTransferAt = last;
            }
            else if (!bonded.Contains(state.IbanHash))
            {
                _db.BankIbanStates.Remove(state);
                deleted++;
            }
        }
        return deleted;
    }

    /// <summary>Hesap reddinin imha kaydı ölçütü: reddedilen hesabın Obifin numarası (kişisel veri değil; 36 aylık denetim
    /// satırında da var). Geri yükleme prosedürü (<c>deploy/README.md</c> "Silmeleri yeniden uygula") <c>#N</c>'yi okur.
    /// <c>IbanMemoryRetentionMonths</c> önekiyle de 100 karakterlik sütuna sığar.</summary>
    public static string RejectionCriterion(long obifinAccountId) => $"reddedilen hesap #{obifinAccountId} (Ö-10)";
}
