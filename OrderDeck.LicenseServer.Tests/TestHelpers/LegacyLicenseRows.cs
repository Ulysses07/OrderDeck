using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Göç testlerinin hedeften önceki şemaya yazdığı <c>Licenses</c> ve <c>OperatorUsers</c> satırları. Güncel EF
/// modeli bu tablolara sonradan sütun ekler (ör. <c>OperatorSectionsEnabledAt</c>, <c>SectionMask</c>); güncel
/// modelle eski şemaya ekleme o sütunu da yazmaya çalışır ve kırılır. Burada yalnız ilk şemadan beri var olan
/// sütunlar parametreli yazılır; sonradan gelen NOT NULL sütunlar kendi DEFAULT değerini alır. Bu, eski imajın
/// yazdığı satırla aynıdır.
/// </summary>
internal static class LegacyLicenseRows
{
    public static Task InsertLicenseAsync(LicenseDbContext db, Guid id, Guid customerId, string licenseKey,
        DateTimeOffset issuedAt, DateTimeOffset expiresAt, string skuCode = "STD", int activationSlots = 1) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO [Licenses] ([Id], [LicenseKey], [CustomerId], [SkuCode], [ActivationSlots], [IssuedAt], [ExpiresAt])
            VALUES ({id}, {licenseKey}, {customerId}, {skuCode}, {activationSlots}, {issuedAt}, {expiresAt})
            """);

    /// <summary>Eşzamanlı sürüm: satırları izleyip sonra kaydeden tohumlayıcılar için.</summary>
    public static void InsertLicense(LicenseDbContext db, Guid id, Guid customerId, string licenseKey,
        DateTimeOffset issuedAt, DateTimeOffset expiresAt) =>
        db.Database.ExecuteSql($"""
            INSERT INTO [Licenses] ([Id], [LicenseKey], [CustomerId], [SkuCode], [ActivationSlots], [IssuedAt], [ExpiresAt])
            VALUES ({id}, {licenseKey}, {customerId}, {"STD"}, {1}, {issuedAt}, {expiresAt})
            """);

    public static Task InsertOperatorAsync(LicenseDbContext db, Guid id, Guid licenseId, string email, string name,
        string passwordHash, string role, DateTimeOffset createdAt, DateTimeOffset? revokedAt = null) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO [OperatorUsers] ([Id], [LicenseId], [Email], [Name], [PasswordHash], [Role], [CreatedAt], [RevokedAt])
            VALUES ({id}, {licenseId}, {email}, {name}, {passwordHash}, {role}, {createdAt}, {revokedAt})
            """);
}
