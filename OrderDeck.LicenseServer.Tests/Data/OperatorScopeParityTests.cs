using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit.Abstractions;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>
/// Y00: göç öncesi ön kontrol (<c>deploy/scripts/operator-scope-preflight.sql</c>) elemanın her işini hangi
/// lisansta yaptığını (eleman, işlem, iş lisansı) üçlüsüyle karşılaştırır. Rol ya da satır sayısı eşit kalsa da
/// yanlış lisansa kayan, tek lisansa inen ya da yabancı lisans kazanan kümeyi yakalamalıdır. Y02 ve Y31
/// <see cref="OperatorScopePreflight"/>'ı gerçek göç ve HTTP sonuçlarıyla kullanır.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OperatorScopeParityTests(SqlServerContainerFixture sql, ITestOutputHelper output)
{
    [Fact]
    public async Task CokLisans_EksilenVeEklenenIsiYakala()
    {
        // X şeması: Y02 genişletmesinden (OperatorSections) bir önceki göç.
        var connection = await sql.CreateDatabaseAsync();
        await using (var db = new LicenseDbContext(
                         new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connection).Options))
        {
            db.Database.IsSqlServer().Should().BeTrue();
            await db.GetService<IMigrator>().MigrateAsync(OperatorSectionsUpgrade.Migrations(db).Previous);
        }

        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        var seed = await OperatorScopeSeed.InsertAsync(conn);

        // X referansı kendiyle eşit; etkin olmayan bağdan erişim yok.
        var baseline = await OperatorScopePreflight.RunAsync(conn);
        output.WriteLine(string.Join(", ", baseline.Metrics.Select(m => $"{m.Key}={m.Value}")));
        baseline.Reference.Should().BeEquivalentTo(seed.ExpectedReference);
        baseline.Candidate.Should().BeEquivalentTo(baseline.Reference);
        baseline.Reference.Select(k => k.OperatorId).Should().NotIntersectWith(seed.InactiveOperators);
        baseline.Metrics.Should().Contain(new Dictionary<string, int>
        {
            ["rcsi-acik"] = 1,
            ["a-kaynagi"] = 0,
            ["hesap"] = 3,
            ["cok-lisansli-hesap"] = 2,
            ["eleman"] = 9,
            ["gecerli-staff"] = 2,
            ["gecerli-stock"] = 2,
            ["iptal-eleman"] = 1,
            ["bozuk-bag"] = 1,
            ["bilinmeyen-rol"] = 3,
            ["cok-lisansli-gecerli"] = 3,
            ["bagli-ilk-etkin-degil"] = 2,
            ["ilk-etkin-esit-tarih"] = 1,
            ["ilk-banka-esit-tarih"] = 0,
            ["x-satir"] = seed.ExpectedReference.Count,
            ["a-satir"] = seed.ExpectedReference.Count,
            ["gecerli-null-maske"] = 0,
            ["maske-esleme-hatasi"] = 0,
            ["eksilen"] = 0,
            ["eklenen"] = 0,
            ["etkin-olmayan-erisim"] = 0,
            ["yabanci-erisim"] = 0,
            ["durdur"] = 0,
        });

        // 1) Aynı sayıda lisans, yanlış lisans: L2'deki stok elemanının kataloğu L1'e kayar. Rol ve satır
        //    sayısı aynı kalır.
        var wrong = await OperatorScopePreflight.RunAsync(conn, c => ExecAsync(c,
            "UPDATE #AScope SET LicenseId = @to WHERE OperatorId = @op AND Operation = 'catalog'",
            ("@op", seed.StockOnL2), ("@to", seed.L1)));
        wrong.Candidate.Should().HaveCount(wrong.Reference.Count);
        AssertDiff(wrong, missing: 1, extra: 1);

        // 2) Hesabın bütün işleri L1'e iner.
        var collapsed = await OperatorScopePreflight.RunAsync(conn, c => ExecAsync(c,
            """
            SELECT DISTINCT a.OperatorId, a.Operation INTO #Collapse
            FROM #AScope a JOIN #Opr o ON o.OperatorId = a.OperatorId WHERE o.AccountId = @account;
            DELETE a FROM #AScope a JOIN #Opr o ON o.OperatorId = a.OperatorId WHERE o.AccountId = @account;
            INSERT INTO #AScope (OperatorId, Operation, LicenseId) SELECT OperatorId, Operation, @to FROM #Collapse;
            """,
            ("@account", seed.Account), ("@to", seed.L1)));
        AssertDiff(collapsed, missing: 18, extra: 3);

        // 3) Yabancı hesabın lisansı eklenir.
        var foreign = await OperatorScopePreflight.RunAsync(conn, c => ExecAsync(c,
            "INSERT INTO #AScope (OperatorId, Operation, LicenseId) VALUES (@op, 'orders', @foreign)",
            ("@op", seed.StaffOnL1), ("@foreign", seed.ForeignLicense)));
        AssertDiff(foreign, missing: 0, extra: 1);
        foreign.Metrics["yabanci-erisim"].Should().Be(1);

        // 4) İptal edilmiş elemana iş açılır.
        var revoked = await OperatorScopePreflight.RunAsync(conn, c => ExecAsync(c,
            "INSERT INTO #AScope (OperatorId, Operation, LicenseId) VALUES (@op, 'orders', @to)",
            ("@op", seed.RevokedOperator), ("@to", seed.L1)));
        AssertDiff(revoked, missing: 0, extra: 1);
        revoked.Metrics["etkin-olmayan-erisim"].Should().Be(1);
    }

    /// <summary>
    /// Genişletmeden sonra betik A kümesini rolden değil, kayıtlı <c>OperatorUsers.SectionMask</c>'tan kurar.
    /// Doldurma hatası (stok elemanına 511), unutulan satır (null) ve işlem üretmeyen sapma (iade biti
    /// eksik 255) <c>#AScope</c>'a elle dokunmadan durdurmalı. Sütun ve ilk doldurma gerçek Y02 göçüyle
    /// (<c>OperatorSections</c>) gelir: veri X şemasına yazılır, sonra yalnız hedef göç uygulanır.
    /// </summary>
    [Fact]
    public async Task GenisletilmisSema_KayitliMaskeyiOkur()
    {
        var connection = await sql.CreateDatabaseAsync();
        await using var db = new LicenseDbContext(
            new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connection).Options);
        db.Database.IsSqlServer().Should().BeTrue();
        var migrator = db.GetService<IMigrator>();
        var (previous, target) = OperatorSectionsUpgrade.Migrations(db);
        await migrator.MigrateAsync(previous);

        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync();
        var seed = await OperatorScopeSeed.InsertAsync(conn);

        // Eski şemada kaynak rol izdüşümüdür; fark yapısal olarak sıfırdır.
        var projected = await OperatorScopePreflight.RunAsync(conn);
        projected.Metrics["a-kaynagi"].Should().Be(0);
        projected.Metrics["durdur"].Should().Be(0);

        await migrator.MigrateAsync(target);

        // Göçün doldurması: kayıtlı maske X ile aynı kümeyi ve aynı bağları verir.
        var stored = await OperatorScopePreflight.RunAsync(conn);
        stored.Metrics["a-kaynagi"].Should().Be(1);
        stored.Reference.Should().BeEquivalentTo(projected.Reference);
        stored.Candidate.Should().BeEquivalentTo(seed.ExpectedReference);
        stored.Metrics.Should().Contain(new Dictionary<string, int>
        {
            ["gecerli-null-maske"] = 0,
            ["maske-esleme-hatasi"] = 0,
            ["eksilen"] = 0,
            ["eklenen"] = 0,
            ["durdur"] = 0,
        });

        // 1) Doldurma hatası: L2'deki stok elemanı 511 alır, hesap geneli işler eklenir.
        await SetMaskAsync(conn, seed.StockOnL2, 511);
        var widened = await OperatorScopePreflight.RunAsync(conn);
        widened.Metrics["eksilen"].Should().Be(0);
        widened.Metrics["eklenen"].Should().BeGreaterThan(0);
        widened.Metrics["maske-esleme-hatasi"].Should().Be(1);
        widened.Metrics["durdur"].Should().Be(1);
        await SetMaskAsync(conn, seed.StockOnL2, 12);

        // 2) Unutulan satır: null erişim vermez, personelin bütün işleri eksilir.
        await SetMaskAsync(conn, seed.StaffOnL1, null);
        var nulled = await OperatorScopePreflight.RunAsync(conn);
        nulled.Metrics["gecerli-null-maske"].Should().Be(1);
        nulled.Metrics["eksilen"].Should().Be(
            seed.ExpectedReference.Count(k => k.OperatorId == seed.StaffOnL1));
        nulled.Metrics["eklenen"].Should().Be(0);
        nulled.Metrics["durdur"].Should().Be(1);

        // 3) İşlem kataloğunda karşılığı olmayan bit (iade) eksik: küme farkı yok, eşleme sayacı durdurur.
        await SetMaskAsync(conn, seed.StaffOnL1, 255);
        var noReturns = await OperatorScopePreflight.RunAsync(conn);
        noReturns.Metrics["eksilen"].Should().Be(0);
        noReturns.Metrics["eklenen"].Should().Be(0);
        noReturns.Metrics["maske-esleme-hatasi"].Should().Be(1);
        noReturns.Metrics["durdur"].Should().Be(1);
    }

    private static async Task SetMaskAsync(SqlConnection conn, Guid operatorId, int? mask)
    {
        // Betik oturumda NOCOUNT açık bırakır; etkilenen satırı @@ROWCOUNT ile oku.
        await using var cmd = new SqlCommand(
            "UPDATE dbo.OperatorUsers SET SectionMask = @mask WHERE Id = @id; SELECT @@ROWCOUNT;", conn);
        cmd.Parameters.AddWithValue("@id", operatorId);
        cmd.Parameters.Add("@mask", System.Data.SqlDbType.Int).Value = (object?)mask ?? DBNull.Value;
        (await cmd.ExecuteScalarAsync()).Should().Be(1);
    }

    private static void AssertDiff(PreflightRun run, int missing, int extra)
    {
        run.Reference.Except(run.Candidate).Should().HaveCount(missing);
        run.Candidate.Except(run.Reference).Should().HaveCount(extra);
        run.Metrics["eksilen"].Should().Be(missing, "X'te olup A'da olmayan (eleman, işlem, lisans) sayısı");
        run.Metrics["eklenen"].Should().Be(extra, "A'da olup X'te olmayan (eleman, işlem, lisans) sayısı");
        run.Metrics["durdur"].Should().Be(1);
    }

    private static async Task ExecAsync(SqlConnection conn, string sqlText, params (string Name, Guid Value)[] args)
    {
        await using var cmd = new SqlCommand(sqlText, conn);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }
}

