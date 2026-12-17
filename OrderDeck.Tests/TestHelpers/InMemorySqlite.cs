using System.Data;
using OrderDeck.Core.Storage;
using Microsoft.Data.Sqlite;

namespace OrderDeck.Tests.TestHelpers;

/// <summary>
/// Shared in-memory SQLite. Each instance owns one connection that stays open for the
/// life of the test (in-memory DBs disappear when the last connection closes).
/// </summary>
public sealed class InMemorySqlite : IDbConnectionFactory, System.IDisposable
{
    private readonly SqliteConnection _keepAlive;
    private readonly string _connectionString;

    public InMemorySqlite(string? databasePath = null)
    {
        var name = $"orderdeck-test-{System.Guid.NewGuid():N}";
        _connectionString = databasePath is null
            ? $"Data Source={name};Mode=Memory;Cache=Shared;Foreign Keys=true"
            : new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false, ForeignKeys = true }.ToString();
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();
        if (databasePath is not null)
        {
            using var command = _keepAlive.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL";
            command.ExecuteScalar();
        }
    }

    public IDbConnection Open()
    {
        WriteScopeGuard.AssertNoActiveScope("InMemorySqlite.Open");
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        // Üretimdeki SqliteConnectionFactory ile aynı: göç 035 tetikleyicileri
        // od_search_key/od_phone_key'i çağırıyor.
        SqliteSearchFunctions.Register(conn);
        return conn;
    }

    public void Dispose() => _keepAlive.Dispose();
}
