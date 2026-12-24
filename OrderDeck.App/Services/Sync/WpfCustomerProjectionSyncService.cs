using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.Services.Sync;

/// <summary>
/// WPF lokal Customer kayıtlarının LicenseServer'a periyodik delta sync'i.
/// Müşteri (shopper) app kullanıcısı bir yayıncıya bağlanırken (LicenseId,
/// Platform, Username) ile match yapılır — bu match için server-side projection
/// gerekli. Server retroactive match'i sync endpoint'inde drive-by yapar.
///
/// <para><b>Biçim 2 (çoklu bilgisayar, Bölüm C, kural 5):</b> her öğe tam alanlarıyla ve
/// BİRİM damgalarıyla gider (yerelde unix ms; sunucu birim başına son-yazan-kazanır
/// uygular). Satırlar <see cref="CustomerSyncRepository.GetForPush"/>'tan okunur. Ad ve takma
/// ad ayrı birimlerdir: R3-02'nin "FullName boşsa DisplayName'e düş" geri düşüşü yalnız eski
/// (biçim 1) sözleşmeydi — biçim 2'de takma ad gerçek ad diye gitmez.</para>
///
/// <para><b>İmleç:</b> SyncCursor(<see cref="CursorName"/> = "customer-projection-out-v2",
/// LicenseKey).Seq — Customer.SyncSeq, tablo geneli kesin artan ama ARDIŞIK OLMAYAN sayaç
/// (N03-g; göç 036/045 tetikleyicileri ve silinmeye dayanıklı sayaç). Önceki sürümün imleci
/// ("customer-projection-out") ayrı kalır (U15). R6-04: imleç veriyle aynı SQLite dosyasında,
/// lisans anahtarına bağlı. R9-D01: settings.json'daki eski alan tohum olarak da okunmuyor —
/// tek kalıcı kaynak SyncCursor satırı, satır yoksa tam tarama. Parti 500; tur, satırlar
/// tükenene kadar parti parti sürer.</para>
///
/// <para><b>Elenen satırlar</b> gönderilmez ama imleç üstlerinden geçer: yerelde silinmiş
/// (<c>PurgedAt</c>), GUID olmayan Id, sunucunun reddedeceği Platform/Username, öğesi
/// kurulamayan bozuk satır (ör. aralık dışı damga).</para>
///
/// <para><b>Yönlendirmeler:</b> sunucu gönderilen bir Id'yi bir asıl kaydın kopyası olarak
/// bağladıysa yanıt bunu söyler; yerel satır asıl kayda taşınır
/// (<see cref="CustomerSyncRepository.RekeyToLocal"/>) — ödeme akışındaki müşteri hariç (U13).</para>
///
/// <para><b>Tek tur kilidi:</b> zamanlayıcı, akış servisinin durma sonrası çağrısı (C7),
/// "gönder ve kapat" (D5) ve imleç geri sarma (C7) aynı imleci yazar.</para>
///
/// <para><b>İş parçacığı:</b> bütün <c>await</c>'ler <c>ConfigureAwait(false)</c>. Taşıma
/// <c>CustomerBusySet</c> kilidini EŞZAMANLI bekler ve o kilit bir senkron öğesi SQLite yazma
/// kilidini beklerken tutulur (yazma kilidi bütçesi kadar sürebilir); arayüz iş parçacığından
/// başlatılan bir tur (D5'in kapanış gönderimi) devamlarını orada koşsaydı pencere donardı.</para>
///
/// LicenseId resolution: GetMyLicensesAsync ile key → Guid (cached).
/// </summary>
public sealed class WpfCustomerProjectionSyncService
{
    private const int BatchSize = 500;

    /// <summary>Biçim-2 gönderim imleci (U15). Önceki sürümün imleci "customer-projection-out"
    /// ayrı kalır: geri dönüşte o sürüm kendi imleciyle sürer; yeniden yükseltmede bu imleç, eski
    /// sürümün aradaki (tetikleyicinin damgaladığı) düzenlemelerini biçim 2 ile yeniden gönderir.
    /// D1'in sayacı da bu sabiti okur.</summary>
    public const string CursorName = "customer-projection-out-v2";

    /// <summary>Durum satırındaki gönderim ilerlemesinin adı (D2 incelemesi I-3).</summary>
    public const string PushStatusName = "musteri";

