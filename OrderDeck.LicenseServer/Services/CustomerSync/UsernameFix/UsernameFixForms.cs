using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>Bir yazıma eşleşen form gönderimi (spec 2026-12-22 §9 #7, §13): Id, telefon ve gönderim anı; kişisel veri
/// taşınmaz, telefon yalnız <see cref="UsernameFixForms.Classify"/>'ın karşılaştırması içindir.</summary>
public sealed record FormMatch(Guid Id, string? Phone, DateTimeOffset SubmittedAt);

/// <summary>
/// Bir gönderimin akıştaki ad yeniden yazımı (spec 2026-12-22 §9 #6): gönderimin <paramref name="Platform"/> alanı T'nin
/// anahtarını (<paramref name="WrongIdentityKey"/>) taşıyorsa yanıtta R'nin güncel adıyla (<paramref name="RealUsername"/>)
/// değişir. Düzeltme kaydından okunur (<see cref="UsernameFixForms.RewritesAsync"/>), uygulanışı
/// <see cref="UsernameFixForms.NamesOf"/>'tur.
/// </summary>
public sealed record FormNameRewrite(string Platform, string WrongIdentityKey, string RealUsername);

/// <summary>Akış yanıtındaki bir gönderimin altı ad alanı (<see cref="UsernameFixForms.NamesOf"/>); gönderimin kendi
/// alanlarıyla aynı anlamda.</summary>
public sealed record FormNames(
    string Username, string? YouTubeUsername, string? InstagramUsername, string? FacebookUsername, string? TikTokUsername,
    string? YouTubeChannelId);

/// <summary>
/// Yazım düzeltmenin form gönderimleri (spec 2026-12-22 §9 #6–#7, §13): bir yazıma eşleşen gönderimler ve telefonlarına göre
/// ayrımları. Önizleme farklı telefonlu gönderimleri sayar, uygulama (plan Görev 7) aynı ayrımla düzeltme kaydının gönderim
/// listesini kurar ve çakışmayı işaretler. Form alınırken yeni gönderim aynı kuralla listeye girer ya da takma adı işaretler
/// (<see cref="OnSubmissionAsync"/>); masaüstüne giden akış listedeki gönderimlerin adını R'nin adıyla verir
/// (<see cref="RewritesAsync"/>, <see cref="NamesOf"/>). Eşleşme kimlik anahtarıyla bellekte yapılır: <c>IdentityKeyOf</c>
/// SQL'e çevrilmez (spec §20). Kayıtlı gönderim hiç değiştirilmez (KVKK kanıtı); yeniden yazım yalnız yanıttadır.
///
/// <para><b>Eşleşmenin tek kuralı</b> <c><see cref="HandleKeyOf"/>(<see cref="FieldOf"/>(…)) == anahtar</c>'dır: masaüstünün
/// formu müşteriye bağlarken uyguladığı sıra (alan → tanıtıcı → kimlik anahtarı). Form akışı yeniden yazımı ve alınış da
/// alanı bu anahtarla tanır; ham alanın <c>IdentityKeyOf</c>'u kullanılmaz (eski "@"lı gönderim T'ye bağlı olduğu hâlde
/// eşleşmezdi).</para>
/// </summary>
public sealed class UsernameFixForms(LicenseDbContext db, UsernameAliasReader aliases)
{
    /// <summary>Formun platform alanları (<see cref="FieldOf"/>'un tanıdıkları).</summary>
    private static readonly string[] FormPlatforms = ["instagram", "facebook", "tiktok", "youtube"];

    private static readonly ILookup<Guid, FormNameRewrite> NoRewrites =
        Array.Empty<FormNameRewrite>().ToLookup(_ => Guid.Empty);

    /// <summary>
    /// Gönderimin <paramref name="platform"/> alanı (harf duyarsız), ham hâliyle: <c>instagram</c>, <c>facebook</c>,
    /// <c>tiktok</c> kendi alanı; <c>youtube</c>'da kanal kimliği (<c>YouTubeChannelId</c>) doluysa o, değilse tanıtıcı
    /// (<c>YouTubeUsername</c>). Masaüstü formu bu sırayla uygular (<c>IntakeFormSyncService.ApplySubmission</c>). Başka
    /// platformda ve boş alanda null. Eşleşme için <see cref="HandleKeyOf"/> ile anahtara çevrilir.
    /// Eski tek <c>Username</c> alanına bakılmaz: platform alanı olmayan eski gönderim (2026-07-20 öncesi) masaüstünde "form"
    /// platformlu satır açar; o satırların formları bilinçli olarak kapsam dışıdır (eşleşme hep boştur).
    /// </summary>
    public static string? FieldOf(IntakeFormSubmission s, string platform)
    {
        var field = platform.Trim().ToLowerInvariant() switch
        {
            "instagram" => s.InstagramUsername,
            "facebook" => s.FacebookUsername,
            "tiktok" => s.TikTokUsername,
            "youtube" => string.IsNullOrWhiteSpace(s.YouTubeChannelId) ? s.YouTubeUsername : s.YouTubeChannelId,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(field) ? null : field;
    }

    /// <summary>
    /// Formdaki bir platform tanıtıcısının kimlik anahtarı, masaüstünün sırasıyla: kırp, baştaki '@'leri at, yine kırp
    /// (masaüstü <c>CustomerIdentity.IntakeHandleOf</c>'un birebir kopyası; sunucu Core'a başvurmaz, biri değişirse öbürü de),
    /// sonra <see cref="WpfCustomerProjection.IdentityKeyOf"/>. Geriye tanıtıcı kalmazsa (boş ya da yalnız "@") null: masaüstü
    /// o kimliği atlar. Neden: form sayfası alanı 2026-08-02'ye dek yalnız kırparak sakladı (o tarihten beri
    /// <c>HandleValidator.Normalize</c>); "@ornekhesap" yazılmış eski gönderim masaüstünde "ornekhesap" satırına bağlıdır.
    /// Masaüstü aramasının yerel duruma bağlı yedekleri (Instagram/TikTok/Facebook'ta eski "@ad" yazımlı satır, YouTube'da
    /// görünen adıyla bulunan kanal satırı) burada uygulanmaz: satırın anahtarı olduğu gibi karşılaştırılır.
    /// </summary>
    public static string? HandleKeyOf(string? handle)
    {
        var bare = (handle ?? "").Trim().TrimStart('@').Trim();
        return bare.Length == 0 ? null : WpfCustomerProjection.IdentityKeyOf(bare);
    }

    /// <summary>
    /// Lisansın kiracısının (formlar kiracı başınadır) <paramref name="platform"/> alanı <paramref name="identityKey"/>'e
    /// eşleşen gönderimleri: <see cref="HandleKeyOf"/>(<see cref="FieldOf"/>) ordinal eşit. SQL yalnız Id, telefon, gönderim
    /// anı, platform alanları ve eski <c>Username</c>'i okur; o platformun alanı boş gönderim SQL'de elenir. Gönderim anı
    /// sırasıyla. Bilinmeyen lisans ya da platformda boş.
    /// </summary>
    public async Task<IReadOnlyList<FormMatch>> MatchingAsync(
        Guid licenseId, string platform, string identityKey, CancellationToken ct)
    {
        var tenant = await db.Licenses.AsNoTracking()
            .Where(l => l.Id == licenseId)
            .Select(l => (Guid?)l.CustomerId)
            .FirstOrDefaultAsync(ct);
        if (tenant is null) return [];

        var ofTenant = db.IntakeFormSubmissions.AsNoTracking().Where(s => s.Config.CustomerId == tenant.Value);
        var forms = platform.Trim().ToLowerInvariant() switch
        {
            "instagram" => ofTenant.Where(s => s.InstagramUsername != null),
            "facebook" => ofTenant.Where(s => s.FacebookUsername != null),
            "tiktok" => ofTenant.Where(s => s.TikTokUsername != null),
            "youtube" => ofTenant.Where(s => s.YouTubeChannelId != null || s.YouTubeUsername != null),
            _ => null,
        };
        if (forms is null) return [];

        var rows = await forms
            .OrderBy(s => s.SubmittedAt).ThenBy(s => s.Id)
            .Select(s => new IntakeFormSubmission
            {
                Id = s.Id,
                Username = s.Username,
                Phone = s.Phone,
                SubmittedAt = s.SubmittedAt,
                InstagramUsername = s.InstagramUsername,
                FacebookUsername = s.FacebookUsername,
                TikTokUsername = s.TikTokUsername,
                YouTubeUsername = s.YouTubeUsername,
                YouTubeChannelId = s.YouTubeChannelId,
            })
            .ToListAsync(ct);
        return rows
            .Where(s => HandleKeyOf(FieldOf(s, platform)) is { } key
                && string.Equals(key, identityKey, StringComparison.Ordinal))
            .Select(s => new FormMatch(s.Id, s.Phone, s.SubmittedAt))
            .ToList();
    }

    /// <summary>
    /// Eşleşen gönderimlerin telefonla ayrımı (spec §13, §9 #7; <see cref="UsernameFixPhone"/>): <c>Listed</c> telefonu boş
    /// ya da T'ninkine ya da R'ninkine eşit olanlar (aynı kişinin formları; düzeltme kaydının gönderim listesine girer),
    /// <c>Conflicting</c> telefonu dolu ve ikisine de eşit olmayanlar (eski yazımla başka biri olabilir; takma adın çakışma
    /// işaretine gider). Telefon <see cref="UsernameFixPhone.KeyOf"/> boşsa boş sayılır. Girdinin sırası korunur.
    /// </summary>
    public static (IReadOnlyList<Guid> Listed, IReadOnlyList<FormMatch> Conflicting) Classify(
        IReadOnlyList<FormMatch> matches, string? wrongPhone, string? realPhone)
    {
        var listed = new List<Guid>();
        var conflicting = new List<FormMatch>();
        foreach (var match in matches)
        {
            if (UsernameFixPhone.KeyOf(match.Phone) is null
                || UsernameFixPhone.Same(match.Phone, wrongPhone)
                || UsernameFixPhone.Same(match.Phone, realPhone))
                listed.Add(match.Id);
            else
                conflicting.Add(match);
        }
        return (listed, conflicting);
    }

    /// <summary>
    /// Akışın yeniden yazımları (spec §9 #6): verilen gönderimlerden düzeltme kayıtlarının gönderim listesinde olanların her
    /// biri için kaydın T'sinin platformu ve anahtarı (<c>IdentityKeyOf(T.Username)</c>; kopya adını ve anahtarını korur)
    /// ile R'nin GÜNCEL asıl kaydının adı. R başka bir kayda birleştiyse o kayıt sayılır; kopyalar birleştirmede
    /// düzleştirildiği için tek adım yeter (takma ad okuyucusunun <c>OfTargetsAsync</c>'iyle aynı kural). Takma ad satırına
    /// bakmaz (Kaldır listeyi durdurmaz), telefon karşılaştırmaz (liste alınış anında kuruldu), R silinmişse de çalışır
    /// (silme kullanıcı adını bırakır). Sayfa başına tek sorgu; boş girdide sorgu yok. Bir gönderimin birden çok yeniden
    /// yazımı kayıt anı sırasıyladır.
    /// </summary>
    public async Task<ILookup<Guid, FormNameRewrite>> RewritesAsync(
        IReadOnlyCollection<Guid> submissionIds, CancellationToken ct)
    {
        if (submissionIds.Count == 0) return NoRewrites;
        var ids = submissionIds.Distinct().ToList();
        var projections = db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking();

        var rows = await (
                from listed in db.CustomerUsernameFixSubmissions.AsNoTracking()
                where ids.Contains(listed.IntakeFormSubmissionId)
                join record in db.CustomerUsernameFixRecords.AsNoTracking() on listed.FixRecordId equals record.Id
                join wrong in projections
                    on new { record.LicenseId, Id = record.WrongCustomerId } equals new { wrong.LicenseId, wrong.Id }
                join real in projections
                    on new { record.LicenseId, Id = record.RealCustomerId } equals new { real.LicenseId, real.Id }
                join canonical in projections
                    on new { real.LicenseId, Id = real.MergedIntoId ?? real.Id } equals new { canonical.LicenseId, canonical.Id }
                orderby record.At, record.Id
                select new
                {
                    listed.IntakeFormSubmissionId, wrong.Platform, WrongUsername = wrong.Username,
                    RealUsername = canonical.Username,
                })
            .ToListAsync(ct);
        return rows.ToLookup(
            r => r.IntakeFormSubmissionId,
            r => new FormNameRewrite(r.Platform, WpfCustomerProjection.IdentityKeyOf(r.WrongUsername), r.RealUsername));
    }

    /// <summary>
    /// Gönderimin akıştaki adları (spec §9 #6, Review Focus 3): bir yeniden yazım yalnız gönderimin o platformdaki alanı
    /// (<see cref="FieldOf"/>) T'nin anahtarını taşıyorsa uygulanır (<see cref="HandleKeyOf"/>); o zaman yalnız o alan ve
    /// aynı anahtarı taşıyorsa eski <c>Username</c> R'nin adını alır. Öbür platformların alanları ve başka adı taşıyan eski
    /// <c>Username</c> aynen kalır; tutmayan yeniden yazımda gönderimin kendi adları döner. YouTube'da R kanal kimlikliyse
    /// (<c>UC</c> + 22 karakter, <see cref="CustomerHandle.IsYouTubeChannelId"/>) kanal kimliği alanı R'nin adını alır ve
    /// tanıtıcı boşalır; değilse kanal kimliği boşalır, tanıtıcı R'nin adını alır (masaüstü kanal kimliği doluysa onunla
    /// bağlar). Karşılaştırmalar gönderimin kayıtlı değerleriyledir; bir alanı ilk tutan yeniden yazım belirler. Varlık
    /// değişmez.
    /// </summary>
    public static FormNames NamesOf(IntakeFormSubmission submission, IEnumerable<FormNameRewrite> rewrites)
    {
        var names = new FormNames(
            submission.Username, submission.YouTubeUsername, submission.InstagramUsername, submission.FacebookUsername,
            submission.TikTokUsername, submission.YouTubeChannelId);
        var rewritten = new HashSet<string>(StringComparer.Ordinal);
        var usernameRewritten = false;
        foreach (var rewrite in rewrites)
        {
            var platform = rewrite.Platform.Trim().ToLowerInvariant();
            if (rewritten.Contains(platform) || !Carries(FieldOf(submission, platform), rewrite.WrongIdentityKey)) continue;
            rewritten.Add(platform);

            var real = rewrite.RealUsername;
            names = platform switch
            {
                "instagram" => names with { InstagramUsername = real },
                "facebook" => names with { FacebookUsername = real },
                "tiktok" => names with { TikTokUsername = real },
                "youtube" when CustomerHandle.IsYouTubeChannelId(platform, real) =>
                    names with { YouTubeChannelId = real, YouTubeUsername = null },
                "youtube" => names with { YouTubeChannelId = null, YouTubeUsername = real },
                _ => names,
            };
            if (!usernameRewritten && Carries(submission.Username, rewrite.WrongIdentityKey))
            {
                names = names with { Username = real };
                usernameRewritten = true;
            }
        }
        return names;
    }

    /// <summary>
    /// Form alınırken takma ad adımı (spec §9 #7; S5 kural 2–3): <c>IntakeFormService.SaveSubmissionAsync</c>'in
    /// kaydından önce, aynı kayıtta yazılacak değişiklikleri izleyiciye ekler, kendisi kaydetmez. Gönderimin platform
    /// alanlarının anahtarları (<see cref="HandleKeyOf"/>(<see cref="FieldOf"/>)) kiracının her lisansında bir kez,
    /// kaldırılmamış takma adlarda aranır (<see cref="UsernameAliasReader.FindActiveAsync"/>). Eşleşen her takma ad için:
    /// gönderimin telefonu R'nin (takma adın güncel asıl kaydının) telefonuna eşitse (<see cref="UsernameFixPhone.Same"/>)
    /// gönderim T'nin düzeltme kaydının listesine girer; dolu ve farklıysa (R'nin telefonu boşken de) takma ada yalnız
    /// alınış anı ve gönderim Id'si yazılır, kişisel veri yazılmaz; boşsa ikisi de yapılmaz. Kaldırılmış takma ad hiçbirini
    /// yapmaz.
    /// </summary>
    public async Task OnSubmissionAsync(IntakeFormSubmission submission, Guid tenantCustomerId, CancellationToken ct)
    {
        var keys = FormPlatforms
            .Select(platform => (Platform: platform, IdentityKey: HandleKeyOf(FieldOf(submission, platform))))
            .Where(k => k.IdentityKey is not null)
            .Select(k => (k.Platform, IdentityKey: k.IdentityKey!))
            .ToList();
        if (keys.Count == 0) return;

        var licenseIds = await db.Licenses.AsNoTracking()
            .Where(l => l.CustomerId == tenantCustomerId)
            .Select(l => l.Id)
            .ToListAsync(ct);
        var phoneFilled = UsernameFixPhone.KeyOf(submission.Phone) is not null;
        var listedFor = new HashSet<(Guid LicenseId, Guid WrongId)>();
        var conflicting = new List<Guid>();
        foreach (var licenseId in licenseIds)
            foreach (var hit in (await aliases.FindActiveAsync(licenseId, keys, ct)).Values)
            {
                if (UsernameFixPhone.Same(submission.Phone, hit.TargetPhone)) listedFor.Add((licenseId, hit.SourceCustomerId));
                else if (phoneFilled) conflicting.Add(hit.AliasId);
            }

        if (listedFor.Count > 0)
        {
            var listedLicenses = listedFor.Select(l => l.LicenseId).Distinct().ToList();
            var wrongIds = listedFor.Select(l => l.WrongId).Distinct().ToList();
            var records = await db.CustomerUsernameFixRecords.AsNoTracking()
                .Where(r => listedLicenses.Contains(r.LicenseId) && wrongIds.Contains(r.WrongCustomerId))
                .Select(r => new { r.Id, r.LicenseId, r.WrongCustomerId })
                .ToListAsync(ct);
            foreach (var record in records.Where(r => listedFor.Contains((r.LicenseId, r.WrongCustomerId))))
                db.CustomerUsernameFixSubmissions.Add(new CustomerUsernameFixSubmission
                {
                    FixRecordId = record.Id, IntakeFormSubmissionId = submission.Id,
                });
        }

        if (conflicting.Count > 0)
            foreach (var alias in await db.CustomerUsernameAliases.Where(a => conflicting.Contains(a.Id)).ToListAsync(ct))
            {
                alias.ConflictSeenAt = submission.SubmittedAt;
                alias.ConflictSubmissionId = submission.Id;
            }
    }

    /// <summary>Alan <paramref name="identityKey"/>'i taşıyor mu: <see cref="HandleKeyOf"/>'u dolu ve ordinal eşit.</summary>
    private static bool Carries(string? field, string identityKey) =>
        HandleKeyOf(field) is { } key && string.Equals(key, identityKey, StringComparison.Ordinal);
}
