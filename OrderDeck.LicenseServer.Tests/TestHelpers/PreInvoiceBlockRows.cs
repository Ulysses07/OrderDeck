using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Fatura bloğu göçü (<c>CustomerInvoiceBlock</c>) öncesi şemanın <c>WpfCustomerProjections</c> satırları. Güncel EF
/// modeli bu tabloya bloğun dokuz sütununu da taşır; o sütunların olmadığı eski şemaya güncel modelle yazmak ya da tam
/// varlık okumak kırılır (<see cref="PreOrderReturnsRows"/> ile aynı durum). Burada yalnız blok öncesinde var olan
/// sütunlar yazılır ve okunur: eski imajın yazdığı ve okuduğu satırla aynı. Bu küme <c>CustomerProjectionFullSync</c>'ten
/// fatura bloğuna dek değişmedi; aradaki her şemada geçerlidir.
/// </summary>
internal static class PreInvoiceBlockRows
{
    /// <summary>Projeksiyonu blok öncesi sütunlarla ekler. <c>ChangeSeq</c> motorundur; <c>IdentityKey</c> varlığınkidir
    /// (kullanıcı adından türer, EF'in yazdığı değerle aynı).</summary>
    public static Task<int> InsertProjectionAsync(LicenseDbContext db, WpfCustomerProjection p) =>
        db.Database.ExecuteSqlAsync(Insert(p));

    /// <summary>Eşzamanlı sürüm: satırları izleyip sonra kaydeden tohumlayıcılar için.</summary>
    public static int InsertProjection(LicenseDbContext db, WpfCustomerProjection p) => db.Database.ExecuteSql(Insert(p));

    /// <summary>
    /// Tam varlık okuması, izlenmez: blok öncesi sütunlar veritabanının değeriyle (kimlik anahtarı ve <c>ChangeSeq</c>
    /// dahil), bu şemada olmayan blok sütunları boş. Sorgu süzgeci (kopyalar gizli) geçerlidir; üstüne sorgu kurulabilir.
    /// </summary>
    public static IQueryable<WpfCustomerProjection> Projections(LicenseDbContext db) => db.WpfCustomerProjections.FromSql($"""
        SELECT p.*,
               CAST(NULL AS nvarchar(200)) AS [InvoiceTitle], CAST(NULL AS nvarchar(512)) AS [InvoiceTaxNumberProtected],
               CAST(NULL AS nvarchar(100)) AS [InvoiceTaxOffice], CAST(NULL AS bit) AS [InvoiceEInvoiceDeclared],
               CAST(NULL AS bit) AS [InvoiceAddressSameAsShipping], CAST(NULL AS nvarchar(64)) AS [InvoiceCity],
               CAST(NULL AS nvarchar(64)) AS [InvoiceDistrict], CAST(NULL AS nvarchar(500)) AS [InvoiceAddress],
               CAST(NULL AS datetimeoffset) AS [InvoiceChangedAt]
        FROM [WpfCustomerProjections] AS p
        """).AsNoTracking();

    private static FormattableString Insert(WpfCustomerProjection p) => $"""
        INSERT INTO [WpfCustomerProjections] ([Id], [LicenseId], [Platform], [Username], [IdentityKey],
                                              [FullName], [FullNameChangedAt], [DisplayName], [DisplayNameChangedAt],
                                              [GroupId], [GroupIdChangedAt], [Address], [City], [District],
                                              [AddressChangedAt], [RecipientPaysActive], [RecipientPaysChangedAt],
                                              [Phone], [PhoneChangedAt], [Email], [EmailChangedAt], [Tckn],
                                              [TcknChangedAt], [WhatsAppConsent], [WhatsAppConsentChangedAt],
                                              [SmsConsent], [SmsConsentChangedAt], [IsBlacklisted], [BlacklistReason],
                                              [BlacklistedAt], [BlacklistChangedAt], [Notes], [NotesChangedAt],
                                              [UpdatedAt], [MergedIntoId], [CreatedByShopper], [PurgedAt])
        VALUES ({p.Id}, {p.LicenseId}, {p.Platform}, {p.Username}, {p.IdentityKey},
                {p.FullName}, {p.FullNameChangedAt}, {p.DisplayName}, {p.DisplayNameChangedAt},
                {p.GroupId}, {p.GroupIdChangedAt}, {p.Address}, {p.City}, {p.District},
                {p.AddressChangedAt}, {p.RecipientPaysActive}, {p.RecipientPaysChangedAt},
                {p.Phone}, {p.PhoneChangedAt}, {p.Email}, {p.EmailChangedAt}, {p.TcknProtected},
                {p.TcknChangedAt}, {p.WhatsAppConsent}, {p.WhatsAppConsentChangedAt},
                {p.SmsConsent}, {p.SmsConsentChangedAt}, {p.IsBlacklisted}, {p.BlacklistReason},
                {p.BlacklistedAt}, {p.BlacklistChangedAt}, {p.Notes}, {p.NotesChangedAt},
                {p.UpdatedAt}, {p.MergedIntoId}, {p.CreatedByShopper}, {p.PurgedAt})
        """;
}
