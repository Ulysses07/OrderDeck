using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Düşen kayıtların SQL Server hata numaraları (gerçek SQL Server testleri): <c>SaveChanges</c> bir veritabanı hatasıyla düşünce istisna
/// zincirindeki (iç istisnalar) ilk <see cref="SqlException"/>'ın numarası sıraya yazılır (2601/2627 tekil indeks, 547 yabancı anahtar,
/// 1205 kilitlenme kurbanı); SQL dışı hatada boş. Zincir yürünür: varsayılan yürütme stratejisi geçici hatayı (1205) sarar, olaya gelen
/// istisna <c>InvalidOperationException → DbUpdateException → SqlException</c> olur; sarılmayan numaralar
/// <c>DbUpdateException → SqlException</c> gelir. Yarışın kaybedeninin hangi kısıta çarptığını kanıtlar: 409 jetondan da tekil indeksten
/// de aynı gelir. Jeton çakışması (<c>DbUpdateConcurrencyException</c>) bu olaya uğramaz, onu <see cref="RaceSaveHook.ConcurrencyFailures"/>
/// sayar. Kancanın kurulduğu bütün bağlamların kayıtlarını toplar; boşken şeffaftır.
/// </summary>
public sealed class SaveFailureLog : SaveChangesInterceptor
{
    private readonly ConcurrentQueue<int?> _numbers = new();

    /// <summary>Düşen kayıtların numaraları, düşüş sırasıyla.</summary>
    public IReadOnlyList<int?> Numbers => _numbers.ToArray();

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        _numbers.Enqueue(SqlNumberOf(eventData.Exception));
        return Task.CompletedTask;
    }

    /// <summary>İstisna zincirindeki ilk <see cref="SqlException"/>'ın numarası; zincirde yoksa null.</summary>
    private static int? SqlNumberOf(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is SqlException sql)
                return sql.Number;
        return null;
    }
}
