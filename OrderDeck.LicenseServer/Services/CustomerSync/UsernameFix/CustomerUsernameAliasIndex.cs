using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Takma ad başına tek etkin kayıt kuralını veritabanına koyan süzgeçli tekil indeks (spec 2026-12-22 §9):
/// <c>(LicenseId, Platform, IdentityKey)</c>, yalnız kaldırılmamış satırlar. Ön koşul (<c>alias-exists</c>) iki
/// eşzamanlı düzeltmenin ikisine de "yok" diyebilir; yarışı bu indeks kapatır, kaybeden yazım 500 değil
/// <c>alias-exists</c> olur (<see cref="CustomerIdentityIndex"/> deseni).
/// </summary>
public static class CustomerUsernameAliasIndex
{
    public const string Name = "UX_CustomerUsernameAliases_Identity";

    /// <summary>Kaldırılmış satır anahtarı tutmaz: aynı yazım yeniden bağlanabilir.</summary>
    public const string Filter = "[RemovedAt] IS NULL";

    /// <summary>Kayıt bu indekse mi çarptı (SQL Server 2601/2627 ve iletide indeks adı). İleti tekil anahtarın
    /// DEĞERİNİ (kullanıcı adı) taşır — günlüğe yazılmaz.</summary>
    public static bool IsViolation(DbUpdateException ex)
        => ex.InnerException is SqlException sql && IsViolation(sql);

    /// <inheritdoc cref="IsViolation(DbUpdateException)"/>
    public static bool IsViolation(SqlException ex)
        => ex.Number is 2601 or 2627 && ex.Message.Contains(Name, StringComparison.Ordinal);
}
