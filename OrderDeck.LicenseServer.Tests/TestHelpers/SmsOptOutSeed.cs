using System.Security.Cryptography;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Ret bağlantısı testlerinin ortak tohumlaması: lisans, (isteğe bağlı)
/// doğrulanmış Netgsm hesabı, kampanya + alıcı satırları, markada İYS onayı.
///
/// <para>Kodu ve başlığı test kendisi üretir, üretim kodundan
/// (<see cref="SmsOptOutLinks"/>) almaz: sayfa testleri kodun nasıl
/// üretildiğinden bağımsız kalsın. Telefon her zaman
/// <see cref="TestPhone.NewE164"/>; repo public.</para>
///
/// <para>Kampanya, açılışın yazdığı m.8 kopyalarıyla (ibare + kimlik satırı +
/// kopyanın markası = lisansın markası) doğar: gönderim işi kopyası boş ya da
/// markası hesabınkinden farklı kampanyayı göndermez, duraklatır.
/// <c>snapshot: false</c> bu işten önce açılmış, kopyasız kampanyayı kurar.</para>
/// </summary>
internal static class SmsOptOutSeed
{
    private const string Base62 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    internal static string NewCode() => RandomNumberGenerator.GetString(Base62, 8);

    /// <summary>9 karakter, Netgsm başlık sınırı (11) içinde; her çağrıda farklı.</summary>
    internal static string NewHeader() => "H" + RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZ", 8);

    internal sealed record SeededLicense(Guid LicenseId, Guid CustomerId, string BrandCode, string AccountHeader);

    internal static async Task<SeededLicense> LicenseAsync(
        LicenseDbContext db, NetgsmAccountService accounts, bool verifiedAccount = true)
    {
        var now = DateTimeOffset.UtcNow;
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"optout-{Guid.NewGuid():N}@example.com",
            EmailConfirmedAt = now,
            CreatedAt = now,
        };
        db.Customers.Add(customer);

        var license = new License
        {
            Id = Guid.NewGuid(),
            // Sütun sınırı 40: önek + 32 hane sığmalı (InMemory sınırı uygulamaz).
            LicenseKey = $"LDK-OO-{Guid.NewGuid():N}",
            CustomerId = customer.Id,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = now,
            ExpiresAt = now.AddDays(30),
        };
        db.Licenses.Add(license);

        var brandCode = Random.Shared.Next(100000, 999999).ToString();
        var header = NewHeader();
        if (verifiedAccount)
        {
            db.NetgsmAccounts.Add(new NetgsmAccount
            {
                Id = Guid.NewGuid(),
                LicenseId = license.Id,
                UserCode = $"user-{Guid.NewGuid():N}"[..32], // sütun sınırı 32
                PasswordProtected = accounts.ProtectPassword($"pw-{Guid.NewGuid():N}"),
                Header = header,
                BrandCode = brandCode,
                Status = NetgsmAccountStatus.Verified,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        await db.SaveChangesAsync();
        return new SeededLicense(license.Id, customer.Id, brandCode, header);
    }

    /// <summary>Tek alıcılı kampanya.</summary>
    internal static async Task<SmsCampaignRecipient> CampaignAsync(
        LicenseDbContext db, SeededLicense license, string phone,
        string? code = null, string status = "pending", string? senderHeader = null,
        string body = "Kampanya", string? identityLine = null, bool snapshot = true)
        => (await CampaignAsync(db, license, [(phone, code)], status, senderHeader, body, identityLine, snapshot))[0];

    /// <param name="identityLine">Kampanyaya kopyalanan kimlik satırı; null ise
    /// <see cref="SmsSenderIdentitySeed.NewLine"/> üretir.</param>
    /// <param name="snapshot">false: ibare, kimlik satırı ve marka kopyası boş —
    /// bu işten önce açılmış kampanya.</param>
    internal static async Task<IReadOnlyList<SmsCampaignRecipient>> CampaignAsync(
        LicenseDbContext db, SeededLicense license,
        IReadOnlyList<(string Phone, string? Code)> recipients,
        string status = "pending", string? senderHeader = null, string body = "Kampanya",
        string? identityLine = null, bool snapshot = true)
    {
        var now = DateTimeOffset.UtcNow;
        var campaign = new SmsCampaign
        {
            Id = Guid.NewGuid(),
            LicenseId = license.LicenseId,
            MessageBody = body,
            SegmentsPerMessage = 1,
            RecipientCount = recipients.Count,
            Status = "pending",
            SenderHeader = senderHeader,
            NatureLabel = snapshot ? CampaignSmsText.NatureLabel : null,
            SenderIdentityLine = snapshot ? identityLine ?? SmsSenderIdentitySeed.NewLine() : null,
            SenderBrandCode = snapshot ? license.BrandCode : null,
            CreatedByCustomerId = license.CustomerId,
            CreatedAt = now,
        };
        db.SmsCampaigns.Add(campaign);

        var rows = recipients.Select(r => new SmsCampaignRecipient
        {
            Id = Guid.NewGuid(),
            CampaignId = campaign.Id,
            Phone = r.Phone,
            Status = status,
            OptOutCode = r.Code,
            SentAt = status == "sent" ? now : null,
        }).ToList();
        db.SmsCampaignRecipients.AddRange(rows);

        await db.SaveChangesAsync();
        return rows;
    }

    /// <summary>Markada İYS satırı. <c>LastLocalEventAt</c> geçmişte: testteki
    /// RET daha yeni olay olsun (collector eski ya da eş zamanlı olayı yok sayar).</summary>
    internal static async Task ConsentAsync(
        LicenseDbContext db, string brandCode, string phone,
        IysConsentStatus status = IysConsentStatus.Onay,
        IysConsentStatus? verified = IysConsentStatus.Onay)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        db.IysConsents.Add(new IysConsent
        {
            Id = Guid.NewGuid(),
            BrandCode = brandCode,
            ChannelType = "MESAJ",
            RecipientType = "BIREYSEL",
            Recipient = phone,
            Status = status,
            LastVerifiedStatus = verified,
            LastVerifiedAt = verified is null ? null : at,
            PushState = IysPushState.Confirmed,
            ConsentDate = at,
            LastLocalEventAt = at,
            CreatedAt = at,
            UpdatedAt = at,
        });
        await db.SaveChangesAsync();
    }
}
