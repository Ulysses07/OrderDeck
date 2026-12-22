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
/// </summary>
public sealed class UsernameFixForms(LicenseDbContext db)
{
    /// <summary>
    /// Gönderimin <paramref name="platform"/> alanı (harf duyarsız): <c>instagram</c>, <c>facebook</c>, <c>tiktok</c> kendi
    /// alanı; <c>youtube</c>'da kanal kimliği (<c>YouTubeChannelId</c>) doluysa o, değilse tanıtıcı (<c>YouTubeUsername</c>).
    /// Masaüstü formu bu sırayla uygular (<c>IntakeFormSyncService.ApplySubmission</c>). Başka platformda ve boş alanda null.
    /// Eski tek <c>Username</c> alanına bakılmaz: platform alanı olmayan eski gönderim masaüstünde "form" satırı açar.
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
    /// Lisansın kiracısının (formlar kiracı başınadır) <paramref name="platform"/> alanı <paramref name="identityKey"/>'e
    /// eşleşen gönderimleri: <see cref="WpfCustomerProjection.IdentityKeyOf"/>(<see cref="FieldOf"/>) ordinal eşit. SQL yalnız
    /// Id, telefon, gönderim anı, platform alanları ve eski <c>Username</c>'i okur; o platformun alanı boş gönderim SQL'de
    /// elenir. Gönderim anı sırasıyla. Bilinmeyen lisans ya da platformda boş.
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
            .Where(s => FieldOf(s, platform) is { } field
                && string.Equals(WpfCustomerProjection.IdentityKeyOf(field), identityKey, StringComparison.Ordinal))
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
