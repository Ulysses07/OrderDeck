using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.ShopperLinking;
using OrderDeck.LicenseServer.Services.Sync.Commands;

namespace OrderDeck.LicenseServer.Controllers.Licenses;

/// <summary>
/// WPF App'in lokal Customer kayıtlarını LicenseServer'a periyodik bulk sync.
/// Server-side WpfCustomerProjection tablosuna upsert. Sipariş eşleşmesi:
/// shopper-app kullanıcısı bir yayıncıya bağlanırken (LicenseId, Platform,
/// Username) ile match yapılır; match retroactive olarak burada da çalıştırılır
/// (sync sırasında yeni eşleşen link.WpfCustomerId güncellenir).
///
/// <para>Çok bilgisayarlı senkron: alanlar birim damgalarıyla
/// <see cref="CustomerFieldMerge"/> kurallarına göre yazılır. Bu partide yeni
/// olan bir Id'nin kimliği (platform + <see cref="WpfCustomerProjection.IdentityKey"/>)
/// başka bir asıl kayıtta zaten varsa Id KOPYA olarak bağlanır, verisi asıl
/// kayda yazılır ve yanıtta yönlendirme döner; istemci yerel satırını asıl
/// kaydın Id'sine taşır. Kopya yolundan (ve devralmada taşınan kararla) gelen
/// yazım asıl kaydın UpdatedAt'ini ilerletmez — eski istemcilerin <c>since</c>
/// ingest'i kullanıcı adını harf duyarlı eşler (bkz. yeni kopya yolu).</para>
///
/// <para>Shopper'ın açtığı GEÇİCİ kayıt
/// (<see cref="WpfCustomerProjection.CreatedByShopper"/>, A5c): birleştirme
/// telefon kanıtını delemez. Yayıncı kişiyi kendi Id'siyle gönderince
/// (devralma) yayıncının satırı asıl kayıt olur, geçici satır kopyaya döner ve
/// taşınan bağlantılar yayıncının telefonuna karşı kanıtı yeniden ister;
/// geçici kökenli kopyanın gönderimi asıl kayda yazılmaz; hâlâ asıl kayıt olan
/// geçici satıra gelen her yazımda da bağlantılar kanıtı yeniden ister.</para>
///
/// <para>Takma ad yedeği (yazım düzeltmesi, spec 2026-12-22 §9 #1–#2, §11): yeni
/// bir Id'nin kimliğinin asıl kaydı yoksa ve anahtarı etkin bir takma adsa satır
/// yalnız telefonu takma adın güncel hedefinin (R) telefonuna eşitse R'nin
/// kopyası olur. Bekleyen Shopper bağı ise anahtarında asıl kayıt olsa da R'ye
/// yedek olarak bağlanabilir: o kaydın canlı hâli bağı kanıtlamıyorsa, yalnız R'ye
/// karşı telefon kanıtıyla. Takma adla ya da takma adın kopyası üzerinden gelen
/// gönderimin GroupId birimi yok sayılır.</para>
/// </summary>
[ApiController]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
[Route("api/v1/licenses/{licenseId:guid}/wpf-customers")]
public sealed class LicensesWpfCustomersSyncController : ControllerBase
{
    /// <summary>Eşzamanlılık çakışmasında partinin en çok kaç kez
    /// uygulanacağı: ilk deneme + BİR yeniden deneme (bkz. <see cref="Sync"/>).</summary>
    private const int MaxAttempts = 2;

    private readonly LicenseDbContext _db;
    private readonly CustomerIdentityMerger _merger;
    private readonly CustomerIdResolver _customerIds;
    private readonly TcknProtector _tckn;
    private readonly CustomerSyncLockPolicy _lockPolicy;
    // Bu denetleyicide "alias" iki kavramdır: projeksiyon kopyası (knownAliasIds, canonicalOfAlias, newAliases, …) ve
    // kullanıcı adı takma adı (yazım düzeltmesi). İkincisinin adları "usernameAlias" önekini taşır.
    private readonly UsernameAliasReader _usernameAliases;
    private readonly ILogger<LicensesWpfCustomersSyncController> _logger;

    public LicensesWpfCustomersSyncController(
        LicenseDbContext db, CustomerIdentityMerger merger, CustomerIdResolver customerIds, TcknProtector tckn,
        CustomerSyncLockPolicy lockPolicy, UsernameAliasReader usernameAliases,
        ILogger<LicensesWpfCustomersSyncController> logger)
    {
        _db = db;
        _merger = merger;
        _customerIds = customerIds;
        _tckn = tckn;
        _lockPolicy = lockPolicy;
        _usernameAliases = usernameAliases;
        _logger = logger;
    }

    /// <param name="Platform">Null olabilir (bkz. <see cref="IsAcceptable"/>):
    /// null olmayan referans tipi ASP.NET'te örtük ZORUNLU sayılır ve tek bir
    /// null alan model doğrulamasında TÜM partiyi 400'e düşürürdü. Kural tek
    /// yerde — kabul edilmeyen öğe yalnız kendini düşürür.</param>
    /// <param name="Username">Platform ile aynı gerekçe.</param>
    /// <param name="Format">1 = eski istemci (yalnız ilk yedi alan, damgasız).
    /// 2 = tam alan + BİRİM damgaları (bkz. CustomerSyncFields). Eski istemci
    /// alanı göndermez → 1.</param>
    /// <param name="InvoiceTaxNumber">Fatura bloğunun vergi nosu, DÜZ (TCKN
    /// gibi): sunucu şifreler. Fatura bloğunun dokuz alanı (şirket adına fatura,
    /// spec 2026-12-23 §9) sona eklendi, varsayılanlı: bu özellikten önceki
    /// istemci onları göndermez, blok hiç gelmemiş sayılır ve hiçbir şeyi ezmez.</param>
    public sealed record SyncItem(
        Guid Id,
        string? Platform,
        string? Username,
        string? FullName,
        string? Phone,
        string? Address,
        DateTimeOffset UpdatedAt,
        int Format = 1,
        DateTimeOffset? FullNameChangedAt = null,
        string? DisplayName = null,
        DateTimeOffset? DisplayNameChangedAt = null,
        string? GroupId = null,
        DateTimeOffset? GroupIdChangedAt = null,
        string? City = null,
        string? District = null,
        DateTimeOffset? AddressChangedAt = null,
        bool RecipientPaysActive = false,
        DateTimeOffset? RecipientPaysChangedAt = null,
        DateTimeOffset? PhoneChangedAt = null,
        string? Email = null,
        DateTimeOffset? EmailChangedAt = null,
        string? Tckn = null,
        DateTimeOffset? TcknChangedAt = null,
        bool WhatsAppConsent = false,
        DateTimeOffset? WhatsAppConsentChangedAt = null,
        bool SmsConsent = false,
        DateTimeOffset? SmsConsentChangedAt = null,
        bool IsBlacklisted = false,
        string? BlacklistReason = null,
        DateTimeOffset? BlacklistedAt = null,
        DateTimeOffset? BlacklistChangedAt = null,
        string? Notes = null,
        DateTimeOffset? NotesChangedAt = null,
        string? InvoiceTitle = null,
        string? InvoiceTaxNumber = null,
        string? InvoiceTaxOffice = null,
        bool? InvoiceEInvoiceDeclared = null,
        bool? InvoiceAddressSameAsShipping = null,
        string? InvoiceCity = null,
        string? InvoiceDistrict = null,
        string? InvoiceAddress = null,
        DateTimeOffset? InvoiceChangedAt = null)
    {
        /// <param name="tcknProtected">ŞİFRELİ TCKN — çağıran (<c>FieldsOf</c>)
        /// üretir. Düz <c>Tckn</c> alanlara asla girmez.</param>
        /// <param name="invoiceTaxNumberProtected">ŞİFRELİ fatura vergi nosu —
        /// çağıran üretir. Düz <c>InvoiceTaxNumber</c> alanlara asla girmez.</param>
        public CustomerSyncFields ToFields(string? tcknProtected, string? invoiceTaxNumberProtected) => new()
        {
            FullName = FullName, FullNameChangedAt = FullNameChangedAt,
            DisplayName = DisplayName, DisplayNameChangedAt = DisplayNameChangedAt,
            GroupId = GroupId, GroupIdChangedAt = GroupIdChangedAt,
            Address = Address, City = City, District = District, AddressChangedAt = AddressChangedAt,
            RecipientPaysActive = RecipientPaysActive, RecipientPaysChangedAt = RecipientPaysChangedAt,
            Phone = Phone, PhoneChangedAt = PhoneChangedAt,
            Email = Email, EmailChangedAt = EmailChangedAt,
            TcknProtected = tcknProtected, TcknChangedAt = TcknChangedAt,
            WhatsAppConsent = WhatsAppConsent, WhatsAppConsentChangedAt = WhatsAppConsentChangedAt,
            SmsConsent = SmsConsent, SmsConsentChangedAt = SmsConsentChangedAt,
            IsBlacklisted = IsBlacklisted, BlacklistReason = BlacklistReason,
            BlacklistedAt = BlacklistedAt, BlacklistChangedAt = BlacklistChangedAt,
            Notes = Notes, NotesChangedAt = NotesChangedAt,
            InvoiceTitle = InvoiceTitle, InvoiceTaxNumberProtected = invoiceTaxNumberProtected,
            InvoiceTaxOffice = InvoiceTaxOffice, InvoiceEInvoiceDeclared = InvoiceEInvoiceDeclared,
            InvoiceAddressSameAsShipping = InvoiceAddressSameAsShipping,
            InvoiceCity = InvoiceCity, InvoiceDistrict = InvoiceDistrict, InvoiceAddress = InvoiceAddress,
            InvoiceChangedAt = InvoiceChangedAt,
        };

        /// <summary>Birim damgaları — saat kayması denetimi için.</summary>
        public IEnumerable<DateTimeOffset?> Stamps() =>
        [
            FullNameChangedAt, DisplayNameChangedAt, GroupIdChangedAt, AddressChangedAt,
            RecipientPaysChangedAt, PhoneChangedAt, EmailChangedAt, TcknChangedAt,
            WhatsAppConsentChangedAt, SmsConsentChangedAt, BlacklistChangedAt, NotesChangedAt,
            InvoiceChangedAt,
        ];
    }

    public sealed record SyncRequest(List<SyncItem> Customers);

    /// <summary>Kopya olarak bağlanan her Id için asıl kayıt. İstemci yerel
    /// satırını bu Id'ye taşır. Eski istemciler alanı yok sayar.</summary>
    public sealed record SyncRedirect(Guid Id, Guid CanonicalId);