    private readonly LicenseApiClient _api;
    private readonly CustomerSyncRepository _sync;
    private readonly SyncCursorRepository _cursors;
    private readonly ICurrentLicenseProvider _licenseProvider;
    private readonly IClock _clock;
    private readonly ILogger<WpfCustomerProjectionSyncService> _log;
    private readonly SyncStatusTracker? _tracker;

    /// <summary>Tek tur kuralı: zamanlayıcı, akış servisinin durma sonrası çağrısı (C7),
    /// "gönder ve kapat" (D5) ve imleç geri sarma (C7) aynı imleci yazıyor; üst üste
    /// binselerdi aynı parti iki kez gider ya da geri sarmayı ileri yazım ezerdi.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Guid? _cachedLicenseId;
    private string? _cachedLicenseKey;

    public WpfCustomerProjectionSyncService(
        LicenseApiClient api,
        CustomerSyncRepository sync,
        SyncCursorRepository cursors,
        ICurrentLicenseProvider licenseProvider,
        IClock clock,
        ILogger<WpfCustomerProjectionSyncService> log,
        SyncStatusTracker? statusTracker = null)
    {
        _api             = api;
        _sync            = sync;
        _cursors         = cursors;
        _licenseProvider = licenseProvider;
        _clock           = clock;
        _log             = log;
        _tracker         = statusTracker;
        _tracker?.RegisterPush(PushStatusName);
    }

