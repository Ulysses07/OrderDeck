using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// G22: iade ekranının müşteri araması. Kapsam istekte çözülen tek lisanstır: sahipte ilk etkin lisans, elemanda
/// doğrulanmış bağlı lisans. Yanıt yalnız asıl müşteri kaydının kimliğini, adını ve kullanıcı adını taşır. Bölüm kuralının
/// gerçek SQL üzerindeki seçim matrisi <c>ReturnsAccessTests</c>'te.
/// </summary>
public sealed class PanelReturnsControllerTests : IClassFixture<OperatorPanelApiFactory>
{
    private const string SearchPath = "/api/panel/returns/search";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly OperatorPanelApiFactory _factory;

    public PanelReturnsControllerTests(OperatorPanelApiFactory factory) => _factory = factory;

    private sealed record ReturnCustomer(Guid CustomerId, string Name, string? Username);
    private sealed record LoginBody(string Token, string RefreshToken, Guid OperatorId);

    [Fact]
    public async Task YalnizIade_AdVeTelefon_KendiLisansinda()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..10];
        var national = TestPhone.NewNational();
        var phone = "+90" + national;

        // Sahibin ilk lisansı L1; eleman ikinci lisans L2'ye bağlı ve yalnız iade açık.
        var l1 = NewLicense(customerId, now.AddDays(-2), sectionsEnabled: false);
        var l2 = NewLicense(customerId, now.AddDays(-1), sectionsEnabled: true);
        var canonical = Projection(l2.Id, $"u{tag}", fullName: $"Ad {tag}", phone: phone);
        // Birleştirmede kopyaya dönmüş eski kayıt: kişisel alanları boş, eski sipariş onun kimliğiyle duruyor.
        var copy = Projection(l2.Id, $"u{tag}", mergedInto: canonical.Id);
        // KVKK ile silinmiş müşteri: kullanıcı adı ve siparişi kalır, aramada görünmez.
        var purged = Projection(l2.Id, $"u{tag}sil", purgedAt: now);
        // Aynı terimler ve aynı telefon sahibin diğer lisansında: elemana sızmamalı.
        var other = Projection(l1.Id, $"u{tag}diger", fullName: $"Ad {tag} diger", phone: phone);
        // On sınırı için aynı adı paylaşan on bir asıl müşteri.
        var many = Enumerable.Range(0, 11).Select(i => Projection(l2.Id, $"k{tag}{i}", fullName: $"Cok {tag} {i}")).ToList();

        var member = Credential.New();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            db.Licenses.AddRange(l1, l2);
            db.WpfCustomerProjections.AddRange(new[] { canonical, copy, purged, other }.Concat(many));
            db.Orders.AddRange(
                NewOrder(l2.Id, canonical, now.AddDays(-3)),
                // Kopyanın siparişi yeniden adlandırmadan önceki kullanıcı adıyla: yalnız kopya kimliğinden asıla varılır.
                NewOrder(l2.Id, copy, now.AddDays(-20), username: $"eski{tag}"),
                NewOrder(l2.Id, purged, now.AddDays(-5)),
                NewOrder(l1.Id, other, now.AddDays(-1)));
            db.Payments.Add(new Payment
            {
                Id = Guid.NewGuid(), LicenseId = l2.Id, PayerName = $"Ad {tag}", Amount = 100m, PaidAt = now,
                ReferansNo = $"ref-{tag}", Status = PaymentStatus.Pending, CreatedAt = now, UpdatedAt = now,
            });
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = member.Id, LicenseId = l2.Id, Email = member.Email, Name = Guid.NewGuid().ToString("N"),
                PasswordHash = hasher.Hash(member.Password), Role = OperatorRoles.Staff,
                SectionMask = (int)PanelSection.Returns, CreatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var expected = new ReturnCustomer(canonical.Id, canonical.FullName!, canonical.Username);

        // Giriş: ad, kullanıcı adı (kopyanın siparişi dahil) ve telefon aynı asıl müşteriyi bir kez bulur.
        using var client = _factory.CreateClient().WithCurrentPanel();
        var login = await LoginAsync(client, member);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        await ExpectOnlyAsync(client, expected, national, $"Ad {tag}", $"u{tag}", $"eski{tag}", "0" + national, phone);

        // Sonuç gövdesinde telefon, ödeme veya bakiye yok; yalnız üç alan.
        using (var resp = await PostSearchAsync(client, "0" + national))
        {
            var raw = await resp.Content.ReadAsStringAsync();
            raw.Should().NotContain(national);
            using var json = JsonDocument.Parse(raw);
            json.RootElement.EnumerateArray().Single().EnumerateObject().Select(p => p.Name)
                .Should().Equal("customerId", "name", "username");
        }

        // En az iki karakter, en çok on eşleşme.
        (await SearchAsync(client, "u")).Should().BeEmpty();
        (await SearchAsync(client, $"Cok {tag}")).Should().HaveCount(10)
            .And.OnlyContain(c => many.Any(m => m.Id == c.CustomerId));

        // Genel arama müşteri bölümü ister: yalnız iade açık eleman 403.
        using (var resp = await client.GetAsync($"/api/panel/search?q=u{tag}"))
        {
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await resp.Content.ReadFromJsonAsync<ProblemDetails>(Web))!.Title
                .Should().Be(PanelAccessFilter.SectionForbiddenTitle);
        }

        // S05 yenilemesinden sonra yeni jeton aynı bağlı lisansta kalır.
        var renewed = await RefreshAsync(member, login);
        using var renewedClient = _factory.CreateClient().WithCurrentPanel();
        renewedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", renewed.Token);
        await ExpectOnlyAsync(renewedClient, expected, national, $"Ad {tag}", $"u{tag}", "0" + national);

        // Sahibin kapsamı ilk etkin lisansı: aynı terimler yalnız L1'in müşterisini bulur.
        var ownerHits = await SearchAsync(owner, $"Ad {tag}");
        ownerHits.Should().ContainSingle().Which.CustomerId.Should().Be(other.Id);
        (await SearchAsync(owner, "0" + national)).Should().ContainSingle().Which.CustomerId.Should().Be(other.Id);

        // İptal edilen eleman aynı jetonla 401 alır.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var row = await db.OperatorUsers.SingleAsync(o => o.Id == member.Id);
            row.RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        (await PostSearchAsync(renewedClient, $"Ad {tag}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---- HTTP ----

    private static Task<HttpResponseMessage> PostSearchAsync(HttpClient client, string query) =>
        client.PostAsJsonAsync(SearchPath, new { query });

    private static async Task<List<ReturnCustomer>> SearchAsync(HttpClient client, string query)
    {
        using var resp = await PostSearchAsync(client, query);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<List<ReturnCustomer>>(raw, Web)!;
    }

    private static async Task ExpectOnlyAsync(HttpClient client, ReturnCustomer expected, string national, params string[] queries)
    {
        foreach (var query in queries)
        {
            var hits = await SearchAsync(client, query);
            hits.Should().Equal([expected], $"'{(query.Contains(national) ? "telefon" : query)}' tek asıl müşteriyi bulmalı");
        }
    }

    private static async Task<LoginBody> LoginAsync(HttpClient client, Credential who)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email = who.Email, password = who.Password });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<LoginBody>(Web))!;
    }

    private async Task<LoginBody> RefreshAsync(Credential who, LoginBody login)
    {
        using var anon = _factory.CreateClient().WithCurrentPanel();
        var resp = await anon.PostAsJsonAsync("/api/v1/auth/operator-refresh", new { login.RefreshToken });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var next = (await resp.Content.ReadFromJsonAsync<LoginBody>(Web))!;
        next.OperatorId.Should().Be(who.Id);
        next.Token.Should().NotBe(login.Token);
        return next;
    }

    // ---- veri ----

    private sealed record Credential(Guid Id, string Email, string Password)
    {
        public static Credential New() =>
            new(Guid.NewGuid(), $"{Guid.NewGuid():N}@example.test", $"pwd-{Guid.NewGuid():N}");
    }

    private static License NewLicense(Guid customerId, DateTimeOffset issued, bool sectionsEnabled) => new()
    {
        Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD",
        ActivationSlots = 1, IssuedAt = issued, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        OperatorSectionsEnabledAt = sectionsEnabled ? DateTimeOffset.UtcNow : null,
    };

    private static WpfCustomerProjection Projection(
        Guid licenseId, string username, string? fullName = null, string? phone = null,
        Guid? mergedInto = null, DateTimeOffset? purgedAt = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, Platform = "instagram", Username = username,
        FullName = fullName, Phone = phone, MergedIntoId = mergedInto, PurgedAt = purgedAt,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static Order NewOrder(
        Guid licenseId, WpfCustomerProjection customer, DateTimeOffset at, string? username = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customer.Id.ToString("N"), Platform = customer.Platform,
        Username = username ?? customer.Username, MessageText = "kazak", Code = $"K-{Guid.NewGuid():N}"[..10], Price = 100m,
        AddedAt = at, UpdatedAt = at,
    };
}
