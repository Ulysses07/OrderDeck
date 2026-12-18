using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Y09: sahip bir elemanın bölüm seçimini <c>PUT /api/panel/operators/{id}/permissions</c> ile, açılışta okuduğu
/// seçimi beklenen dizi olarak göndererek kaydeder. Maske yalnız kimlik, sahip, etkin lisans, iptal ve eski maske
/// koşullu tek güncellemeyle değişir; bağlı lisansın kutucukları aynı veritabanı işleminde, yalnız boşken açılır.
/// Eşzamanlılık InMemory'de kanıtlanamaz: gerçek SQL Server, her senaryo ayrı veritabanında.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class OperatorPermissionsRelationalTests(SqlServerContainerFixture sql)
{
    private const string ConflictTitle = "permissions-conflict";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private sealed record OperatorDto(Guid Id, Guid LicenseId, string Email, string Role, string[] Permissions);
    private sealed record Member(Guid Id, string Email, string Password);
    private sealed record LoginBody(string Token);
    private sealed record AccessBody(string[] Permissions);
    private sealed record OperatorRow(Guid Id, Guid LicenseId, string Role, int? SectionMask, DateTimeOffset? RevokedAt);
    private sealed record SessionRow(Guid Id, Guid OperatorId, Guid LicenseId, Guid CustomerId, DateTimeOffset? RevokedAt);

    [Fact]
    public async Task SahipKilitlenmez_AyniJetonBirSonrakiIstekteReddedilir()
    {
        var hook = new PermissionsWriteHook();
        await using var factory = new PermissionsFactory(await sql.CreateDatabaseAsync(), hook);
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var now = DateTimeOffset.UtcNow;
        var license = await AddLicenseAsync(factory, customerId, now.AddDays(-1));
        var full = await SeedOperatorAsync(factory, license, (int)PanelSection.All);
        var member = await SeedOperatorAsync(factory, license, (int)PanelSection.Orders);
        var revoked = await SeedOperatorAsync(factory, license, (int)PanelSection.Orders, revoked: true);
        var expiredLicense = await AddLicenseAsync(factory, customerId, now.AddDays(-40), expiresAt: now.AddDays(-1));
        var expired = await SeedOperatorAsync(factory, expiredLicense, (int)PanelSection.Orders);
        var (foreignOwner, foreignCustomerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var foreignLicense = await AddLicenseAsync(factory, foreignCustomerId, now.AddDays(-1));
        var foreign = await SeedOperatorAsync(factory, foreignLicense, (int)PanelSection.Orders);

        using var fullClient = await LoginAsync(factory, full, OperatorPanelTestKit.MinPanel);
        using var memberClient = await LoginAsync(factory, member, OperatorPanelTestKit.MinPanel);
        var operatorsBefore = await OperatorsAsync(factory);
        var sessionsBefore = await SessionsAsync(factory);
        sessionsBefore.Should().HaveCount(2);

        // 511'li eleman dahi başkasını veya kendini değiştiremez: yetki kapısında kalır.
        await ExpectProblemAsync(await PutAsync(fullClient, member.Id, ["orders", "payments"], ["orders"]),
            HttpStatusCode.Forbidden, PanelAccessFilter.OwnerOnlyTitle);
        await ExpectProblemAsync(await PutAsync(fullClient, full.Id, [], PanelSections.Keys(PanelSection.All)),
            HttpStatusCode.Forbidden, PanelAccessFilter.OwnerOnlyTitle);

        // Sahip kimliği, yabancı satır, iptal edilmiş eleman ve süresi bitmiş lisans güncelleme yoluna girmez.
        foreach (var (client, id, because) in new[]
                 {
                     (owner, customerId, "sahip kimliği"),
                     (owner, foreign.Id, "başka müşterinin elemanı"),
                     (foreignOwner, member.Id, "başka sahip"),
                     (owner, revoked.Id, "iptal edilmiş eleman"),
                     (owner, expired.Id, "süresi bitmiş lisans"),
                     (owner, Guid.NewGuid(), "olmayan satır"),
                 })
        {
            using var resp = await PutAsync(client, id, [], ["orders"]);
            resp.StatusCode.Should().Be(HttpStatusCode.NotFound, because);
        }

        // Eksik, null, geçersiz, yinelenen seçim; rol, sahip veya sayısal maske ekleme: 400.
        foreach (var body in InvalidBodies)
        {
            using var resp = await PutRawAsync(owner, member.Id, body);
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        }

        (await OperatorsAsync(factory)).Should().BeEquivalentTo(operatorsBefore, "reddedilen istek hiçbir satıra dokunmaz");
        (await EnabledAtAsync(factory, [license, expiredLicense, foreignLicense])).Should().OnlyContain(t => t == null);
        hook.ActivationWrites.Should().Be(0);

        // Değişiklikten önce 200 veren aynı jeton hemen sonra 403, geri açılınca yine 200.
        (await memberClient.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK);
        var closed = await PutOkAsync(owner, member.Id, [], ["orders"]);
        closed.Permissions.Should().BeEmpty();
        closed.Role.Should().Be(OperatorRoles.Staff);
        closed.LicenseId.Should().Be(license);
        await ExpectProblemAsync(await memberClient.GetAsync("/api/panel/operators"),
            HttpStatusCode.Forbidden, PanelAccessFilter.SectionForbiddenTitle);
        (await PutOkAsync(owner, member.Id, ["orders"], [])).Permissions.Should().Equal("orders");
        (await memberClient.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Rol, bağlı lisans, iptal, yenileme oturumları ve müşteri değişmedi; diğer satırlar aynı.
        (await OperatorsAsync(factory)).Should().BeEquivalentTo(operatorsBefore);
        (await SessionsAsync(factory)).Should().BeEquivalentTo(sessionsBefore);
        (await EnabledAtAsync(factory, [expiredLicense, foreignLicense])).Should().OnlyContain(t => t == null);
    }

    [Fact]
    public async Task IkiSahipSekmesi_EskiSecimYeniKarariEzmez()
    {
        await using var factory = new PermissionsFactory(await sql.CreateDatabaseAsync(), new PermissionsWriteHook());
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-1));

        // SonKutu senaryosu: davetle iki eleman, biri yalnız siparişlerde.
        var member = await InviteAsync(owner, ["orders"]);
        var other = await InviteAsync(owner, ["payments"]);
        using var client = await LoginAsync(factory, member, OperatorPanelTestKit.MinPanel);
        (await client.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK, "ilk Ekip okuması");

        // İki sahip sekmesi aynı listeyi açar.
        var tabA = (await ListAsync(owner)).Single(r => r.Id == member.Id).Permissions;
        var tabB = (await ListAsync(owner)).Single(r => r.Id == member.Id).Permissions;
        tabA.Should().Equal("orders");

        // B son kutuyu kaldırır; yanıtı kaybolan istek aynen yinelenir: ikisi de 200, tek karar.
        (await PutOkAsync(owner, member.Id, [], tabB)).Permissions.Should().BeEmpty();
        (await PutOkAsync(owner, member.Id, [], tabB)).Permissions.Should().BeEmpty("istenen durum zaten var");

        // A eski seçimle yazar: 409, B'nin kararı ezilmez.
        await ExpectProblemAsync(await PutAsync(owner, member.Id, ["orders", "payments"], tabA),
            HttpStatusCode.Conflict, ConflictTitle);
        (await MaskAsync(factory, member.Id)).Should().Be(0);

        // Aynı operatörün eski erişimi: aynı jetonla Ekip 403, gövdede üye yok; erişim 200 ve boş dizi.
        var team = await client.GetAsync("/api/panel/operators");
        var teamBody = await team.Content.ReadAsStringAsync();
        team.StatusCode.Should().Be(HttpStatusCode.Forbidden, teamBody);
        teamBody.Should().Contain(PanelAccessFilter.SectionForbiddenTitle).And.NotContain(other.Email);
        var access = await client.GetAsync("/api/panel/access");
        access.StatusCode.Should().Be(HttpStatusCode.OK);
        (await access.Content.ReadFromJsonAsync<AccessBody>(Web))!.Permissions.Should().BeEmpty();

        // Son eleman da kapalıyken sahip listeler ve tekrar açar.
        (await PutOkAsync(owner, other.Id, [], ["payments"])).Permissions.Should().BeEmpty();
        var listed = await ListAsync(owner);
        listed.Should().OnlyContain(r => r.Permissions.Length == 0);
        (await PutOkAsync(owner, member.Id, ["orders"], listed.Single(r => r.Id == member.Id).Permissions))
            .Permissions.Should().Equal("orders");
        (await client.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// Aynı beklenen seçimle iki farklı değişiklik koşullu yazıma birlikte varır: biri kazanır, diğeri 409 alır ve
    /// kazananın kararını ezmez. Okuyup yazan (koşulsuz) bir güncelleme burada iki 200 verir.
    /// </summary>
    [Fact]
    public async Task EsZamanliIkiSecim_TekKazanan()
    {
        var hook = new PermissionsWriteHook();
        await using var factory = new PermissionsFactory(await sql.CreateDatabaseAsync(), hook);
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-1));
        var member = await SeedOperatorAsync(factory, license, (int)PanelSection.Orders);

        // İki istek de koşullu yazımın önünde buluşur, sonra birlikte yazar.
        var arrived = 0;
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hook.BeforeMask = async (_, ct) =>
        {
            if (Interlocked.Increment(ref arrived) == 2) together.TrySetResult();
            await together.Task.WaitAsync(Limit, ct);
        };

        var responses = await Task.WhenAll(
            PutAsync(owner, member.Id, ["payments"], ["orders"]),
            PutAsync(owner, member.Id, ["customers"], ["orders"]));

        hook.MaskWrites.Should().Be(2);
        var statuses = responses.Select(r => r.StatusCode).ToList();
        statuses.Should().BeEquivalentTo(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
        var winner = responses[statuses.IndexOf(HttpStatusCode.OK)];
        var winnerDto = JsonSerializer.Deserialize<OperatorDto>(await winner.Content.ReadAsStringAsync(), Web)!;
        await ExpectProblemAsync(responses[statuses.IndexOf(HttpStatusCode.Conflict)], HttpStatusCode.Conflict, ConflictTitle);
        PanelSections.TryParse(winnerDto.Permissions, out var won).Should().BeTrue();
        (await MaskAsync(factory, member.Id)).Should().Be((int)won, "kaybeden kazananın kararını ezmez");
        new[] { PanelSection.Payments, PanelSection.Customers }.Should().Contain(won);
        foreach (var r in responses) r.Dispose();
    }

    /// <summary>Kayıt, koşullu yazımdan hemen önce silinir: PUT 404 alır, satır yeniden oluşmaz, lisans açılmaz.</summary>
    [Fact]
    public async Task SilmeyleYaris_SatirYenidenOlusmaz()
    {
        var hook = new PermissionsWriteHook();
        await using var factory = new PermissionsFactory(await sql.CreateDatabaseAsync(), hook);
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, customerId, DateTimeOffset.UtcNow.AddDays(-1));
        var member = await SeedOperatorAsync(factory, license, (int)PanelSection.Orders);

        using var deleter = factory.CreateClient();
        deleter.DefaultRequestHeaders.Authorization = owner.DefaultRequestHeaders.Authorization;
        hook.BeforeMask = async (_, ct) =>
        {
            hook.BeforeMask = null;
            (await deleter.DeleteAsync($"/api/panel/operators/{member.Id}", ct)).StatusCode
                .Should().Be(HttpStatusCode.NoContent, "ikinci sekme elemanı siler");
        };

        using var resp = await PutAsync(owner, member.Id, ["payments"], ["orders"]);

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
        hook.MaskWrites.Should().Be(1);
        hook.ActivationWrites.Should().Be(0);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.OperatorUsers.AnyAsync(o => o.Id == member.Id || o.Email == member.Email)).Should().BeFalse();
        (await EnabledAtAsync(factory, [license])).Single().Should().BeNull();
    }

    [Fact]
    public async Task IlkSecim_LisansVeMaskeyiBirlikteKaydeder()
    {
        var hook = new PermissionsWriteHook();
        var connection = await sql.CreateDatabaseAsync();
        await using var factory = new PermissionsFactory(connection, hook);
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var now = DateTimeOffset.UtcNow;
        var l1 = await AddLicenseAsync(factory, customerId, now.AddDays(-2));
        var l2 = await AddLicenseAsync(factory, customerId, now.AddDays(-1));
        var (foreignOwner, foreignCustomerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var l3 = await AddLicenseAsync(factory, foreignCustomerId, now.AddDays(-3));
        Guid[] licenses = [l1, l2, l3];
        // Göçte açılmış (henüz kutucuksuz) lisansların elemanları; başlıksız giriş bugün geçerli.
        var a = await SeedOperatorAsync(factory, l1, (int)PanelSection.Orders);
        var b = await SeedOperatorAsync(factory, l1, (int)PanelSection.Orders);
        var c = await SeedOperatorAsync(factory, l2, (int)PanelSection.Orders);
        var f = await SeedOperatorAsync(factory, l3, (int)PanelSection.Orders);
        using var bClient = await LoginAsync(factory, b, version: null);
        using var cClient = await LoginAsync(factory, c, version: null);
        (await bClient.GetAsync("/api/panel/access")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Hata, yarış kaybı (eski seçim) ve başka müşteri sıfır etki bırakır.
        (await PutRawAsync(owner, a.Id, """{"permissions":["admin"],"expectedPermissions":["orders"]}"""))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await ExpectProblemAsync(await PutAsync(owner, a.Id, ["customers"], ["payments"]),
            HttpStatusCode.Conflict, ConflictTitle);
        (await PutAsync(foreignOwner, a.Id, [], ["orders"])).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await PutAsync(owner, f.Id, [], ["orders"])).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await EnabledAtAsync(factory, licenses)).Should().OnlyContain(t => t == null);
        (await MaskAsync(factory, a.Id)).Should().Be((int)PanelSection.Orders);
        (await MaskAsync(factory, f.Id)).Should().Be((int)PanelSection.Orders);
        hook.ActivationWrites.Should().Be(0, "kaybeden veya reddedilen istek açılış yazımını denemez");

        // Açılış yazımı düşerse aynı işlemdeki maske de geri alınır.
        hook.BeforeActivation = (_, _) => throw new InvalidOperationException("test: açılış yazımı düştü");
        HttpStatusCode? failed = null;
        try
        {
            failed = (await PutAsync(owner, a.Id, [], ["orders"])).StatusCode;
        }
        catch (InvalidOperationException)
        {
            // TestServer işlenmemiş hatayı istemciye taşıyabilir; sonuç aynı: kayıt başarısız.
        }
        failed.Should().NotBe(HttpStatusCode.OK);
        hook.ActivationWrites.Should().Be(1);
        (await MaskAsync(factory, a.Id)).Should().Be((int)PanelSection.Orders, "maske açılışla birlikte geri alınır");
        (await EnabledAtAsync(factory, licenses)).Should().OnlyContain(t => t == null);
        hook.BeforeActivation = null;

        // Mevcut seçimi ilk kez onaylamak da seçimdir: yalnız hedef lisans, UTC, aynı işlemde.
        var before = DateTimeOffset.UtcNow;
        var confirmed = await PutOkAsync(owner, a.Id, ["orders"], ["orders"]);
        var after = DateTimeOffset.UtcNow;
        confirmed.LicenseId.Should().Be(l1);
        confirmed.Permissions.Should().Equal("orders");
        var opened = (await EnabledAtAsync(factory, [l1])).Single();
        opened.Should().NotBeNull();
        opened!.Value.Offset.Should().Be(TimeSpan.Zero);
        opened.Value.Should().BeOnOrAfter(before.AddSeconds(-1)).And.BeOnOrBefore(after.AddSeconds(1));
        (await EnabledAtAsync(factory, [l2, l3])).Should().OnlyContain(t => t == null);
        hook.MaskOutsideTransaction.Should().Be(0);
        hook.ActivationOutsideTransaction.Should().Be(0, "açılış maskeyle aynı veritabanı işleminde yazılır");

        // Aynı lisansın ikinci elemanı başlıksız bir sonraki istekte 409; diğer lisansın elemanı olağan yanıtı alır.
        await ExpectProblemAsync(await bClient.GetAsync("/api/panel/access"),
            HttpStatusCode.Conflict, OperatorPanelVersion.ProblemTitle);
        (await cClient.GetAsync("/api/panel/access")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Son kutuyu kaldırmak sürüm şartını kaldırmaz; açılış zamanı değişmez.
        (await PutOkAsync(owner, a.Id, [], ["orders"])).Permissions.Should().BeEmpty();
        (await EnabledAtAsync(factory, [l1])).Single().Should().Be(opened);
        await ExpectProblemAsync(await bClient.GetAsync("/api/panel/access"),
            HttpStatusCode.Conflict, OperatorPanelVersion.ProblemTitle);

        // İkinci lisansta boş dizi ilk seçimdir; yarışta önce yazılmış tarih ezilmez.
        var concurrent = new DateTimeOffset(DateTimeOffset.UtcNow.AddHours(-1).Ticks, TimeSpan.Zero);
        hook.BeforeActivation = async (_, ct) =>
        {
            hook.BeforeActivation = null;
            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE [Licenses] SET [OperatorSectionsEnabledAt] = @at "
                + "WHERE [Id] = @id AND [OperatorSectionsEnabledAt] IS NULL";
            cmd.Parameters.AddWithValue("@at", concurrent);
            cmd.Parameters.AddWithValue("@id", l2);
            (await cmd.ExecuteNonQueryAsync(ct)).Should().Be(1, "yarışan işlem lisansı önce açar");
        };
        (await PutOkAsync(owner, c.Id, [], ["orders"])).Permissions.Should().BeEmpty();
        (await EnabledAtAsync(factory, [l2])).Single().Should().Be(concurrent, "dolu tarih ezilmez");
        (await EnabledAtAsync(factory, [l1])).Single().Should().Be(opened);
        (await EnabledAtAsync(factory, [l3])).Single().Should().BeNull();
        await ExpectProblemAsync(await cClient.GetAsync("/api/panel/access"),
            HttpStatusCode.Conflict, OperatorPanelVersion.ProblemTitle);
    }

    // ---- gövdeler ----

    /// <summary>Hiçbiri yazıma ulaşmaz: bağlama veya doğrulama reddeder.</summary>
    private static readonly string[] InvalidBodies =
    [
        "{",
        "[]",
        "{}",
        """{"permissions":["orders"]}""",
        """{"expectedPermissions":["orders"]}""",
        """{"permissions":null,"expectedPermissions":["orders"]}""",
        """{"permissions":[],"expectedPermissions":null}""",
        """{"permissions":["admin"],"expectedPermissions":["orders"]}""",
        """{"permissions":["owner"],"expectedPermissions":["orders"]}""",
        """{"permissions":["Orders"],"expectedPermissions":["orders"]}""",
        """{"permissions":[null],"expectedPermissions":["orders"]}""",
        """{"permissions":["orders","orders"],"expectedPermissions":["orders"]}""",
        """{"permissions":["orders"],"expectedPermissions":["orders","orders"]}""",
        """{"permissions":["orders"],"expectedPermissions":["nope"]}""",
        """{"permissions":[],"expectedPermissions":["orders"],"role":"staff"}""",
        """{"permissions":[],"expectedPermissions":["orders"],"owner":true}""",
        """{"permissions":[],"expectedPermissions":["orders"],"sectionMask":0}""",
        """{"permissions":511,"expectedPermissions":["orders"]}""",
    ];

    // ---- HTTP ----

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, Guid id, string[] permissions, string[] expected) =>
        client.PutAsJsonAsync($"/api/panel/operators/{id}/permissions",
            new { permissions, expectedPermissions = expected });

    private static Task<HttpResponseMessage> PutRawAsync(HttpClient client, Guid id, string json) =>
        client.PutAsync($"/api/panel/operators/{id}/permissions",
            new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<OperatorDto> PutOkAsync(HttpClient owner, Guid id, string[] permissions, string[] expected)
    {
        using var resp = await PutAsync(owner, id, permissions, expected);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        resp.Headers.CacheControl?.NoStore.Should().BeTrue();
        var dto = JsonSerializer.Deserialize<OperatorDto>(raw, Web)!;
        dto.Id.Should().Be(id);
        return dto;
    }

    private static async Task<List<OperatorDto>> ListAsync(HttpClient owner)
    {
        using var resp = await owner.GetAsync("/api/panel/operators");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<List<OperatorDto>>(raw, Web)!;
    }

    private static async Task<Member> InviteAsync(HttpClient owner, string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var password = $"pwd-{Guid.NewGuid():N}";
        using var resp = await owner.PostAsJsonAsync("/api/panel/operators",
            new { email, name = "Ekip", password, permissions });
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Created, raw);
        return new Member(JsonSerializer.Deserialize<OperatorDto>(raw, Web)!.Id, email, password);
    }

    private static async Task ExpectProblemAsync(HttpResponseMessage resp, HttpStatusCode status, string title)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(status, raw);
            JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be(title, raw);
        }
    }

    /// <summary>Elemanla giriş yapar; <paramref name="version"/> verilirse istemcinin bütün isteklerine eklenir.</summary>
    private static async Task<HttpClient> LoginAsync(ApiFactory factory, Member who, string? version)
    {
        var client = factory.CreateClient();
        if (version is not null) client.WithCurrentPanel();
        var resp = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email = who.Email, password = who.Password });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var token = (await resp.Content.ReadFromJsonAsync<LoginBody>(Web))!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    // ---- veritabanı ----

    private static void AssertSqlServer(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
    }

    private static async Task<Guid> AddLicenseAsync(
        ApiFactory factory, Guid customerId, DateTimeOffset issuedAt, DateTimeOffset? expiresAt = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}",
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = issuedAt,
            ExpiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    private static async Task<Member> SeedOperatorAsync(ApiFactory factory, Guid licenseId, int mask, bool revoked = false)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var password = $"pwd-{Guid.NewGuid():N}";
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
        var op = new OperatorUser
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Email = email, Name = "Ekip",
            PasswordHash = hasher.Hash(password), Role = OperatorRoles.Staff, SectionMask = mask,
            CreatedAt = DateTimeOffset.UtcNow, RevokedAt = revoked ? DateTimeOffset.UtcNow : null,
        };
        db.OperatorUsers.Add(op);
        await db.SaveChangesAsync();
        return new Member(op.Id, email, password);
    }

    private static async Task<List<OperatorRow>> OperatorsAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.OperatorUsers.AsNoTracking()
            .Select(o => new OperatorRow(o.Id, o.LicenseId, o.Role, o.SectionMask, o.RevokedAt)).ToListAsync();
    }

    private static async Task<List<SessionRow>> SessionsAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.OperatorRefreshSessions.AsNoTracking()
            .Select(s => new SessionRow(s.Id, s.OperatorId, s.LicenseId, s.CustomerId, s.RevokedAt)).ToListAsync();
    }

    private static async Task<int?> MaskAsync(ApiFactory factory, Guid operatorId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.OperatorUsers.AsNoTracking().Where(o => o.Id == operatorId).Select(o => o.SectionMask).SingleAsync();
    }

    private static async Task<List<DateTimeOffset?>> EnabledAtAsync(ApiFactory factory, Guid[] licenseIds)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var rows = await db.Licenses.AsNoTracking().Where(l => licenseIds.Contains(l.Id))
            .Select(l => new { l.Id, l.OperatorSectionsEnabledAt }).ToListAsync();
        rows.Should().HaveCount(licenseIds.Length);
        return licenseIds.Select(id => rows.Single(r => r.Id == id).OperatorSectionsEnabledAt).ToList();
    }

    private sealed class PermissionsFactory(string connection, PermissionsWriteHook hook) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };

        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(hook);
    }

    /// <summary>
    /// Maskeyi ve lisansın açılış zamanını yazan komutları yakalar: kaç kez denendiklerini, işlem dışında çalışıp
    /// çalışmadıklarını sayar ve istenirse komuttan hemen önce bir eylem (hata, silme veya yarışan yazım) çalıştırır.
    /// </summary>
    private sealed class PermissionsWriteHook : DbCommandInterceptor
    {
        public Func<DbCommand, CancellationToken, Task>? BeforeMask;
        public Func<DbCommand, CancellationToken, Task>? BeforeActivation;
        public int MaskWrites;
        public int MaskOutsideTransaction;
        public int ActivationWrites;
        public int ActivationOutsideTransaction;

        private static bool IsUpdateOf(DbCommand command, string column) =>
            command.CommandText.Contains("UPDATE", StringComparison.Ordinal)
            && command.CommandText.Contains($"[{column}] =", StringComparison.Ordinal);

        private async Task OnCommandAsync(DbCommand command, CancellationToken ct)
        {
            if (IsUpdateOf(command, nameof(OperatorUser.SectionMask)))
            {
                Interlocked.Increment(ref MaskWrites);
                if (command.Transaction is null) Interlocked.Increment(ref MaskOutsideTransaction);
                if (BeforeMask is { } before) await before(command, ct);
            }
            else if (IsUpdateOf(command, nameof(License.OperatorSectionsEnabledAt)))
            {
                Interlocked.Increment(ref ActivationWrites);
                if (command.Transaction is null) Interlocked.Increment(ref ActivationOutsideTransaction);
                if (BeforeActivation is { } before) await before(command, ct);
            }
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await OnCommandAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await OnCommandAsync(command, cancellationToken);
            return result;
        }
    }
}