    public sealed record SyncResponse(int Synced, int RetroactiveMatches, List<SyncRedirect> Redirects);

    /// <summary>Bir partinin uygulanma sonucu (kayıt öncesi). Sayaçlar günlüğe
    /// kayıttan SONRA yazılır: yeniden denenen ilk denemenin sayısı
    /// kaydedilmemiş bir şeyi anlatırdı.</summary>
    /// <param name="LinksUnbound">Telefon kanıtını yeniden veremeyip beklemeye
    /// alınan Shopper bağlantısı sayısı (devralma ya da geçici satıra yazım).</param>
    /// <param name="TakenOver">Yayıncının satırına devredilen geçici kayıt sayısı.</param>
    /// <param name="UntrustedAliasPushes">Asıl kayda hiçbir şey yazılmayan
    /// geçici kökenli kopya gönderimi sayısı.</param>
    /// <param name="UnboundLinks">Kesilen bağların küme boşaltma anahtarları
    /// (<see cref="CustomerIdentityMerger.ClearUnboundPaymentsAsync"/>); boşsa
    /// partide kanıt kaybı yok, kayıt için işlemi yalnız güncelleyen partinin
    /// müşteri kilidi açar.</param>
    private sealed record BatchOutcome(
        int Synced, List<SyncRedirect> Redirects, int LinksUnbound, int TakenOver, int UntrustedAliasPushes,
        IReadOnlyList<UnboundLink> UnboundLinks);

