using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>Bir yazıma eşleşen form gönderimi (spec 2026-12-22 §9 #7, §13): Id, telefon ve gönderim anı; kişisel veri
/// taşınmaz, telefon yalnız <see cref="UsernameFixForms.Classify"/>'ın karşılaştırması içindir.</summary>
public sealed record FormMatch(Guid Id, string? Phone, DateTimeOffset SubmittedAt);

/// <summary>
/// Yazım düzeltmenin form gönderimleri (spec 2026-12-22 §9 #6–#7, §13): bir yazıma eşleşen gönderimler ve telefonlarına göre
/// ayrımları. Önizleme farklı telefonlu gönderimleri sayar, uygulama (plan Görev 7) aynı ayrımla düzeltme kaydının gönderim
/// listesini kurar ve çakışmayı işaretler. Eşleşme kimlik anahtarıyla bellekte yapılır: <c>IdentityKeyOf</c> SQL'e
/// çevrilmez (spec §20). Kayıtlı gönderim hiç değiştirilmez.
///
/// <para><b>Eşleşmenin tek kuralı</b> <c><see cref="HandleKeyOf"/>(<see cref="FieldOf"/>(…)) == anahtar</c>'dır: masaüstünün
/// formu müşteriye bağlarken uyguladığı sıra (alan → tanıtıcı → kimlik anahtarı). Form akışı yeniden yazımı (plan Görev 11)
/// da alanı bu anahtarla tanır; ham alanın <c>IdentityKeyOf</c>'u kullanılmaz (eski "@"lı gönderim T'ye bağlı olduğu hâlde
/// eşleşmezdi).</para>
/// </summary>
public sealed class UsernameFixForms(LicenseDbContext db)
{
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
}
