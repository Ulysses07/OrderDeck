using System.Diagnostics.CodeAnalysis;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain.Bank;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// Obifin'den hareket çekimi (spec §5). Bağlantı başına: ilk çekimde bağlantı anından <see cref="InitialGraceDays"/> gün
/// geriye (çapa, <see cref="ObifinConnection.InitialCollectFrom"/>; KVKK Ö-5), sonra `[bugün−30, bugün]` + `BaslangicHareketId`
/// imleci. İki yolda da istenen aralık çapada başlar, çapadan eski gün Obifin'den istenmez. Yazım idempotent ((LicenseId,
/// ObifinId) tekil); imleç yalnız tam başarılı turda ilerler. Webhook yok — bu iş tek kaynak. Yalnız gelen, tutarı sıfırdan
/// büyük ve işlem günü çapadan eski olmayan hareket kaydedilir (KVKK K-4, Ö-5): Obifin istenen aralığın dışından hareket
/// döndürse de (tarih süzgecinin hangi tarihe baktığı belgelenmemiş) çapadan eskisi yazılmaz. Yalnız yöneticinin onayladığı
/// hesabın hareketi kaydedilir (KVKK Ö-10, <see cref="BankAccount.ApprovedAt"/>; fail-closed): onaysız ya da bilinmeyen hesabın
/// hareketi atılır, sayılır, imleci yine ilerletir — onaydan sonra geriye dönük gelmez.
///
/// <para><b>Hata sınıfları.</b> Obifin'in kendi mesajı (<see cref="ObifinApiException"/>, ör. kimlik hatalı)
/// kendiliğinden düzelmez → Failed + LastError, koşu BAŞARILI biter (admin düzeltip yeniden doğrular; Failed
/// bağlantı sonraki koşularda atlanır). Ağ/vekil/zaman aşımı geçicidir → LastError yazılır, durum Verified
/// KALIR, istisna DIŞARI çıkar (Hangfire panosunda Failed; 5 dakika sonraki koşu aynı imleçten dener). İşin
/// kendi iptali hiçbir şey yazmaz. Sınıf dışı hata (ör. DB; sink işin kendi iptali dışında fırlatmaz) geçici gibi ele
/// alınır ama LastError'a yalnız tür adı yazılır (<see cref="UnexpectedErrorMessage"/>). Bir bağlantının hatası
/// sıradakileri bekletmez (<see cref="RunAsync"/>).</para>
///
/// <para><b>Kimlik değişimi — eşzamanlılık jetonu BİLEREK yok.</b> Admin çekim sürerken kimliği değiştirirse
/// <see cref="ObifinConnectionService.UpsertAsync"/> imleci sıfırlar, gölge veriyi siler. Eski koşu ne eski
/// hesabın satırlarını ne eski imleci ne eski kimliğin hatasını geri yazmalı: hareket/imleç/hata kaydeden HER
/// SaveChanges'ten önce UserCode/BaseUrl/UpdatedAt taze okunur, biri değiştiyse kaydedilmez.</para>
///
/// <para><b>Bağlantı sonu.</b> Çekimin gövdesi bir <c>try/finally</c> içindedir: bağlantının çekimi nasıl biterse bitsin (başarı,
/// geçici ya da sınıf dışı hata, kimlik değişimi, Obifin reddi, iptal) sink'in <see cref="IBankTransactionSink.FlushAsync"/>'i bir
/// kez, <see cref="CancellationToken.None"/> ile çağrılır; sink o bağlantıda doğan havale sorularını yayıncıya bildirir (S3c planı
/// Karar 4). Flush fırlatmaz, asıl istisnanın yerine geçmez.</para>
///
/// <para><b>Ham JSON</b> saklanmadan önce beyaz listeye indirilir, açıklamaları maskelenir (<see cref="BankRawJsonRedactor"/>,
/// KVKK Ö-2); IBAN özeti + maske DTO'nun ham değerinden üretilir. Karşı tarafın VKN/TCKN'si okunmaz ve yazılmaz (KVKK Ö-2).</para>
/// </summary>
[DisableConcurrentExecution(LockResource, 300)]
[AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
public sealed class ObifinPollJob
{
    /// <summary>Sabit kilit adı: zamanlanmış <see cref="RunAsync"/> ile admin'in "Şimdi çek"i
    /// (<see cref="PollConnectionAsync"/>) aynı bağlantıyı aynı anda çekip tekil index'te çarpışmasın. Varsayılan
    /// kaynak adı yöntem başınadır; iki yöntemi birbirinden korumazdı. Saatlik hesap yenileme
    /// (<see cref="ObifinAccountRefreshJob"/>) da AYNI kilidi tutar: başarısı <c>UpdatedAt</c>'i yazar ve kimlik
    /// denetimi eşzamanlı çekimi boşuna iptal ederdi; yer tutucu/gerçek hesap satırı da yarışırdı.</summary>
    public const string LockResource = "obifin-poll";
    /// <summary>İlk çekimin bağlantı anından geriye gittiği gün sayısı (KVKK Ö-5). Dekont bağdaştırmasının aday penceresine
    /// (<see cref="PaymentMatchReconciler.CandidateWindow"/>) eşit: bağlantıdan hemen önce gönderilmiş, dekontu sonra onaylanan
    /// havale ölçüme girebilsin; daha eskisinin kullanımı yok.</summary>
    public const int InitialGraceDays = 2;
    public const int WindowDays = 31;
    public const int MaxDrainRounds = 10;
    /// <summary>Tek pencerenin (31 gün) sert sayfa tavanı: 1000'lik sayfayla 100 bin hareket — bu işte anomali. Aşılırsa
    /// <see cref="ObifinProtocolException"/> (geçici sınıf: imleç yerinde, LastError yazılır, koşu Failed). Sayfa sayısı
    /// gelmeyen ve hep dolu, hep yeni Id'li sayfa döndüren bir sunucu kilidi sonsuza dek tutamasın.</summary>
    public const int MaxPagesPerWindow = 100;

    /// <summary>Yer tutucu hesabın maskesi; gerçek maske saatlik yenilemeyle gelir.</summary>
    private const string PlaceholderIbanMask = "?";

    private readonly LicenseDbContext _db;
    private readonly IObifinClient _client;
    private readonly ObifinConnectionService _connections;
    private readonly BankHasher _hasher;
    private readonly IBankTransactionSink _sink;
    /// <summary><see cref="ObifinOptions.PageSize"/>; ≤ 0 → <see cref="ObifinOptions.DefaultPageSize"/> (bozuk yapılandırma
    /// Obifin'e anlamsız bir sayfa boyutu göndermesin — TimeoutSeconds'taki kalıp).</summary>
    private readonly int _pageSize;
    private readonly ILogger<ObifinPollJob> _log;

    /// <summary>Test için: TR takvim günü.</summary>
    public Func<DateOnly> TodayTr { get; set; } = () =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, ObifinConnectionService.TrZone));

    public ObifinPollJob(LicenseDbContext db, IObifinClient client, ObifinConnectionService connections,
        BankHasher hasher, IBankTransactionSink sink, IOptions<ObifinOptions> opt, ILogger<ObifinPollJob> log)
    {
        _db = db; _client = client; _connections = connections; _hasher = hasher; _sink = sink; _log = log;
        _pageSize = opt.Value.PageSize <= 0 ? ObifinOptions.DefaultPageSize : opt.Value.PageSize;
    }

    /// <summary>Tüm Verified bağlantılar; lisansı biten önce Disabled'a çekilir, çekilmez (KVKK K-6). Kiracı yalıtımı: bir
    /// bağlantının hatası (geçici ya da beklenmeyen) döngüyü kesmez — toplanır, sıradakine geçilir, sonda tek
    /// <see cref="AggregateException"/> fırlar (Hangfire koşuyu yine Failed gösterir). Aksi hâlde sürekli düşen bir
    /// bağlantı, sırada ondan sonra gelen yayıncıları her koşuda aç bırakırdı. Yalnız işin kendi iptali döngüyü hemen
    /// keser.</summary>
    public async Task RunAsync(CancellationToken ct = default)
    {
        // KVKK K-6: lisansı biten bağlantı önce Disabled'a çekilir; aşağıdaki Verified listesine girmez.
        await ObifinConnectionService.DisableEndedLicensesAsync(_db, DateTimeOffset.UtcNow, _log, ct);
        var ids = await _db.ObifinConnections.AsNoTracking()
            .Where(c => c.Status == ObifinConnectionStatus.Verified)
            .Select(c => c.Id).ToListAsync(ct);
        var failures = new List<Exception>();
        foreach (var id in ids)
        {
            try
            {
                await PollConnectionAsync(id, ct);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                // Yarım kalmış izleme (kaydedilmemiş satırlar, yer tutucu hesaplar) sıradakinin SaveChanges'ine taşınmasın.
                _db.ChangeTracker.Clear();
                // Sınıflandırılmış istemci hatası PollConnectionAsync'te zaten loglandı; burada yalnız beklenmeyenler.
                if (ObifinConnectionService.DescribeClientFailure(ex, ct) is null)
                    _log.LogError(ex, "Obifin çekimi beklenmeyen hatayla düştü — bağlantı={ConnectionId}; sıradakine geçiliyor", id);
                failures.Add(ex);
            }
        }
        if (failures.Count > 0)
            throw new AggregateException($"Obifin çekimi {failures.Count} bağlantıda düştü.", failures);
    }

    /// <summary>Tek bağlantı; admin "Şimdi çek" de bunu kuyruğa atar.</summary>
    public async Task PollConnectionAsync(Guid connectionId, CancellationToken ct = default)
    {
        var conn = await _db.ObifinConnections.FirstOrDefaultAsync(c => c.Id == connectionId, ct);
        if (conn is null || conn.Status != ObifinConnectionStatus.Verified) return;
        // KVKK K-6: "Şimdi çek" bu metodu doğrudan kuyruğa atar, RunAsync'teki denetimi atlardı; lisans koşu sırasında da
        // bitmiş olabilir. İzlenen conn aynı örnektir: lisansı bittiyse Disabled'a çekilmiş döner, Obifin'e gidilmez.
        // Yalnız bu bağlantı denetlenir (kiracı yalıtımı); bütün kiracıları RunAsync'in başı ve hesap yenileme durdurur.
        await ObifinConnectionService.DisableEndedLicensesAsync(_db, DateTimeOffset.UtcNow, _log, ct, onlyConnectionId: conn.Id);
        if (conn.Status != ObifinConnectionStatus.Verified) return;
        var creds = _connections.TryResolveCredentials(conn);
        if (creds is null)
        {
            // Anahtar halkası kaybı: Obifin'e gidilmez, admin kimliği yeniden girer.
            conn.Status = ObifinConnectionStatus.Failed; conn.LastError = ObifinConnectionService.UndecryptableMessage;
            conn.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            _log.LogWarning("Obifin çekimi: saklı kimlik çözülemedi — bağlantı={ConnectionId}", connectionId);
            return;
        }
        var identity = new IdentitySnapshot(conn.UserCode, conn.BaseUrl, conn.UpdatedAt);
        var today = TodayTr();
        var skipped = new UnapprovedTally();
        try
        {
            if (conn.BackfillCompletedAt is null)
            {
                // KVKK Ö-5: geçmiş 90 gün çekilmez. Çapa ilk turun başında, Obifin'e gidilmeden kaydedilir: tur sonra nasıl
                // biterse bitsin (yarıda kalma, geçici hata, Obifin reddi, beklenmeyen hata) sonraki turlar aynı çapadan
                // sürer. Sonraki tur çapayı kendi gününden hesaplasaydı Obifin ilk bağlantıda InitialGraceDays'ten uzun
                // kapalı kaldığında bağlantıdan sonra gelen havaleler hiç alınmazdı. Çapa her turda uygulanır: artımlı
                // pencere de UpsertAsync de ondan eskisini almaz.
                if (conn.InitialCollectFrom is null)
                {
                    conn.InitialCollectFrom = today.AddDays(-InitialGraceDays);
                    await SaveIfIdentityUnchangedAsync(connectionId, identity, ct);
                }
                long? maxId = conn.LastObifinTransactionId;
                var start = conn.InitialCollectFrom.Value;
                for (var from = start; from <= today; from = from.AddDays(WindowDays))
                {
                    var to = from.AddDays(WindowDays - 1) > today ? today : from.AddDays(WindowDays - 1);
                    var (seen, _) = await FetchWindowWithMetaAsync(conn, creds, identity, from, to, sinceId: null, skipped, ct);
                    if (seen is { } s && (maxId is null || s > maxId)) maxId = s;
                }
                conn.LastObifinTransactionId = maxId;
                conn.BackfillCompletedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                var from = today.AddDays(-(WindowDays - 1));
                // KVKK Ö-5: çapadan eskisi Obifin'den istenmez (ilk turu boş geçen bağlantıda imleç yoktur; pencere 31 gün
                // geriye bakardı). Pencere yalnız daralır: çapası 30 günden eski bağlantıda 31 günü aşmaz. Saat geri gidip
                // çapa bugünü aştıysa istenecek gün yoktur: Obifin'e gidilmez, imleç yerinde kalır (ilk çekimin döngüsü de
                // aynı durumda hiç istemez).
                if (conn.InitialCollectFrom is { } anchor && anchor > from) from = anchor;
                for (var round = 0; round < MaxDrainRounds && from <= today; round++)
                {
                    var before = conn.LastObifinTransactionId;
                    var (seen, lastPageFull) = await FetchWindowWithMetaAsync(conn, creds, identity, from, today, before, skipped, ct);
                    if (seen is { } s && (before is null || s > before)) conn.LastObifinTransactionId = s;
                    if (!lastPageFull || conn.LastObifinTransactionId == before) break;
                }
            }
            // KVKK Ö-10: onaysız hesapta atlanan hareketlerin sayımı imleçle AYNI kayıtta yazılır (bkz. UnapprovedTally).
            var skippedTotal = skipped.ApplyToAccounts();
            var now = DateTimeOffset.UtcNow;
            conn.LastPolledAt = now;
            conn.LastError = null;
            conn.UpdatedAt = now;
            await SaveIfIdentityUnchangedAsync(connectionId, identity, ct);
            if (skippedTotal > 0)
                _log.LogWarning("Obifin çekimi: onaysız hesap(lar)ın {Count} hareketi yazılmadı — bağlantı={ConnectionId}; " +
                    "admin/obifin'de yalnız yayıncının müşteri tahsilatı hesabını onaylayın", skippedTotal, connectionId);
        }
        catch (IdentityChangedException)
        {
            _db.ChangeTracker.Clear();
            _log.LogWarning("Obifin çekimi: kimlik değişti, çekim iptal — bağlantı={ConnectionId}", connectionId);
        }
        catch (Exception ex) when (ObifinConnectionService.DescribeClientFailure(ex, ct) is { } msg)
        {
            // İmleç DEĞİŞMEDİ: yalnız yukarıdaki başarılı yolda kaydedilir; kaydedilmemiş satırlar atılır.
            // Obifin "hayır" dedi: kendiliğinden düzelmez, admin düzeltir (Failed, koşu başarılı biter). Geçici hata:
            // durum korunur, istisna yukarı gider.
            var refused = ex is ObifinApiException;
            // Uyarı kayıttan ÖNCE: kayıt da düşerse hatanın ne olduğu günlükte kalsın.
            if (refused)
                _log.LogWarning("Obifin çekimi Obifin hatasıyla durdu — bağlantı={ConnectionId}: {Error}", connectionId, msg);
            else
                _log.LogWarning(ex, "Obifin çekimi geçici hatayla düştü — bağlantı={ConnectionId}: {Error}", connectionId, msg);
            // Hata kaydı düşerse (ör. DB o an gitti) asıl istisnanın sınıfı korunur: kayıt hatası yalnız loglanır, Obifin
            // reddi yine koşuyu düşürmez, geçici hata yine KENDİ türüyle yukarı çıkar (sınıf dışı yoldaki kalıp).
            try
            {
                await RecordErrorIfIdentityUnchangedAsync(connectionId, identity, msg, markFailed: refused, ct);
            }
            catch (Exception recordEx) when (!(recordEx is OperationCanceledException && ct.IsCancellationRequested))
            {
                // Düşen kayıt izleyicide Modified kalır. Red yolu RunAsync'in catch'ine (orada da temizlenir) ulaşmaz:
                // temizlenmezse sıradaki bağlantının ilk SaveChanges'i bu Failed/LastError'ı onun kimlik denetimiyle —
                // yani bu bağlantının kimliği sınanmadan — yazardı.
                _db.ChangeTracker.Clear();
                _log.LogError(recordEx, "Obifin çekimi: hata bağlantıya yazılamadı — bağlantı={ConnectionId}", connectionId);
            }
            if (refused) return;
            throw;
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            // Sınıf dışı hata (ör. DB; sink kendi alt kapsamında eşleştirir, işin kendi iptali dışında fırlatmaz): admin
            // ekranı "son hata yok" demesin. Mesaj DEĞİL yalnız tür adı —
            // istisna mesajı veri (IBAN, ad, SQL parametresi) taşıyabilir. Durum çevrilmez: kimlik aleyhine kanıt değil.
            // Hata kaydı da düşerse (ör. DB tamamen gitti) asıl istisna kaybolmasın: kayıt hatası yalnız loglanır.
            try
            {
                await RecordErrorIfIdentityUnchangedAsync(connectionId, identity, UnexpectedErrorMessage(ex), markFailed: false, ct);
            }
            catch (Exception recordEx) when (!(recordEx is OperationCanceledException && ct.IsCancellationRequested))
            {
                // Düşen kayıt izleyicide kalmasın (bkz. yukarıdaki yol): başka bir SaveChanges onu sonradan yazmasın.
                _db.ChangeTracker.Clear();
                _log.LogError(recordEx, "Obifin çekimi: beklenmeyen hata bağlantıya yazılamadı — bağlantı={ConnectionId}", connectionId);
            }
            throw;
        }
        finally
        {
            // S3c planı Karar 4: sink'in bu bağlantıda biriktirdiği yeni havale soruları, çekim nasıl biterse bitsin (sonraki
            // sayfanın hatası, kimlik değişimi, Obifin reddi, iptal) bildirilir: sayfalar ayrı commit edildi, tarama onları bir
            // daha değerlendirmez. İptal edilemez jeton: işin jetonu iptalde bildiricinin kapı okumasını düşürür, kayıp kalıcı
            // olurdu. FlushAsync fırlatmaz (sözleşme): asıl istisnayı maskelemez.
            await _sink.FlushAsync(CancellationToken.None);
        }
    }

    /// <summary>Sınıf dışı hatanın <c>LastError</c> metni: yalnız tür adı.</summary>
    private static string UnexpectedErrorMessage(Exception ex) => $"Beklenmeyen hata ({ex.GetType().Name})";

    /// <summary>Hata kaydı da kimlik korumalı (bkz. <see cref="SaveIfIdentityUnchangedAsync"/>): koşu sürerken admin kimliği
    /// değiştirdiyse (<see cref="ObifinConnectionService.UpsertAsync"/> UpdatedAt'i yazar, durumu Unverified'a çeker) eski
    /// kimliğin hatası yeni kaydın üstüne yazılmaz — düzeltilmiş bağlantı Failed'a düşmez. İzleyici boşaltılır (kaydedilmemiş
    /// satırlar atılır), bağlantı taze okunur. <paramref name="markFailed"/>: Failed'a çek; Disabled admin'in anahtarıdır,
    /// çevrilmez.</summary>
    private async Task RecordErrorIfIdentityUnchangedAsync(Guid connectionId, IdentitySnapshot identity, string error,
        bool markFailed, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var fresh = await _db.ObifinConnections.FirstOrDefaultAsync(c => c.Id == connectionId, ct);
        if (fresh is null || !identity.Matches(fresh.UserCode, fresh.BaseUrl, fresh.UpdatedAt))
        {
            _log.LogWarning("Obifin çekimi: kimlik değişti, hata kaydı atlandı — bağlantı={ConnectionId}", connectionId);
            return;
        }
        fresh.LastError = error;
        fresh.UpdatedAt = DateTimeOffset.UtcNow;
        if (markFailed && fresh.Status != ObifinConnectionStatus.Disabled) fresh.Status = ObifinConnectionStatus.Failed;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Pencereyi sayfa sayfa çeker, yazar; (görülen en büyük Id, son sayfa dolu muydu) döner.
    /// Sayfalama sunucunun GERÇEK sayfa boyutuna bakar (istenen değil: Obifin 2000 istenince 1000 döndürür):
    /// ToplamSayfaSayisi geldiyse o, gelmediyse "sayfa dolu → devam, eksik ya da boş → dur".
    /// <para><b>Sonsuz döngü koruması.</b> Sunucu istenen sayfayı vermezse (yanıttaki SayfaNo tutmuyor ya da sayfa bir
    /// öncekine göre hiç yeni Id getirmiyor — son sayfaya kısma ya da SayfaNo'yu yok sayma) pencere burada biter; son
    /// dolu sayfa "dolu" kalır, artımlı çekimde <c>BaslangicHareketId</c>'li drenaj turu kalanı yeni imleçle alır. Hep
    /// dolu, hep yeni Id'li sayfalar <see cref="MaxPagesPerWindow"/>'da <see cref="ObifinProtocolException"/> ile
    /// kesilir. Böylece hiçbir sunucu davranışı kilidi (<see cref="LockResource"/>) sonsuza dek tutamaz.</para></summary>
    private async Task<(long? MaxId, bool LastPageFull)> FetchWindowWithMetaAsync(ObifinConnection conn, ObifinCredentials creds,
        IdentitySnapshot identity, DateOnly from, DateOnly to, long? sinceId, UnapprovedTally skipped, CancellationToken ct)
    {
        long? maxId = null; var lastPageFull = false;
        HashSet<long>? previousIds = null;
        for (var page = 1; ; page++)
        {
            var result = await _client.ListTransactionsAsync(creds, from, to, sinceId, page, _pageSize, ct);
            var ordered = result.Items.OrderBy(t => t.Id).ToList();
            var pageIds = ordered.Select(t => t.Id).ToHashSet();
            if (previousIds is not null && pageIds.Count > 0 && (result.PageNo != page || previousIds.IsSupersetOf(pageIds)))
            {
                _log.LogWarning("Obifin çekimi: sunucu {Requested}. sayfa yerine {Returned}. sayfayı verdi ya da sayfa yeni " +
                    "hareket getirmedi; pencere ({From:yyyy-MM-dd}–{To:yyyy-MM-dd}) burada bitiriliyor — bağlantı={ConnectionId}",
                    page, result.PageNo, from, to, conn.Id);
                break;
            }
            await UpsertAsync(conn, identity, ordered, skipped, ct);
            if (ordered.Count > 0) maxId = Math.Max(maxId ?? 0, ordered[^1].Id);
            lastPageFull = result.PageSize > 0 && result.Items.Count >= result.PageSize;
            var hasMore = result.TotalPages is { } totalPages ? page < totalPages : lastPageFull;
            if (result.Items.Count == 0 || !hasMore) break;
            if (page >= MaxPagesPerWindow)
                throw new ObifinProtocolException(
                    $"Obifin sayfalaması {MaxPagesPerWindow} sayfada bitmedi ({from:yyyy-MM-dd}–{to:yyyy-MM-dd})");
            previousIds = pageIds;
        }
        return (maxId, lastPageFull);
    }

    /// <param name="skipped">Turun onaysız hesap sayımı (<see cref="UnapprovedTally"/>); sayfa kaydı yazmaz, tur sonu yazar.</param>
    private async Task UpsertAsync(ObifinConnection conn, IdentitySnapshot identity, IReadOnlyList<ObifinTransactionDto> items,
        UnapprovedTally skipped, CancellationToken ct)
    {
        if (items.Count == 0) return;
        var ids = items.Select(i => i.Id).ToList();
        var existing = await _db.BankTransactions
            .Where(t => t.LicenseId == conn.LicenseId && ids.Contains(t.ObifinId))
            .Select(t => t.ObifinId).ToHashSetAsync(ct);
        var accounts = await _db.BankAccounts.Where(a => a.LicenseId == conn.LicenseId)
            .ToDictionaryAsync(a => a.ObifinAccountId, ct);
        // Önceki sayfada açılmış ama henüz kaydedilmemiş yer tutucu (o sayfada yazılacak hareket yoktu, sayfa kaydı olmadı): sorgu
        // onu döndürmez. Yeniden açılsaydı aynı (LicenseId, ObifinAccountId) iki kez eklenir, tekil indekse çarpan tur her seferinde
        // düşer, imleç ilerlemezdi. Yalnız Added: silinmiş satırın bayat örneği kullanılmaz (Görev 11 kuralı, çakışma yolu aynı).
        foreach (var pending in _db.ChangeTracker.Entries<BankAccount>())
            if (pending.State == EntityState.Added && pending.Entity.LicenseId == conn.LicenseId)
                accounts.TryAdd(pending.Entity.ObifinAccountId, pending.Entity);
        // KVKK Ö-10: onay sayfa başına TAZE okunur. Hesap satırı tur boyunca izlenir ve yukarıdaki sorgu izlenen örneği döndürür
        // (EF kimlik çözümü değerleri tazelemez): tur ortasında verilen onay da kaldırılan onay da (Görev 13'ün reddi) ancak böyle
        // sonraki sayfada görülür. Çekimin kaydı onay sütunlarına yazmaz; yöneticinin kararını geri yazamaz.
        var approved = await _db.BankAccounts.AsNoTracking()
            .Where(a => a.LicenseId == conn.LicenseId && a.ApprovedAt != null)
            .Select(a => a.ObifinAccountId).ToHashSetAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var fresh = new List<BankTransaction>();
        foreach (var dto in items)
        {
            // KVKK K-4: yalnız hesaba GELEN ve tutarı sıfırdan büyük hareket kaydedilir. Giden hareket (maaş, kira, tedarikçi,
            // şahsi harcama) ve sıfır tutarlı satır hiçbir amaca hizmet etmez; Obifin'de yön süzgeci yok, burada atılır. İmleç
            // sıralı listeden hesaplanır (FetchWindowWithMetaAsync): atlanan satır imleci yine ilerletir.
            if (dto.SignedAmount <= 0) continue;
            // KVKK Ö-5: çapadan eski işlem tarihli hareket yazılmaz. Pencere çapada başlasa da süzgeç burada: Obifin'in tarih
            // süzgecinin hangi tarihe baktığı belgelenmemiş (IslemZamaniDT olmayabilir). İmleç yine ilerler (yukarıdaki not).
            if (conn.InitialCollectFrom is { } collectFrom && DateOnly.FromDateTime(dto.OccurredAtTr) < collectFrom) continue;
            // Aynı sayfada tekrar eden Id (beklenmez) de tekil index'e çarpmaz.
            if (!existing.Add(dto.Id)) continue;
            if (!accounts.TryGetValue(dto.AccountId, out var account))
            {
                // Bilinmeyen hesap: yer tutucu; saatlik yenileme (ObifinAccountRefreshJob) tamamlar. Onaysız doğar (KVKK Ö-10):
                // yönetici admin/obifin'de görür, hesap numarasıyla onaylar ya da reddeder.
                account = new BankAccount
                {
                    Id = Guid.NewGuid(), LicenseId = conn.LicenseId, ObifinAccountId = dto.AccountId,
                    BankaKodu = Trim(dto.BankaKodu, 32), IbanMasked = PlaceholderIbanMask, Currency = Trim(dto.Currency, 3),
                    Active = false, RefreshedAt = now,
                };
                _db.BankAccounts.Add(account);
                accounts[dto.AccountId] = account;
            }
            // KVKK Ö-10: yönetici onaylamadıkça hesabın hareketi hiçbir lisansa yazılmaz (fail-closed). İmleç sıralı listeden
            // hesaplanır: atlanan hareket onaydan sonra geriye dönük gelmez — bilinçli, onay öncesi toplanmaz. Süzgeç IBAN niteliği
            // sayacından ÖNCE (Görev 11 kuralı 1): onaysız hareket o sayaca girmez.
            if (!approved.Contains(dto.AccountId))
            {
                skipped.Add(account);
                continue;
            }
            // KVKK Ö-7: banka hesabı başına IBAN niteliği sayacı (değer yazılmaz). Maskeli/geçersiz IBAN özetlenmez (HashIban
            // null). Sayaç izlenen hesap satırında; hareketle aynı kimlik korumalı kayıtta yazılır.
            switch (BankHasher.Classify(dto.CounterpartyIban))
            {
                case IbanQuality.Full: account.IbanFullCount++; break;
                case IbanQuality.Masked: account.IbanMaskedCount++; break;
                default: account.IbanEmptyCount++; break;
            }
            // IBAN özeti + maske ham DTO değerinden; sütuna ham IBAN girmez (DB CHECK kısıtı da 64 hex ister). Özet ve maske
            // yalnız geçerli IBAN'da dolu (BankHasher.NormalizeIban); maskeli değerin maskesi ShortValueMask.
            // Boş maske ("") null saklanır: MaskIban ham girdiyi döndürmez, boş değer görüntüde yer tutmasın.
            var masked = BankHasher.MaskIban(dto.CounterpartyIban);
            var ibanHash = _hasher.HashIban(dto.CounterpartyIban);
            var tx = new BankTransaction
            {
                Id = Guid.NewGuid(), LicenseId = conn.LicenseId, ObifinId = dto.Id, BankAccountId = account.Id,
                ObifinAccountId = dto.AccountId, BankaKodu = Trim(dto.BankaKodu, 32),
                Direction = BankTransactionDirection.Incoming,
                Amount = dto.SignedAmount, Currency = Trim(dto.Currency, 3),
                OccurredAt = ObifinConnectionService.TrToUtc(dto.OccurredAtTr),
                // KVKK Ö-16: açıklamadaki IBAN ve 11 haneli numara maskelenerek yazılır (kırpmadan önce: 512 sınırı IBAN'ın
                // ortasına düşerse kırpılmış baş hiçbir kalıba uymaz).
                Description = Trim(BankDescriptionMasker.Mask(dto.Description), 512), TransactionCode = Trim(dto.TransactionCode, 32),
                CommonType = Trim(dto.CommonType, 64), BankReference = Trim(dto.BankReference, 64),
                CounterpartyIbanHash = ibanHash, CounterpartyIbanHashValid = ibanHash is not null,
                CounterpartyIbanMasked = masked.Length == 0 ? null : masked,
                // KVKK veri küçültme: gönderen adı yazılmaz (ham kaydın beyaz listesinde de yok). Faz 1'de okuyan kod yok,
                // prod'da hiç dolu gelmedi; eşleştirme adı açıklamada arar. Faz 2'de amacıyla birlikte açılır. Sütun ve
                // okuyucuları (veri talebi dökümü, saklama işi, silme) eski satırlar için kalır.
                CounterpartyName = null,
                RawJson = BankRawJsonRedactor.Redact(dto.RawJson), FetchedAt = now,
            };
            _db.BankTransactions.Add(tx);
            fresh.Add(tx);
        }
        // Onaysız hesabın sayımı sayfa kaydına girmez, turun sonundaki kayıtta imleçle birlikte yazılır (UnapprovedTally). Yazılacak
        // hareket yoksa sayfa kaydı da yok: yeni yer tutucu izleyicide kalır, sonraki sayfa onu yeniden açmaz (yukarıda).
        if (fresh.Count == 0) return;
        await SaveIfIdentityUnchangedAsync(conn.Id, identity, ct);
        // Yalnız gelen ve sıfırdan büyük satır yazıldı (yukarıdaki süzgeç): hepsi eşleştiriciye gider.
        foreach (var tx in fresh)
            await _sink.OnNewIncomingAsync(tx, ct);
        // Kaydedilen satırlar koşu boyunca izleyicide birikmesin: yoğun bir hesabın penceresi binlerce satır (ham JSON dahil)
        // tutar, her SaveChanges'in DetectChanges'i büyürdü. Bağlantı (conn) izlenmeye devam eder — imleç onun üzerinde;
        // az sayıdaki hesap satırı da kalır.
        foreach (var tx in fresh) _db.Entry(tx).State = EntityState.Detached;
    }

    /// <summary>Hareket/imleç kaydeden TEK yol: kimlik alanları taze (izlenmeyen) okunur; biri değiştiyse ya da
    /// bağlantı silindiyse kaydetmeden <see cref="IdentityChangedException"/>.</summary>
    private async Task SaveIfIdentityUnchangedAsync(Guid connectionId, IdentitySnapshot identity, CancellationToken ct)
    {
        var current = await _db.ObifinConnections.AsNoTracking()
            .Where(c => c.Id == connectionId)
            .Select(c => new { c.UserCode, c.BaseUrl, c.UpdatedAt })
            .FirstOrDefaultAsync(ct);
        if (current is null || !identity.Matches(current.UserCode, current.BaseUrl, current.UpdatedAt))
            throw new IdentityChangedException();
        await _db.SaveChangesAsync(ct);
    }

    [return: NotNullIfNotNull(nameof(s))]
    private static string? Trim(string? s, int max) => s is null ? null : (s.Length > max ? s[..max] : s);

    /// <summary>Koşu başında okunan kimlik alanları; her kayıttan önce taze değerle karşılaştırılır.</summary>
    private readonly record struct IdentitySnapshot(string UserCode, string BaseUrl, DateTimeOffset UpdatedAt)
    {
        public bool Matches(string userCode, string baseUrl, DateTimeOffset updatedAt)
            => string.Equals(userCode, UserCode, StringComparison.Ordinal)
               && string.Equals(baseUrl, BaseUrl, StringComparison.Ordinal)
               && updatedAt == UpdatedAt;
    }

    /// <summary>
    /// Bir çekim turunda onaysız hesap başına atlanan hareket sayısı (KVKK Ö-10, <see cref="BankAccount.UnapprovedSkippedCount"/>).
    /// Sayım sayfa kaydıyla değil, turun sonunda imleçle aynı kayıtta yazılır (<see cref="ApplyToAccounts"/>): atlanan hareket
    /// imleç onu geçince "görülmüş" olur ve imleç yalnız tam başarılı turda yazılır. Yazılan hareketin izi tablodadır, sonraki tur
    /// <c>existing</c> denetiminde atlar; atılan hareketin izi yok. Sayfa kaydıyla yazılsaydı yarıda kalan turun kaydedilmiş
    /// sayfasındaki onaysız hareket, aynı imleçten yeniden çeken turda bir daha sayılırdı. Anahtar izlenen hesap örneğidir (yer
    /// tutucu kaydedilmeden de sayılır).
    /// </summary>
    private sealed class UnapprovedTally
    {
        private readonly Dictionary<BankAccount, int> _byAccount = new(ReferenceEqualityComparer.Instance);

        public void Add(BankAccount account) => _byAccount[account] = _byAccount.GetValueOrDefault(account) + 1;

        /// <summary>Sayımı izlenen hesap satırlarına ekler (kaydetmez; turun son kaydı yazar), toplamı döner.</summary>
        public int ApplyToAccounts()
        {
            var total = 0;
            foreach (var (account, count) in _byAccount)
            {
                account.UnapprovedSkippedCount += count;
                total += count;
            }
            _byAccount.Clear();
            return total;
        }
    }

    /// <summary>Koşu içi kontrol akışı; <see cref="PollConnectionAsync"/> yakalar, dışarı çıkmaz.</summary>
    private sealed class IdentityChangedException : Exception
    {
        public IdentityChangedException() : base("Obifin kimliği çekim sırasında değişti.") { }
    }
}
