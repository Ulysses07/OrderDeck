using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;

namespace OrderDeck.LicenseServer.Services.Iys;

/// <summary>
/// Hangfire işi: <c>/iys/search</c> ile İYS'nin gerçek cevabını okur.
///
/// <para><b>Push'tan AYRI bir adım olması bu tasarımın merkezi.</b> Push
/// "kuyruğa alındı" cevabı döner; kabul yalnız burada görülebilir. Sonuç
/// <see cref="IysConsent.LastVerifiedStatus"/>'e yazılır — yerel
/// <see cref="IysConsent.Status"/> asla ezilmez, çünkü o kişinin bize verdiği
/// onayın ispatı (kural 2).</para>
///
/// <para>Randevu takvimi <see cref="IysVerifySchedule"/>: 15dk → 1sa → 6sa →
/// 24sa. Erken sorgu, henüz işlenmemiş kaydı "RET" sanmaya yol açar.</para>
///
/// <para><b>Takvim yalnız İYS'nin CEVABIYLA ilerler.</b> Cevapsızlık — ağ
/// hatası, <c>code ≠ "0"</c>, ya da alıcının ONAY/RET'i yanıtta okunamadı —
/// kaydı <see cref="TransientRetryDelay"/> kadar erteler;
/// <see cref="IysConsent.VerifyAttempts"/>'e ve İYS durumuna dokunmaz. Okuma
/// hatası takvimi tüketirse kayıt Failed, son tarih geçince Expired olur:
/// 2026-10-22'de 24 onay böyle kaybedildi.</para>
///
/// <para><b>Marka başına adalet:</b> hem sorgu hem koşu sınırı marka başına
/// uygulanır. Sınır markadan önce uygulanırsa, kalıcı hata veren bir
/// yayıncının kayıtları her koşuda ilk sıraları kapar ve diğer yayıncılar
/// sonsuza dek doğrulanmadan bekler (hat başı tıkanması).</para>
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
[AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
public sealed class IysConsentVerifyJob
{
    /// <summary>Tek sorguda sorulan alıcı sayısı.</summary>
    public const int BatchSize = 20;

    /// <summary>Tek koşuda tek markadan doğrulanacak azami kayıt.</summary>
    public const int MaxPerBrandPerRun = BatchSize * 5;

    /// <summary>Ağ/geçici hata sonrası aynı kaydı yeniden denemeden önceki bekleme.</summary>
    public static readonly TimeSpan TransientRetryDelay = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Çok alıcılı yanıtta okunamayan satırlardan tek koşuda tek başına yeniden
    /// sorulacak azami sayı. Netgsm ~10 istek/dk sınırlı ve kota push işiyle
    /// paylaşılıyor; fazlası ertelenir, sonraki koşuda sıra alır.
    /// </summary>
    public const int MaxSingleFallbackPerBrandPerRun = 5;

    /// <summary>Tekli sorgular arası bekleme (oran sınırı; push işinin
    /// <see cref="IysConsentPushJob.BatchDelay"/>'iyle aynı gerekçe).</summary>
    public static readonly TimeSpan DefaultSingleQueryDelay = TimeSpan.FromSeconds(6);

    /// <summary>Push'tan bu kadar sonra hâlâ okunabilir cevap yoksa kayıt
    /// işaretlenir (<see cref="UnansweredErrorPrefix"/>) ve seyrek sorulur.</summary>
    public static readonly TimeSpan UnansweredAlarmAfter = TimeSpan.FromHours(24);

    /// <summary>İşaretlenen cevapsız kaydın sorulma aralığı (tavan).</summary>
    public static readonly TimeSpan UnansweredSlowDelay = TimeSpan.FromHours(1);

    /// <summary><see cref="IysConsent.LastError"/> öneki; admin İYS sayfası
    /// Pushed satırlarını bu önekle "sorunlu" listesine alır.</summary>
    public const string UnansweredErrorPrefix = "iys-unanswered";

    private readonly LicenseDbContext _db;
    private readonly IIysClient _client;
    private readonly NetgsmAccountService _accounts;
    private readonly ILogger<IysConsentVerifyJob> _log;
    private readonly TimeSpan _singleQueryDelay;

    public IysConsentVerifyJob(
        LicenseDbContext db, IIysClient client, NetgsmAccountService accounts,
        ILogger<IysConsentVerifyJob> log, TimeSpan? singleQueryDelay = null)
    {
        _db = db;
        _client = client;
        _accounts = accounts;
        _log = log;
        _singleQueryDelay = singleQueryDelay ?? DefaultSingleQueryDelay;
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        var accounts = await _accounts.ListVerifiedAsync(ct);
        if (accounts.Count == 0) return;

        foreach (var acct in accounts)
        {
            try
            {
                await VerifyBrandAsync(acct, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Change tracker'ı BOŞALT: bütün marka turları aynı scoped
                // DbContext'i paylaşıyor. Düşen turun kirli (Modified/Added)
                // varlıkları askıda kalırsa SIRADAKİ markanın SaveChangesAsync'i
                // onları da yazar — A'nın doğrulama olayları B'nin turunda
                // commit edilir. Her tur kendi içinde kaydettiği için burada
                // atılacak bir şey yok: kaydedilmemiş her şey o turun çöpüdür.
                _db.ChangeTracker.Clear();

                // Marka başına yalıtım: A'nın bozuk ayarı B'nin doğrulamasını
                // durdurmaz. Randevular olduğu yerde kalır; ayar düzeltilince
                // kaldığı yerden devam eder.
                _log.LogError(ex,
                    "İYS doğrulama: {Brand} markası atlandı (lisans {LicenseId})",
                    acct.BrandCode, acct.LicenseId);
            }
        }
    }

    private async Task VerifyBrandAsync(NetgsmAccount acct, CancellationToken ct)
    {
        var password = _accounts.TryUnprotectPassword(acct.PasswordProtected);
        if (password is null)
        {
            // Hesabın Status'üne DOKUNULMAZ (bkz. IysConsentPushJob): Failed →
            // Verified dönen kod yolu yok ve IysConsentCollector markayı yalnız
            // Verified hesaptan çözer — hesabı kapatmak o yayıncının YENİ onay
            // toplamasını da durdurur, geri doldurulamaz. Anahtar geri geldiğinde
            // sistem kendiliğinden düzelsin; şimdilik yalnız arızayı görünür kıl.
            //
            // Hesabı VERİTABANINDAN TAZE oku — elimizdeki acct izlenmiyor
            // (ListVerifiedAsync no-tracking döner) ve bütün marka turları aynı
            // scoped DbContext'i paylaşıyor. Detached nesneye yazıp SaveChanges
            // demek hiçbir hata vermeden hiçbir satırı güncellemez; LastError'ın
            // TEK amacı operatöre görünürlük olduğu için o sessiz kayıp
            // düzeltmenin kendisini işe yaramaz kılar. "Gereksiz sorgu" diye
            // sadeleştirilmemeli.
            var tracked = await _db.NetgsmAccounts
                .FirstOrDefaultAsync(a => a.Id == acct.Id, ct);
            if (tracked is not null)
            {
                tracked.LastError = Truncate(
                    "Kayıtlı şifre çözülemedi (veri koruma anahtarı okunamıyor); "
                    + "anahtar erişimi düzelene kadar İYS doğrulaması bekletiliyor.", 500);
                tracked.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
            }
            // Satır yoksa hesap bu koşu sırasında silinmiş (KVKK/lisans iptali);
            // yazacak yer yok, log yeterli.
            _log.LogError(
                "İYS doğrulama: {Brand} markasının şifresi çözülemedi, bu tur atlandı "
                + "(hesap durumu değiştirilmedi)", acct.BrandCode);
            return;
        }

        var account = new IysAccountContext(
            acct.LicenseId, acct.UserCode, password, acct.BrandCode);

        var now = DateTimeOffset.UtcNow;
        var due = await _db.IysConsents
            .Where(c => c.BrandCode == acct.BrandCode
                        && c.PushState == IysPushState.Pushed
                        && c.NextVerifyAt != null && c.NextVerifyAt <= now)
            .OrderBy(c => c.NextVerifyAt)
            .Take(MaxPerBrandPerRun)
            .ToListAsync(ct);

        if (due.Count == 0) return;

        // Çok alıcılı yanıtta okunamayan satırlar. 2026-12-13 → 20 arası prod:
        // İYS'ye hiç girmemiş TEK numara içeren her partide Netgsm'in "query"
        // dizisinden tek satır okunamadı; aynı numaralar tek başına sorulunca
        // nesne yanıtı okunuyordu. Parti hep aynı kayıtlardan oluştuğu için 14
        // geçerli onay 7 gün doğrulanamadı. Tek başına sormak zehirli numarayı
        // yalıtır: yalnız kendisi bekler.
        var fallback = new List<IysConsent>();
        foreach (var batch in due.Chunk(BatchSize))
        {
            var unread = await AskAsync(account, batch, ct);
            if (batch.Length > 1) fallback.AddRange(unread);
        }

        if (fallback.Count > 0)
        {
            var singles = fallback.Take(MaxSingleFallbackPerBrandPerRun).ToArray();
            _log.LogWarning(
                "İYS doğrulama: {Brand} markasında çok alıcılı yanıtta {Unread} kayıt okunamadı; "
                + "{Singles} tanesi tek tek soruluyor, kalanı sonraki koşuya kaldı",
                account.BrandCode, fallback.Count, singles.Length);

            foreach (var c in singles)
            {
                if (_singleQueryDelay > TimeSpan.Zero) await Task.Delay(_singleQueryDelay, ct);
                await AskAsync(account, new[] { c }, ct);
            }
        }

        var confirmed = due.Count(c => c.PushState == IysPushState.Confirmed);
        _log.LogInformation(
            "İYS doğrulama ({Brand}): {Total} kayıt soruldu, {Confirmed} beyanla eşleşti (kabul)",
            account.BrandCode, due.Count, confirmed);
    }

    /// <summary>
    /// Tek bir <c>/iys/search</c> çağrısı ve sonucunun işlenmesi. Dönen liste:
    /// <c>code 0</c> yanıtında ONAY/RET'i okunamayan (ertelenmiş) satırlar —
    /// çağıran çok alıcılı partide bunları tek tek yeniden sorar. Ağ hatası ve
    /// <c>code ≠ 0</c> boş döner: Netgsm isteği işlemedi (çoğu kez oran
    /// sınırı), üstüne tekli sorgu yağdırmak durumu kötüleştirir.
    /// </summary>
    private async Task<IReadOnlyList<IysConsent>> AskAsync(
        IysAccountContext account, IysConsent[] batch, CancellationToken ct)
    {
        IysSearchResult result;
        try
        {
            result = await _client.SearchAsync(
                account, batch.Select(c => c.Recipient).ToArray(), ct);
        }
        catch (IysConfigurationException cfg)
        {
            // Bu markanın turu durur — RunAsync'teki döngü yakalar.
            // Randevular olduğu yerde kalır: ayar düzeltildiğinde
            // doğrulama kaldığı yerden devam eder.
            _log.LogError(cfg,
                "İYS yapılandırma hatası ({Code}) — {Brand} markasının doğrulaması durdu",
                cfg.Code, account.BrandCode);
            throw;
        }
        catch (Exception ex)
        {
            // Randevuyu İLERİ AL. Eskiden randevu olduğu yerde kalıyordu:
            // kalıcı hata veren kayıtlar her koşuda yeniden ilk sıraları
            // kapıyor, aynı markanın diğer kayıtları hiç sıra alamıyordu.
            // VerifyAttempts'e DOKUNULMAZ — o sayaç İYS'nin cevabını
            // bekleme takvimidir; bir ağ hatası onu tüketip kaydı erken
            // Failed yapmamalı.
            Defer(batch, DateTimeOffset.UtcNow, account.BrandCode);
            await _db.SaveChangesAsync(ct);
            _log.LogWarning(ex,
                "İYS doğrulama: {Brand} markasında {Count} kayıtlık sorgu başarısız",
                account.BrandCode, batch.Length);
            return Array.Empty<IysConsent>();
        }

        // CEVAPSIZLIK İYS'NİN CEVABI DEĞİLDİR. code ≠ "0" (oran sınırı,
        // istemcinin kendi bastığı "parse-error", boş gövde) Netgsm'in
        // isteği işlemediği demek; satırlara güvenilmez, bütün parti ağ
        // hatası gibi ertelenir. Eskiden herkes Unknown sayılıp takvim
        // tüketiliyordu: Failed → kurtarma son tarih geçince Expired. Aynı
        // sınıf iki kez onay kaybettirdi (2026-09-22 kesik gövde, 2026-10-22
        // tek alıcılı nesne yanıtı); tetikleyiciyi kapatmak yetmez, takvim
        // cevapsızlıktan düşülmemeli. Telefon yazılmaz (KVKK).
        if (result.Code != "0")
        {
            Defer(batch, DateTimeOffset.UtcNow, account.BrandCode);
            await _db.SaveChangesAsync(ct);
            _log.LogError(
                "İYS doğrulama: {Brand} markasında {Count} kayıtlık sorgu code={Code} döndü; "
                + "cevapsız sayıldı, takvim tüketilmedi, {Delay} sonra yeniden sorulacak",
                account.BrandCode, batch.Length, result.Code, TransientRetryDelay);
            return Array.Empty<IysConsent>();
        }

        var stamp = DateTimeOffset.UtcNow;
        var unanswered = new List<IysConsent>();
        foreach (var c in batch)
        {
            // code "0" ama alıcının ONAY/RET'i okunamadı (yanıtta yok ya da
            // durumu tanınmıyor): bu da cevapsızlık. İYS kayıtsız numaraya
            // da RET satırı döner (2026-09-17 ölçümü) — eksik ya da okunamaz
            // satır meşru bir cevap değil, okuma/biçim hatasıdır. Yalnız o
            // satır ertelenir; İYS durumu yazılmaz, olay eklenmez (5 dk'da
            // bir tekrarlayan cevapsızlık ekle-only ispat tablosunu
            // şişirirdi). Fail-closed korunur: kapı LastVerifiedStatus ==
            // Onay ister.
            if (!result.Statuses.TryGetValue(c.Recipient, out var status)
                || status == IysConsentStatus.Unknown)
            {
                unanswered.Add(c);
                continue;
            }

            c.LastVerifiedStatus = status;
            c.LastVerifiedAt = stamp;
            c.VerifyAttempts++;
            c.UpdatedAt = stamp;

            _db.IysConsentEvents.Add(new IysConsentEvent
            {
                Id = Guid.NewGuid(),
                LicenseId = account.LicenseId,
                BrandCode = account.BrandCode,
                IysConsentId = c.Id,
                Recipient = c.Recipient,
                OccurredAt = stamp,
                EventType = IysConsentEventType.SearchResult,
                Status = status,
                ApiResponseCode = result.Code,
                ApiResponseBody = result.RawBody.Length > 2000 ? result.RawBody[..2000] : result.RawBody,
            });

            // İYS artık OKUNABİLİR bir cevap verdi: cevapsızlık notu bayatladı.
            if (c.LastError?.StartsWith(UnansweredErrorPrefix, StringComparison.Ordinal) == true)
                c.LastError = null;

            // Kabul = İYS BEYANIMIZLA aynı şeyi söylüyor: ONAY beyanı için
            // ONAY, RET beyanı için RET. Yalnız ONAY'a bakmak iki yönde
            // yanlıştı: (1) RET beyanı İYS RET dese de hiç Confirmed
            // olamıyor, takvim tükenip Failed'a düşüyor, kurtarma yeniden
            // itiyor ve satır pencere dolana dek admin "sorunlu" listesinde
            // dönüyordu — İYS kabul etmişken; (2) RET beyanı, İYS reddi
            // henüz İŞLEMEMİŞKEN gelen ONAY cevabıyla "kabul" sayılıyordu.
            // RET tarafında "kayıt yok" ile "reddetti" ayırt edilemez ama
            // ikisi de aynı sonuca çıkar: gönderim yok. Confirmed RET
            // gönderim izni DEĞİLDİR — kapı Status'u da okur (kural 4).
            // (Unknown buraya ulaşmaz — yukarıda cevapsız sayıldı.)
            if (status == c.Status)
            {
                c.PushState = IysPushState.Confirmed;
                c.NextVerifyAt = null;
                c.LastError = null;
                continue;
            }

            // Beyanla henüz eşleşmiyor (ONAY için "kayıt yok/reddetti",
            // RET için "İYS reddi henüz işlemedi"). Beklemekten başka
            // yapacak bir şey yok; takvim tükenene kadar tekrar sorulur.
            var next = IysVerifySchedule.Next(stamp, c.VerifyAttempts);
            c.NextVerifyAt = next;
            if (next is null)
            {
                c.PushState = IysPushState.Failed;
                c.LastError = $"iys-not-confirmed status={status}";
            }
        }

        if (unanswered.Count > 0) Defer(unanswered, stamp, account.BrandCode);
        await _db.SaveChangesAsync(ct);

        if (unanswered.Count > 0)
            _log.LogError(
                "İYS doğrulama: {Brand} markasında code=0 yanıtında {Unanswered}/{Count} alıcının "
                + "ONAY/RET'i okunamadı; cevapsız sayıldı, takvim tüketilmedi, yeniden sorulacak",
                account.BrandCode, unanswered.Count, batch.Length);

        return unanswered;
    }

    /// <summary>
    /// Cevapsız kaydı ertele: <see cref="IysConsent.VerifyAttempts"/> ve İYS
    /// durumu yerinde. Randevu normalde <see cref="TransientRetryDelay"/> ileri;
    /// push'un üstünden <see cref="UnansweredAlarmAfter"/> geçmişse TAVAN:
    /// <see cref="UnansweredSlowDelay"/> ileri + görünür not. Eskiden sınır
    /// yoktu — 2026-12-13 → 20 arası aynı 15 kayıt 5 dakikada bir soruldu ve
    /// tek iz admin sayfasında değil, kimsenin bakmadığı günlükteydi. Durum
    /// DEĞİŞMEZ: İYS okunabilir cevap verdiği an kayıt kendiliğinden doğrulanır.
    /// </summary>
    private void Defer(IEnumerable<IysConsent> rows, DateTimeOffset at, string brandCode)
    {
        var alarmed = 0;
        var maxHours = 0;
        foreach (var c in rows)
        {
            var waited = c.LastPushedAt is { } pushed ? at - pushed : TimeSpan.Zero;
            if (waited >= UnansweredAlarmAfter)
            {
                c.NextVerifyAt = at + UnansweredSlowDelay;
                c.LastError = $"{UnansweredErrorPrefix}: İYS {(int)waited.TotalHours} saattir "
                              + "okunabilir cevap vermedi; saatte bir soruluyor";
                alarmed++;
                maxHours = Math.Max(maxHours, (int)waited.TotalHours);
            }
            else
            {
                c.NextVerifyAt = at + TransientRetryDelay;
            }
            // UpdatedAt randevu DEĞİL, "en son ne zaman dokunuldu" damgası;
            // randevuyu yazmak onu geleceğe atardı ve satırı zaman aralığına
            // göre süzen her sorguyu yanıltırdı.
            c.UpdatedAt = at;
        }

        if (alarmed > 0)
            _log.LogError(
                "İYS doğrulama: {Brand} markasında {Count} kayıt en çok {Hours} saattir cevapsız; "
                + "admin İYS sayfasında sorunlu listesinde, saatte bir soruluyor",
                brandCode, alarmed, maxHours);
    }

    private static string? Truncate(string? s, int max)
        => s is null || s.Length <= max ? s : s[..max];
}