    [HttpPost("sync")]
    public async Task<IActionResult> Sync(Guid licenseId, [FromBody] SyncRequest req, CancellationToken ct)
    {
        var customerId = User.GetTenantCustomerId();
        var ownsLicense = await _db.Licenses
            .AnyAsync(l => l.Id == licenseId && l.CustomerId == customerId, ct);
        if (!ownsLicense) return NotFound();

        if (req?.Customers is null || req.Customers.Count == 0)
            return Ok(new SyncResponse(0, 0, new List<SyncRedirect>()));

        // Parti boyutu istemci hatasıdır (veri değil): 400 kalır.
        if (req.Customers.Count > 500)
            return Problem(title: "batch-too-large", statusCode: 400, detail: "Max 500 customers per batch");

        // Aşağıdaki elemeler aynı kuraldan: TEK bir öğe partiyi ASLA düşürmez.
        // Düşürseydi aynı hata her denemede tekrarlanır, istemcinin imleci hiç
        // ilerlemez, aynı parti sonsuza kadar yeniden gönderilir ve arkasındaki
        // müşteriler rehin kalırdı (2026-08-14'te sahada 565 müşteri 12 gün
        // böyle bekledi). Elenen öğe yazılmadan SAYILIR; günlüğe yalnız Id'ler.

        // (0) Null öğe: tekilleştirme Id'ye erişirken NullReferenceException →
        // 500 olurdu. Id'si yok; günlüğe yalnız sayı.
        var nonNull = req.Customers.Where(c => c is not null).ToList();
        var nullItems = req.Customers.Count - nonNull.Count;
        if (nullItems > 0)
            _logger.LogWarning(
                "Müşteri senkronu: {Count} null öğe geldi, yazılmadan sayıldı (lisans {LicenseId})",
                nullItems, licenseId);

        // (1) Id'ye göre TEKİLLEŞTİR (orders/sync deseni): aynı Id iki kez
        // gelirse ikinci giriş aynı yeni satırı ikinci kez izlemeye ekler →
        // izleme istisnası → 500. Son giriş kazanır: payload sırası istemcinin
        // niyet sırasıdır.
        var deduped = nonNull.GroupBy(c => c.Id).Select(g => g.Last()).ToList();

        // (2) Bozuk (null, boş ya da kolon sınırını aşan) platform/kullanıcı
        // adı. İstemci bunları göndermeden önce kendisi de eliyor
        // (WpfCustomerProjectionSyncService); bu, başka bir istemcinin ya da
        // sürümün kuyruğunu kilitlemesin diye. Öğe zaten eşleşemezdi —
        // eşleşme platform + kullanıcı adına dayanıyor.
        var invalid = deduped.Where(c => !IsAcceptable(c)).Select(c => c.Id).ToList();
        if (invalid.Count > 0)
            _logger.LogWarning(
                "Müşteri senkronu: {Count} öğe geçersiz platform/kullanıcı adıyla geldi, yazılmadan sayıldı (lisans {LicenseId}): {Ids}",
                invalid.Count, licenseId, IdsForLog(invalid));
        var candidates = deduped.Where(IsAcceptable).ToList();

        // (3) Başka bir lisansta kayıtlı Id: lisansa göre aranan satırlar onu
        // bulamaz, öğe "yeni" sanılır ve INSERT birincil anahtara çarpar (ör.
        // yeniden verilen bir lisansın bilgisayarı aynı yerel Id'leri yeniden
        // gönderir). Başka yayıncının satırına ASLA yazılmaz. Kopyalar da
        // aranır (IgnoreQueryFilters): birincil anahtar onları da kapsar. Yalnız
        // Id seçilir — o satırın kişisel verisi bu isteğe hiç yüklenmez.
        var candidateIds = candidates.Select(c => c.Id).ToList();
        var foreign = await _db.WpfCustomerProjections.IgnoreQueryFilters()
            .Where(p => p.LicenseId != licenseId && candidateIds.Contains(p.Id))
            .Select(p => p.Id)
            .ToListAsync(ct);
        if (foreign.Count > 0)
            _logger.LogWarning(
                "Müşteri senkronu: {Count} öğenin Id'si başka bir lisansta kayıtlı, yazılmadan sayıldı (lisans {LicenseId}): {Ids}",
                foreign.Count, licenseId, IdsForLog(foreign));
        var foreignIds = foreign.ToHashSet();
        var items = candidates.Where(c => !foreignIds.Contains(c.Id)).ToList();
        var skipped = nullItems + invalid.Count + foreign.Count;

        var ids = items.Select(c => c.Id).ToList();
        var now = DateTimeOffset.UtcNow;

        // Saat kayması: damgalar bilgisayar saatidir; ileri saatli bilgisayar,
        // gerçek zaman yetişene kadar her çakışmayı kazanır. KIRPILMAZ (kırpılsa
        // sunucu ile istemci damgası farklı kalır, satır gidip gelirdi); yalnız
        // günlüğe yazılır ki yayıncıya "saatini düzelt" denebilsin.
        var futureLimit = now.AddMinutes(5);
        var futureStamps = items.Where(c => c.Format >= 2)
            .Sum(c => c.Stamps().Count(st => st > futureLimit));
        if (futureStamps > 0)
            _logger.LogWarning(
                "Müşteri senkronu: {Count} alan damgası sunucu saatinin 5 dakikadan fazla ilerisinde (lisans {LicenseId}) — bilgisayar saati ileri olabilir",
                futureStamps, licenseId);

        // Eşzamanlılık çakışması (DbUpdateConcurrencyException) partiyi hemen
        // 409'la reddetmez: değişiklik izleyicisi temizlenir ve parti TAZE
        // okumayla BAŞTAN bir kez daha uygulanır (ShopperPurgeService.SaveAsync
        // deseni); ikinci çakışma 409. Çakışmanın tipik kaynağı birleştiricinin
        // dokunduğu bir sipariş/bakiye satırıdır — 500 müşterilik partiyi bunun
        // için reddetmek canlı yayında gereksiz gürültü (A4 kalite incelemesi).
        // Projeksiyonun MergedIntoId'si de jetondur (yazım düzeltmesi spec
        // 2026-12-22 §10 adım 4): satırı asıl kayıt diye okumuş parti, arada
        // kopyaya dönen satıra 0 satır günceller; taze okuma kopya yoluna girer.
        //
        // Silmeyi geri ALMAZ: yeniden deneme bayat değerleri yeniden yükleyip
        // tekrar kaydetmiyor, kuralları taze satıra yeniden uyguluyor. Purge bu
        // isteğin okumasından sonra tombstone yazdıysa (PurgedAt jetonu
        // çakışmanın kaynağı), taze okuma PurgedAt'ı görür ve kişisel alanlara
        // hiçbir şey yazılmaz.
        //
        // Kimlik indeksi ihlali (B1) de aynı döngüde: bu partinin "asıl kaydı
        // yok" diye açtığı kimliği okuma ile kayıt arasında başka bir istek
        // (öbür bilgisayar, Shopper kaydı) açtı. Taze okumada kimlik araması o
        // asıl kaydı bulur: bu Id kopya + yönlendirme olur, ya da açılan satır
        // geçiciyse devralınır. Günlüğe yalnız sayı ve lisans Id'si — ihlalin
        // iletisi anahtarın değerini (kullanıcı adı) taşır.
        //
        // IBAN tekili ihlali de aynı kollarla (spec 2026-10-10 §9, banka
        // havalesi S3b planı Karar 21; CustomerIbanIndex): birleştirici kopyanın
        // bağını asıl kayda taşırken aynı özetli ikizi okumada arar; okumadan
        // sonra aynı özeti asıl kayda öğreten bir yazım (gölge öğrenme, "Evet")
        // kaydı geniş tekile çarptırır. Taze okumada birleştirici ikizi görür,
        // tek bağa indirir; ikinci çarpma 409. Bugünkü akışlarda bu hataya
        // yalnız birleştirme işi çarpar (orada grup geri alınır): burada
        // savunmadır. Yakalanmasa 500 olurdu, istemci aynı partiyi sonsuza dek
        // yeniden gönderirdi. Günlüğe yalnız sayı ve lisans Id'si — iletide
        // IBAN özeti ve müşteri Id'si var.
        //
        // Kanıt kaybı olan parti (banka havalesi S3b planı Karar 22) kendi
        // işleminde kaydeder: kayıt, kayıttan sonraki küme UPDATE'i
        // (CustomerIdentityMerger.ClearUnboundPaymentsAsync: okumadan sonra
        // commit olan dekontu yakalar) ve commit birlikte. İşlem deneme
        // başınadır ve await using ile kapanır: düşen deneme bütünüyle geri
        // alınır, izleyici temizlenir, yeniden deneme yeni işlem açar ve UPDATE'i
        // yalnız kendi kesmeleriyle koşar. Kesme olmayan parti kesme için işlem
        // açmaz: küme UPDATE'i ve ek sorgu yok (güncelleyen partinin müşteri kilidi
        // işlemi aşağıda; kesme olursa kayıt o işlemi kullanır).
        //
        // Müşteri kilidi (yazım düzeltmesi spec 2026-12-22 §10 "Senkron itişi"):
        // var olan asıl kayıtları GÜNCELLEYEN parti, güncellediği satırların
        // kilidini (SalesCommandLock.CustomerResource) PAYLAŞIMLI kipte, Id
        // sırasıyla alır; düzeltme aynı satırları ÖZEL kipte alır. Kilit, yazılacak
        // satırlar okunmadan ÖNCE tutulmalıdır: kilitsiz okuyup kayıttan hemen önce
        // kilitlenen parti, düzeltmenin arada yazdığı satırı bayat okumasına göre
        // ezerdi (ChangeSeq jeton değil: kayıp güncelleme). Biçim: ilk geçiş kilitsiz
        // koşar; partinin projeksiyon evresi (ApplyProjectionsAsync) izleyicide
        // güncellenen asıl kayıtları bulur (UpdatedCanonicalIds). Küme boşsa (yalnız
        // ekleyen parti) aynı geçiş referans evresiyle (ApplyReferencesAsync: taşıma,
        // yeniden kanıt) tamamlanır, bugünkü yol: kilit ve işlem yok. Küme projeksiyon
        // evresinden sonra doluysa işlem açılır, küme DefaultTimeout (5 sn) içinde
        // kilitlenir, izleyici temizlenir ve parti kilit altında taze okumayla
        // bütünüyle yeniden uygulanır; referans evresi kümeyi değiştirmediği için ilk
        // geçişte koşmaz, kopya ağırlıklı parti taşımaları iki kez ödemez. Savunma
        // (kural koda bağlı): küme referans evresinden sonra da bellekte yeniden
        // hesaplanır; dolduysa parti kilitsiz kaydedilmez, aynı kilitli yola geçer (bu
        // seyrek yolda taşımalar iki kez yapılır). İkinci geçiş kilitli kümede olmayan
        // bir satırı güncelliyorsa deneme geri alınır, küme genişler ve döngü bir kez
        // daha dener; bitince 409. Kilit süresinde alınamazsa (SalesCommandRejection)
        // bugünkü çakışma yanıtı, bilgisayar sonraki turda yeniden gönderir.
        // Paylaşımlı kipler birbirini beklemez: iki bilgisayarın itişi birbirine
        // takılmaz. Politika kapalıysa (yalnız yük ölçümünün tabanı) bugünkü yol.
        //
        // Kilitlenme kurbanı (1205) yalnız kesme olan partide yeniden denenir:
        // işlem bağlantının X kilidini tutarken dekontlarda U kilidi ister,
        // gönderimin denetimi ters sırayla kilitleyebilir (ClearUnboundPaymentsAsync
        // özeti). Varsayılan yürütme stratejisi 1205'i InvalidOperationException'a
        // sarar (PersonBalance.IsDeadlock iki biçimi de tanır). Taze okumayla bir
        // kez daha, ikincide 409. Kesme olmayan partinin bu yolla doğan bir
        // kilitlenmesi yok; orada hata bugünkü gibi yukarı çıkar.
        BatchOutcome outcome;
        // Müşteri kilidi kümesi: denemeler boyunca yalnız büyür (yukarıdaki "Müşteri kilidi").
        var locked = new HashSet<Guid>();
        for (var attempt = 1; ; attempt++)
        {
            var cutting = false;
            try
            {
                var pass = await ApplyProjectionsAsync(licenseId, items, ids, ct);
                if (_lockPolicy.Enabled) locked.UnionWith(UpdatedCanonicalIds());
                if (locked.Count == 0)
                {
                    outcome = await ApplyReferencesAsync(licenseId, pass, ct);
                    // Kilitsiz yolun dayanağı "referans evresi projeksiyona yazmaz" kuralıdır; kural koda bağlı: küme bu
                    // evreden sonra yeniden hesaplanır (bellek içi, sorgu yok). Dolduysa parti kilitsiz kaydedilmez, aşağıdaki
                    // kilitli yola geçer (izleyici orada temizlenir, parti taze okumayla yeniden uygulanır).
                    if (_lockPolicy.Enabled) locked.UnionWith(UpdatedCanonicalIds());
                    if (locked.Count == 0)
                    {
                        cutting = outcome.UnboundLinks.Count > 0;
                        await SaveBatchAsync(outcome, ct);
                        break;
                    }
                }

                // Kümeyi projeksiyon evresinde bulan geçişin referans evresi koşmaz (ApplyReferencesAsync: kümeyi değiştirmez,
                // izleyici aşağıda temizlenir); kilit altındaki geçiş partiyi bütünüyle uygular.
                await using var transaction = _db.Database.IsRelational()
                    ? await _db.Database.BeginTransactionAsync(ct)
                    : null;
                await SalesCommandLock.AcquireCustomersAsync(
                    _db, licenseId, locked, SalesCommandLock.DefaultTimeout, ct, SalesCommandLock.SharedMode);
                _db.ChangeTracker.Clear();
                outcome = await ApplyBatchAsync(licenseId, items, ids, ct);
                var unlocked = UpdatedCanonicalIds().Where(id => !locked.Contains(id)).ToList();
                if (unlocked.Count > 0)
                {
                    // Okumalar arasında küme değişti (ör. bu Id'ye yeni yönlenen asıl kayıt): kilitsiz satır yazılmaz.
                    // Deneme geri alınır (await using), izleyici boş bırakılır.
                    locked.UnionWith(unlocked);
                    _db.ChangeTracker.Clear();
                    if (attempt < MaxAttempts)
                    {
                        _logger.LogInformation(
                            "Müşteri senkronu kilit altında kilitlenmemiş {Count} asıl kaydı da güncelliyor (lisans {LicenseId}); parti genişlemiş kümeyle bir kez yeniden uygulanıyor",
                            unlocked.Count, licenseId);
                        continue;
                    }
                    _logger.LogWarning(
                        "Müşteri senkronu yeniden denemede de kilitlenmemiş {Count} asıl kaydı güncelliyor (lisans {LicenseId}); 409 dönülüyor",
                        unlocked.Count, licenseId);
                    return SyncConflict();
                }
                cutting = outcome.UnboundLinks.Count > 0;
                await SaveBatchAsync(outcome, ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
                break;
            }
            catch (SalesCommandRejection)
            {
                // Kilit süresinde alınamadı (düzeltme satırı tutuyor) ya da kilitlenme kurbanı: işlem geri alındı
                // (await using), hiçbir satır yazılmadı. İzleyici boş bırakılır (aşağıdaki gerekçe).
                _db.ChangeTracker.Clear();
                _logger.LogWarning(
                    "Müşteri senkronu {Count} asıl kaydın müşteri kilidini {Timeout} içinde alamadı (lisans {LicenseId}); 409 dönülüyor",
                    locked.Count, SalesCommandLock.DefaultTimeout, licenseId);
                return SyncConflict();
            }
            catch (DbUpdateConcurrencyException ex) when (attempt < MaxAttempts)
            {
                _logger.LogInformation(
                    "Müşteri senkronu eşzamanlı bir yazımla çakıştı (lisans {LicenseId}, varlık {Entities}); parti taze okumayla bir kez yeniden uygulanıyor",
                    licenseId, ConcurrencyConflicts.EntityNamesOf(ex));
                _db.ChangeTracker.Clear();
            }
            catch (DbUpdateConcurrencyException ex)
            {
                // İzleyici boş bırakılır: yarım uygulanmış parti bu istekteki
                // sonraki bir SaveChanges'le diske inmesin.
                _db.ChangeTracker.Clear();
                _logger.LogWarning(
                    "Müşteri senkronu yeniden denemede de çakıştı (lisans {LicenseId}, varlık {Entities}); 409 dönülüyor",
                    licenseId, ConcurrencyConflicts.EntityNamesOf(ex));
                return SyncConflict();
            }
            catch (DbUpdateException ex) when (attempt < MaxAttempts && CustomerIdentityIndex.IsViolation(ex))
            {
                _logger.LogInformation(
                    "Müşteri senkronu eşzamanlı açılan bir asıl kayda çarptı (lisans {LicenseId}, {Count} öğe); parti taze okumayla bir kez yeniden uygulanıyor",
                    licenseId, items.Count);
                _db.ChangeTracker.Clear();
            }
            catch (DbUpdateException ex) when (CustomerIdentityIndex.IsViolation(ex))
            {
                // İstemci partiyi yeniden gönderir; o zaman kimlik araması
                // aradaki asıl kayıtları bulur.
                _db.ChangeTracker.Clear();
                _logger.LogWarning(
                    "Müşteri senkronu yeniden denemede de eşzamanlı açılan bir asıl kayda çarptı (lisans {LicenseId}, {Count} öğe); 409 dönülüyor",
                    licenseId, items.Count);
                return SyncConflict();
            }
            catch (DbUpdateException ex) when (attempt < MaxAttempts && CustomerIbanIndex.IsViolation(ex))
            {
                _logger.LogInformation(
                    "Müşteri senkronu eşzamanlı öğretilen bir IBAN bağına çarptı (lisans {LicenseId}, {Count} öğe); parti taze okumayla bir kez yeniden uygulanıyor",
                    licenseId, items.Count);
                _db.ChangeTracker.Clear();
            }
            catch (DbUpdateException ex) when (CustomerIbanIndex.IsViolation(ex))
            {
                // İstemci partiyi yeniden gönderir; o zaman birleştirici
                // aradaki bağı ikiz olarak görür.
                _db.ChangeTracker.Clear();
                _logger.LogWarning(
                    "Müşteri senkronu yeniden denemede de eşzamanlı öğretilen bir IBAN bağına çarptı (lisans {LicenseId}, {Count} öğe); 409 dönülüyor",
                    licenseId, items.Count);
                return SyncConflict();
            }
            catch (Exception ex) when (cutting && attempt < MaxAttempts && PersonBalance.IsDeadlock(ex))
            {
                _logger.LogInformation(
                    "Müşteri senkronu kanıt kaybı olan partide kilitlenme kurbanı oldu (lisans {LicenseId}, {Count} öğe); parti taze okumayla bir kez yeniden uygulanıyor",
                    licenseId, items.Count);
                _db.ChangeTracker.Clear();
            }
            catch (Exception ex) when (cutting && PersonBalance.IsDeadlock(ex))
            {
                // İşlem geri alındı; izleyici boş bırakılır (yukarıdaki gerekçe).
                _db.ChangeTracker.Clear();
                _logger.LogWarning(
                    "Müşteri senkronu kanıt kaybı olan partide yeniden denemede de kilitlenme kurbanı oldu (lisans {LicenseId}, {Count} öğe); 409 dönülüyor",
                    licenseId, items.Count);
                return SyncConflict();
            }
        }

        if (outcome.TakenOver + outcome.LinksUnbound + outcome.UntrustedAliasPushes > 0)
            _logger.LogInformation(
                "Müşteri senkronu (lisans {LicenseId}): {TakenOver} geçici kayıt yayıncının satırına devredildi, {LinksUnbound} Shopper bağlantısı telefon kanıtını yeniden veremeyip beklemeye alındı, {Untrusted} geçici kökenli kopya gönderimi asıl kayda yazılmadı",
                licenseId, outcome.TakenOver, outcome.LinksUnbound, outcome.UntrustedAliasPushes);

        // Retroactive match: for newly-synced (or updated) projections, find any
        // ShopperBroadcasterLink with matching (LicenseId, Platform, kimlik anahtarı)
        // where WpfCustomerId is null, and set it. Drive-by — avoids needing a cron job.
        //
        // Burada da telefon kanıtı şart; kural WpfCustomerLinkMatcher'da. Bu üçüncü
        // kopyanın kapısız kalması, kayıt ve katılma akışlarındaki düzeltmeleri
        // TAMAMEN boşa çıkarırdı: kanıt gelmediği için beklemede bırakılan bağlantı
        // bir sonraki WPF sync'inde buradan sessizce bağlanırdı.
        //
        // Bu aynı zamanda kurtarma yolu: yayıncı WPF'te müşterinin telefonunu
        // girdiğinde sync o telefonu buraya taşır ve beklemedeki bağlantı kendiliğinden
        // kurulur — ayrı bir onay ekranı gerekmiyor.
        // Ham payload'ı burada yeniden kullanma: yukarıda tombstone olduğu için
        // atlanan öğe hâlâ telefon taşıyabilir. İlk kayıttan sonra yalnız DB'de
        // gerçekten var olan ve PurgedAt IS NULL satırlar eşleştirmeye adaydır.
        // Kopyalar (MergedIntoId dolu) aday değildir: kişisel alanları boş, bir
        // bağlantı yalnız asıl kayda bağlanmalı. Bu isteğin yönlendirdiği asıl
        // kayıtlar ise adaydır: kopya gönderimi asıl kaydın telefonunu doldurmuş
        // olabilir — bekleyen bağlantı asıl kaydın kendi bilgisayarının
        // gönderimini beklemesin. Devralmada (A5c) asıl kayıt olan yayıncı
        // satırı zaten bu partinin Id'lerinde: gerçek müşterinin bekleyen
        // bağlantısı yayıncının telefonuyla aynı istekte bağlanır.
        var matchIds = ids.Concat(outcome.Redirects.Select(r => r.CanonicalId)).Distinct().ToList();
        var matchableProjections = await _db.WpfCustomerProjections
            .Where(p => p.LicenseId == licenseId
                && matchIds.Contains(p.Id)
                && p.PurgedAt == null
                && p.MergedIntoId == null)
            .ToListAsync(ct);

        var retroactiveMatches = 0;
        var reboundShoppers = new HashSet<Guid>();
        if (matchableProjections.Count > 0)
        {
            // Bağlantı ↔ projeksiyon eşleşmesi KİMLİK ANAHTARIYLA: shopper kullanıcı
            // adını kendi yazdığı gibi tutar ("İrem"), yayıncının kaydı kendi
            // bilgisayarındaki yazımla gelir ("irem"); tam karşılaştırma (CI_AS'de
            // bile N'İ' ≠ N'i') bekleyen bağlantıyı hiç bağlamazdı. Bağlantı
            // tablosunda anahtar kolonu yok: aday bağlantılar lisans + platformla
            // yüklenir, bellekte süzülür.
            var linkPlatforms = matchableProjections.Select(p => p.Platform).Distinct().ToList();
            var pendingLinks = (await _db.ShopperBroadcasterLinks
                    .Where(l => l.LicenseId == licenseId
                        && l.WpfCustomerId == null
                        && l.LeftAt == null
                        && linkPlatforms.Contains(l.Platform))
                    .Select(l => new { Link = l, l.Shopper.Phone, l.Shopper.PhoneVerifiedAt })
                    .ToListAsync(ct))
                .ToLookup(r => (r.Link.Platform, WpfCustomerProjection.IdentityKeyOf(r.Link.Username)));
            foreach (var projection in matchableProjections)
            {
                foreach (var row in pendingLinks[(projection.Platform, projection.IdentityKey)])
                {
                    // Bu turda başka bir asıl kayda bağlandıysa dokunma (Bölüm B'den
                    // önce bir kimliğin birden çok asıl kaydı olabilir).
                    if (row.Link.WpfCustomerId is not null) continue;
                    if (!WpfCustomerLinkMatcher.PhoneProves(
                            projection.Phone, row.Phone, row.PhoneVerifiedAt)) continue;
                    row.Link.WpfCustomerId = projection.Id;
                    retroactiveMatches++;
                    reboundShoppers.Add(row.Link.ShopperId);
                }
            }

            // Takma ad yedeği (yazım düzeltmesi spec 2026-12-22 §9 #2, S5 kural 5): yukarıda bağlanmayan her bekleyen
            // bağın anahtarı, bu partide eşleştirmeye aday bir asıl kayda (R) hedeflenen etkin bir takma adsa R yedek
            // adaydır, anahtarda asıl kayıt (eski yazımla açılmış gerçek öbür hesap) olsa da. Önce olağan eşleşme: bağın
            // kendi anahtarının canlı asıl kayıtlarından biri (bu partide olmasa da) bağı telefonla kanıtlıyorsa bağ R'ye
            // kurulmaz, o kayda da bu yolda bağlanmaz: olağan eşleşmenin alanıdır (eşitlikte olağan aday kazanır). Yoksa bağ
            // yalnız R'ye karşı telefon kanıtıyla kurulur. Shopper yollarıyla aynı kural, gerekçe
            // ShopperAuthController.AliasCandidateAsync'te (Görev 20: dar kural sıraya bağlıydı). Takma adlar partideki
            // asıl kayıtlardan aranır. Okuma yalnız eşleşmeyen bekleyen bağ varken (lisansın, partinin platformunda tek bir
            // eski bekleyen bağı yeter: olağan bir itişte sık) ve lisansta etkin takma ad varken: önce tek parametreli bir
            // EXISTS, tutarsa takma ad hedefleri okuması (bir sorgu, partinin aday asıl kayıtları kadar parametre, en çok
            // ~1000), eşleşen anahtar varsa o anahtarların canlı asıl kayıtlarının telefonlarıyla okunması (bir sorgu,
            // anahtar sayısı kadar parametre). Takma adsız lisansta yalnız EXISTS koşar.
            var unmatched = pendingLinks
                .SelectMany(g => g.Where(r => r.Link.WpfCustomerId is null).Select(r => (Key: g.Key, Row: r)))
                .ToList();
            if (unmatched.Count > 0 && await _usernameAliases.AnyActiveAsync(licenseId, ct))
            {
                var matchable = matchableProjections.ToDictionary(p => p.Id);
                var realOf = new Dictionary<(string Platform, string IdentityKey), WpfCustomerProjection>();
                foreach (var usernameAliasesOfReal in await _usernameAliases.OfTargetsAsync(
                             [licenseId], matchable.Keys.ToList(), includeRemoved: false, ct))
                    foreach (var usernameAlias in usernameAliasesOfReal)
                        realOf.TryAdd((usernameAlias.Platform, usernameAlias.IdentityKey), matchable[usernameAliasesOfReal.Key]);
                var usernameAliasKeys = unmatched.Select(u => u.Key).Where(k => realOf.ContainsKey(k)).Distinct().ToList();
                if (usernameAliasKeys.Count > 0)
                {
                    var phonesOfKey = await CanonicalPhonesAsync(licenseId, usernameAliasKeys, ct);
                    foreach (var (linkKey, row) in unmatched)
                    {
                        if (!realOf.TryGetValue(linkKey, out var real)) continue;
                        if (phonesOfKey[linkKey].Any(phone =>
                                WpfCustomerLinkMatcher.PhoneProves(phone, row.Phone, row.PhoneVerifiedAt))) continue;
                        if (!WpfCustomerLinkMatcher.PhoneProves(real.Phone, row.Phone, row.PhoneVerifiedAt)) continue;
                        row.Link.WpfCustomerId = real.Id;
                        retroactiveMatches++;
                        reboundShoppers.Add(row.Link.ShopperId);
                    }
                }
            }
        }
        if (retroactiveMatches > 0)
        {
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Ana parti YUKARIDA kaydedildi; eşleştirme yan iş. İstisnayı
                // yalnız arada SİLİNEN bağlantı doğurur (ör. purge bağlantıları
                // siler: UPDATE 0 satıra düşer) — ShopperBroadcasterLink'te
                // eşzamanlılık jetonu yok, araya giren bir değişiklik çakışma
                // sayılmaz. 500 dönmek istemciye kaydedilmiş partiyi boşuna
                // yeniden gönderttirirdi.
                // Eşleştirme sonraki bir gönderimde yeniden denenir; sayaç yalnız
                // gerçekten kaydedileni söyler (kayıt bütün ya da hiç).
                _logger.LogWarning(
                    "Müşteri senkronu: {Count} geriye dönük eşleştirme eşzamanlı bir yazımla çakıştı, kaydedilmedi (lisans {LicenseId})",
                    retroactiveMatches, licenseId);
                _db.ChangeTracker.Clear();
                retroactiveMatches = 0;
            }
        }

        // Bağ kaydedildiyse shopper'ın bu lisanstaki dekontları türetme kuralıyla yeniden yazılır (spec 2026-10-10 §2.3, S2b
        // planı Karar 10): bağ beklerken gönderilmiş ya da bağı düşüp boşalmış dekont müşterisini alır. Bağlamayla aynı kayda
        // konmaz (yukarıdaki yakalayıcı bağlamayı da düşürürdü); yazım koşulludur, düşerse yanıt değişmez (uyarı logu).
        if (retroactiveMatches > 0)
            foreach (var shopperId in reboundShoppers)
                await ShopperCustomerResolver.TryRederivePaymentsAsync(_db, shopperId, [licenseId], _logger, ct);

        return Ok(new SyncResponse(outcome.Synced + skipped, retroactiveMatches, outcome.Redirects));
    }

