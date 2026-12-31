using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using Microsoft.EntityFrameworkCore;

namespace OrderDeck.LicenseServer.Services.IntakeForm;

/// <summary>
/// Domain orchestration for intake form configs and submissions.
/// Enforces slug uniqueness, license-active guard, and submission persistence.
/// </summary>
public sealed class IntakeFormService
{
    private readonly LicenseDbContext _db;
    private readonly Iys.IysConsentCollector _iys;
    private readonly Privacy.TcknProtector _tckn;
    private readonly CustomerSync.UsernameFix.UsernameFixForms _usernameFixForms;

    public IntakeFormService(
        LicenseDbContext db, Iys.IysConsentCollector iys, Privacy.TcknProtector tckn,
        CustomerSync.UsernameFix.UsernameFixForms usernameFixForms)
    {
        _db = db;
        _iys = iys;
        _tckn = tckn;
        _usernameFixForms = usernameFixForms;
    }

    public sealed class SlugAlreadyTakenException : Exception
    {
        public string Slug { get; }
        public SlugAlreadyTakenException(string slug)
            : base($"Slug '{slug}' already taken by another customer.")
            => Slug = slug;
    }

    /// <summary>Loads a customer's existing config, or null if not configured.</summary>
    public Task<IntakeFormConfig?> GetByCustomerAsync(Guid customerId, CancellationToken ct = default) =>
        _db.IntakeFormConfigs.FirstOrDefaultAsync(c => c.CustomerId == customerId, ct);

    /// <summary>Formu oluşturan yayıncının veri sorumlusu bilgileri (KVKK K-3); girilmediyse null.</summary>
    public Task<Privacy.DataControllerView?> GetDataControllerAsync(Guid customerId, CancellationToken ct = default)
        => Privacy.DataControllerProfiles.ReadAsync(_db, customerId, ct);

    /// <summary>Sayfanın bildirdiği veri sorumlusu sürümü bu yayıncıda var mı (karar 24: yalnız varsa kayda yazılır).</summary>
    public Task<bool> DataControllerVersionExistsAsync(Guid customerId, int version, CancellationToken ct = default)
        => Privacy.DataControllerProfiles.VersionExistsAsync(_db, customerId, version, ct);

    /// <summary>
    /// Bu form SMS onayı toplayabilir mi? Kutu bunu okur, böylece görünürlük
    /// ile toplayıcının davranışı aynı sorgudan beslenir: ikisi ayrı yazılırsa
    /// biri değişip diğeri kalır ve "kutu var, onay yok" yalanı geri döner.
    /// Yalnız <see cref="NetgsmAccountStatus.Verified"/> sayılır — marka ancak
    /// doğrulanmış hesaptan çözülür.
    /// </summary>
    public async Task<bool> IsSmsConsentEnabledAsync(Guid configId, CancellationToken ct = default)
    {
        var config = await _db.IntakeFormConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == configId, ct);
        if (config is null) return false;

        var licenseId = await Controllers.Panel.PanelLicenseScope.ResolveAsync(
            _db, config.CustomerId, ct);
        if (licenseId is null) return false;

