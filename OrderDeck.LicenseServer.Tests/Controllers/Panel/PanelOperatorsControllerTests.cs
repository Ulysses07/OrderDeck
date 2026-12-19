using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

public class PanelOperatorsControllerTests : IClassFixture<PanelOperatorsControllerTests.Factory>
{
    private const string MinPanel = "3.4.0";

    private readonly ApiFactory _factory;

    public PanelOperatorsControllerTests(Factory factory) => _factory = factory;

    /// <summary>Kutucuklu lisansın sürüm eşiği ayarlı fabrika; eleman isteklerinde başlık açıkça gönderilir.</summary>
    public sealed class Factory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { ["OperatorPanel:MinClientVersion"] = MinPanel };
    }

    /// <summary>
    /// Per-test dummy password — runtime'da Guid ile generate edilir. Hard-coded
    /// string değil, secret scanner'lar entropy üzerinden bir şey eşleyemez.
    /// Server min 8 char istiyor, Guid.ToString("N") 32 char hex.
    /// </summary>
    private static string DummyPassword() => "pwd-" + Guid.NewGuid().ToString("N");

    private sealed record OperatorDto(
        Guid Id, Guid LicenseId, string Email, string Name, string Role,
        DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, DateTimeOffset? RevokedAt,
        string[] Permissions);

    private async Task<(HttpClient client, Guid licenseId)> SeedAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        Guid licenseId;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = "LDK-OP-" + Guid.NewGuid().ToString("N"),
            CustomerId = customerId,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        };
        db.Licenses.Add(license);
        licenseId = license.Id;
        await db.SaveChangesAsync();
        return (client, licenseId);
    }

    [Fact]
    public async Task Invite_creates_staff_operator()
    {
        var (client, licenseId) = await SeedAsync();

        var resp = await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "ali@example.com",
            name = "Ali Veli",
            password = DummyPassword()
        });
        resp.StatusCode.Should().Be(HttpStatusCode.Created);

        var body = await resp.Content.ReadFromJsonAsync<OperatorDto>();
        body!.Email.Should().Be("ali@example.com");
        body.Name.Should().Be("Ali Veli");
        body.Role.Should().Be("staff");
        body.LicenseId.Should().Be(licenseId);
        body.RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task Invite_400_on_weak_password()
    {
        var (client, _) = await SeedAsync();
        var resp = await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "x@example.test", name = "X", password = Guid.NewGuid().ToString("N")[..4] // 8 karakterden kısa
        });
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Invite_409_on_duplicate_email()
    {
        var (client, _) = await SeedAsync();
        await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "dup@example.com", name = "First", password = DummyPassword()
        });
        var second = await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "dup@example.com", name = "Second", password = DummyPassword()
        });
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    /// <summary>
    /// Satır e-postayı kırpılmış ve küçük harfle saklar; tekrar denetimi de aynı biçimle bakar. Harf büyüklüğü ya da
    /// boşluk farkı ikinci hesap açmaz (gerçek veritabanında benzersiz dizine çarpıp 500 dönerdi), 409 alır.
    /// </summary>
    [Fact]
    public async Task Invite_409_on_duplicate_email_differing_in_case_or_whitespace()
    {
        var (client, licenseId) = await SeedAsync();
        var local = Guid.NewGuid().ToString("N");
        var first = await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = $"{local}@example.test", name = "First", password = DummyPassword()
        });
        first.StatusCode.Should().Be(HttpStatusCode.Created);

        foreach (var variant in new[] { $"{local.ToUpperInvariant()}@EXAMPLE.TEST", $"  {local}@example.test " })
        {
            var again = await client.PostAsJsonAsync("/api/panel/operators", new
            {
                email = variant, name = "Second", password = DummyPassword()
            });
            again.StatusCode.Should().Be(HttpStatusCode.Conflict, $"'{variant}': {await again.Content.ReadAsStringAsync()}");
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.OperatorUsers.CountAsync(o => o.LicenseId == licenseId)).Should().Be(1);
    }

    [Fact]
    public async Task List_returns_only_own_license_operators()
    {
        var (client1, _) = await SeedAsync();
        var (client2, _) = await SeedAsync();

        await client1.PostAsJsonAsync("/api/panel/operators", new
        { email = "first@example.test", name = "First", password = DummyPassword() });
        await client2.PostAsJsonAsync("/api/panel/operators", new
        { email = "second@example.test", name = "Second", password = DummyPassword() });

        var listResp1 = await client1.GetAsync("/api/panel/operators");
        var rows1 = await listResp1.Content.ReadFromJsonAsync<List<OperatorDto>>();
        rows1!.Should().ContainSingle(r => r.Email == "first@example.test");
        rows1.Should().NotContain(r => r.Email == "second@example.test");
    }

    [Fact]
    public async Task Delete_removes_own_operator()
    {
        var (client, _) = await SeedAsync();
        var createResp = await client.PostAsJsonAsync("/api/panel/operators", new
        { email = "del@example.test", name = "Del", password = DummyPassword() });
        var created = await createResp.Content.ReadFromJsonAsync<OperatorDto>();

        var del = await client.DeleteAsync($"/api/panel/operators/{created!.Id}");
        del.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var still = await db.OperatorUsers.AnyAsync(o => o.Id == created.Id);
        still.Should().BeFalse();
    }

    [Fact]
    public async Task Delete_404_for_other_tenant_operator()
    {
        var (client1, _) = await SeedAsync();
        var (client2, _) = await SeedAsync();

        var createResp = await client1.PostAsJsonAsync("/api/panel/operators", new
        { email = "iso@example.test", name = "I", password = DummyPassword() });
        var created = await createResp.Content.ReadFromJsonAsync<OperatorDto>();

        var del = await client2.DeleteAsync($"/api/panel/operators/{created!.Id}");
        del.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Y06: sahip hesabın bütün lisanslarındaki satırları eski alanlar ve doğru bölüm dizisiyle görür. Kullanılabilir
    /// bölümü olan eleman aynı satır kümesini yalnız <c>id, name, email, lastLoginAt</c> ile görür; başkasının rolü,
    /// lisansı veya seçimi ham JSON'a hiç girmez. Yalnız <c>returns</c> seçimi altı iade eylemi kurulduğu
    /// için (G29) kullanılabilir bölümdür, Ekip'i salt okunur görür. Sıfır veya eski null seçimle liste 403'tür. Başka müşterinin satırı hiçbir yanıtta yoktur.
    /// </summary>
    [Fact]
    public async Task Ekip_HamJsonBaskaUyeninYetkisiniTasimaz()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var enabled = await AddLicenseAsync(customerId, sectionsEnabled: true);
        var legacy = await AddLicenseAsync(customerId, sectionsEnabled: false);

        var everything = await AddOperatorAsync(enabled, (int)PanelSection.All);
        var catalogStock = await AddOperatorAsync(legacy, (int)(PanelSection.Catalog | PanelSection.Stock));
        var none = await AddOperatorAsync(enabled, 0);
        var returnsOnly = await AddOperatorAsync(enabled, (int)PanelSection.Returns);
        var legacyNull = await AddOperatorAsync(legacy, null);
        Credential[] team = [everything, catalogStock, none, returnsOnly, legacyNull];

        var (foreignOwner, foreignCustomerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var foreignLicense = await AddLicenseAsync(foreignCustomerId, sectionsEnabled: true);
        var foreign = await AddOperatorAsync(foreignLicense, (int)PanelSection.All);

        // Sahip: hesabın iki lisansındaki satırlar, eski alanlar ve sorgudan sonra çevrilen anahtarlar.
        var ownerRaw = await ListOkAsync(owner, withVersion: false);
        using (var doc = JsonDocument.Parse(ownerRaw))
        {
            foreach (var row in doc.RootElement.EnumerateArray())
                row.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                [
                    "id", "licenseId", "email", "name", "role",
                    "createdAt", "lastLoginAt", "revokedAt", "permissions",
                ]);
        }
        var ownerRows = JsonSerializer.Deserialize<List<OperatorDto>>(ownerRaw, Web)!;
        ownerRows.Select(r => r.Id).Should().BeEquivalentTo(team.Select(t => t.Id));
        ownerRows.Should().OnlyContain(r => r.Role == OperatorRoles.Staff);
        Permissions(ownerRows, everything).Should().Equal(
            "payments", "orders", "catalog", "stock", "customers",
            "whatsapp", "announcements", "reports", "returns");
        Permissions(ownerRows, catalogStock).Should().Equal("catalog", "stock");
        Permissions(ownerRows, none).Should().BeEmpty();
        Permissions(ownerRows, returnsOnly).Should().Equal("returns");
        Permissions(ownerRows, legacyNull).Should().BeEmpty();
        ownerRows.Single(r => r.Id == catalogStock.Id).LicenseId.Should().Be(legacy);
        ownerRows.Single(r => r.Id == everything.Id).Email.Should().Be(everything.Email);

        // Başka müşteri: yalnız kendi satırı; satırsız müşteri boş dizi.
        var foreignRows = JsonSerializer.Deserialize<List<OperatorDto>>(
            await ListOkAsync(foreignOwner, withVersion: false), Web)!;
        foreignRows.Select(r => r.Id).Should().Equal(foreign.Id);
        var (lonelyOwner, lonelyCustomerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        await AddLicenseAsync(lonelyCustomerId, sectionsEnabled: false);
        (await ListOkAsync(lonelyOwner, withVersion: false)).Should().Be("[]");

        // Kullanılabilir bölümü olan eleman: aynı hesabın satırları, yalnız dört alan.
        foreach (var member in new[] { everything, catalogStock, returnsOnly })
        {
            var client = Bearer(await LoginAsync(member));
            var raw = await ListOkAsync(client, withVersion: true);
            using var doc = JsonDocument.Parse(raw);
            doc.RootElement.EnumerateArray().Select(r => r.GetProperty("id").GetGuid())
                .Should().BeEquivalentTo(team.Select(t => t.Id), "eleman da hesabın bütün ekip satırlarını görür");
            foreach (var row in doc.RootElement.EnumerateArray())
                row.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                    ["id", "name", "email", "lastLoginAt"]);
            raw.Should().NotContain(enabled.ToString()).And.NotContain(legacy.ToString())
                .And.NotContain(customerId.ToString())
                .And.NotContain(foreign.Email).And.NotContain(foreign.Id.ToString());
        }

        // Yabancı müşterinin elemanı bu hesabın satırlarını görmez.
        var foreignRaw = await ListOkAsync(Bearer(await LoginAsync(foreign)), withVersion: true);
        foreach (var member in team) foreignRaw.Should().NotContain(member.Id.ToString());

        // Sıfır ve eski null maske: 403, gövdede üye bilgisi yok.
        foreach (var member in new[] { none, legacyNull })
        {
            var (status, body) = await ListAsync(Bearer(await LoginAsync(member)), withVersion: true);
            status.Should().Be(HttpStatusCode.Forbidden, body);
            body.Should().Contain(PanelAccessFilter.SectionForbiddenTitle);
            foreach (var other in team) body.Should().NotContain(other.Email);
        }

        // Kutucuklu lisansta sürüm reddi bölüm kararından önce gelir; liste gövdesi dönmez.
        var stale = await ListAsync(Bearer(await LoginAsync(everything)), withVersion: false);
        stale.Status.Should().Be(HttpStatusCode.Conflict, stale.Body);
        stale.Body.Should().Contain(OperatorPanelVersion.ProblemTitle).And.NotContain(catalogStock.Email);
    }

    /// <summary>
    /// Y07: yeni davette hiçbir bölüm kendiliğinden açılmaz. Alan yok, null veya boş dizi 0 yazar; rol seçim üretmez
    /// (göç eşlemesi yeni davete uygulanmaz). Geçerli alt küme yalnız seçilenleri açar. Geçersiz, tekrar eden veya
    /// büyük harfli anahtar, atanamayan rol, sayısal maske ve bilinmeyen alan 400 alır; hesap da denetim kaydı da
    /// oluşmaz, lisansın kutucukları açılmaz. Eleman davet edemez (403), aynı e-posta 409'dur.
    /// </summary>
    [Fact]
    public async Task Davet_SecilmemisBolumlerKapali()
    {
        var (owner, licenseId) = await SeedAsync();

        var invalid = new (string Why, Func<string, object> Body)[]
        {
            ("bilinmeyen anahtar", e => Invite(e, permissions: new[] { "admin" })),
            ("sahip anahtarı", e => Invite(e, permissions: new[] { "owner" })),
            ("tekrar", e => Invite(e, permissions: new[] { "orders", "orders" })),
            ("harf büyüklüğü", e => Invite(e, permissions: new[] { "Orders" })),
            ("boşluk", e => Invite(e, permissions: new[] { " orders" })),
            ("null öge", e => Invite(e, permissions: new string?[] { "orders", null })),
            ("sayı metni", e => Invite(e, permissions: new[] { "2" })),
            ("atanamayan rol", e => Invite(e, role: "admin", permissions: new[] { "orders" })),
            ("sahip rolü", e => Invite(e, role: OperatorRoles.Owner)),
            ("sayısal maske", e => new { email = e, name = "X", password = DummyPassword(), permissions = 12 }),
            ("sayı dizisi", e => new { email = e, name = "X", password = DummyPassword(), permissions = new[] { 4 } }),
            ("dizi yerine metin", e => new { email = e, name = "X", password = DummyPassword(), permissions = "orders" }),
            ("maske alanı", e => new { email = e, name = "X", password = DummyPassword(), sectionMask = 12 }),
            ("bilinmeyen alan", e => new { email = e, name = "X", password = DummyPassword(), permissions = Array.Empty<string>(), isOwner = true }),
        };
        foreach (var (why, body) in invalid)
        {
            var email = NewEmail();
            var resp = await owner.PostAsJsonAsync("/api/panel/operators", body(email));
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{why}: {await resp.Content.ReadAsStringAsync()}");
            (await CountByEmailAsync(email)).Should().Be((0, 0), why);
        }
        (await EnabledAtAsync(licenseId)).Should().BeNull("geçersiz davet lisansın kutucuklarını açmaz");

        // Seçimsiz davet: alan yok veya null → 0; rol korunur ama bölüm açmaz, lisans açılmaz.
        var missing = await InviteOkAsync(owner, Invite(NewEmail(), role: OperatorRoles.Staff));
        var nullSelection = await InviteOkAsync(owner, Invite(NewEmail(), role: OperatorRoles.Stock, permissions: null, sendNull: true));
        nullSelection.Role.Should().Be(OperatorRoles.Stock);
        missing.Role.Should().Be(OperatorRoles.Staff);
        foreach (var dto in new[] { missing, nullSelection })
        {
            dto.Permissions.Should().BeEmpty();
            (await MaskAsync(dto.Id)).Should().Be(0, "yeni davet göç eşlemesini tetiklemez");
        }
        (await EnabledAtAsync(licenseId)).Should().BeNull("dizi verilmeyen davet kutucukları açmaz");

        // Boş dizi de seçimdir: 0 yazar.
        var empty = await InviteOkAsync(owner, Invite(NewEmail(), permissions: Array.Empty<string>()));
        empty.Permissions.Should().BeEmpty();
        (await MaskAsync(empty.Id)).Should().Be(0);
        (await EnabledAtAsync(licenseId)).Should().NotBeNull("boş dizi de ilk seçim kaydıdır");

        // Geçerli alt küme: yalnız seçilenler, sabit sırayla.
        var subset = await InviteOkAsync(owner, Invite(NewEmail(), role: OperatorRoles.Stock, permissions: new[] { "reports", "orders" }));
        subset.Permissions.Should().Equal("orders", "reports");
        subset.Role.Should().Be(OperatorRoles.Stock);
        (await MaskAsync(subset.Id)).Should().Be((int)(PanelSection.Orders | PanelSection.Reports));
        var all = await InviteOkAsync(owner, Invite(NewEmail(), permissions: PanelSections.Keys(PanelSection.All)));
        all.Permissions.Should().Equal(PanelSections.Keys(PanelSection.All));
        (await MaskAsync(all.Id)).Should().Be((int)PanelSection.All);

        // Çakışma: 409, ikinci hesap ve ikinci denetim kaydı yok.
        var duplicate = await owner.PostAsJsonAsync("/api/panel/operators",
            Invite(subset.Email, permissions: new[] { "payments" }));
        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CountByEmailAsync(subset.Email)).Should().Be((1, 1));
        (await MaskAsync(subset.Id)).Should().Be((int)(PanelSection.Orders | PanelSection.Reports));

        // Eleman (dokuz bölümü açık olsa da) davet edemez; sahip koşulu alan doğrulamasından önce gelir. Lisansın kutucukları
        // açıldığı için eleman güncel panelle gelir (Y08: sürüm reddi yetki kararından önce).
        var member = await AddOperatorAsync(licenseId, (int)PanelSection.All);
        var staff = Bearer(await LoginAsync(member)).WithCurrentPanel();
        foreach (var body in new[]
                 {
                     Invite(NewEmail(), permissions: new[] { "orders" }),
                     new { email = NewEmail(), name = "", password = "" },
                     // Model bağlamadan önce: bilinmeyen alan ve tür hatası da 400 değil 403 owner-only.
                     new { email = NewEmail(), name = "X", password = DummyPassword(), sectionMask = 12 },
                     new { email = NewEmail(), name = "X", password = DummyPassword(), permissions = 12 },
                 })
        {
            var resp = await staff.PostAsJsonAsync("/api/panel/operators", body);
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, raw);
            raw.Should().Contain(PanelAccessFilter.OwnerOnlyTitle);
        }
        (await CountOperatorsAsync(licenseId)).Should().Be(6, "beş davet ve hazır üye; eleman denemeleri hesap açmaz");
    }

    // ---- Y07 yardımcıları ----

    private static string NewEmail() => $"{Guid.NewGuid():N}@example.test";

    /// <summary>Davet gövdesi. <paramref name="sendNull"/> verilirse <c>permissions</c> alanı JSON'da null olarak bulunur.</summary>
    private static object Invite(string email, string? role = null, string?[]? permissions = null, bool sendNull = false)
    {
        if (permissions is null && !sendNull)
            return role is null
                ? new { email, name = "Ekip", password = DummyPassword() }
                : new { email, name = "Ekip", password = DummyPassword(), role };
        return new { email, name = "Ekip", password = DummyPassword(), role, permissions };
    }

    private static async Task<OperatorDto> InviteOkAsync(HttpClient owner, object body)
    {
        var resp = await owner.PostAsJsonAsync("/api/panel/operators", body);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Created, raw);
        return JsonSerializer.Deserialize<OperatorDto>(raw, Web)!;
    }

    private async Task<int?> MaskAsync(Guid operatorId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.OperatorUsers.Where(o => o.Id == operatorId).Select(o => o.SectionMask).SingleAsync();
    }

    private async Task<DateTimeOffset?> EnabledAtAsync(Guid licenseId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.Licenses.Where(l => l.Id == licenseId).Select(l => l.OperatorSectionsEnabledAt).SingleAsync();
    }

    private async Task<int> CountOperatorsAsync(Guid licenseId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.OperatorUsers.CountAsync(o => o.LicenseId == licenseId);
    }

    /// <summary>E-postaya ait hesap ve davet denetim kaydı sayısı.</summary>
    private async Task<(int Operators, int Audits)> CountByEmailAsync(string email)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var operators = await db.OperatorUsers.CountAsync(o => o.Email == email);
        var audits = await db.AuditLogs.CountAsync(a =>
            a.EventType == OrderDeck.LicenseServer.Services.Audit.AuditEvents.OperatorInvited && a.Details!.Contains(email));
        return (operators, audits);
    }

    // ---- Y06 yardımcıları ----

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Credential(Guid Id, string Email, string Password);

    private static string[] Permissions(List<OperatorDto> rows, Credential who) =>
        rows.Single(r => r.Id == who.Id).Permissions;

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<(HttpStatusCode Status, string Body)> ListAsync(HttpClient client, bool withVersion)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/panel/operators");
        if (withVersion)
            request.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, MinPanel).Should().BeTrue();
        var resp = await client.SendAsync(request);
        var body = await resp.Content.ReadAsStringAsync();
        if (resp.StatusCode == HttpStatusCode.OK)
        {
            resp.Headers.CacheControl.Should().NotBeNull("ekip yanıtı önbelleğe alınmamalı");
            resp.Headers.CacheControl!.NoStore.Should().BeTrue();
        }
        return (resp.StatusCode, body);
    }

    private async Task<string> ListOkAsync(HttpClient client, bool withVersion)
    {
        var (status, body) = await ListAsync(client, withVersion);
        status.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private async Task<string> LoginAsync(Credential who)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/operator-login")
        {
            Content = JsonContent.Create(new { email = who.Email, password = who.Password }),
        };
        request.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, MinPanel).Should().BeTrue();
        var resp = await _factory.CreateClient().SendAsync(request);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    private async Task<Guid> AddLicenseAsync(Guid customerId, bool sectionsEnabled)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = now, ExpiresAt = now.AddDays(30),
            OperatorSectionsEnabledAt = sectionsEnabled ? now : null,
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    private async Task<Credential> AddOperatorAsync(Guid licenseId, int? mask)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
        var credential = new Credential(Guid.NewGuid(), $"{Guid.NewGuid():N}@example.test", $"pwd-{Guid.NewGuid():N}");
        db.OperatorUsers.Add(new OperatorUser
        {
            Id = credential.Id, LicenseId = licenseId, Email = credential.Email,
            Name = Guid.NewGuid().ToString("N"), PasswordHash = hasher.Hash(credential.Password),
            Role = OperatorRoles.Staff, SectionMask = mask, CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return credential;
    }
}
