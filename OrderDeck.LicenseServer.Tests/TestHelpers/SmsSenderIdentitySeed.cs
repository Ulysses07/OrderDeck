using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Gönderici kimliği tohumlaması (m.8): kampanya testlerinin hesabına kimlik satırı ya da kampanya kopyası için hazır
/// kimlik satırı. Değerler her çağrıda üretilir (<see cref="TestTaxIds"/>, <see cref="TestPhone"/>); repo public.
/// </summary>
internal static class SmsSenderIdentitySeed
{
    /// <summary>Hesaba tacir kimliğini satır olarak doğrudan yazar (servisten geçmez) ve kullandığı değerleri döner.
    /// <paramref name="brandCode"/> beyan anındaki marka: hesabın markasından farklıysa kimlik yok sayılır.</summary>
    internal static async Task<SenderIdentityValues> AddAsync(LicenseDbContext db, Guid netgsmAccountId, string brandCode)
    {
        var values = NewTacir();
        db.SmsSenderIdentities.Add(new SmsSenderIdentity
        {
            NetgsmAccountId = netgsmAccountId,
            Kind = values.Kind,
            MersisNo = values.MersisNo,
            ContactPhone = values.ContactPhoneE164,
            BrandCode = brandCode,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return values;
    }

    /// <summary>Üretilmiş tacir değerleriyle SMS'e eklenen kimlik satırı
    /// (<see cref="SmsSenderIdentityRules.SmsLine"/>).</summary>
    internal static string NewLine() => SmsSenderIdentityRules.SmsLine(NewTacir());

    private static SenderIdentityValues NewTacir()
        => new(SmsSenderKind.Tacir, TestTaxIds.NewMersis(), null, null, null, TestPhone.NewE164());
}