    /// <summary>
    /// Partiyi izleyiciye uygular (SaveChanges ÇAĞIRMAZ). Her çağrı satırları
    /// veritabanından TAZE okur; çakışmadan sonraki yeniden deneme bu yüzden
    /// izleyici temizlendikten sonra aynen yeniden çağrılabilir. İki evre:
    /// projeksiyon (<see cref="ApplyProjectionsAsync"/>) ve referans
    /// (<see cref="ApplyReferencesAsync"/>).
    /// </summary>
    private async Task<BatchOutcome> ApplyBatchAsync(
        Guid licenseId, List<SyncItem> items, List<Guid> ids, CancellationToken ct)
        => await ApplyReferencesAsync(licenseId, await ApplyProjectionsAsync(licenseId, items, ids, ct), ct);

    /// <summary>
    /// Partinin projeksiyon evresi: projeksiyon satırlarını okur ve izleyicide yazar (yeni asıl kayıt, kopya, devralma,
    /// birim kuralları). Referans evresinin (<see cref="ApplyReferencesAsync"/>) girdilerini döner; projeksiyon satırına
    /// yalnız bu evre yazar, güncellenen asıl kayıtlar kümesi (<see cref="UpdatedCanonicalIds"/>) bu evreden sonra kesindir.
    /// </summary>
    private async Task<ProjectionPass> ApplyProjectionsAsync(
        Guid licenseId, List<SyncItem> items, List<Guid> ids, CancellationToken ct)
    {
        // IgnoreQueryFilters ŞART: kopyalar varsayılan sorgulardan gizli (A5b).
        // Filtreli kalsa eski sürümün kopya Id'siyle gönderimi "yeni satır"
        // sanılır, aynı birincil anahtarla INSERT denenir → 500 → istemcinin
        // kuyruğu kilitlenir. Aşağıdaki bilinen-kopya yolu bu satırın
        // MergedIntoId'sini görüp veriyi asıl kayda yönlendirir.
        var existing = await _db.WpfCustomerProjections.IgnoreQueryFilters()
            .Where(p => p.LicenseId == licenseId && ids.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, ct);

        // Kimlik araması: bu partide yeni olan Id'lerin (platform, anahtar)
        // asıl kayıtları. B1'in tekil indeksi (CustomerIdentityIndex) bir
        // kimliğe tek asıl kayıt bırakır; bu okumadan sonra aynı kimliği başka
        // bir istek açarsa kayıt indekse çarpar ve parti taze okumayla yeniden
        // uygulanır (bkz. Sync). Aşağıdaki seçim kuralı indeksten önceki
        // dönemden kaldı (indeksle her grupta tek satır olur): yayıncı satırı
        // varken Shopper'ın açtığı GEÇİCİ satır asıl kayıt seçilmez (A5c: beyan,
        // yayıncı verisinin asıl kaydı olamaz; seçilen geçici satır aşağıda
        // devralınır); sonra en eski UpdatedAt'li olan, eşitlikte küçük Id —
        // sorgu sırasından bağımsız, her istek aynı kaydı seçsin.
        var newItems = items.Where(c => !existing.ContainsKey(c.Id)).ToList();
        var platforms = newItems.Select(c => KeyOf(c).Platform).Distinct().ToList();
        var keys = newItems.Select(c => KeyOf(c).IdentityKey).Distinct().ToList();
        // IdentityKey != "": anahtarlar zaten boş değil (IsAcceptable); sabit
        // koşul sorguyu filtreli kimlik indeksinin koşuluna (asıl kayıt + boş
        // olmayan anahtar) bağlar, SQL Server o indeksi kullanabilsin.
        var canonicalByKey = (await _db.WpfCustomerProjections
                .Where(p => p.LicenseId == licenseId && p.MergedIntoId == null && p.IdentityKey != ""
                    && platforms.Contains(p.Platform) && keys.Contains(p.IdentityKey))
                .ToListAsync(ct))
            .GroupBy(p => (p.Platform, p.IdentityKey))
            .ToDictionary(g => g.Key, g => g
                .OrderBy(p => p.CreatedByShopper).ThenBy(p => p.UpdatedAt).ThenBy(p => p.Id)
                .First());

        // Takma ad yedeği (yazım düzeltmesi spec 2026-12-22 §9 #1): kimliğinin asıl kaydı OLMAYAN yeni Id'lerin
        // anahtarları etkin (kaldırılmamış) takma adlarda aranır. Takma ad okuması parti başına tek sorgudur (yalnız böyle
        // bir anahtar varken); isabet olursa hedeflerin kopya zinciri (en çok CustomerIdResolver.MaxHops adım, adım başına bir
        // sorgu) ve telefonları (bir sorgu) da okunur. İsabetin hedefi kopya zinciriyle çözülmüş güncel asıl kayıttır (R),
        // telefonu R'nin bugünkü telefonu. Okuma deneme başınadır: kilit altındaki geçiş ve yeniden deneme de taze okur (T arada
        // kopyaya dönüp takma adı yazılmış olabilir).
        var usernameAliasHits = await _usernameAliases.FindActiveAsync(
            licenseId, newItems.Select(KeyOf).Where(k => !canonicalByKey.ContainsKey(k)).Distinct().ToList(), ct);

        // Bilinen kopyaların (eski Id'yle yeniden gönderen) asıl kayıtları — ÇOK
        // ADIMDA ve sınırlı (CustomerIdResolver): bir yarışın bıraktığı zincir
        // (kopyanın kopyası) tek adımda kopyaya çıkar ve gönderim sonsuza dek
        // sessizce düşerdi. Sınırın ötesindeki uç hâlâ kopyaysa asıl kayıt
        // sayılmaz: kopya satırına asla veri yazılmaz. Veritabanı durumuyla
        // çözülür; bu partide devralınan geçici satır aşağıda halefine (W) izlenir.
        var knownAliasIds = existing.Values.Where(p => p.MergedIntoId is not null).Select(p => p.Id).ToList();
        var canonicalOfAlias = knownAliasIds.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await _customerIds.CanonicalOfAsync(licenseId, knownAliasIds, ct);
        // Takma ad hedefleri de aynı okumayla: veri R'ye bilinen kopyanınki gibi asıl kayıt üzerinden yazılır.
        var targetIds = canonicalOfAlias.Values
            .Concat(usernameAliasHits.Values.Select(h => h.TargetCustomerId))
            .Distinct()
            .ToList();
        var targets = await _db.WpfCustomerProjections
            .Where(p => p.LicenseId == licenseId && targetIds.Contains(p.Id) && p.MergedIntoId == null)
            .ToDictionaryAsync(p => p.Id, ct);

        // Takma ad ve T üzerinden gelen itişte GroupId yok sayılır (spec 2026-12-22 §11): bilinen kopyanın anahtarı
        // asıl kaydına hedeflenen bir takma adsa (kaldırılmış dahil) — T'nin kendisi ya da takma adla açılmış kopya.
        // Ölçüt anahtar eşitsizliği DEĞİLDİR: "@" ikizi kopyasının anahtarı da asıl kaydınkinden farklıdır, onun
        // numarası bugünkü gibi birleşir. Takma adlar güncel asıl kayda göre gruplanır (OfTargetsAsync).
        var usernameAliasesOfTarget = knownAliasIds.Count == 0
            ? null
            : await _usernameAliases.OfTargetsAsync(
                [licenseId], canonicalOfAlias.Values.Distinct().ToList(), includeRemoved: true, ct);

        var redirects = new List<SyncRedirect>();
        var newAliases = new List<(Guid From, Guid To)>();
        // Bağlı bağlantıları birleştirmeden SONRA yeniden kanıt isteyen asıl
        // kayıtlar: devralmada açılan yayıncı satırı ve yayıncı yazımı alan
        // geçici satırlar. Id'ye göre — aynı satıra partide birden çok öğe
        // düşerse kanıt bir kez, son durumla.
        var reprove = new Dictionary<Guid, WpfCustomerProjection>();
        var synced = 0;
        var untrustedAliasPushes = 0;

        // DEVRALMA (A5c) — partinin geri kalanından ÖNCE. Yeni bir Id'nin
        // kimliğinin asıl kaydı Shopper'ın açtığı GEÇİCİ kayıtsa (S; silinmiş
        // olsun olmasın): adı/telefonu/adresi kişinin kendi beyanı, bağlantısı
        // kanıtsız — o adla ilk kaydolan saldırgan olabilir. Yayıncı bu kişiyi
        // KENDİ Id'siyle (W) gönderdi: W, yeni bir satır gibi ASIL kayıt olur
        // (yönlendirme yok), S onun kopyasına döner.
        //   - S'nin beyanı boşaltılır (ScrubPersonal; PurgedAt'e dokunmaz — bu
        //     bir KVKK silmesi değil) ve bayrağı KÖKEN olarak kalır: S'yi eski
        //     `since` ingest'iyle indirmiş bilgisayar onu kendi Id'siyle
        //     yankılamayı sürdürür; geçici kökenli kopyanın gönderimi aşağıda
        //     asıl kayda hiç yazılmaz. S asıl kayıt kalsaydı o yankı (damgasız
        //     telefon son gönderimle yazılır) shopper'ın telefonunu geri getirir,
        //     geriye dönük eşleştirme saldırganı yeniden bağlardı.
        //   - S'nin siparişleri, bağlantıları, bakiyesi… W'ye taşınır (kayıttan
        //     önce, RepointReferencesAsync); S'ye yönlenmiş eski kopyalar W'ye
        //     yönlenir — kopyanın kopyası kalmaz. Taşınan bağlantılar W'nin
        //     telefonuna karşı yeniden kanıt ister.
        //   - Silinmiş S de böyle devralınır: silinen shopper'ın beyanıdır,
        //     gerçek müşterinin kaydı değil; yayıncının verisi W'ye iner.
        //   - S'deki DAMGALI birimler yayıncının kararıdır (geçici satıra kendi
        //     Id'siyle yazılmış kara liste, not…): S boşaltılmadan ÖNCE W'ye
        //     taşınır, damgalar W'nin gönderimiyle son-yazan-kazanır yarışır.
        //     Damgasız birim kişinin kendi beyanıdır — taşınmaz. Silinmiş S'nin
        //     kişisel birimlerindeki "damgalı boş" bilinçli silme değildir —
        //     o birimler çıkarılır, W'nin verisini silmez.
        // Döngüden ÖNCE yapılır: aynı partide S'nin kendi Id'si ya da S'nin bir
        // kopyası nerede gelirse gelsin S'yi kopya olarak görsün — sonuç
        // payload sırasına bağlı kalmasın.
        var takenOver = new List<(Guid From, Guid To)>();
        var successorOf = new Dictionary<Guid, Guid>(); // devralınan S → W
        var takeoverItems = new HashSet<Guid>();
        foreach (var item in newItems)
        {
            var key = KeyOf(item);
            if (!canonicalByKey.TryGetValue(key, out var provisional) || !provisional.CreatedByShopper) continue;

            var created = AddCanonical(licenseId, item);
            var carried = CustomerSyncFields.From(provisional).StampedOnly();
            if (provisional.PurgedAt is not null) carried = carried.WithoutScrubbedUnits();
            // W yeni satır gibi kendi gönderim zamanıyla (AddCanonical) kalır:
            // taşınan karar UpdatedAt'i ilerletmez (gerekçe kopya yolunda, aşağıda).
            CustomerFieldMerge.Apply(created, carried);
            // Kopyaya dönen S'nin (ve ona yönlenmiş eski kopyaların) UpdatedAt'i
            // KORUNUR — gerekçe yeni kopya yolunda, aşağıda.
            provisional.ScrubPersonal();
            provisional.MergedIntoId = created.Id;
            var olderAliases = await _db.WpfCustomerProjections.IgnoreQueryFilters()
                .Where(p => p.LicenseId == licenseId && p.MergedIntoId == provisional.Id)
                .ToListAsync(ct);
            foreach (var alias in olderAliases)
                alias.MergedIntoId = created.Id;

            canonicalByKey[key] = created; // partide aynı kimliğin sonraki Id'leri W'ye bağlansın
            targets[created.Id] = created; // S ve eski kopyalar artık W'ye yönlü
            successorOf[provisional.Id] = created.Id;
            reprove[created.Id] = created;
            takenOver.Add((provisional.Id, created.Id));
            takeoverItems.Add(item.Id);
        }

        foreach (var item in items)
        {
            // Devralmada asıl kayıt olarak açıldı (yukarıda).
            if (takeoverItems.Contains(item.Id))
            {
                synced++;
                continue;
            }

            var key = KeyOf(item);

            if (existing.TryGetValue(item.Id, out var current))
            {
                if (current.MergedIntoId is { } immediateTarget)
                {
                    // Zincirin sonu (yukarıda çok adımda çözüldü). Satır bu partide
                    // kopyaya döndüyse (devralınan S) çözüm tablosunda yok: anlık
                    // hedefi W. Çözülen asıl kayıt bu partide devralındıysa halefi.
                    var canonicalId = canonicalOfAlias.TryGetValue(current.Id, out var resolved)
                        ? resolved
                        : immediateTarget;
                    if (successorOf.TryGetValue(canonicalId, out var successor)) canonicalId = successor;
                    if (targets.TryGetValue(canonicalId, out var target))
                    {
                        if (current.CreatedByShopper)
                        {
                            // GEÇİCİ KÖKENLİ kopya (devralınan ya da birleştirilen
                            // Shopper satırı): gönderimi güvenilmez — eski `since`
                            // ingest'i shopper'ın beyanını yayıncı bilgisayarına
                            // sıradan müşteri olarak indirdi, o bilgisayar onu bu
                            // Id'yle geri yankılıyor. Asıl kayda HİÇBİR şey yazılmaz
                            // (boşu doldurmak da yok: boş telefona shopper'ın
                            // telefonu dolsa sonraki "kanıt" kendiliğinden geçerdi).
                            // Bedeli: o bilgisayarda bu Id'yle yapılan düzenleme,
                            // PR-3 satırı yerelde asıl kayda taşıyana kadar
                            // sunucuya ulaşmaz.
                            untrustedAliasPushes++;
                        }
                        else
                        {
                            // Bilinen kopya: istemci henüz yerelde taşımamış. Veri
                            // asıl kayda aynı birim kurallarıyla yazılır (damgalı
                            // yeni değer kazanır, damgasız yalnız damgasız boşu
                            // doldurur). Asıl kayıt geçici olabilir (birleştirme
                            // işinden sonra): kural kendi Id'siyle yazımdakiyle aynı.
                            // UpdatedAt ilerlemez (gerekçe yeni kopya yolunda, aşağıda).
                            // Kopyanın anahtarı asıl kaydın takma adıysa GroupId
                            // birimi yok sayılır (yukarıda, usernameAliasesOfTarget).
                            Merge(target, item, viaCopy: true,
                                ignoreGroup: usernameAliasesOfTarget is not null
                                    && IsUsernameAliasKeyOf(current, usernameAliasesOfTarget[canonicalId]));
                            NoteProvisionalWrite(target, item, reprove);
                        }
                        // Yönlendirme her durumda (yeniden) söylenir.
                        redirects.Add(new SyncRedirect(item.Id, canonicalId));
                    }
                    else
                    {
                        // Asıl kayıt yok (olmamalı — savunma): kopya satırına ASLA
                        // yazılmaz, yönlendirme de söylenmez (gösterecek asıl kayıt
                        // yok). Sayılır ki istemcinin imleci ilerlesin. Günlüğe
                        // yalnız Id'ler.
                        _logger.LogWarning(
                            "Müşteri senkronu: kopya {AliasId} için asıl kayıt {CanonicalId} bulunamadı (lisans {LicenseId}); öğe yazılmadan sayıldı",
                            item.Id, canonicalId, licenseId);
                    }
                    synced++;
                    continue;
                }

                // Silinmiş kayıt: kişisel alanlara DOKUNMA. Yayıncının kendi
                // bilgisayarındaki kopya silinmediği için (WPF ingest yalnızca
                // yeni satır ekliyor, var olanı güncellemiyor) bu satır her
                // push'ta ad/telefon/adresi geri getirirdi; silme tek bir
                // yayında yorum yazılmasıyla sessizce geri alınırdı.
                // Sayılıyor ama yazılmıyor: istemcinin watermark'ı ilerlesin,
                // aynı parti sonsuza kadar yeniden gönderilmesin.
                if (current.PurgedAt is not null)
                {
                    synced++;
                    continue;
                }

                // Username/Platform mevcut Id'de GÜNCELLENMEZ. WPF adı yalnız
                // bekleyen kopyanın yerel kimliğini emekliye ayırırken değiştirir,
                // o da yalnız yerelde (CustomerSyncRepository.RetireIdentity,
                // bütün dal düzeltmesi madde 30): emekli ad tele çıkmaz (gönderim
                // özgün adı, sunucu sınırına sığmak için kırpılmış olabilir,
                // götürür; etiket gönderimi Label.Username'i kullanır). Ad burada
                // güncellenseydi kimlik anahtarı başka bir asıl kaydın üstüne
                // kayabilirdi.
                if (Merge(current, item, viaCopy: false)) current.UpdatedAt = item.UpdatedAt;
                NoteProvisionalWrite(current, item, reprove);
                synced++;
                continue;
            }

            // Takma ad yedeği (yazım düzeltmesi spec 2026-12-22 §9 #1, S5 kural 4): kimliğin
            // asıl kaydı yoksa ve anahtar etkin bir takma adsa satır, yalnız telefonu dolu ve
            // takma adın güncel hedefinin (R) telefonuna eşitse (UsernameFixPhone.Same; R'ninki
            // boşsa hiçbir telefon eşit değildir) yeni asıl kayıt açmaz, R'nin kopyası olur.
            // Aksi hâlde olağan yeni asıl kayıt. İtiş satırın kaynağını bilmez: sohbetten açılan
            // satır telefonsuz gelir ve yeni asıl kayıt olur (S5 kural 1: eski yazıma eşit sohbet
            // adı gerçekten başka bir hesaptır). Veri yazılan R güncellenen asıl kayıtlar
            // kümesine, böylece müşteri kilidine kendiliğinden girer (bkz. Sync). Shopper
            // yollarının yedeği anahtarda asıl kayıt varken de sorulur, bu yol dar kalır:
            // itilen masaüstü satırının kimliği kendi tanıtıcısıdır, Shopper'ınki doğrulanmış
            // telefonudur.
            var viaUsernameAlias = false;
            if (!canonicalByKey.TryGetValue(key, out var canonical)
                && usernameAliasHits.TryGetValue(key, out var usernameAliasHit)
                && UsernameFixPhone.Same(item.Phone, usernameAliasHit.TargetPhone)
                && targets.TryGetValue(usernameAliasHit.TargetCustomerId, out var real))
            {
                canonical = real;
                viaUsernameAlias = true;
            }

            if (canonical is not null)
            {
                // Aynı kişi başka bilgisayarda zaten var: bu Id kopya olarak
                // kaydedilir (eski Id'yle geç gelen veri yönlensin diye), veri
                // asıl kayda aynı birim kurallarıyla yazılır. Anahtarla bulunan
                // asıl kayıt burada geçici OLAMAZ: yeni Id'lerin geçici asıl
                // kayıtları yukarıda devralındı. Takma adın hedefi bilinen
                // kopyanınki gibi zincirle çözülür: kuralı da onunki
                // (NoteProvisionalWrite), GroupId birimi yok sayılır (spec §11:
                // formun damgalı numarası R'yi grubundan çıkarmasın).
                // Kopya satırı istemcinin UpdatedAt'iyle (sunucu saati değil): PR-1
                // tarafında kopyanın UpdatedAt'ini okuyan yok; elle PR-1 öncesi bir
                // imaja dönülürse eski `since` (kopya filtresi yok) yeni zamanlı
                // kopyaları bütün bilgisayarlara ikinci müşteri olarak yeniden
                // dağıtırdı (bkz. deploy/README "PR-1 geri dönüş tabanı").
                _db.WpfCustomerProjections.Add(new WpfCustomerProjection
                {
                    Id = item.Id,
                    LicenseId = licenseId,
                    Platform = key.Platform,
                    Username = item.Username!,
                    MergedIntoId = canonical.Id,
                    UpdatedAt = item.UpdatedAt,
                });
                // Asıl kaydın UpdatedAt'i İLERLEMEZ (bilinen kopya ve devralma da
                // böyle; kendi Id'siyle gönderim istemcinin değerini yazar). Eski
                // istemcilerin `since` ingest'i kullanıcı adını HARF DUYARLI eşler:
                // ilerleyen UpdatedAt asıl kaydı, yalnız harf farklı kopyayı tutan
                // bilgisayara YENİ bir yerel müşteri olarak indirirdi. Değişiklik
                // akışı rowversion kullanır — verinin yeni istemcilere inişi
                // etkilenmez. (Kopya satırının kendisi: yukarıda, istemcinin değeri.)
                Merge(canonical, item, viaCopy: true, ignoreGroup: viaUsernameAlias);
                if (viaUsernameAlias) NoteProvisionalWrite(canonical, item, reprove);
                redirects.Add(new SyncRedirect(item.Id, canonical.Id));
                newAliases.Add((item.Id, canonical.Id));
                synced++;
                continue;
            }

            canonicalByKey[key] = AddCanonical(licenseId, item); // aynı partide ikinci kopya buna bağlansın
            synced++;
        }

        return new ProjectionPass(
            synced, redirects, untrustedAliasPushes, newAliases.Concat(takenOver).ToList(), reprove.Values,
            takenOver.Select(t => t.From).ToList());
    }

