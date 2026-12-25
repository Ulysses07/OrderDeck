using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Yayıncının bildirdiği SMS reddinin gerçek SQL Server'daki yarışları. InMemory tekil indeksi
/// uygulamadığı için ikisi de orada sahte yeşil yanardı:
/// <list type="bullet">
/// <item>Aynı isteğin tekrarı (yanıtı kaybolan isteği masaüstü kuyruğu yeniden gönderir) ilk
/// istek hâlâ sürerken gelirse ön denetimi ikisi de geçer — tek olayı indeks garanti eder.</item>
/// <item>İki bilgisayar aynı yeni numaraya aynı anda ret girerse ikisi de durum satırı açmaya
/// çalışır — ikincisi taze okumayla var olan satıra yazar.</item>
/// </list>
/// Yarış zamanlamayla değil sırayla kurulur: rakip istek, asıl isteğin kaydından HEMEN önce
/// baştan sona koşar.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class SmsRevocationRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private Factory _factory = null!;

    public SmsRevocationRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync() => _factory = new Factory(await _sql.CreateDatabaseAsync());

    public Task DisposeAsync()
    {
        _factory.Hook.Disarm();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private sealed class Factory : RelationalApiFactory
    {
        public Factory(string connectionString) : base(connectionString) { }

        public BeforeRevocationSave Hook { get; } = new();

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Hook);
    }

    /// <summary>Yalnız ret olayı ekleyen kayıtta, bir kez: kimlik doğrulama ya da kurulum yazımları
    /// kancayı tüketmesin. Rakibin kendi kaydı kancayı yeniden tetiklemez.</summary>
    private sealed class BeforeRevocationSave : SaveChangesInterceptor
    {
        private Func<Task>? _action;
        private int _running;

        public void Arm(Func<Task> action) => Volatile.Write(ref _action, action);

        public void Disarm() => Volatile.Write(ref _action, null);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var addsRevocation = eventData.Context?.ChangeTracker.Entries<IysConsentEvent>()
                .Any(e => e.State == EntityState.Added && e.Entity.SourceTable == "DesktopSmsRevocation") == true;
            if (!addsRevocation || Interlocked.CompareExchange(ref _running, 1, 0) != 0) return result;
            try
            {
                if (Interlocked.Exchange(ref _action, null) is { } action) await action();
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
            return result;
        }
    }

    private sealed record RevocationResponse(string Outcome);

    private async Task<(HttpClient Client, Guid LicenseId, string Brand)> SeedAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = $"LDK-RET-{Guid.NewGuid():N}",
            CustomerId = customerId,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        var brand = Random.Shared.Next(100000, 999999).ToString();
        db.Licenses.Add(license);
        db.NetgsmAccounts.Add(new NetgsmAccount
        {
            Id = Guid.NewGuid(),
            LicenseId = license.Id,
            // Abone numarası üretilir (sabit değer gerçek bir aboneye ait olabilir) ve kolon sınırına sığar.
            UserCode = Random.Shared.NextInt64(8_500_000_000, 8_599_999_999).ToString(),
            PasswordProtected = accounts.ProtectPassword($"pw-{Guid.NewGuid():N}"),
            Header = "ORDERDECK",
            BrandCode = brand,
            Status = NetgsmAccountStatus.Verified,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return (client, license.Id, brand);
    }

    private async Task<T> WithDbAsync<T>(Func<LicenseDbContext, Task<T>> read)
    {
        using var scope = _factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    private static string Url(Guid licenseId) => $"/api/v1/licenses/{licenseId}/sms-revocations";

    [Fact]
    public async Task Ayni_istek_ilki_surerken_tekrar_gelirse_tek_olay_yazilir()
    {
        var (client, licenseId, brand) = await SeedAsync();
        var phone = TestPhone.NewE164();
        var body = new { requestId = Guid.NewGuid(), phone };
        _factory.Hook.Arm(async () => (await client.PostAsJsonAsync(Url(licenseId), body)).EnsureSuccessStatusCode());

        var resp = await client.PostAsJsonAsync(Url(licenseId), body);

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await resp.Content.ReadFromJsonAsync<RevocationResponse>())!.Outcome.Should().Be("already-recorded");
        (await WithDbAsync(db => db.IysConsentEvents
                .CountAsync(e => e.LicenseId == licenseId && e.Recipient == phone)))
            .Should().Be(1);
        (await WithDbAsync(db => db.IysConsents.SingleAsync(c => c.BrandCode == brand && c.Recipient == phone)))
            .Status.Should().Be(IysConsentStatus.Ret);
    }

    [Fact]
    public async Task Iki_bilgisayardan_ayni_yeni_numaraya_eszamanli_ret_tek_satirda_birlesir()
    {
        var (client, licenseId, brand) = await SeedAsync();
        var phone = TestPhone.NewE164();
        _factory.Hook.Arm(async () => (await client.PostAsJsonAsync(
            Url(licenseId), new { requestId = Guid.NewGuid(), phone })).EnsureSuccessStatusCode());

        var resp = await client.PostAsJsonAsync(Url(licenseId), new { requestId = Guid.NewGuid(), phone });

        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        (await resp.Content.ReadFromJsonAsync<RevocationResponse>())!.Outcome.Should().Be("recorded");
        (await WithDbAsync(db => db.IysConsents.Where(c => c.BrandCode == brand && c.Recipient == phone).ToListAsync()))
            .Should().ContainSingle().Which.Status.Should().Be(IysConsentStatus.Ret);
        (await WithDbAsync(db => db.IysConsentEvents
                .CountAsync(e => e.LicenseId == licenseId && e.Recipient == phone)))
            .Should().Be(2, "iki ayrı beyan iki ayrı ispat olayıdır");
    }

    [Fact]
    public async Task Tekil_indeks_yalniz_masaustu_retlerini_kapsar()
    {
        var licenseId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        IysConsentEvent Event(string sourceTable) => new()
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            Recipient = TestPhone.NewE164(),
            OccurredAt = DateTimeOffset.UtcNow,
            EventType = IysConsentEventType.LocalRevoke,
            Status = IysConsentStatus.Ret,
            SourceTable = sourceTable,
            SourceId = sourceId,
        };

        // Uygulama profili kutuyu her kaydetmede yeniden yazar: aynı shopper için çok olay normal.
        await WithDbAsync(async db =>
        {
            db.IysConsentEvents.AddRange(Event("Shopper"), Event("Shopper"));
            return await db.SaveChangesAsync();
        });
        await WithDbAsync(async db =>
        {
            db.IysConsentEvents.Add(Event("DesktopSmsRevocation"));
            return await db.SaveChangesAsync();
        });

        var duplicate = () => WithDbAsync(async db =>
        {
            db.IysConsentEvents.Add(Event("DesktopSmsRevocation"));
            return await db.SaveChangesAsync();
        });

        await duplicate.Should().ThrowAsync<DbUpdateException>();
    }
}