internal sealed record ScopeKey(Guid OperatorId, string Operation, Guid LicenseId);

internal sealed record PreflightRun(
    IReadOnlyDictionary<string, int> Metrics, IReadOnlySet<ScopeKey> Reference, IReadOnlySet<ScopeKey> Candidate);

/// <summary>
/// Ön kontrol betiğini prod'daki gibi tek oturumda, iki toplu işte koşar. <paramref name="alterCandidate"/>
/// iki toplu işin arasında A kümesini (<c>#AScope</c>) değiştirir. <c>SectionMask</c> sütunu varken betik A
/// kümesini kayıtlı maskeden kendisi kurar (<c>a-kaynagi</c> 1); Y02 göçten sonra bu yolu kullanır.
/// Kimlikler yalnız testin belleğinde okunur, betiğin çıktısı adettir.
/// </summary>
internal static class OperatorScopePreflight
{
    public const string ScriptPath = "deploy/scripts/operator-scope-preflight.sql";

    public static IReadOnlyList<string> Batches()
    {
        var text = File.ReadAllText(FindRepoFile(ScriptPath));
        var batches = Regex.Split(text, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .ToList();
        batches.Should().HaveCount(2, "betik yakalama ve karşılaştırma toplu işlerinden oluşur");
        return batches;
    }

    public static async Task<PreflightRun> RunAsync(SqlConnection conn, Func<SqlConnection, Task>? alterCandidate = null)
    {
        var batches = Batches();
        // Parametresiz komut düz toplu iş olarak gider: geçici tablolar oturumda kalır.
        await using (var build = new SqlCommand(batches[0], conn))
            await build.ExecuteNonQueryAsync();

        if (alterCandidate is not null)
            await alterCandidate(conn);

        var reference = await ReadAsync(conn, "SELECT OperatorId, Operation, LicenseId FROM #XScope");
        var candidate = await ReadAsync(conn, "SELECT OperatorId, Operation, LicenseId FROM #AScope");

        var metrics = new Dictionary<string, int>();
        await using (var compare = new SqlCommand(batches[1], conn))
        await using (var reader = await compare.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                metrics.Add(reader.GetString(0), reader.GetInt32(1));
        }

        return new PreflightRun(metrics, reference, candidate);
    }

    private static async Task<HashSet<ScopeKey>> ReadAsync(SqlConnection conn, string query)
    {
        var set = new HashSet<ScopeKey>();
        await using var cmd = new SqlCommand(query, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            set.Add(new ScopeKey(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2))).Should().BeTrue();
        return set;
    }

    /// <summary>Testler bin klasöründen koşuyor; repo kökünü yukarı yürüyerek buluyoruz.</summary>
    internal static string FindRepoFile(string relativePath)
    {
        var parts = relativePath.Split('/');
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, Path.Combine(parts));
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException(
            $"{relativePath} bulunamadı ({AppContext.BaseDirectory} klasöründen yukarı arandı). " +
            "Dosya taşındıysa bu testi güncelle; testi silme.");
    }
}

