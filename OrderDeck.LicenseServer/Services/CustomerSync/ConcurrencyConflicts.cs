using Microsoft.EntityFrameworkCore;

namespace OrderDeck.LicenseServer.Services.CustomerSync;

/// <summary>
/// Jeton çakışmasının (<see cref="DbUpdateConcurrencyException"/>) günlük biçimi, tek tanım: müşteri senkronunun itişi
/// (<c>LicensesWpfCustomersSyncController</c>) ve yazım düzeltmesi (<c>UsernameFixService</c>) çakışan varlıkları aynı
/// biçimde yazar.
/// </summary>
public static class ConcurrencyConflicts
{
    /// <summary>Çakışan varlıkların tür adları, virgülle ve birer kez; kişisel veri ve değer taşımaz.</summary>
    public static string EntityNamesOf(DbUpdateConcurrencyException ex) =>
        string.Join(",", ex.Entries.Select(e => e.Metadata.ClrType.Name).Distinct());
}
