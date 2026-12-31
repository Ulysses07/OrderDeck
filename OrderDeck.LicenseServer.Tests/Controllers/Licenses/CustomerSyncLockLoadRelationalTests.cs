using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;
using Xunit.Abstractions;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Müşteri kilidinin itişe maliyeti (yazım düzeltmesi spec 2026-12-22 §10 "Kabul ölçütü", §20; plan Görev 5 Step 5): 500
/// satırlık GÜNCELLEME partisi politika açık (ilk geçiş, paylaşımlı kilit, kilit altında ikinci geçiş, açık işlem) ve kapalı
/// (bugünkü yol: tek geçiş, açık işlem ve kilit yok) dönüşümlü koşulur; ısınmadan sonra 10'ar koşu. Ortancalar
/// <see cref="ITestOutputHelper"/>'a yazılır. Kabul: ortanca artış en çok 250 ms ve en çok %20; aşılırsa iş durur, sayılar
/// sahibe götürülür.
///
/// <para>Elle koşulur: makine gürültüsü CI'yı düşürmesin diye <c>ORDERDECK_RUN_LOAD=1</c> yokken hiçbir şey koşmadan döner
/// (veritabanı bile açılmaz). PowerShell: <c>$env:ORDERDECK_RUN_LOAD='1'; dotnet test ... --filter
/// "FullyQualifiedName~CustomerSyncLockLoad"</c>, sonra <c>Remove-Item Env:ORDERDECK_RUN_LOAD</c>. Testcontainers kullandığı
/// için canlı yayın sırasında ÇALIŞTIRILMAZ.</para>
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class CustomerSyncLockLoadRelationalTests
{
    private const string RunVariable = "ORDERDECK_RUN_LOAD";
    private const int BatchSize = 500;
    private const int Runs = 10;
    private const double MaxIncreaseMs = 250;
    private const double MaxIncreasePercent = 20;

    private readonly SqlServerContainerFixture _sql;
    private readonly ITestOutputHelper _output;

    public CustomerSyncLockLoadRelationalTests(SqlServerContainerFixture sql, ITestOutputHelper output)
    {
        _sql = sql;
        _output = output;
    }

    [Fact]
    public async Task Guncelleme_partisinde_kilidin_ortanca_artisi_butcede()
    {
        if (Environment.GetEnvironmentVariable(RunVariable) != "1")
        {
            _output.WriteLine($"{RunVariable}=1 yok: yük ölçümü koşmadı.");
            return;
        }

        var connectionString = await _sql.CreateDatabaseAsync();
        using var factory = new LoadFactory(connectionString);
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseId = await SeedLicenseAsync(connectionString, customerId);
        var url = $"/api/v1/licenses/{licenseId}/wpf-customers/sync";
        var ids = Enumerable.Range(0, BatchSize).Select(_ => Guid.NewGuid()).ToArray();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var round = 0;

        // Her parti bütün satırlara yeni damgalı ad yazar: her koşu gerçek bir 500 satırlık güncellemedir.
        object NextBatch()
        {
            round++;
            var at = DateTimeOffset.UtcNow;
            return new
            {
                customers = ids.Select((id, i) => new
                {
                    id, platform = "tiktok", username = $"y{i:D3}-{suffix}", fullName = $"Ad {i} {round}",
                    fullNameChangedAt = at, updatedAt = at, format = 2,
                }).ToArray(),
            };
        }

        async Task<double> PushAsync(bool locking)
        {
            factory.Policy = new CustomerSyncLockPolicy(locking);
            var batch = NextBatch();
            var clock = Stopwatch.StartNew();
            var resp = await client.PostAsJsonAsync(url, batch);
            clock.Stop();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
            return clock.Elapsed.TotalMilliseconds;
        }

        // Tohum: 500 yeni asıl kayıt (yalnız ekleyen parti, iki kipte de kilitsiz). Sonra iki kipte birer ısınma.
        await PushAsync(locking: true);
        await PushAsync(locking: true);
        await PushAsync(locking: false);

        var locked = new List<double>();
        var unlocked = new List<double>();
        for (var i = 0; i < Runs; i++)
        {
            // Sıra dönüşümlü: makinenin ısınması ve önbellekler bir kipe yazılmasın.
            if (i % 2 == 0)
            {
                locked.Add(await PushAsync(locking: true));
                unlocked.Add(await PushAsync(locking: false));
            }
            else
            {
                unlocked.Add(await PushAsync(locking: false));
                locked.Add(await PushAsync(locking: true));
            }
        }

        await using (var db = NewDb(connectionString))
        {
            (await db.WpfCustomerProjections.AsNoTracking().Where(p => p.LicenseId == licenseId)
                    .Select(p => p.FullName).ToListAsync())
                .Should().HaveCount(BatchSize).And.OnlyContain(name => name != null && name.EndsWith($" {round}"),
                    "her koşu 500 satırı gerçekten güncelledi");
        }

        var medianLocked = Median(locked);
        var medianUnlocked = Median(unlocked);
        var increase = medianLocked - medianUnlocked;
        var percent = increase / medianUnlocked * 100;
        _output.WriteLine(Invariant(
            $"Müşteri kilidi yük ölçümü: {BatchSize} satırlık güncelleme partisi, kip başına {Runs} koşu (dönüşümlü, ısınmadan sonra)"));
        _output.WriteLine(Invariant($"politika açık (kilitli) ortanca: {medianLocked:F1} ms; koşular: {Join(locked)}"));
        _output.WriteLine(Invariant($"politika kapalı (bugünkü yol) ortanca: {medianUnlocked:F1} ms; koşular: {Join(unlocked)}"));
        _output.WriteLine(Invariant(
            $"ortanca artış: {increase:F1} ms (%{percent:F1}); kabul: <= {MaxIncreaseMs} ms ve <= %{MaxIncreasePercent}"));

        (increase <= MaxIncreaseMs && percent <= MaxIncreasePercent).Should().BeTrue(Invariant(
            $"kabul (spec §10): ortanca artış <= {MaxIncreaseMs} ms ve <= %{MaxIncreasePercent}; ölçülen {increase:F1} ms, %{percent:F1}"));
    }

    private static double Median(IReadOnlyCollection<double> values)
    {
        var sorted = values.Order().ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private static string Join(IEnumerable<double> values) =>
        string.Join(", ", values.Select(v => v.ToString("F0", CultureInfo.InvariantCulture)));

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static LicenseDbContext NewDb(string connectionString) =>
        new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connectionString).Options);

    private static async Task<Guid> SeedLicenseAsync(string connectionString, Guid customerId)
    {
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            // LicenseKey HasMaxLength(40) — gerçek SQL'de tam Guid taşar.
            LicenseKey = "sync-load-" + Guid.NewGuid().ToString("N")[..12],
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = now,
            ExpiresAt = now.AddDays(30),
        };
        await using var db = NewDb(connectionString);
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    /// <summary>İlişkisel fabrika; itiş politikayı her istekte <see cref="Policy"/>'den alır (Program.cs'teki tek örneğin
    /// yerine): iki kip aynı host, aynı bağlantı havuzu ve aynı JIT durumuyla ölçülür.</summary>
    private sealed class LoadFactory(string connectionString) : RelationalApiFactory(connectionString)
    {
        public CustomerSyncLockPolicy Policy { get; set; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services => services.AddTransient(_ => Policy));
        }
    }
}