    /// <summary>
    /// Tek gönderim turu: depo BatchSize'dan az satır döndürene kadar parti parti gönderir;
    /// gönderilen toplam müşteri sayısını döner. İmleç her başarılı partiden sonra SyncCursor
    /// tablosunda ilerler; bir parti başarısız olursa tur, imleci o partinin ötesine taşımadan
    /// biter. Aynı anda tek tur koşar (<see cref="_gate"/>).
    /// </summary>
    /// <param name="countsAsCatchUpProgress">Son inceleme M-1: bu çağrı akış turunun İÇİNDE, akışın
    /// ilk sayfasından ÖNCE koşuyorsa (<see cref="OrderDeck.App.Services.Sync.CustomerChangesPullService"/>)
    /// true. Gerçek bir parti giden her başarılı gönderim o zaman izleyiciye yetişme ilerlemesi de
    /// yazar (<see cref="SyncStatusTracker.MarkCatchUpProgress"/>) — ilk kurulumun uzun biçim-2 resend'i
    /// akışın ilk sayfasına varmadan üç dakikayı geçerse durum satırı yine de "Çevrimdışı" demesin
    /// (sunucuya gerçekten ulaşılıyor). Varsayılan false: bağımsız zamanlayıcı turu ve "gönder ve
    /// kapat" (D5) akıştan bağımsızdır — tam yetişmenin HEMEN ardından gelen yankı gönderimi
    /// (<see cref="CustomerChangesPullService"/>'in kendi çağrısı) de bunu bilerek vermez, yoksa
    /// <see cref="SyncStatusTracker.MarkPullSucceeded"/>'in sıfırladığı ilerleme hemen geri gelirdi.</param>
    public async Task<int> SyncOnceAsync(CancellationToken ct, bool countsAsCatchUpProgress = false)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await SyncCoreAsync(ct, countsAsCatchUpProgress).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>Gönderim imlecini sıfırlar: sonraki tur bütün müşterileri yeniden
    /// gönderir. Akış servisi sunucudan CursorReset alınca çağırır (sunucu yedekten
    /// dönmüş, son gönderilenleri kaybetmiş olabilir — kural 8).</summary>
    public async Task RewindAsync(string licenseKey, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { _cursors.Upsert(CursorName, licenseKey, seq: 0); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Şu anki gönderim imleci. Akış servisi "bu yerel satır sunucuya gitti mi" sorusunu
    /// bununla cevaplar (U3, U5). Satır yoksa 0 = hiçbir şey gitmedi → tam tarama.
    /// R9-D01: eski settings alanı tohum OLMUYOR — settings dosyası yedeğin dışında yaşadığı
    /// için hangi veri nesline ve hangi lisansa ait olduğu kanıtlanamıyor (037 yedeği ilk 038
    /// çalışmasından önce geri yüklenince ileri kalmış değer satırları sonsuza dek atlatıyordu).
    /// Tam tarama güvenli (sunucu gönderimi idempotent, PurgedAt kapılı): bedeli bir tur fazla
    /// trafik.
    /// </summary>
    public long Watermark(string licenseKey) => _cursors.Get(CursorName, licenseKey)?.Seq ?? 0L;

    private async Task<int> SyncCoreAsync(CancellationToken ct, bool countsAsCatchUpProgress = false)
    {
        var licenseKey = _licenseProvider.CurrentLicenseKey;
        var licenseId  = await ResolveLicenseIdAsync(ct).ConfigureAwait(false);
        if (licenseId is null || string.IsNullOrWhiteSpace(licenseKey))
        {
            _log.LogDebug("Customer projection sync skipped — no active license resolved");
            return 0;
        }

        var watermark = Watermark(licenseKey);
        int totalSynced = 0, totalMatches = 0, rekeyed = 0, waiting = 0;
        var drained = false;

        while (!ct.IsCancellationRequested)
        {
            var batch = _sync.GetForPush(watermark, BatchSize);
            if (batch.Count == 0) { drained = true; break; }

            var items = new List<WpfCustomerSyncItem>(batch.Count);
            foreach (var c in batch)
            {
                // Yerelde silinmiş satır gönderilmez (C4 kalite incelemesi): akıştan inen KVKK
                // silmesi, silinmiş kimliğe sohbetten açılan satır ya da önceki sürümlerden kalma
                // bayat mezar taşı. Sohbet eklemesindeki mezar taşı boşaltması "[Silindi]"yi şimdi
                // damgasıyla yazar — gitseydi sunucudaki asıl kayıt silinmemişse gerçek takma adı
                // her bilgisayarda ezerdi; dönüştürülen silinmiş miras satırı da sunucuda
                // "[Silindi]" adlı asıl kayıt açardı. Atlama BURADA, GUID olmayan satırlar gibi:
                // imleç üstünden geçer (yoksa silinmiş bir kimlik sahibi akışı U5'te sonsuza dek
                // durdururdu). Kabul edilen sonuç: hiç gönderilmemiş silinmiş satır sunucu Id'sini
                // görmeden yeniden anahtarlanabilir; o Id'yle senkronlanmış sipariş/etiket sunucuda
                // asıl kayda çözülmez — KVKK ile silinmiş kişi için kabul edilebilir.
                if (c.Fields.PurgedAt is not null)
                {
                    _log.LogDebug("Skipping purged customer Id={Id} (yerelde silinmiş — gönderilmez)", c.Id);
                    continue;
                }
                if (!Guid.TryParseExact(c.Id, "N", out var customerGuid))
                {
                    _log.LogWarning("Skipping customer with non-GUID Id={Id}", c.Id);
                    continue;
                }
                // Sunucu boş/aşırı uzun Platform veya Username taşıyan satırı
                // yazmaz: bugün yazılmadan sayılır (LicensesWpfCustomersSyncController,
                // 'invalid' kolu). Eski sunucu PARTİNİN TAMAMINI 400'le reddederdi;
                // watermark hatada ilerlemediği için tek bir bozuk satır boru hattını
                // KALICI kilitlerdi: aynı parti her turda yeniden gönderilir, arkasındaki
                // herkes rehin kalırdı. 2026-08-14'te sahada tam olarak bu yaşandı
                // — Facebook App Review onayından önce açılmış, Username'i boş
                // TEK kayıt 565 müşteriyi 12 gün boyunca sunucuya ulaştırmadı.
                //
                // Bu yüzden bozuk satır burada da elenir. Sunucudaki doğrulama
                // aynen kalmalı: sınır orada, bu yalnız istemcinin kendi
                // kuyruğunu zehirlememesi. Elenen kayıt zaten eşleşemezdi —
                // sunucu tarafı match'i (LicenseId, Platform, Username) üçlüsüne
                // dayanıyor, bu alanlar boşken eşleşecek bir şey yok. Tanım Core'da tek
                // (ServerCustomerRule): ödeme sahibi kuralı da gönderilemeyen satırı aynı
                // tanımla eler (ortak bakiye §6.1-a).
                if (!ServerCustomerRule.IsServerAcceptable(c.Platform, c.Username))
                {
                    _log.LogWarning(
                        "Skipping customer Id={Id}: sunucunun reddedeceği Platform/Username " +
                        "(platform uzunluk {PlatformLength}, username uzunluk {UsernameLength})",
                        c.Id, c.Platform?.Length ?? 0, c.Username?.Length ?? 0);
                    continue;
                }
                // Bozuk satır (ör. aralık dışı damga — DateTimeOffset dönüşümü fırlatır) yalnız
                // kendisi elenir. Yoksa aynı istisna her turda bütün turu düşürür, imleç hiç
                // ilerlemez ve arkasındaki herkes rehin kalırdı (yukarıdaki 2026-08-14 olayıyla
                // aynı sınıf). Günlüğe yalnız Id.
                WpfCustomerSyncItem item;
                try
                {
                    item = ToItem(customerGuid, c);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "Skipping customer Id={Id}: gönderim öğesi kurulamadı (bozuk değer)", c.Id);
                    continue;
                }
                items.Add(item);
            }

            // If all items in the batch were skipped (purged / invalid rows), advance
            // watermark to prevent an infinite loop, then continue.
            if (items.Count == 0)
            {
                AdvanceWatermark(licenseKey, batch, ref watermark);
                if (batch.Count < BatchSize) { drained = true; break; }
                continue;
            }

            WpfCustomerSyncResponse resp;
            try
            {
                resp = await _api.SyncWpfCustomersAsync(licenseId.Value, items, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Customer projection sync batch failed; abandoning this tick");
                return totalSynced; // don't advance watermark on failure
            }
            totalSynced  += resp.Synced;
            totalMatches += resp.RetroactiveMatches;

            // İmleçten ÖNCE: taşıma asıl kaydın SyncSeq'ini ilerletir (U2) → aynı turun
            // sonraki partisinde ya da sonraki turda asıl kaydın Id'siyle gider. Eşik,
            // gönderilen partinin en büyük SyncSeq'i (C4 incelemesi M-7) — imleç değil.
            var (r, w, lockContention) = ApplyRedirects(resp.Redirects, pushedThroughSeq: batch[^1].SyncSeq);
            rekeyed += r;
            waiting += w;
            // Kilit çekişmesi geçicidir: tur biter, imleç İLERLEMEZ — parti sonraki turda yeniden
            // gider (sunucuda idempotent), sunucu yönlendirmeleri yeniden söyler (S7).
            if (lockContention) return totalSynced;

            AdvanceWatermark(licenseKey, batch, ref watermark);
            // N-2: gönderilip imleci ilerleten her parti ilerlemedir — büyük ilk gönderim (biçim 2)
            // 429'lar altında birkaç tura yayılırken durum satırı "Gönderilemiyor" göstermesin.
            _tracker?.MarkPushOk(PushStatusName, DateTimeOffset.UtcNow);
            // Son inceleme M-1: akıştan ÖNCE koşan bu çağrının gerçek bir partisi gitti — bağlantı
            // var. Parti parti yazılır ki uzun bir resend sürerken (binlerce yerel müşteri) durum
            // satırı akışın ilk sayfasını beklemeden "Güncelleniyor…" görünsün.
            if (countsAsCatchUpProgress) _tracker?.MarkCatchUpProgress(DateTimeOffset.UtcNow);
            if (batch.Count < BatchSize) { drained = true; break; } // last page — no more rows
        }

        // I-3: kuyruk bu turda boşaldı (gönderecek bir şey yoksa da) — durum satırı gönderimi sağlıklı
        // sayar. Parti hatası ve kilit çekişmesi yukarıda erken döner, yazılmaz.
        if (drained) _tracker?.MarkPushOk(PushStatusName, DateTimeOffset.UtcNow);

        if (totalSynced > 0 || rekeyed + waiting > 0)
        {
            _log.LogInformation(
                "Customer projection sync: pushed {Synced} (retro matches {Matches}), redirects rekeyed {Rekeyed}, waiting {Waiting}, watermark→{Watermark}",
                totalSynced, totalMatches, rekeyed, waiting, watermark);
        }

        return totalSynced;
    }

    /// <summary>
    /// Biçim-2 öğesi: tam alanlar + birim damgaları, sunucunun <c>SyncItem</c> adlarıyla.
    /// <see cref="WpfCustomerSyncItem"/>'in sondaki parametreleri isteğe bağlı: buradan unutulan
    /// bir argüman DERLENİR ve sessiz hata olur — değeri olmadan giden damga sunucuda değeri
    /// siler, damgası olmadan giden değer yayılmaz (C5 incelemesi). Testi 42 özelliğin hepsini
    /// (fatura bloğunun dokuzu dahil) doğrular.
    /// </summary>
    private static WpfCustomerSyncItem ToItem(Guid id, CustomerSyncRow c)
    {
        var f = c.Fields;
        return new WpfCustomerSyncItem(
            Id: id,
            Platform: c.Platform,
            Username: c.Username,
            // Biçim 2'de ad ve takma ad ayrı birimler. R3-02'nin "FullName boşsa
            // DisplayName" geri düşüşü eski sözleşmeydi; takma ad gerçek ad diye gitmez.
            FullName: f.FullName,
            Phone: f.Phone,
            Address: f.Address,
            // Eski `since` okuyucuları (henüz güncellenmemiş bilgisayarlar) için iş zamanı —
            // biçim 1'deki anlamı korunur; birim kuralları damgalara bakar.
            UpdatedAt: DateTimeOffset.FromUnixTimeSeconds(c.LastSeenAt),
            Format: 2,
            FullNameChangedAt: Ms(f.FullNameChangedAt),
            DisplayName: f.DisplayName,
            DisplayNameChangedAt: Ms(f.DisplayNameChangedAt),
            GroupId: f.GroupId,
            GroupIdChangedAt: Ms(f.GroupIdChangedAt),
            City: f.City,
            District: f.District,
            AddressChangedAt: Ms(f.AddressChangedAt),
            RecipientPaysActive: f.RecipientPaysActive,
            RecipientPaysChangedAt: Ms(f.RecipientPaysChangedAt),
            PhoneChangedAt: Ms(f.PhoneChangedAt),
            Email: f.Email,
            EmailChangedAt: Ms(f.EmailChangedAt),
            Tckn: f.Tckn,                                   // DÜZ — sunucu şifreler
            TcknChangedAt: Ms(f.TcknChangedAt),
            WhatsAppConsent: f.WhatsAppConsent,
            WhatsAppConsentChangedAt: Ms(f.WhatsAppConsentChangedAt),
            SmsConsent: f.SmsConsent,
            SmsConsentChangedAt: Ms(f.SmsConsentChangedAt),
            IsBlacklisted: f.IsBlacklisted,
            BlacklistReason: f.BlacklistReason,
            // Yerelde unix SANİYE (Customer tablosuyla aynı) — damgalar gibi ms değil.
            BlacklistedAt: f.BlacklistedAt is long s ? DateTimeOffset.FromUnixTimeSeconds(s) : null,
            BlacklistChangedAt: Ms(f.BlacklistChangedAt),
            Notes: f.Notes,
            NotesChangedAt: Ms(f.NotesChangedAt),
            // Fatura bloğu (göç 056): sekiz parça tek damgayla; vergi no DÜZ — sunucu şifreler.
            InvoiceTitle: f.InvoiceTitle,
            InvoiceTaxNumber: f.InvoiceTaxNumber,
            InvoiceTaxOffice: f.InvoiceTaxOffice,
            InvoiceEInvoiceDeclared: f.InvoiceEInvoiceDeclared,
            InvoiceAddressSameAsShipping: f.InvoiceAddressSameAsShipping,
            InvoiceCity: f.InvoiceCity,
            InvoiceDistrict: f.InvoiceDistrict,
            InvoiceAddress: f.InvoiceAddress,
            InvoiceChangedAt: Ms(f.InvoiceChangedAt));
    }

    private static DateTimeOffset? Ms(long? unixMs)
        => unixMs is long v ? DateTimeOffset.FromUnixTimeMilliseconds(v) : null;

    /// <summary>
    /// Sunucu bu Id'yi bir asıl kaydın KOPYASI olarak bağladı (S6/S7). Asıl kayıt yerelde
    /// varsa yerel satır ona taşınır; yoksa (TargetMissing; kopya partiden sonra değiştiyse
    /// Deferred) depo yönlendirmeyi aynı işlemde bekletir ve kopyanın yerel kimliğini emekliye
    /// ayırır (göç 055, bütün dal düzeltmesi madde 73, W7I inceleme S1,
    /// <see cref="CustomerSyncRepository.RekeyToLocal(string, string, long, long)"/>): akış
    /// asıl kaydı indirdiğinde kopya, anahtarı aynı da olsa farklı da, bekleyen satırıyla taşınır;
    /// asıl kayıttan önce aynı yazımla inen başka bir asıl kayda taşınmaz. Ödeme akışındaki
    /// müşteri taşınmaz (U13): depo kaynağı kararla aynı işlemde yeniden gönderime koyar ve
    /// yönlendirmeyi bekletir, sonraki turun yanıtı yönlendirmeyi yeniden getirir.
    /// <para><b>Kabul edilen pencere (madde 73; W7I inceleme K1, K2 — karar yöneticide).</b> Asıl
    /// kayıt yerelde değilken istemci kopyanın anahtarının asılınkiyle aynı olup olmadığını bilemez:
    /// aynı anahtarlı olağan kopya da emekliye ayrılır. Asıl kayıt yerelde açılana kadar aynı kişinin
    /// sohbet ya da form girişi emekli satırla eşleşmez, yeni bir yerel satır açar (o da gönderilip
    /// aynı asıl kayda katlanır). Bu tur müşteri akışının turundan çağrıldıysa pencere o turun akış
    /// sayfasına kadar sürer; satış turunun ya da ödeme kirasının ön gönderiminden, zamanlayıcıdan ya
    /// da kapanış gönderiminden çağrıldıysa müşteri akışının bir sonraki turuna (≤30 sn) kadar. Lisansa
    /// katılan ya da lisansı değişen bilgisayarda ilk tam gönderim akışın ilk sayfasından önce koşar:
    /// öbür bilgisayarda da olan bütün müşteriler pencereye girer, pencere yetişme boyunca açık kalır.</para>
    /// <para><b>Geç bağlanan kopyanın KVKK boşaltması</b> (madde 31, 72): yanıt kopyayı silme kararı
    /// daha önce inmiş (yerelde açılmamış) bir asıl kayda bağlarsa depo kopyayı aynı işlemde silme
    /// kuralıyla boşaltır; yerelde VAR OLAN silinmiş asıl kayda taşırsa kopyanın kişisel verisi düşer ve
    /// etiket metni boşalır, ikisi de sayılır (W7I inceleme S2, K4; W8D madde 34); oraya taşıma ertelenirse
    /// (kopya partiden sonra değişti ya da ödeme akışında) kopya aynı işlemde boşalır (W8D madde 32).
    /// Boşaltma görünür kalır: partinin yönlendirmeleri bitince (kilit çekişmesiyle erken bitse de) parti
    /// başına bir Information satırı, yalnız sayılar.</para>
    /// <para><b>Taşıma fırlatırsa</b> iki ayrı yol: kilit çekişmesi (SQLITE_BUSY/LOCKED — başka bir
    /// yazım yazma kilidini bütçeden uzun tuttu) geçicidir: kalan yönlendirmeler denenmez,
    /// <c>LockContention</c> döner ve çağıran turu imleci İLERLETMEDEN bitirir — parti sonraki
    /// turda yeniden gider (sunucuda idempotent), sunucu yönlendirmeleri yeniden söyler (S7).
    /// Başka her hata kalıcı olabilir (zehirli yönlendirme) ve kuyruğu kilitlememeli: günlüğe
    /// yazılır, sıradaki yönlendirmeye geçilir, imleç ilerler. O taşımayı akıştaki kopya satırı
    /// (C7) ya da satırın sonraki bir değişiklikle giden gönderimi yeniden dener. Günlüğe yalnız
    /// Id'ler.</para>
    /// </summary>
    /// <param name="pushedThroughSeq">Gönderilen partinin en büyük SyncSeq'i (C4 incelemesi M-7): kopya
    /// partiden sonra değiştiyse depo yeniden anahtarlamaz (Deferred) — sonraki gönderim onu götürür.</param>
    private (int Rekeyed, int Waiting, bool LockContention) ApplyRedirects(
        IReadOnlyList<WpfCustomerRedirect>? redirects, long pushedThroughSeq)
    {
        if (redirects is null || redirects.Count == 0) return (0, 0, false);
        var now = _clock.UnixNow();
        int rekeyed = 0, waiting = 0, copiesScrubbed = 0, labelTextsScrubbed = 0;
        foreach (var r in redirects)
        {
            try
            {
                var result = _sync.RekeyToLocal(r.Id.ToString("N"), r.CanonicalId.ToString("N"), pushedThroughSeq, now,
                    out var copies, out var labelTexts);
                copiesScrubbed += copies;
                labelTextsScrubbed += labelTexts;
                switch (result)
                {
                    case RekeyResult.Rekeyed: rekeyed++; break;
                    // Hedef yoksa bekleyen satır yazıldı (madde 73), asıl kayıt akışla gelince taşınır; hedef kopyanın kendisine
                    // çözülüyorsa yazım yok.
                    case RekeyResult.TargetMissing: waiting++; break;
                    case RekeyResult.Busy: waiting++; break;           // U13: ödeme akışı sürüyor; depo aynı işlemde yeniden kuyruğa koydu
                    case RekeyResult.Deferred: waiting++; break;       // kopya partiden sonra değişti (yönlendirme bekletildi); sonraki gönderim götürür
                    case RekeyResult.SourceMissing: break;             // yerelde yok (zaten taşınmış) — yapılacak şey yok
                }
            }
            catch (Exception ex) when (IsLockContention(ex))
            {
                _log.LogWarning(ex,
                    "Müşteri {From} → {To} yerel taşıma kilit çekişmesine takıldı; tur bitti, parti sonraki turda yeniden gönderilecek",
                    r.Id, r.CanonicalId);
                LogLateCopyScrubs(copiesScrubbed, labelTextsScrubbed);
                return (rekeyed, waiting, true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Müşteri {From} → {To} yerel taşıma başarısız; atlandı, akış ya da sonraki gönderim yeniden dener",
                    r.Id, r.CanonicalId);
            }
        }
        LogLateCopyScrubs(copiesScrubbed, labelTextsScrubbed);
        return (rekeyed, waiting, false);
    }

    /// <summary>Madde 72: yanıtın silinmiş asıl kayda bağladığı kopyaların commit edilmiş boşaltması görünür kalır — parti başına
    /// tek Information satırı, yalnız sayılar (Id yok).</summary>
    private void LogLateCopyScrubs(int copies, int labelTexts)
    {
        if (copies + labelTexts > 0)
            _log.LogInformation(
                "KVKK silme: gönderim yanıtının silinmiş asıl kayda bağladığı {Copies} kopya silme kuralıyla boşaltıldı, {LabelTexts} etiketin metni boşaltıldı",
                copies, labelTexts);
    }

    /// <summary>Kilit çekişmesi (başka bir yazım yazma kilidini bütçeden uzun tuttu) geçicidir —
    /// akış servisinin (C7) sınıflandırmasıyla aynı: SQLITE_BUSY (5), SQLITE_LOCKED (6).</summary>
    private static bool IsLockContention(Exception ex)
        => ex is SqliteException { SqliteErrorCode: 5 or 6 };

    /// <summary>İmleci partinin SON satırına taşır ve kalıcılaştırır. Depo
    /// SyncSeq ASC sıralı döndürdüğü için son satır = partinin en büyük imleci.
    /// R6-04: kalıcılaştırma SyncCursor tablosuna — imleç, tarif ettiği
    /// SyncSeq değerleriyle aynı dosyada yaşamalı ki yedek/geri yükleme
    /// ikisini birlikte taşısın.</summary>
    private void AdvanceWatermark(
        string licenseKey,
        IReadOnlyList<CustomerSyncRow> batch,
        ref long watermark)
    {
        var w = batch[^1].SyncSeq;
        watermark = w;
        _cursors.Upsert(CursorName, licenseKey, seq: w);
    }

    // ─── LicenseId resolution (same caching pattern as other sync services) ──

    private async Task<Guid?> ResolveLicenseIdAsync(CancellationToken ct)
    {
        var key = _licenseProvider.CurrentLicenseKey;
        if (string.IsNullOrWhiteSpace(key)) return null;

        if (_cachedLicenseId is not null && _cachedLicenseKey == key)
            return _cachedLicenseId;

        try
        {
            var licenses = await _api.GetMyLicensesAsync(ct).ConfigureAwait(false);
            var match    = licenses.FirstOrDefault(l => l.LicenseKey == key);
            if (match?.Id is null) return null;

            _cachedLicenseId  = match.Id;
            _cachedLicenseKey = key;
            return _cachedLicenseId;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "License resolve failed for customer projection sync");
            return null;
        }
    }
}
