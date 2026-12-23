using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Senkron itişinin takma ad yedeği gerçek SQL Server'da (yazım düzeltmesi spec 2026-12-22 §9 #1, §10; plan Görev 9): takma
/// ad okuması deneme başınadır, kilit altındaki ikinci geçiş ve indeks ihlalinden sonraki yeniden deneme onu taze okur.
/// <list type="bullet">
/// <item>Eski yazımla yeni Id iten parti, T hâlâ asıl kayıtken ilk geçişte T'ye yazacaktı ve T'nin kilidinde bekler; bu
/// arada düzeltme T'yi R'nin kopyası yapıp takma adı yazar. Kilit altındaki geçiş takma ad kuralını uygular: telefon
/// R'ninkine eşitse R'ye kopya, değilse yeni asıl kayıt.</item>
/// <item>Telefonu farklı satır yeni asıl kayıt açarken eski yazımla başka bir asıl kayıt araya girerse kimlik indeksine
/// çarpar; yeniden deneme o asıl kaydı bulur ve satır ona katılır, R'ye değil (anahtarın asıl kaydı varken takma ada
/// bakılmaz).</item>
/// </list>
/// Düzeltmenin yerini testin kendi işleminde tuttuğu özel kilit ve elle yazdığı kopya + takma ad alır (düzeltme ucu ayrı
/// görevdir). Kapatma anahtarı kapalıyken. Testcontainers kullandığı için canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class WpfCustomersAliasPushRelationalTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private const string Platform = "instagram";
    private const string Real = "ornek_hesap";
    private const string Wrong = "ornekhesap";

    private readonly SqlServerContainerFixture _sql;
    private string _cs = null!;
    private RaceRelationalApiFactory _factory = null!;

    public WpfCustomersAliasPushRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
    {
        _cs = await _sql.CreateDatabaseAsync();
        _factory = new RaceRelationalApiFactory(_cs);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private sealed record RedirectBody(Guid Id, Guid CanonicalId);
    private sealed record SyncBody(int Synced, int RetroactiveMatches, List<RedirectBody> Redirects);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Kilitte_beklerken_T_kopya_olunca_itis_takma_ad_kuraliyla_yeniden_uygulanir(bool samePhone)
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var realPhone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: realPhone, phoneChangedAt: DateTimeOffset.UtcNow.AddDays(-1));
        var wrong = await SeedAsync(licenseId, Wrong);
        var row = Guid.NewGuid();
        var pushedPhone = samePhone ? realPhone : TestPhone.NewE164();
        var (pushedName, pushedAt) = ($"ad-{Guid.NewGuid():N}", DateTimeOffset.UtcNow);
        // Yeni bilgisayarın eski yazımlı satırı: telefonu ve adı damgalı. İlk geçiş anahtarın asıl kaydını (T) bulur, veriyi
        // ona yazacaktı.
        var item = new
        {
            id = row, platform = Platform, username = Wrong, phone = pushedPhone, phoneChangedAt = pushedAt,
            fullName = pushedName, fullNameChangedAt = pushedAt, updatedAt = pushedAt, format = 2,
        };
        Task<HttpResponseMessage> push;
        await using (var fix = await LockHolder.AcquireAsync(_cs, licenseId, [wrong]))
        {
            // Düzeltmenin yazımı itişten önce izleyicide hazırlanır (kaydedilmez): bekleyen görüldükten sonra yalnız kayıt ve
            // commit kalır, itişin 5 sn'lik bekleme sınırına yük altında da sığar.
            var t = await fix.Db.WpfCustomerProjections.SingleAsync(p => p.Id == wrong);
            t.ScrubPersonal();
            t.MergedIntoId = real;
            fix.Db.CustomerUsernameAliases.Add(Alias(t, real, tenantId));

            push = Task.Run(() => client.PostAsJsonAsync(SyncUrl(licenseId), Batch(item)));
            (await WaitsOnLockAsync(push)).Should().BeTrue("T'yi güncelleyen itiş T'nin müşteri kilidinde bekler");

            // Düzeltme kilidi tutarken T'yi R'nin kopyası yapar, takma adı yazar ve commit eder: kilit bırakılır.
            await fix.CommitAsync();
        }

        var body = await OkBodyAsync(await push.WaitAsync(WaitLimit));

        var created = await RowAsync(row);
        var storedReal = await RowAsync(real);
        if (samePhone)
        {
            body.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(row, real),
                "kilit altındaki geçiş taze okudu: anahtarın asıl kaydı yok, takma ad var, telefon R'ninkine eşit");
            created.MergedIntoId.Should().Be(real);
            created.Phone.Should().BeNull("kopya satırına kişisel veri yazılmaz");
            (storedReal.FullName, storedReal.PhoneChangedAt).Should().Be((pushedName, (DateTimeOffset?)pushedAt),
                "kilit altındaki ikinci geçiş R'ye yazdı ve commit etti: itişin adı ve telefon damgası R'de");
        }
        else
        {
            body.Redirects.Should().BeEmpty("telefon R'ninkinden farklı: takma ad uygulanmaz, olağan yeni asıl kayıt");
            created.MergedIntoId.Should().BeNull();
            created.Phone.Should().Be(pushedPhone);
            (created.FullName, storedReal.FullName).Should().Be((pushedName, (string?)null),
                "veri yeni asıl kayda indi, R'ye yazılmadı");
        }
        storedReal.Phone.Should().Be(realPhone);
        var copy = await RowAsync(wrong);
        copy.MergedIntoId.Should().Be(real);
        copy.Phone.Should().BeNull("ilk geçişin T'ye yazımı kaydedilmedi");
    }

    [Fact]
    public async Task Indekse_carpan_ekleme_taze_okumayla_o_asil_kayda_katilir()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var realPhone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: realPhone);
        var wrong = await SeedAsync(licenseId, Wrong);
        await FixAsync(tenantId, wrong, real);
        var row = Guid.NewGuid();
        var other = Guid.NewGuid();
        var pushedPhone = TestPhone.NewE164();
        var hookedOnInsert = false;
        // Telefon R'ninkinden farklı: takma ad uygulanmaz, itiş eski yazımla yeni asıl kayıt açar. Kaydından hemen
        // önce öbür bilgisayar aynı yazımla başka bir asıl kayıt açar (eski yazımlı gerçek hesap): ilk kayıt kimlik
        // indeksine çarpar.
        _factory.Hook.Once(async saving =>
        {
            hookedOnInsert = saving.ChangeTracker.Entries<WpfCustomerProjection>()
                .Any(e => e.State == EntityState.Added && e.Entity.Id == row && e.Entity.MergedIntoId == null);
            await SeedAsync(licenseId, Wrong, id: other);
        });

        var body = await OkBodyAsync(
            await client.PostAsJsonAsync(SyncUrl(licenseId), Batch(PhoneItem(row, Wrong, pushedPhone))));

        hookedOnInsert.Should().BeTrue("kanca itişin satırı asıl kayıt diye ekleyen ilk kaydında tetiklendi");
        body.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(row, other),
            "yeniden deneme taze okudu: anahtarın asıl kaydı var, satır ona katıldı, R'ye değil");
        (await RowAsync(row)).MergedIntoId.Should().Be(other);
        (await RowAsync(other)).Phone.Should().Be(pushedPhone, "veri o asıl kayda indi");
        (await RowAsync(real)).Phone.Should().Be(realPhone, "R'ye hiçbir şey yazılmadı");
    }

    // ── Yardımcılar ─────────────────────────────────────────────────────────────

    private static string SyncUrl(Guid licenseId) => $"/api/v1/licenses/{licenseId}/wpf-customers/sync";

    private static object Batch(params object[] items) => new { customers = items };

    /// <summary>Yayıncı bilgisayarının format 2 gönderimi: telefon damgalı (şimdi).</summary>
    private static object PhoneItem(Guid id, string username, string phone)
    {
        var t = DateTimeOffset.UtcNow;
        return new { id, platform = Platform, username, phone, phoneChangedAt = t, updatedAt = t, format = 2 };
    }

    private static async Task<SyncBody> OkBodyAsync(HttpResponseMessage resp)
    {
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<SyncBody>())!;
    }

    private LicenseDbContext NewDb() => new(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(_cs).Options);

    /// <summary>Oturum açmış yayıncı, kiracı Id'si ve lisansı. Fabrikanın ilk isteği veritabanını göçlerle kurar. Kapatma
    /// anahtarı kapalıdır: takma ad bakışı ondan bağımsızdır (spec §9).</summary>
    private async Task<(HttpClient Client, Guid TenantId, Guid LicenseId)> SetupAsync()
    {
        var (client, tenantId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        _factory.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("takma ad yolları anahtar kapalıyken sınanır");
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = tenantId,
            // LicenseKey HasMaxLength(40) — gerçek SQL'de tam Guid taşar.
            LicenseKey = "alias-push-" + Guid.NewGuid().ToString("N")[..12],
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
        };
        await using var db = NewDb();
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return (client, tenantId, license.Id);
    }

    /// <summary>"Başka bir bilgisayarın" gönderdiği asıl kayıt — kancasız, ayrı bir bağlamdan.</summary>
    private async Task<Guid> SeedAsync(
        Guid licenseId, string username, string? phone = null, DateTimeOffset? phoneChangedAt = null, Guid? id = null)
    {
        var row = new WpfCustomerProjection
        {
            Id = id ?? Guid.NewGuid(), LicenseId = licenseId, Platform = Platform, Username = username, Phone = phone,
            PhoneChangedAt = phoneChangedAt, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1),
        };
        await using var db = NewDb();
        db.WpfCustomerProjections.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    /// <summary>Düzeltmenin satırlara bıraktığı sonuç, kilitsiz ayrı bir bağlamdan: T R'nin kopyası, yazımı R'ye takma
    /// ad.</summary>
    private async Task FixAsync(Guid tenantId, Guid wrong, Guid real)
    {
        await using var db = NewDb();
        var t = await db.WpfCustomerProjections.SingleAsync(p => p.Id == wrong);
        t.ScrubPersonal();
        t.MergedIntoId = real;
        db.CustomerUsernameAliases.Add(Alias(t, real, tenantId));
        await db.SaveChangesAsync();
    }

    private static CustomerUsernameAlias Alias(WpfCustomerProjection wrong, Guid real, Guid tenantId) => new()
    {
        Id = Guid.NewGuid(), LicenseId = wrong.LicenseId, Platform = wrong.Platform, Username = wrong.Username,
        SourceCustomerId = wrong.Id, TargetCustomerId = real, CreatedAt = DateTimeOffset.UtcNow,
        CreatedByCustomerId = tenantId,
    };

    private async Task<WpfCustomerProjection> RowAsync(Guid id)
    {
        await using var db = NewDb();
        // Kopyalar varsayılan sorgulardan gizli (A5b) — burada açıkça istenir.
        return await db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == id);
    }

    /// <summary>İtişin bir uygulama kilidinde beklediğini SQL Server'dan okur (<see cref="AppLockWaiterProbe"/>). İtiş
    /// beklemeden biterse hemen false; sabit süre varsayılmaz.</summary>
    private async Task<bool> WaitsOnLockAsync(Task push)
    {
        using var stop = new CancellationTokenSource();
        var probe = AppLockWaiterProbe.WaitForWaiterAsync(_cs, WaitLimit, stop.Token);
        if (await Task.WhenAny(probe, push) == probe) return await probe;
        stop.Cancel();
        try
        {
            await probe;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SqlException)
        {
            // Yoklama durduruldu; sonuç zaten belli.
        }
        return false;
    }

    /// <summary>
    /// Yazım düzeltmesinin yerine testin kendi işleminde tuttuğu ÖZEL müşteri kilidi, üretimdeki yardımcıyla
    /// (<see cref="SalesCommandLock.AcquireCustomersAsync"/>). Bağlam (<see cref="Db"/>) aynı işlemdedir;
    /// <see cref="CommitAsync"/> yazımı kaydedip commit eder, çıkış geri alır. İkisi de kilidi bırakır.
    /// </summary>
    private sealed class LockHolder : IAsyncDisposable
    {
        private readonly IDbContextTransaction _transaction;
        private bool _finished;

        private LockHolder(LicenseDbContext db, IDbContextTransaction transaction)
        {
            Db = db;
            _transaction = transaction;
        }

        public LicenseDbContext Db { get; }

        public static async Task<LockHolder> AcquireAsync(
            string connectionString, Guid licenseId, IReadOnlyCollection<Guid> customers)
        {
            var db = new LicenseDbContext(
                new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(connectionString).Options);
            var holder = new LockHolder(db, await db.Database.BeginTransactionAsync());
            try
            {
                await SalesCommandLock.AcquireCustomersAsync(db, licenseId, customers, TimeSpan.FromSeconds(5),
                    CancellationToken.None, SalesCommandLock.ExclusiveMode);
                return holder;
            }
            catch
            {
                await holder.DisposeAsync();
                throw;
            }
        }

        public async Task CommitAsync()
        {
            await Db.SaveChangesAsync();
            await _transaction.CommitAsync();
            _finished = true;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_finished) await _transaction.RollbackAsync();
            _finished = true;
            await _transaction.DisposeAsync();
            await Db.DisposeAsync();
        }
    }
}