        return await _db.NetgsmAccounts.AsNoTracking().AnyAsync(
            a => a.LicenseId == licenseId && a.Status == NetgsmAccountStatus.Verified, ct);
    }

    /// <summary>
    /// Returns config only if (a) form IsActive AND (b) customer has an active license
    /// (RevokedAt null AND ExpiresAt &gt; now). Otherwise null — caller treats as 410 Gone.
    /// </summary>
    public async Task<IntakeFormConfig?> GetActiveBySlugAsync(string slug, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var config = await _db.IntakeFormConfigs
            .FirstOrDefaultAsync(c => c.Slug == slug && c.IsActive, ct);
        if (config is null) return null;

        var hasActiveLicense = await _db.Licenses
            .AnyAsync(l => l.CustomerId == config.CustomerId
                        && l.RevokedAt == null
                        && l.ExpiresAt > now, ct);
        return hasActiveLicense ? config : null;
    }

    /// <summary>Idempotent claim/update. Throws SlugAlreadyTakenException if slug used by another customer.</summary>
    /// <param name="instagramDmBotEnabled">null: bayrağa dokunma (yeni kayıt kapalı başlar). WPF bu
    /// alanı hiç yollamaz; eksik alanı false saymak her Kaydet'te "!kayıt → DM" botunu kapatıyordu.</param>
    public async Task<IntakeFormConfig> UpsertConfigAsync(
        Guid customerId, string slug, string whatsAppPhone, string? customTitle, bool isActive,
        bool? instagramDmBotEnabled = null,
        CancellationToken ct = default)
    {
        var conflict = await _db.IntakeFormConfigs
            .FirstOrDefaultAsync(c => c.Slug == slug && c.CustomerId != customerId, ct);
        if (conflict is not null) throw new SlugAlreadyTakenException(slug);

        var existing = await GetByCustomerAsync(customerId, ct);
        var now = DateTimeOffset.UtcNow;

        if (existing is null)
        {
            var created = new IntakeFormConfig
            {
                Id = Guid.NewGuid(),
                CustomerId = customerId,
                Slug = slug,
                WhatsAppPhone = whatsAppPhone,
                CustomTitle = customTitle,
                IsActive = isActive,
                InstagramDmBotEnabled = instagramDmBotEnabled ?? false,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.IntakeFormConfigs.Add(created);
            await _db.SaveChangesAsync(ct);
            return created;
        }

        existing.Slug = slug;
        existing.WhatsAppPhone = whatsAppPhone;
        existing.CustomTitle = customTitle;
        existing.IsActive = isActive;
        existing.InstagramDmBotEnabled = instagramDmBotEnabled ?? existing.InstagramDmBotEnabled;
        existing.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return existing;
    }

    // Phase 4f overload kept for backwards compatibility with existing tests.
    public Task<IntakeFormSubmission> SaveSubmissionAsync(
        Guid configId, string username, string fullName, string address,
        string? ipAddress, string? userAgent, CancellationToken ct = default)
        => SaveSubmissionAsync(configId, username, fullName, address, null, ipAddress, userAgent, ct);

    // Phase 4g overload — delegates to the full multi-platform overload.
    public Task<IntakeFormSubmission> SaveSubmissionAsync(
        Guid configId, string username, string fullName, string address,
        string? phone, string? ipAddress, string? userAgent, CancellationToken ct = default)
        => SaveSubmissionAsync(
            configId,
            youTubeUsername: null, instagramUsername: null,
            facebookUsername: null, tikTokUsername: null,
            legacyUsername: username, fullName: fullName, address: address, phone: phone,
            email: null, tckn: null, whatsAppConsent: false, smsConsent: false,
            ipAddress: ipAddress, userAgent: userAgent, ct: ct);

    /// <summary>Multi-platform gönderim: platform kullanıcı adları + email/TC +
    /// mesaj izinleri. <paramref name="legacyUsername"/> eski WPF sync'i için
    /// ilk dolu platform adına set edilir.
    ///
    /// <paramref name="kvkkTextVersion"/>: müşterinin okuduğunu onayladığı
    /// aydınlatma metninin sürümü (<see cref="KvkkNotice.TextVersion"/>).
    /// Onay ZAMANI burada, gönderim damgasıyla aynı okumadan yazılır — ikisi
    /// ayrı parametre olsaydı biri dolu diğeri boş bir satır mümkün olurdu.
    /// Onayın zorunluluğu formun kapısında (IntakeForm.cshtml.cs); bu
    /// metod yalnız kanıtı yazar.
    ///
    /// <paramref name="dataControllerVersion"/>: formda gösterilen veri
    /// sorumlusu bloğunun sürümü (KVKK m. 10/1-a ispatı, karar 24); çağıran
    /// doğrular.
    ///
    /// <paramref name="invoice"/>: "Fatura türü: Kurumsal" gönderiminin
    /// doğrulanmış fatura bilgisi (spec 2026-12-23 §7; kurallar
    /// <see cref="CompanyInvoiceRules"/>, çağıran doğrular). Null ise sekiz
    /// fatura kolonu boş kalır; doluysa vergi no TCKN gibi şifreli yazılır.
    ///
    /// Alınış adımı, kayıt ya da commit hata atarsa işlem geri alınır, istek
    /// kapsamındaki bağlamın izleyicisi temizlenir (çağıranın izlediği
    /// varlıklar da ayrılır) ve hata çağırana çıkar.</summary>
    public async Task<IntakeFormSubmission> SaveSubmissionAsync(
        Guid configId,
        string? youTubeUsername, string? instagramUsername,
        string? facebookUsername, string? tikTokUsername,
        string legacyUsername, string fullName, string address, string? phone,
        string? email, string? tckn, bool whatsAppConsent, bool smsConsent,
        string? ipAddress, string? userAgent, CancellationToken ct = default,
        string? youTubeChannelId = null,
        string? city = null, string? district = null,
        string? kvkkTextVersion = null,
        int? dataControllerVersion = null,
        CompanyInvoice? invoice = null)
    {
        var now = DateTimeOffset.UtcNow;
        var sub = new IntakeFormSubmission
        {
            Id = Guid.NewGuid(),
            IntakeFormConfigId = configId,
            Username = legacyUsername,
            YouTubeUsername = youTubeUsername,
            InstagramUsername = instagramUsername,
            FacebookUsername = facebookUsername,
            TikTokUsername = tikTokUsername,
            YouTubeChannelId = youTubeChannelId,
            FullName = fullName,
            Address = address,
            City = city,
            District = district,
            Phone = phone,
            Email = email,
            // Daralt adımı (2. sürüm/PR-0b): yazma artık ŞİFRELİ. Var olan düz
            // metin satırlar TcknBackfillJob tarafından arka planda şifrelenir;
            // okuma hâlâ her iki biçimi de çözüyor (bu akışta değişmedi). Form
            // sayfasının 11 hane/checksum doğrulaması artık bir çözme kâhini
            // koruması değil — Protect zaten her girdiyi şifreliyor — yalnız ek
            // bir savunma katmanı. Bkz. TcknProtector sınıf dokümanı.
            TcknProtected = _tckn.Protect(tckn),
            WhatsAppConsent = whatsAppConsent,
            SmsConsent = smsConsent,
            KvkkTextVersion = kvkkTextVersion,
            KvkkAcknowledgedAt = kvkkTextVersion is null ? null : now,
            DataControllerVersion = dataControllerVersion,
            // Şirket adına fatura: blok bütün yazılır ya da hiç yazılmaz. Vergi no TCKN ile aynı korumayla (ortak amaç).
            InvoiceTitle = invoice?.Title,
            InvoiceTaxNumberProtected = invoice is null ? null : _tckn.Protect(invoice.TaxNumber),
            InvoiceTaxOffice = invoice?.TaxOffice,
            InvoiceEInvoiceDeclared = invoice?.EInvoiceDeclared,
            InvoiceAddressSameAsShipping = invoice?.AddressSameAsShipping,
            InvoiceCity = invoice?.City,
            InvoiceDistrict = invoice?.District,
            InvoiceAddress = invoice?.Address,
            SubmittedAt = now,
            IpAddress = ipAddress,
            UserAgent = userAgent
        };
        _db.IntakeFormSubmissions.Add(sub);

        // Formun yapılandırması her gönderimde okunur: kiracı (CustomerId) hem
        // İYS kolunun hem takma ad adımının girdisi.
        var config = await _db.IntakeFormConfigs.FirstOrDefaultAsync(c => c.Id == configId, ct);

        // İYS onay boru hattı — aynı transaction. Onay yazılıp İYS kaydı
        // yazılmazsa o onay üç iş günü içinde bildirilemez ve hukuken geçersiz
        // olur. İşaretsiz kutu için ÇAĞIRMIYORUZ: 6563'e göre sessizlik ret
        // değildir, kişi önceki onayını geri çekmiş sayılmaz.
        if (smsConsent)
        {
            // Form müşteriye (CustomerId) bağlı, İYS markası lisansa. Aradaki
            // eşlemeyi panel tarafındaki mevcut çözümleyici yapıyor; müşterinin
            // aktif lisansı yoksa marka da yoktur ve collector "no-brand"
            // olayı yazıp satır açmaz — bu yol bilinçli olarak fail-closed.
            if (config is null)
                throw new InvalidOperationException($"Intake form config {configId} bulunamadı");

            var licenseId = await Controllers.Panel.PanelLicenseScope.ResolveAsync(
                _db, config.CustomerId, ct);

            await _iys.RecordAsync(
                licenseId ?? Guid.Empty, phone, consented: true, occurredAt: sub.SubmittedAt,
                sourceTable: "IntakeFormSubmission", sourceId: sub.Id,
                ip: ipAddress, userAgent: userAgent, ct: ct);
        }

        // Yazım düzeltmesinin takma adı (spec 2026-12-22 §9 #7) — aynı kayıt.
        // Eski yazımla gelen gönderim telefonu R'ninkine eşitse düzeltme
        // kaydının listesine girer (akış onu R'nin adıyla verir), dolu ve
        // farklıysa takma ada çakışma işareti düşer. Yapılandırma yoksa adım
        // atlanır. Adım takma adı okumadan önce yazımın anahtar kilidini
        // paylaşımlı alır ve kilit commit'e dek tutulur (düzeltme aynı kaynağı
        // özel alır): bu yüzden açık işlemde; işlem yalnız ilişkisel
        // sağlayıcıda açılır (InMemory'de kilit de yok).
        await using var transaction = config is not null && _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;
        try
        {
            if (config is not null)
                await _usernameFixForms.OnSubmissionAsync(sub, config.CustomerId, ct);

            await _db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
        }
        catch
        {
            // İşlem geri alınır (ör. anahtar kilidinin meşgul yolu, SalesCommandRejection). İstek kapsamındaki bağlam
            // reddedilen gönderimi ve İYS onayını izlemeye devam etmesin: aynı istekte sonradan yapılan bir kayıt onları
            // diske indirirdi.
            _db.ChangeTracker.Clear();
            throw;
        }
        return sub;
    }

    /// <summary>
    /// WPF'in artımlı çektiği kayıt akışı. İmleç <b>bileşik</b>
    /// (<paramref name="since"/> + <paramref name="sinceId"/>) ve kararlılık
    /// ufkunun altında; iki kuralın da gerekçesi
    /// <see cref="Sync.ReverseSyncCursor"/>'da yazılı.
    ///
    /// <para><b>Burada bedeli ne.</b> Bu uçtan atlanan satır bir müşteri
    /// KAYDIdır: yayıncı formu dolduran müşteriyi masaüstünde hiç görmez ve
    /// kendiliğinden onarılmaz, çünkü gönderim bir daha güncellenmiyor. Yalnız
    /// <c>SubmittedAt</c> üstünde koşan eski imleç iki yoldan satır kaybediyordu
    /// — aynı damgayı paylaşan satırların ortasından geçen sayfa sınırı ve
    /// damgasını okuduktan sonra geç commit eden gönderim.</para>
    ///
    /// <para><paramref name="sinceId"/> isteğe bağlı: sahadaki eski WPF
    /// kurulumları göndermiyor, o zaman imleçteki eşitlik kümesi yeniden gönderilir
    /// (istemci tarafı idempotent upsert — kayıp değil fazlalık).</para>
    /// </summary>
    public Task<List<IntakeFormSubmission>> GetSubmissionsSinceAsync(
        Guid customerId, DateTimeOffset since, Guid sinceId, int limit,
        CancellationToken ct = default)
    {
        var horizon = Sync.ReverseSyncCursor.Horizon();
        return _db.IntakeFormSubmissions
            .Where(s => s.Config.CustomerId == customerId
                        && s.SubmittedAt <= horizon
                        && (s.SubmittedAt > since
                            || (s.SubmittedAt == since && s.Id.CompareTo(sinceId) > 0)))
            .OrderBy(s => s.SubmittedAt).ThenBy(s => s.Id)
            .Take(limit)
            .ToListAsync(ct);
    }
}