    /// <summary>
    /// Projeksiyon evresinin sonucu (<see cref="ApplyProjectionsAsync"/>) ve referans evresinin girdileri.
    /// </summary>
    /// <param name="Repoints">Referansları taşınacak çiftler, sırayla: yeni kopyalar (kopya → asıl kayıt), sonra devralınan
    /// geçici satırlar (S → W).</param>
    /// <param name="Reprove">Bağlı bağlantıları birleştirmeden sonra yeniden kanıt isteyen asıl kayıtlar.</param>
    /// <param name="TakenOverFrom">Devralınan geçici satırlar (S).</param>
    private sealed record ProjectionPass(
        int Synced, List<SyncRedirect> Redirects, int UntrustedAliasPushes, List<(Guid From, Guid To)> Repoints,
        IReadOnlyCollection<WpfCustomerProjection> Reprove, List<Guid> TakenOverFrom);

    /// <summary>
    /// Partinin referans evresi (SaveChanges ÇAĞIRMAZ): referansları asıl kayda taşır ve bağlantıları yeniden kanıtlatır.
    /// Yalnız siparişlere, kargo dosyalarına, bağlantılara, bakiyeye, IBAN bağına, eşleşmeye, ödemeye ve WhatsApp sohbetine
    /// yazar; projeksiyon satırına dokunmaz, güncellenen asıl kayıtlar kümesini değiştirmez. Bu yüzden kilitli yolun kümeyi
    /// bulan ilk geçişi bu evreyi koşmaz: her yeni kopyanın taşıması yaklaşık on sorgudur, kilit altındaki geçişte bir kez
    /// ödenir. Kilitsiz yol bu kurala güvenmez: kümeyi bu evreden sonra yeniden hesaplar, dolduysa kilitli yola geçer
    /// (<see cref="Sync"/>).
    /// </summary>
    private async Task<BatchOutcome> ApplyReferencesAsync(Guid licenseId, ProjectionPass pass, CancellationToken ct)
    {
        // Kopya bu bilgisayardan daha önce sipariş/kargo göndermiş olabilir:
        // onlar eski Id'yi taşıyor. Devralınan geçici satıra bağlı her şey de
        // (Shopper bağlantısı, eski ingest'le o Id'ye düşmüş siparişler…) yeni
        // asıl kayda. Aynı kayıt işleminde.
        foreach (var (from, to) in pass.Repoints)
            await _merger.RepointReferencesAsync(licenseId, from, to, ct);

        var unboundLinks = new List<UnboundLink>();
        var linksUnbound = await ReproveLinksAsync(licenseId, pass.Reprove, pass.TakenOverFrom, unboundLinks, ct);

        return new BatchOutcome(
            pass.Synced, pass.Redirects, linksUnbound, pass.TakenOverFrom.Count, pass.UntrustedAliasPushes, unboundLinks);
    }