/// <summary>
/// Çok lisanslı hesap, yabancı hesap ve eşit tarihli ilk lisans. Yalnız eski (X) sütunlarıyla parametreli
/// eklenir: Y02 aynı veriyi göç öncesi şemaya da yazar.
/// <list type="bullet">
/// <item>Hesap A: L4 (en eski, süresi bitmiş), L1 (ilk etkin), L2, L3 (ilk banka lisansı). L1'de personel,
/// L2'de stok elemanı; iptal edilmiş personel (L1), süresi bitmiş bağ (L4), tarihsel <c>owner</c> satırı ve
/// birebir eşleşmeyen iki rol (<c>Staff</c>, sonda boşluklu <c>stock</c>) (L1).</item>
/// <item>Hesap F (yabancı): tek lisans, bir personel.</item>
/// <item>Hesap G: ilk etkin iki lisans aynı tarihte; stok elemanı üçüncü lisansta.</item>
/// </list>
/// </summary>
internal sealed record OperatorScopeSeed(
    Guid Account, Guid L1, Guid L2, Guid L3, Guid L4, Guid ForeignLicense,
    Guid StaffOnL1, Guid StockOnL2, Guid RevokedOperator,
    IReadOnlyCollection<Guid> InactiveOperators, IReadOnlySet<ScopeKey> ExpectedReference)
{
    /// <param name="newId">Verilirse bütün kimlikler ve üretilen metinler buradan alınır: aynı diziyi yeniden veren
    /// kaynakla iki veritabanına birebir aynı veri yazılır (Y31'in X ve A kopyaları).</param>
    /// <param name="at">Verilirse "şimdi" yerine kullanılır.</param>
    public static async Task<OperatorScopeSeed> InsertAsync(
        SqlConnection conn, Func<Guid>? newId = null, DateTimeOffset? at = null)
    {
        newId ??= Guid.NewGuid;
        var now = at ?? DateTimeOffset.UtcNow;
        var t0 = now.AddDays(-30);
        var future = now.AddYears(1);

        var account = await CustomerAsync(conn, now, newId);
        var l4 = await LicenseAsync(conn, account, t0.AddDays(-1), now.AddDays(-1), bank: false, newId);
        var l1 = await LicenseAsync(conn, account, t0, future, bank: false, newId);
        var l2 = await LicenseAsync(conn, account, t0.AddDays(1), future, bank: false, newId);
        var l3 = await LicenseAsync(conn, account, t0.AddDays(2), future, bank: true, newId);

        var staff = await OperatorAsync(conn, l1, "staff", now, revoked: false, newId);
        var stock = await OperatorAsync(conn, l2, "stock", now, revoked: false, newId);
        var revoked = await OperatorAsync(conn, l1, "staff", now, revoked: true, newId);
        var expiredBinding = await OperatorAsync(conn, l4, "staff", now, revoked: false, newId);
        var ownerRow = await OperatorAsync(conn, l1, "owner", now, revoked: false, newId);
        // S05 rolü birebir karşılaştırır; SQL'in harf duyarsız harmanlaması ve sondaki boşluk eşitliği geçerli saymamalı.
        var caseRole = await OperatorAsync(conn, l1, "Staff", now, revoked: false, newId);
        var paddedRole = await OperatorAsync(conn, l1, "stock ", now, revoked: false, newId);

        var foreignAccount = await CustomerAsync(conn, now, newId);
        var lf = await LicenseAsync(conn, foreignAccount, t0, future, bank: false, newId);
        var foreignStaff = await OperatorAsync(conn, lf, "staff", now, revoked: false, newId);

        var tiedAccount = await CustomerAsync(conn, now, newId);
        await LicenseAsync(conn, tiedAccount, t0, future, bank: false, newId);
        await LicenseAsync(conn, tiedAccount, t0, future, bank: false, newId);
        var g3 = await LicenseAsync(conn, tiedAccount, t0.AddDays(1), future, bank: false, newId);
        var tiedStock = await OperatorAsync(conn, g3, "stock", now, revoked: false, newId);

        var expected = new HashSet<ScopeKey>();
        void Add(Guid op, string operation, params Guid[] licenses)
        {
            foreach (var license in licenses) expected.Add(new ScopeKey(op, operation, license));
        }

        Guid[] all = [l1, l2, l3, l4];
        // L1'deki personel L2 siparişini ve L3 dekontunu görür; havale L3'te, WhatsApp ve yeni duyuru L1'de.
        Add(staff, "payments.receipts", all);
        Add(staff, "payments.bank", l3);
        Add(staff, "orders", all);
        Add(staff, "catalog", l1);
        Add(staff, "stock", l1);
        Add(staff, "customers", all);
        Add(staff, "whatsapp", l1);
        Add(staff, "announcements.new", l1);
        Add(staff, "announcements.existing", all);
        Add(staff, "reports", all);
        // L2'deki stok elemanının kataloğu ve stoğu L2'de kalır.
        Add(stock, "catalog", l2);
        Add(stock, "stock", l2);
        // Yabancı hesabın banka lisansı yok.
        foreach (var operation in new[]
                 {
                     "payments.receipts", "orders", "catalog", "stock", "customers", "whatsapp",
                     "announcements.new", "announcements.existing", "reports",
                 })
            Add(foreignStaff, operation, lf);
        Add(tiedStock, "catalog", g3);
        Add(tiedStock, "stock", g3);

        return new OperatorScopeSeed(
            account, l1, l2, l3, l4, lf, staff, stock, revoked,
            [revoked, expiredBinding, ownerRow, caseRole, paddedRole], expected);
    }

    internal static async Task<Guid> CustomerAsync(SqlConnection conn, DateTimeOffset now, Func<Guid>? newId = null)
    {
        newId ??= Guid.NewGuid;
        var id = newId();
        await using var cmd = new SqlCommand(
            """
            INSERT INTO Customers (Id, Email, Name, PasswordHash, AuthVersion, CreatedAt, Unsubscribed)
            VALUES (@id, @email, @name, @hash, 0, @now, 0)
            """, conn);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@email", $"{newId():N}@example.test");
        cmd.Parameters.AddWithValue("@name", newId().ToString("N"));
        cmd.Parameters.AddWithValue("@hash", $"hash-{newId():N}");
        cmd.Parameters.AddWithValue("@now", now);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    internal static async Task<Guid> LicenseAsync(
        SqlConnection conn, Guid customerId, DateTimeOffset issuedAt, DateTimeOffset expiresAt, bool bank,
        Func<Guid>? newId = null)
    {
        newId ??= Guid.NewGuid;
        var id = newId();
        await using var cmd = new SqlCommand(
            """
            INSERT INTO Licenses (Id, LicenseKey, CustomerId, SkuCode, ActivationSlots, IssuedAt, ExpiresAt,
                                  ShopperAppEnabled, SalesSyncMode, BankQuestionsEnabled, BankAutoApproveEnabled,
                                  BankQuestionsSince)
            VALUES (@id, @key, @customer, 'STD', 1, @issued, @expires, 0, 0, 0, 0, @bankSince)
            """, conn);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@key", $"key-{newId():N}");
        cmd.Parameters.AddWithValue("@customer", customerId);
        cmd.Parameters.AddWithValue("@issued", issuedAt);
        cmd.Parameters.AddWithValue("@expires", expiresAt);
        cmd.Parameters.AddWithValue("@bankSince", bank ? (object)issuedAt : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    internal static async Task<Guid> OperatorAsync(
        SqlConnection conn, Guid licenseId, string role, DateTimeOffset now, bool revoked,
        Func<Guid>? newId = null)
    {
        newId ??= Guid.NewGuid;
        var id = newId();
        await using var cmd = new SqlCommand(
            """
            INSERT INTO OperatorUsers (Id, LicenseId, Email, Name, PasswordHash, Role, CreatedAt, RevokedAt)
            VALUES (@id, @license, @email, @name, @hash, @role, @now, @revoked)
            """, conn);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@license", licenseId);
        cmd.Parameters.AddWithValue("@email", $"{newId():N}@example.test");
        cmd.Parameters.AddWithValue("@name", newId().ToString("N"));
        cmd.Parameters.AddWithValue("@hash", $"hash-{newId():N}");
        cmd.Parameters.AddWithValue("@role", role);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@revoked", revoked ? (object)now : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }
}
