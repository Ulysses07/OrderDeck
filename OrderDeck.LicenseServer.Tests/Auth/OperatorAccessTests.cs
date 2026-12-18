using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Auth;

/// <summary>Compose anahtarı seçenek bölümünden türemeli; yeniden adlandırılırsa eşik sessizce bağlanmaz.</summary>
public sealed class OperatorPanelDeployTests
{
    [Fact]
    public void Compose_anahtari_secenek_bolumuyle_eslesir_bos_varsayilanli()
    {
        var compose = File.ReadAllText(
            OrderDeck.LicenseServer.Tests.Data.OperatorScopePreflight.FindRepoFile("deploy/docker-compose.yml"));
        var key = $"{OperatorPanelOptions.Section}__{nameof(OperatorPanelOptions.MinClientVersion)}";

        compose.Should().Contain($"      {key}: \"${{{key}:-}}\"");
        compose.Should().NotContain($"${{{key}:?", "eksik .env satırı config -q kapısını düşürmemeli");
    }
}

/// <summary>
/// Y03: sürüm kararı elemanın bağlı lisansından verilir, bölüm erişimi her istekte veritabanından okunur.
/// Kutucuklar yalnız bir lisansta açıkken o lisansın elemanı eski panelle giriş ve yenileme yapamaz; reddedilen
/// istek oturum, tüketim ve son giriş kaydına dokunmaz.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OperatorAccessTests(SqlServerContainerFixture sql)
{
    private const string Min = "3.4.0";
    private const string Header = "X-OrderDeck-Panel-Version";

    /// <summary>Eski panel sayılan başlık biçimleri: yok, boş, bozuk, çoklu, eşik altı, aynı numaralı ön sürüm.</summary>
    private static readonly string[] Stale = ["yok", "bos", "bozuk", "coklu", "esikAlti", "onSurum"];

    private static string[]? StaleHeader(string kind) => kind switch
    {
        "yok" => null,
        "bos" => [""],
        "bozuk" => ["panel"],
        "coklu" => [Min, Min],
        "esikAlti" => ["3.3.9"],
        "onSurum" => [Min + "-rc1"],
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Fact]
    public async Task EtkinLisans_BasliksizYenilemeTuketmez()
    {
        await using var factory = new PanelFactory(await sql.CreateDatabaseAsync(), Min);
        var seed = await SeedAsync(factory);
        await OpenAsync(factory, seed.L1);
        using var client = factory.CreateClient();

        // Giriş: geçerli kimlikle her eski biçim 409, son giriş ve oturum yok.
        foreach (var kind in Stale)
        {
            var resp = await OperatorLoginAsync(client, seed.OnL1, StaleHeader(kind));
            await ExpectUpdateRequiredAsync(resp, $"giriş · {kind}");
        }
        using (var scope = factory.Services.CreateScope())
        {
            var db = SqlDb(scope);
            (await db.OperatorUsers.Where(o => o.Id == seed.OnL1.Id).Select(o => o.LastLoginAt).SingleAsync())
                .Should().BeNull("sürüm reddi son girişi yazmamalı");
            (await db.OperatorRefreshSessions.CountAsync()).Should().Be(0);
            (await db.OperatorRefreshTokens.CountAsync()).Should().Be(0);
        }

        // Geçersiz kimlik sürümden önce gelir.
        (await OperatorLoginAsync(client, seed.OnL1 with { Password = $"wrong-{Guid.NewGuid():N}" }, null))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await RefreshAsync(client, $"raw-{Guid.NewGuid():N}", null))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Eşit ve sayısal olarak daha yüksek sürüm geçer (metin sırası "3.10.0" < "3.4.0" der).
        var first = await ReadLoginAsync(await OperatorLoginAsync(client, seed.OnL1, [Min]));
        (await ReadLoginAsync(await OperatorLoginAsync(client, seed.OnL1, ["3.10.0"]))).OperatorId.Should().Be(seed.OnL1.Id);
        var before = await SnapshotAsync(factory);
        before.Sessions.Should().Be(2);

        // Yenileme: her eski biçim 409, tüketim ve yeni satır yok.
        foreach (var kind in Stale)
        {
            var resp = await RefreshAsync(client, first.RefreshToken, StaleHeader(kind));
            await ExpectUpdateRequiredAsync(resp, $"yenileme · {kind}");
        }
        (await SnapshotAsync(factory)).Should().BeEquivalentTo(before, "sürüm reddi yenileme hakkını tüketmemeli");

        // Aynı değer güncel panelle bir kez çalışır.
        var next = await ReadLoginAsync(await RefreshAsync(client, first.RefreshToken, [Min]));
        next.RefreshToken.Should().NotBe(first.RefreshToken);
        (await RefreshAsync(client, first.RefreshToken, [Min])).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // Tüketilmiş değer eski panelle de 401: geçersiz oturum sürüm kararından önce gelir.
        (await RefreshAsync(client, first.RefreshToken, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var after = await SnapshotAsync(factory);
        after.Tokens.Should().Be(before.Tokens + 1);
        after.Consumed.Should().Be(before.Consumed + 1);

        // Açılmamış L2'nin elemanı ve sahip başlıksız çalışır.
        var onL2 = await ReadLoginAsync(await OperatorLoginAsync(client, seed.OnL2, null));
        (await ReadLoginAsync(await RefreshAsync(client, onL2.RefreshToken, null))).OperatorId.Should().Be(seed.OnL2.Id);
        var owner = await OwnerLoginAsync(client, seed);
        (await client.PostAsJsonAsync("/api/v1/auth/refresh", new { owner.RefreshToken }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        using var ownerRequest = new HttpRequestMessage(HttpMethod.Get, "/api/panel/categories");
        ownerRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner.Token);
        (await client.SendAsync(ownerRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AyniJeton_AyniRol_SonrakiIstekteYeniMaske()
    {
        var connection = await sql.CreateDatabaseAsync();
        await using var factory = new PanelFactory(connection, Min);
        var seed = await SeedAsync(factory);
        using var client = factory.CreateClient();
        var login = await ReadLoginAsync(await OperatorLoginAsync(client, seed.OnL1, null));
        // Başlık istemci iddiasıdır: sürüm şartını karşılasa da erişim vermez.
        string[] claim = ["99.0.0"];

        var access = await PanelReadAsync(factory, client, login.Token, claim);
        access.Should().Be(new PanelAccess(false, seed.CustomerId, seed.OnL1.Id, seed.L1, PanelSection.All, false));

        foreach (var mask in new[] { 2, 0, 12 })
        {
            await SetMaskAsync(factory, seed.OnL1.Id, mask);
            (await PanelReadAsync(factory, client, login.Token, claim)).Should().Be(
                access with { Sections = (PanelSection)mask }, $"maske {mask} bir sonraki istekte geçerli olmalı");
        }

        // Hesabın diğer lisansının açılması bağlı lisansı açmaz; bağlı lisans açılınca aynı jeton görür.
        await OpenAsync(factory, seed.L2);
        (await PanelReadAsync(factory, client, login.Token, claim)).SectionsEnabled.Should().BeFalse();
        await OpenAsync(factory, seed.L1);
        (await PanelReadAsync(factory, client, login.Token, claim)).Should().Be(
            access with { Sections = PanelSection.Catalog | PanelSection.Stock, SectionsEnabled = true });

        // Yenilemeden sonra da güncel seçim geçer: yeni jeton bölüm taşımaz, maske yine her istekte okunur.
        var renewed = await ReadLoginAsync(await RefreshAsync(client, login.RefreshToken, [Min]));
        (await PanelReadAsync(factory, client, renewed.Token, [Min])).Should().Be(
            access with { Sections = PanelSection.Catalog | PanelSection.Stock, SectionsEnabled = true });
        await SetMaskAsync(factory, seed.OnL1.Id, (int)PanelSection.Reports);
        (await PanelReadAsync(factory, client, renewed.Token, [Min])).Should().Be(
            access with { Sections = PanelSection.Reports, SectionsEnabled = true }, "yenilenmiş jeton da yeni maskeyi görür");
        (await PanelReadAsync(factory, client, login.Token, [Min])).Sections.Should().Be(PanelSection.Reports);
        await SetMaskAsync(factory, seed.OnL1.Id, (int)(PanelSection.Catalog | PanelSection.Stock));

        // Eski imajın eklediği null maske hiçbir bölüm açmaz.
        await SetMaskAsync(factory, seed.OnL1.Id, null);
        (await PanelReadAsync(factory, client, login.Token, claim)).Sections.Should().Be(PanelSection.None);

        // Rol sonucu belirlemez: stok rolündeki elemanın maskesi yalnız siparişse erişimi yalnız sipariştir. L1 açık:
        // Y08'den beri panel isteği de güncel sürüm ister.
        var stock = await ReadLoginAsync(await OperatorLoginAsync(client, seed.StockOnL1, [Min]));
        (await PanelReadAsync(factory, client, stock.Token, [Min])).Should().Be(
            new PanelAccess(false, seed.CustomerId, seed.StockOnL1.Id, seed.L1, PanelSection.Orders, true));

        // Tutarsız erişim: jetondaki rol veritabanındakiyle artık uyuşmuyor → 401, erişim verisi yazılmaz. Rol geri
        // dönünce aynı jeton yeniden geçer (aşağıdaki iptal sınaması rolden bağımsız kalsın).
        await SetRoleAsync(factory, seed.StockOnL1.Id, OperatorRoles.Staff);
        await ExpectRejectedAsync(factory, client, stock.Token);
        await SetRoleAsync(factory, seed.StockOnL1.Id, OperatorRoles.Stock);
        (await PanelReadAsync(factory, client, stock.Token, [Min])).Sections.Should().Be(PanelSection.Orders);

        // Sahip başlıksız, tam ve bağsız.
        var owner = await OwnerLoginAsync(client, seed);
        (await PanelReadAsync(factory, client, owner.Token, null)).Should().Be(
            new PanelAccess(true, seed.CustomerId, null, null, PanelSection.All, false));

        // İptal edilen eleman ve süresi biten lisans 401; erişim verisi yazılmaz.
        await using (var scope = factory.Services.CreateAsyncScope())
            await SqlDb(scope).OperatorUsers.Where(o => o.Id == seed.StockOnL1.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.RevokedAt, DateTimeOffset.UtcNow));
        await ExpectRejectedAsync(factory, client, stock.Token);
        await using (var scope = factory.Services.CreateAsyncScope())
            await SqlDb(scope).Licenses.Where(l => l.Id == seed.L1)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        await ExpectRejectedAsync(factory, client, login.Token);

        // Eşik eksik veya bozuksa yalnız açılmış lisansın elemanı reddedilir. Hazırlık: L1 yeniden geçerli,
        // L2 yeniden açılmamış (yukarıda yalnız bağ ayrımını göstermek için açılmıştı).
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await SqlDb(scope).Licenses.Where(l => l.Id == seed.L1)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAt, DateTimeOffset.UtcNow.AddYears(1)));
            await SqlDb(scope).Licenses.Where(l => l.Id == seed.L2)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.OperatorSectionsEnabledAt, (DateTimeOffset?)null));
        }
        await SetMaskAsync(factory, seed.OnL1.Id, 511);
        foreach (var min in new string?[] { null, "", "surum" })
        {
            await using var broken = new PanelFactory(connection, min);
            using var other = broken.CreateClient();
            await ExpectUpdateRequiredAsync(await OperatorLoginAsync(other, seed.OnL1, ["99.0.0"]), $"eşik '{min}'");
            (await OperatorLoginAsync(other, seed.OnL2, null)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await OwnerLoginAsync(other, seed)).Token.Should().NotBeNullOrEmpty();
        }
    }

    // ---- yardımcılar ----

    private sealed record Credential(Guid Id, string Email, string Password);

    private sealed record Seed(
        Guid CustomerId, string OwnerEmail, string OwnerPassword, Guid L1, Guid L2,
        Credential OnL1, Credential OnL2, Credential StockOnL1);

    private sealed record LoginBody(string Token, string RefreshToken, Guid OperatorId);

    private sealed record Snapshot(int Sessions, int Tokens, int Consumed, int Revoked, DateTimeOffset? LastLogin);

    private static LicenseDbContext SqlDb(IServiceScope scope)
    {
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Database.IsSqlServer().Should().BeTrue();
        return db;
    }

    private static async Task<Seed> SeedAsync(PanelFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = SqlDb(scope);
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
        var now = DateTimeOffset.UtcNow;
        var ownerPassword = $"pwd-{Guid.NewGuid():N}";
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@example.test", Name = Guid.NewGuid().ToString("N"),
            PasswordHash = hasher.Hash(ownerPassword), CreatedAt = now, EmailConfirmedAt = now
        };
        License NewLicense(DateTimeOffset issued) => new()
        {
            Id = Guid.NewGuid(), Customer = customer, CustomerId = customer.Id,
            LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = issued, ExpiresAt = now.AddYears(1)
        };
        var l1 = NewLicense(now.AddDays(-2));
        var l2 = NewLicense(now.AddDays(-1));
        Credential Add(License license, string role, int mask)
        {
            var credential = new Credential(Guid.NewGuid(), $"{Guid.NewGuid():N}@example.test", $"pwd-{Guid.NewGuid():N}");
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = credential.Id, License = license, LicenseId = license.Id, Email = credential.Email,
                Name = Guid.NewGuid().ToString("N"), PasswordHash = hasher.Hash(credential.Password),
                Role = role, SectionMask = mask, CreatedAt = now
            });
            return credential;
        }
        var onL1 = Add(l1, OperatorRoles.Staff, (int)PanelSection.All);
        var onL2 = Add(l2, OperatorRoles.Staff, (int)PanelSection.All);
        var stockOnL1 = Add(l1, OperatorRoles.Stock, (int)PanelSection.Orders);
        await db.SaveChangesAsync();
        return new Seed(customer.Id, customer.Email, ownerPassword, l1.Id, l2.Id, onL1, onL2, stockOnL1);
    }

    /// <summary>Kutucukları bağımsız bir bağlamdan açar (Y07/Y09 öncesi tek yol).</summary>
    private static async Task OpenAsync(PanelFactory factory, Guid licenseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        (await SqlDb(scope).Licenses.Where(l => l.Id == licenseId)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.OperatorSectionsEnabledAt, DateTimeOffset.UtcNow)))
            .Should().Be(1);
    }

    private static async Task SetMaskAsync(PanelFactory factory, Guid operatorId, int? mask)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        (await SqlDb(scope).OperatorUsers.Where(o => o.Id == operatorId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.SectionMask, mask))).Should().Be(1);
    }

    private static async Task SetRoleAsync(PanelFactory factory, Guid operatorId, string role)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        (await SqlDb(scope).OperatorUsers.Where(o => o.Id == operatorId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Role, role))).Should().Be(1);
    }

    private static async Task<Snapshot> SnapshotAsync(PanelFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = SqlDb(scope);
        return new Snapshot(
            await db.OperatorRefreshSessions.CountAsync(),
            await db.OperatorRefreshTokens.CountAsync(),
            await db.OperatorRefreshTokens.CountAsync(t => t.ConsumedAt != null),
            await db.OperatorRefreshSessions.CountAsync(s => s.RevokedAt != null),
            await db.OperatorUsers.MaxAsync(o => o.LastLoginAt));
    }

    private static HttpRequestMessage Post(string path, object body, string[]? version)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (version is not null) request.Headers.TryAddWithoutValidation(Header, version).Should().BeTrue();
        return request;
    }

    private static async Task<HttpResponseMessage> OperatorLoginAsync(HttpClient client, Credential who, string[]? version)
    {
        using var request = Post("/api/v1/auth/operator-login", new { email = who.Email, password = who.Password }, version);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> RefreshAsync(HttpClient client, string raw, string[]? version)
    {
        using var request = Post("/api/v1/auth/operator-refresh", new { refreshToken = raw }, version);
        return await client.SendAsync(request);
    }

    private static async Task<LoginBody> OwnerLoginAsync(HttpClient client, Seed seed)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = seed.OwnerEmail, password = seed.OwnerPassword });
        return await ReadLoginAsync(resp);
    }

    private static async Task<LoginBody> ReadLoginAsync(HttpResponseMessage resp)
    {
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<LoginBody>())!;
    }

    private static async Task ExpectUpdateRequiredAsync(HttpResponseMessage resp, string because)
    {
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, because);
        var problem = await resp.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Title.Should().Be("panel-update-required", because);
        problem.Detail.Should().Be("Paneli güncelleyin", because);
        problem.Status.Should().Be(409);
    }

    /// <summary>Kimliği doğrulanmış panel okuması; doğrulamanın tek operatör sorgusuyla yazdığı erişimi döner.</summary>
    private static async Task<PanelAccess> PanelReadAsync(
        PanelFactory factory, HttpClient client, string token, string[]? version)
    {
        var (status, access, operatorSelects) = await SendPanelAsync(factory, client, token, version);
        status.Should().Be(HttpStatusCode.OK);
        access.Should().NotBeNull("doğrulanmış istekte güncel erişim bulunmalı");
        operatorSelects.Should().Be(access!.IsOwner ? 0 : 1,
            "doğrulama elemanı, lisansı ve maskeyi tek sorguda okumalı; sahip operatör tablosuna gitmez");
        return access;
    }

    private static async Task ExpectRejectedAsync(PanelFactory factory, HttpClient client, string token)
    {
        var (status, access, _) = await SendPanelAsync(factory, client, token, [Min]);
        status.Should().Be(HttpStatusCode.Unauthorized);
        access.Should().BeNull();
    }

    private static async Task<(HttpStatusCode, PanelAccess?, int)> SendPanelAsync(
        PanelFactory factory, HttpClient client, string token, string[]? version)
    {
        factory.Reset();
        // Her elemana açık ortak okuma (Y08): maske ne olursa olsun 200, erişim yine her istekte okunur.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/panel/access");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (version is not null) request.Headers.TryAddWithoutValidation(Header, version);
        var resp = await client.SendAsync(request);
        return (resp.StatusCode, factory.Captured, factory.OperatorSelects);
    }

    /// <summary>
    /// Gerçek SQL Server fabrikası: panel alt sürümü ayarı, istek sonunda <see cref="PanelAccess.Current"/>
    /// yakalayan ara katman ve operatör tablosuna giden SELECT sayacı.
    /// </summary>
    private sealed class PanelFactory(string connection, string? min) : RelationalApiFactory(connection)
    {
        private readonly Counter _counter = new();
        private PanelAccess? _captured;

        public PanelAccess? Captured => Volatile.Read(ref _captured);
        public int OperatorSelects => _counter.Count;

        public void Reset()
        {
            Volatile.Write(ref _captured, null);
            _counter.Reset();
        }

        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { ["OperatorPanel:MinClientVersion"] = min };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(_counter);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(s => s.AddSingleton<IStartupFilter>(new CaptureFilter(this)));
        }

        private sealed class CaptureFilter(PanelFactory owner) : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (HttpContext context, Func<Task> inner) =>
                {
                    await inner();
                    if (context.Request.Path.StartsWithSegments("/api/panel"))
                        Volatile.Write(ref owner._captured, PanelAccess.Current(context));
                });
                next(app);
            };
        }
    }

    private sealed class Counter : DbCommandInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Reset() => Interlocked.Exchange(ref _count, 0);

        private void Note(DbCommand command)
        {
            if (command.CommandText.Contains("FROM [OperatorUsers]", StringComparison.Ordinal))
                Interlocked.Increment(ref _count);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Note(command);
            return result;
        }
    }
}