    /// <summary>
    /// İzleyicideki güncellenen asıl kayıtlar (yazım düzeltmesi spec 2026-12-22 §10): değişmiş (Modified) ve ÖZGÜN
    /// <see cref="WpfCustomerProjection.MergedIntoId"/>'si boş projeksiyonlar. Ölçüt özgün değerdir: devralmada aynı geçişte
    /// kopyaya dönen geçici satır da kümededir. Eklenen satırlar (yeni asıl kayıt, yeni kopya) ve yönü değişen eski kopyalar
    /// kümede değildir.
    /// </summary>
    private List<Guid> UpdatedCanonicalIds() => _db.ChangeTracker.Entries<WpfCustomerProjection>()
        .Where(e => e.State == EntityState.Modified
            && e.OriginalValues.GetValue<Guid?>(nameof(WpfCustomerProjection.MergedIntoId)) is null)
        .Select(e => e.Entity.Id)
        .ToList();

    /// <summary>Partinin kaydı: kanıt kaybı yoksa yalnız SaveChanges, varsa <see cref="SaveWithUnboundPaymentsAsync"/>.</summary>
    private async Task SaveBatchAsync(BatchOutcome outcome, CancellationToken ct)
    {
        if (outcome.UnboundLinks.Count == 0) await _db.SaveChangesAsync(ct);
        else await SaveWithUnboundPaymentsAsync(outcome.UnboundLinks, ct);
    }

