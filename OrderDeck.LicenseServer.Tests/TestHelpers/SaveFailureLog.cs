using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Düşen kayıtların SQL Server hata numaraları (gerçek SQL Server testleri): <c>SaveChanges</c> bir veritabanı hatasıyla düşünce iç
/// <see cref="SqlException"/>'ın numarası sıraya yazılır (2601/2627 tekil indeks, 547 yabancı anahtar, 1205 kilitlenme kurbanı); SQL
/// dışı hatada boş. Yarışın kaybedeninin hangi kısıta çarptığını kanıtlar: 409 jetondan da tekil indeksten de aynı gelir. Jeton
/// çakışması (<c>DbUpdateConcurrencyException</c>) bu olaya uğramaz, onu <see cref="RaceSaveHook.ConcurrencyFailures"/> sayar.
/// Kancanın kurulduğu bütün bağlamların kayıtlarını toplar; boşken şeffaftır.
/// </summary>
public sealed class SaveFailureLog : SaveChangesInterceptor
{
    private readonly ConcurrentQueue<int?> _numbers = new();

    /// <summary>Düşen kayıtların numaraları, düşüş sırasıyla.</summary>
    public IReadOnlyList<int?> Numbers => _numbers.ToArray();

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        _numbers.Enqueue((eventData.Exception.InnerException as SqlException)?.Number);
        return Task.CompletedTask;
    }
}
