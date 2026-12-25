using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.Core.Storage;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Sıfırdan kurulan bir veritabanında gömülü göç script'lerinin tamamı
/// koşmalı. Geliştirici makinesinde veritabanı zaten göç etmiş olduğu için
/// bu yol yerelde hiç sınanmıyordu; kırık bir göç ancak CI'da ya da sahada
/// yeni kurulumda ortaya çıkıyordu.
/// </summary>
public sealed class FreshDatabaseMigrationTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), $"orderdeck-fresh-{Guid.NewGuid():N}");

    public FreshDatabaseMigrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void All_embedded_scripts_apply_to_an_empty_file()
    {
        var factory = new SqliteConnectionFactory(Path.Combine(_dir, "orderdeck.db"));

        new MigrationRunner(factory).Run();

        using var conn = factory.Open();
        var tables = conn.Query<string>(
            "SELECT name FROM sqlite_master WHERE type='table'").ToHashSet();

        tables.Should().Contain(new[] { "Customer", "Label", "Giveaway", "Payment" });
    }

    /// <summary>
    /// AppHost'un kaydının birebir aynısı. Konteynerden çözülen runner gerçek
    /// script'lerle koşmalı.
    ///
    /// Bunu ayrı bir test yapan olay: test dikişi olarak eklenen
    /// <c>IEnumerable</c> alan kurucuyu DI tercih etti — MS.DI hiçbir kayıt
    /// olmasa da <c>IEnumerable&lt;T&gt;</c>'yi boş koleksiyonla çözer. Göç
    /// sıfır script'le sessizce "başarılı" oldu, şema hiç kurulmadı. Doğrudan
    /// <c>new MigrationRunner(factory)</c> çağıran test bunu göremiyordu.
    /// </summary>
    [Fact]
    public void Runner_resolved_from_the_container_applies_the_real_scripts()
    {
        var dbPath = Path.Combine(_dir, "di.db");

        var services = new ServiceCollection();
        services.AddSingleton<IDbConnectionFactory>(_ => new SqliteConnectionFactory(dbPath));
        services.AddSingleton<MigrationRunner>();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<MigrationRunner>().Run();

        using var conn = provider.GetRequiredService<IDbConnectionFactory>().Open();
        conn.Query<string>("SELECT name FROM sqlite_master WHERE type='table'")
            .Should().Contain("Giveaway");
    }

    /// <summary>
    /// Göç 052 (plan 2026-12-18 W01) dolu bir veritabanında yalnız sütun ekler: yerel ve uzak oturum, etiket ve
    /// müşteri satırları aynen kalır, yeni yayın dışı günü bütün eski oturumlarda boştur.
    /// </summary>
    [Fact]
    public void Goc052_DoluVeritabani_SatirlarKorunur_GunBos()
    {
        var factory = new SqliteConnectionFactory(Path.Combine(_dir, "dolu.db"));
        new MigrationRunner(factory, EmbeddedMigrationScripts.UpTo(51)).Run();
        using (var c = factory.Open())
        {
            c.Execute(@"INSERT INTO Customer (Id, Platform, Username, FirstSeenAt, LastSeenAt, TotalLabelsPrinted, TotalAmount)
                        VALUES ('c1', 'tiktok', 'alici_ornek', 1, 1, 1, 150)");
            c.Execute(@"INSERT INTO StreamSession (Id, Title, StartedAt, EndedAt, Platforms, SyncedAt, Revision) VALUES
                        ('s-yerel', 'Kendi yayını', 100, 200, '[""tiktok""]', 210, 3),
                        ('s-acik', NULL, 300, NULL, '[]', NULL, 0)");
            c.Execute(@"INSERT INTO StreamSession (Id, Title, StartedAt, EndedAt, Platforms, SyncedAt, Origin, Authority,
                                                   OwnerMachineName, ReleasedAt) VALUES
                        ('s-uzak', 'Akşam yayını', 400, 500, '[""instagram""]', 510, 'remote', 'server', 'PC-B', 505)");
            c.Execute(@"INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Code, Price, AddedAt,
                                           PrintedAt, SyncedAt, StockSyncedAt) VALUES
                        ('l1', 's-yerel', 'c1', 'tiktok', 'alici_ornek', 'A1 aldım', 'A1', 150, 110, 120, 130, 130)");
        }
        IReadOnlyDictionary<string, IReadOnlyList<string>> columns;
        string before;
        using (var c = factory.Open())
        {
            columns = SchemaDigest.Columns(c);
            before = SchemaDigest.Of(c, columns);
        }

        new MigrationRunner(factory).Run();

        using var conn = factory.Open();
        conn.ExecuteScalar<int>("SELECT SchemaVersion FROM _meta WHERE Id = 1").Should().Be(55);
        SchemaDigest.Of(conn, columns).Should().Be(before, "yalnız ekleyici: var olan kolonların içeriği değişmez");
        conn.QuerySingle<(string Type, long NotNull)>(
                @"SELECT type, ""notnull"" FROM pragma_table_info('StreamSession') WHERE name = 'OffBroadcastDay'")
            .Should().Be(("TEXT", 0L));
        conn.ExecuteScalar<long>("SELECT COUNT(*) FROM StreamSession").Should().Be(3);
        conn.ExecuteScalar<long>("SELECT COUNT(*) FROM StreamSession WHERE OffBroadcastDay IS NOT NULL")
            .Should().Be(0, "göç gün uydurmaz");
    }
}