    /// <summary>
    /// Kanıt kaybı olan partinin kaydı (banka havalesi S3b planı Karar 22): bir işlemde SaveChanges, ardından kesilen bağların
    /// küme UPDATE'i (<see cref="CustomerIdentityMerger.ClearUnboundPaymentsAsync"/>), sonra commit. Müşteri kilidinin işlemi
    /// açıksa (güncelleyen parti, <see cref="Sync"/>) aynı işlemi kullanır, ikincisini açmaz; commit'i işlemi açan yapar. İşlem
    /// await using ile kapanır: herhangi bir adım düşerse bütünü geri alınır, hata çağırana (Sync'in yeniden deneme kollarına)
    /// çıkar. InMemory'de işlem yok, küme UPDATE'i de iş yapmaz.
    /// </summary>
    private async Task SaveWithUnboundPaymentsAsync(IReadOnlyCollection<UnboundLink> unboundLinks, CancellationToken ct)
    {
        await using var transaction = _db.Database.IsRelational() && _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;
        await _db.SaveChangesAsync(ct);
        await _merger.ClearUnboundPaymentsAsync(unboundLinks, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    /// <summary>Kimlik: (küçük harf platform, kimlik anahtarı). Öğe
    /// IsAcceptable'dan geçti — Platform/Username null değil (`!`).</summary>
    private static (string Platform, string IdentityKey) KeyOf(SyncItem item)
        => (item.Platform!.ToLowerInvariant(), WpfCustomerProjection.IdentityKeyOf(item.Username!));

    /// <summary>Verilen kimliklerin (platform, anahtar) lisanstaki canlı asıl kayıtlarının telefonları, kimlik başına:
    /// kopyalar ve KVKK ile silinmişler dışarıda, geçici asıl kayıtlar dahil (varsayılan süzgeçler). Geriye dönük bağ
    /// eşleştirmesinin takma ad yedeği bağın kendi anahtarının asıl kaydı onu kanıtlıyor mu diye bakar (önce olağan
    /// eşleşme). Tek sorgu; eşleşme ordinaldir: anahtar SQL'de BIN2, platform ayrıca bellekte birebir denetlenir. Kaydı
    /// olmayan kimlik boş dizi döner.</summary>
    private async Task<ILookup<(string Platform, string IdentityKey), string?>> CanonicalPhonesAsync(
        Guid licenseId, IReadOnlyCollection<(string Platform, string IdentityKey)> keys, CancellationToken ct)
    {
        var wanted = keys.ToHashSet();
        var platforms = wanted.Select(k => k.Platform).Distinct().ToList();
        var identityKeys = wanted.Select(k => k.IdentityKey).Distinct().ToList();
        return (await _db.WpfCustomerProjections
                .Where(p => p.LicenseId == licenseId && p.MergedIntoId == null && p.PurgedAt == null && p.IdentityKey != ""
                    && platforms.Contains(p.Platform) && identityKeys.Contains(p.IdentityKey))
                .Select(p => new { p.Platform, p.IdentityKey, p.Phone })
                .ToListAsync(ct))
            .Where(p => wanted.Contains((p.Platform, p.IdentityKey)))
            .ToLookup(p => (p.Platform, p.IdentityKey), p => p.Phone);
    }

    /// <summary>Kopyanın kimliği (platform + kullanıcı adının anahtarı) asıl kaydına hedeflenen takma adlardan birinin
    /// mi (spec 2026-12-22 §11). Anahtar takma adınki gibi kullanıcı adından türetilir; ordinal.</summary>
    private static bool IsUsernameAliasKeyOf(
        WpfCustomerProjection copy, IEnumerable<CustomerUsernameAlias> usernameAliasesOfCanonical)
    {
        var key = WpfCustomerProjection.IdentityKeyOf(copy.Username);
        return usernameAliasesOfCanonical.Any(a =>
            string.Equals(a.Platform, copy.Platform, StringComparison.Ordinal)
            && string.Equals(a.IdentityKey, key, StringComparison.Ordinal));
    }

    /// <summary>Öğeden yeni bir ASIL kayıt açar: kimliğin bu lisanstaki ilk
    /// kaydı ya da devralma (yayıncının satırı geçici kaydın yerine asıl kayıt
    /// olur). Kendi Id'siyle ilk gönderimin kuralı (viaCopy: false).</summary>
    private WpfCustomerProjection AddCanonical(Guid licenseId, SyncItem item)
    {
        var created = new WpfCustomerProjection
        {
            Id = item.Id,
            LicenseId = licenseId,
            Platform = KeyOf(item).Platform,
            Username = item.Username!,
            UpdatedAt = item.UpdatedAt,
        };
        Merge(created, item, viaCopy: false);
        _db.WpfCustomerProjections.Add(created);
        return created;
    }

    /// <summary>
    /// Hâlâ ASIL kayıt olan geçici (Shopper'ın açtığı) satıra yayıncıdan gelen
    /// yazım — kendi Id'siyle ya da yayıncı kökenli bir kopya üzerinden
    /// (devralma ve geçici kökenli kopyanın gönderimi ayrı, bkz.
    /// ApplyBatchAsync). Bağlı bağlantılar her durumda yeniden kanıt ister; aynı
    /// telefonun yankısı kanıtı değiştirmez. Benimseme (bayrağın kalkması) yalnız
    /// DAMGALI telefonla (format 2, PhoneChangedAt dolu): eski <c>since</c>
    /// ingest'i beyanı yayıncı bilgisayarına sıradan müşteri olarak indirip
    /// damgasız geri yankılıyor — yankı benimseme sayılsaydı beyan yayıncı
    /// verisi sayılırdı. Silinmiş satıra yazım olmaz: dokunulmaz.
    /// </summary>
    private static void NoteProvisionalWrite(
        WpfCustomerProjection row, SyncItem item, Dictionary<Guid, WpfCustomerProjection> reprove)
    {
        if (!row.CreatedByShopper || row.PurgedAt is not null) return;
        if (item.Format >= 2 && item.PhoneChangedAt is not null) row.CreatedByShopper = false;
        reprove[row.Id] = row;
    }

    /// <summary>
    /// Verilen asıl kayıtlara bağlı HER bağlantı — etkin ya da AYRILMIŞ — satırın
    /// ŞİMDİKİ telefonuna karşı yeniden kanıt ister
    /// (<see cref="WpfCustomerLinkMatcher.PhoneProves"/>); veremeyen beklemeye
    /// düşer (WpfCustomerId = null). Normal akışlar — geriye dönük eşleştirme,
    /// telefon doğrulaması — yayıncının telefonu eşleşince yeniden bağlar.
    /// Müşterisini düşen bağlantıdan almış dekont da müşterisiz kalır, banka
    /// satırı kalır (<see cref="CustomerIdentityMerger.UnbindPaymentsAsync"/>,
    /// S3b planı Karar 22); kesilen bağın küme boşaltma anahtarı
    /// <paramref name="unboundLinks"/>'e eklenir (kayıttan sonra, aynı işlemde:
    /// <see cref="SaveWithUnboundPaymentsAsync"/>).
    /// SaveChanges ÇAĞIRMAZ: değişiklikler partiyle aynı kayıtta; yeniden
    /// deneme bunu da taze okumayla baştan yapar.
    ///
    /// <para><b>Ayrılmış bağlantı da</b> (A5c kalite incelemesi, gerçek SQL
    /// Server'da doğrulandı): birleştirici ayrılmış bağlantıyı da taşır ve
    /// ShopperPurgeService shopper'ın AYRILMIŞ bağlantılarından da ulaştığı
    /// projeksiyonu siler. Önce kaydolup (geçici satır) ayrılan saldırganın
    /// kanıtsız bağlantısı devralmada gerçek müşterinin kaydına taşınıp bağlı
    /// kalsaydı, KVKK silme talebi o kaydı silerdi — mezar taşı tüm
    /// bilgisayarlara iner. Ayrılmış bağlantıyı boşaltmak zararsız: erişim
    /// vermez, yeniden katılma yeni bağlantı açar.</para>
    /// </summary>
    /// <param name="movedFrom">Bağlantıları bu istekte, henüz kaydedilmeden bu
    /// satırlardan birine taşınan Id'ler (devralınan geçici satırlar). Sorgu
    /// veritabanındaki değere bakar ve taşınan bağlantı orada hâlâ eski Id'yi
    /// taşır: onu da arar; karar bağlantının izleyicideki GÜNCEL değerine
    /// (yeni asıl kayıt) göre verilir.</param>
    private async Task<int> ReproveLinksAsync(
        Guid licenseId, IReadOnlyCollection<WpfCustomerProjection> rows,
        IReadOnlyCollection<Guid> movedFrom, List<UnboundLink> unboundLinks, CancellationToken ct)
    {
        if (rows.Count == 0) return 0;
        var byId = rows.ToDictionary(r => r.Id);
        var dbIds = byId.Keys.Concat(movedFrom).Select(id => (Guid?)id).ToList();
        var bound = await _db.ShopperBroadcasterLinks
            .Where(l => l.LicenseId == licenseId && dbIds.Contains(l.WpfCustomerId))
            .Select(l => new { Link = l, l.Shopper.Phone, l.Shopper.PhoneVerifiedAt })
            .ToListAsync(ct);

        var unbound = 0;
        foreach (var row in bound)
        {
            // İzlenen örnek döner (kimlik çözümü): WpfCustomerId GÜNCEL değer.
            if (row.Link.WpfCustomerId is not { } id || !byId.TryGetValue(id, out var projection)) continue;
            if (WpfCustomerLinkMatcher.PhoneProves(projection.Phone, row.Phone, row.PhoneVerifiedAt)) continue;
            row.Link.WpfCustomerId = null;
            if (await _merger.UnbindPaymentsAsync(row.Link, id, ct) is { } unboundLink) unboundLinks.Add(unboundLink);
            unbound++;
        }
        return unbound;
    }

    /// <summary>
    /// Gelen öğenin alanları; düz TCKN burada şifrelenir. Sınır şifrelemeden
    /// ÖNCE düz metne uygulanır, şifreli metin asla kırpılmaz. 11 karakteri
    /// aşan değer bozuktur: TCKN birimi HİÇ GELMEMİŞ sayılır — değer de damga da
    /// düşer. Damga taşınıp değer tutulsaydı sunucu ile istemci aynı damgada
    /// farklı değerde kalır, bir daha hiç eşitlenmezdi. Tek bozuk alan ne
    /// partiyi 400'e düşürüp istemcinin kuyruğunu kilitlesin ne geçerli bir
    /// TCKN'yi silsin.
    ///
    /// <para>Fatura bloğunun vergi nosu da aynı kuralla (spec 2026-12-23 §9):
    /// düz değer burada şifrelenir; yalnız ASCII rakam ve 10/11 hane değilse
    /// (<see cref="VknValidator.IsWellFormed"/>) blok HİÇ gelmemiş sayılır —
    /// sekiz değer de damga da düşer, sunucudaki blok kalır. Boş vergi no
    /// bozuk değildir: damgalıysa kaldırmadır ("Şirket faturasını kaldır").</para>
    ///
    /// <para>Blok kuralının "kargo adresiyle aynı" parçası da burada uygulanır
    /// (her katmanda aynı kural): bayrak false değilse — null bayrağı masaüstü
    /// <c>InvoiceBlock.FromColumns</c> "aynı" okur — fatura il, ilçe ve adresi
    /// boşaltılır. Masaüstü yazarları bloğu zaten böyle gönderir
    /// (<c>InvoiceBlock.ColumnsOf</c>); bu sunucunun kendi garantisidir.
    /// Projeksiyona blok yalnız bu kapıdan girer; <see cref="CustomerFieldMerge"/>
    /// ve yazım düzeltme onu satırlar arasında olduğu gibi taşır.</para>
    /// </summary>
    private CustomerSyncFields FieldsOf(SyncItem item)
    {
        var plain = TcknValidator.Normalize(item.Tckn);
        var tcknOverlong = plain is { Length: > 11 };
        var taxNumber = VknValidator.Normalize(item.InvoiceTaxNumber);
        var invoiceMalformed = !VknValidator.IsWellFormed(taxNumber);
        var fields = item.ToFields( // Protect(null/boş) → null
            tcknProtected: tcknOverlong ? null : _tckn.Protect(plain),
            invoiceTaxNumberProtected: invoiceMalformed ? null : _tckn.Protect(taxNumber));
        if (tcknOverlong) fields = fields with { TcknChangedAt = null };
        if (invoiceMalformed) return fields.Without(CustomerFieldUnits.Invoice);
        return fields.InvoiceAddressSameAsShipping == false
            ? fields
            : fields with { InvoiceCity = null, InvoiceDistrict = null, InvoiceAddress = null };
    }

    /// <summary>Format 2 birim kurallarıyla yazar (hedef kaydın kendisi de
    /// olabilir, bir kopyanın asıl kaydı da — kural aynı). Format 1: kendi Id'si
    /// için eski sürüm kuralı (ApplyLegacy: dolu telefon/adres son gönderimle
    /// güncellenir); KOPYA Id'siyle gelen eski sürüm gönderimi ise yalnız boşu
    /// doldurur. Yoksa asıl kaydın sahibi bilgisayar da eski sürümse ikisi aynı
    /// kaydı sırayla ezip telefonu/adresi gidip getirirdi — Shopper telefon
    /// kanıtı, İYS aynası ve WhatsApp etiket kuralı bu telefona bakıyor (A3
    /// yeniden incelemesi).
    /// <para><paramref name="ignoreGroup"/>: GroupId birimi değeri ve damgasıyla
    /// birleştirmeden önce boşaltılır (takma ad ve T üzerinden gelen itiş, yazım
    /// düzeltmesi spec 2026-12-22 §11). Format 1 GroupId taşımaz.</para></summary>
    private bool Merge(WpfCustomerProjection target, SyncItem item, bool viaCopy, bool ignoreGroup = false)
        => item.Format >= 2
        ? CustomerFieldMerge.Apply(
            target, ignoreGroup ? FieldsOf(item).Without(CustomerFieldUnits.GroupId) : FieldsOf(item))
        : viaCopy
            ? CustomerFieldMerge.Apply(target, new CustomerSyncFields
                { FullName = item.FullName, Phone = item.Phone, Address = item.Address })
            : CustomerFieldMerge.ApplyLegacy(target, item.FullName, item.Phone, item.Address);

    /// <summary>Tek yeniden deneme de çakıştı: istemci partiyi sonra yeniden
    /// gönderir.</summary>
    private ObjectResult SyncConflict() => Problem(
        title: "sync-conflict",
        detail: "Müşteri verisi eşzamanlı değişti; güncel durumla yeniden deneyin.",
        statusCode: StatusCodes.Status409Conflict);

    /// <summary>Sunucunun kabul sınırları = kolon sınırları (Platform 32,
    /// Username 128). İstemci aynı sınırları göndermeden önce de uygular
    /// (WpfCustomerProjectionSyncService.IsServerAcceptable).</summary>
    private static bool IsAcceptable(SyncItem c)
        => !string.IsNullOrWhiteSpace(c.Platform) && c.Platform.Length <= 32
        && !string.IsNullOrWhiteSpace(c.Username) && c.Username.Length <= 128;

    /// <summary>Günlüğe yazılan Id sayısının üst sınırı: yeniden verilen bir
    /// lisansın ilk gönderiminde bir partide 500 Id olabilir.</summary>
    private const int MaxLoggedIds = 20;

    /// <summary>Günlük için Id listesi (en çok <see cref="MaxLoggedIds"/>, kalanı
    /// sayıyla) — kişisel veri taşımaz.</summary>
    private static string IdsForLog(IReadOnlyCollection<Guid> ids)
        => ids.Count <= MaxLoggedIds
            ? string.Join(",", ids)
            : string.Join(",", ids.Take(MaxLoggedIds)) + $" (+{ids.Count - MaxLoggedIds})";
}
