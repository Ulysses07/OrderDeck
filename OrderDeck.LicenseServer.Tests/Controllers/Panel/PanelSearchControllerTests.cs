using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

public class PanelSearchControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public PanelSearchControllerTests(ApiFactory factory) => _factory = factory;

    private sealed record SearchResultDto(
        List<CustomerHitDto> Customers,
        List<OrderHitDto> Orders,
        List<PaymentHitDto> Payments);

    private sealed record CustomerHitDto(
        string CustomerId, string Username, string? DisplayName, string Platform, string? Handle = null);

    private sealed record OrderHitDto(
        Guid Id, Guid? SessionId, string? Code, string MessageText,
        string Username, string? DisplayName, decimal Price, DateTimeOffset AddedAt, string? Handle = null);

    private sealed record PaymentHitDto(
        Guid Id, string ReferansNo, string PayerName, decimal Amount,
        string Status, DateTimeOffset CreatedAt);

    private async Task<(HttpClient client, Guid licenseId)> SeedAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        Guid licenseId;
        var now = DateTimeOffset.UtcNow;

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = "LDK-SEARCH-" + Guid.NewGuid().ToString("N"),
            CustomerId = customerId,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = now,
            ExpiresAt = now.AddDays(30)
        };
        db.Licenses.Add(license);
        licenseId = license.Id;

        db.Orders.AddRange(
            new Order
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = "cust_alpha",
                Platform = "youtube", Username = "alibaba", DisplayName = "Ali Baba",
                MessageText = "Yeşil kazak", Code = "AB-001", Price = 100m,
                AddedAt = now.AddMinutes(-5), UpdatedAt = now
            },
            new Order
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = "cust_beta",
                Platform = "instagram", Username = "beyza", DisplayName = "Beyza",
                MessageText = "Mavi kazak", Code = "BZ-002", Price = 150m,
                AddedAt = now.AddMinutes(-3), UpdatedAt = now
            });

        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(), LicenseId = licenseId,
            PayerName = "Ali Baba", Amount = 100m, PaidAt = now.AddMinutes(-10),
            ReferansNo = "TXN-12345-ABC", Status = PaymentStatus.Pending,
            CreatedAt = now, UpdatedAt = now
        });

        await db.SaveChangesAsync();
        return (client, licenseId);
    }

    [Fact]
    public async Task Search_finds_customer_by_username()
    {
        var (client, _) = await SeedAsync();
        var resp = await client.GetAsync("/api/panel/search?q=ali");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SearchResultDto>();
        body!.Customers.Should().ContainSingle(c => c.Username == "alibaba");
    }

    [Fact]
    public async Task Search_finds_order_by_code()
    {
        var (client, _) = await SeedAsync();
        var resp = await client.GetAsync("/api/panel/search?q=BZ-002");
        var body = await resp.Content.ReadFromJsonAsync<SearchResultDto>();
        body!.Orders.Should().ContainSingle(o => o.Code == "BZ-002");
    }

    [Fact]
    public async Task Search_finds_payment_by_referansNo()
    {
        var (client, _) = await SeedAsync();
        var resp = await client.GetAsync("/api/panel/search?q=12345");
        var body = await resp.Content.ReadFromJsonAsync<SearchResultDto>();
        body!.Payments.Should().ContainSingle(p => p.ReferansNo.Contains("12345"));
    }

    [Fact]
    public async Task Short_query_returns_empty()
    {
        var (client, _) = await SeedAsync();
        var resp = await client.GetAsync("/api/panel/search?q=a");
        var body = await resp.Content.ReadFromJsonAsync<SearchResultDto>();
        body!.Customers.Should().BeEmpty();
        body.Orders.Should().BeEmpty();
        body.Payments.Should().BeEmpty();
    }

    [Fact]
    public async Task Empty_query_returns_empty()
    {
        var (client, _) = await SeedAsync();
        var resp = await client.GetAsync("/api/panel/search?q=");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<SearchResultDto>();
        body!.Customers.Should().BeEmpty();
    }

    [Fact]
    public async Task Arama_banka_referansiyla_dekontu_listeden_dusurmez()
    {
        // Banka satırının referansı "bank:{hareket}:{n}" (tasarım §2.3; satırı "Evet" yazar): kısa bir arama ondaki hex'e de vurur.
        // Adsız ve daha yeni on banka satırı 10'luk listeyi doldurup aynı terimle bulunan dekontu düşürürdü; banka onayları yalnız
        // havale listesinde görünür. Terim (t) ve değerler üretilir.
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var t = Guid.NewGuid().ToString("N")[..4];
        var now = DateTimeOffset.UtcNow;
        var receiptId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var licenseId = Guid.NewGuid();
            db.Licenses.Add(new License
            {
                Id = licenseId, LicenseKey = "LDK-SEARCH-" + Guid.NewGuid().ToString("N"), CustomerId = customerId, SkuCode = "STD",
                ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30)
            });
            db.Payments.Add(new Payment
            {
                Id = receiptId, LicenseId = licenseId, PayerName = $"p-{Guid.NewGuid():N}", Amount = 100m, PaidAt = now.AddHours(-1),
                ReferansNo = $"r-{t}-{Guid.NewGuid():N}", Status = PaymentStatus.Pending,
                CreatedAt = now.AddMinutes(-30), UpdatedAt = now.AddMinutes(-30)
            });
            for (var i = 0; i < 10; i++)
                db.Payments.Add(new Payment
                {
                    Id = Guid.NewGuid(), LicenseId = licenseId, Source = PaymentSource.Bank, PayerName = "", Amount = 100m,
                    PaidAt = now.AddMinutes(-i), ReferansNo = $"bank:{t}{Guid.NewGuid():N}:1", BankTransactionId = Guid.NewGuid(),
                    Status = PaymentStatus.Approved, ApprovalSource = PaymentApprovalSource.BankHuman, ApprovedAt = now,
                    CreatedAt = now.AddMinutes(-i), UpdatedAt = now.AddMinutes(-i)
                });
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync($"/api/panel/search?q={t}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<SearchResultDto>())!.Payments.Select(p => p.Id)
            .Should().Equal(new[] { receiptId }, "dekont listede, banka satırı yok");
    }

    // ─── Handle (ortak sözleşme 2026-12-19) ───────────────────────────────────

    private async Task<SearchResultDto> SearchAsync(HttpClient client, string q)
    {
        var resp = await client.GetAsync($"/api/panel/search?q={Uri.EscapeDataString(q)}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK, q);
        return (await resp.Content.ReadFromJsonAsync<SearchResultDto>())!;
    }

    /// <summary>Sorgunun başındaki <c>@</c> kırpılır: "@ali" yazan, kullanıcı adı <c>@</c>'siz saklanan müşteriyi de bulur.
    /// En kısa sorgu kırpılmış hâle bakar: "@a" tek harftir, "@" ve "@@" boştur.</summary>
    [Fact]
    public async Task Search_bastaki_at_isareti_kirpilir_en_kisa_sorgu_kirpilmis_hale_bakar()
    {
        var (client, _) = await SeedAsync();

        (await SearchAsync(client, "@ali")).Customers.Should().ContainSingle(c => c.Username == "alibaba");
        (await SearchAsync(client, " @@ali ")).Customers.Should().ContainSingle(c => c.Username == "alibaba");
        (await SearchAsync(client, "@BZ-002")).Orders.Should().ContainSingle(o => o.Code == "BZ-002", "@ her grupta kırpılır");
        foreach (var q in new[] { "@a", "@", "@@", " @ " })
        {
            var body = await SearchAsync(client, q);
            body.Customers.Should().BeEmpty("'{0}' kırpılınca 2 karakterden kısa", q);
            body.Orders.Should().BeEmpty();
            body.Payments.Should().BeEmpty();
        }
    }

    /// <summary>YouTube kanal kimliğiyle (<c>UC…</c>) kayıtlı müşteri takma adıyla bulunur (<c>@</c>'li de <c>@</c>'siz de) ve
    /// isabetler gösterilecek tanıtıcıyı verir (<c>handle</c>): müşteri ve sipariş isabetinde takma ad; kanal kimliği
    /// <c>username</c>'de aynen kalır. Başka platformun isabetinde tanıtıcı kullanıcı adının kendisi.</summary>
    [Fact]
    public async Task Search_kanal_kimlikli_musteriyi_takma_adiyla_bulur_isabetler_handle_tasir()
    {
        var (client, licenseId) = await SeedAsync();
        var channelId = "UC" + $"{Guid.NewGuid():N}"[..22];
        var stem = $"kanal{Guid.NewGuid():N}"[..15];
        var handle = $"@{stem}";
        var code = $"YT-{Guid.NewGuid():N}"[..11];
        var customerId = Guid.NewGuid().ToString("N");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Orders.Add(new Order
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, CustomerId = customerId,
                Platform = "youtube", Username = channelId, DisplayName = handle,
                MessageText = "Kırmızı kazak", Code = code, Price = 120m,
                AddedAt = DateTimeOffset.UtcNow.AddMinutes(-1), UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        // Büyük-küçük harf burada sınanmaz: InMemory Contains harf duyarlıdır (SQL Server'ın harmanı değildir).
        foreach (var q in new[] { handle, stem })
        {
            var hit = (await SearchAsync(client, q)).Customers.Should().ContainSingle(q).Subject;
            hit.Should().Be(new CustomerHitDto(customerId, channelId, handle, "youtube", handle));
        }
        var orderHit = (await SearchAsync(client, code)).Orders.Should().ContainSingle().Subject;
        (orderHit.Username, orderHit.DisplayName, orderHit.Handle).Should().Be((channelId, handle, handle));

        var other = await SearchAsync(client, "beyza");
        other.Customers.Should().ContainSingle().Which.Handle.Should().Be("beyza", "kanal kimliği olmayan kullanıcı adı aynen");
        (await SearchAsync(client, "BZ-002")).Orders.Should().ContainSingle().Which.Handle.Should().Be("beyza");
    }
}
