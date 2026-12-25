using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers;

public sealed class IntakeFormControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public IntakeFormControllerTests(ApiFactory factory) => _factory = factory;

    private async Task<(HttpClient client, Guid customerId)> CreateAuthedClientAsync()
    {
        var client = _factory.CreateClient();
        var email = $"ifc-{Guid.NewGuid():N}@x";
        await client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, name = "IFC", password = "secret-password" });

        Guid tokenId, customerId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var customer = await db.Customers.FirstAsync(c => c.Email == email);
            customerId = customer.Id;
            var token = await db.EmailConfirmationTokens
                .Where(t => t.CustomerId == customerId).FirstAsync();
            tokenId = token.Token;

            // Aktif lisans seed
            db.Licenses.Add(new License
            {
                Id = Guid.NewGuid(),
                LicenseKey = "LDK-IFC-" + Guid.NewGuid().ToString("N"),
                CustomerId = customerId,
                SkuCode = "STD",
                ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
            });
            await db.SaveChangesAsync();
        }
        await client.GetAsync($"/api/v1/auth/confirm-email/{tokenId}");

        var loginResp = await client.PostAsJsonAsync("/api/v1/auth/login",
            new { email, password = "secret-password" });
        var login = await loginResp.Content.ReadFromJsonAsync<LoginBody>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.Token);
        return (client, customerId);
    }

    [Fact]
    public async Task Get_intake_form_returns_404_when_not_configured()
    {
        var (client, _) = await CreateAuthedClientAsync();
        var resp = await client.GetAsync("/api/v1/me/intake-form");
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Put_intake_form_creates_config_and_returns_200()
    {
        var (client, _) = await CreateAuthedClientAsync();
        var slug = $"s-{Guid.NewGuid():N}"[..10];

        var resp = await client.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug,
            whatsAppPhone = TestPhone.NewE164(),
            customTitle = "Test Form",
            isActive = true
        });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<IntakeFormBody>();
        body!.slug.Should().Be(slug);
        body.formUrl.Should().EndWith($"/musteri-kayit/{slug}");
    }

    [Fact]
    public async Task Get_intake_form_returns_200_after_put()
    {
        var (client, _) = await CreateAuthedClientAsync();
        var slug = $"s-{Guid.NewGuid():N}"[..10];

        await client.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug, whatsAppPhone = TestPhone.NewE164(), isActive = true
        });

        var resp = await client.GetAsync("/api/v1/me/intake-form");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<IntakeFormBody>();
        body!.slug.Should().Be(slug);
    }

    [Fact]
    public async Task Put_intake_form_returns_400_for_invalid_slug()
    {
        var (client, _) = await CreateAuthedClientAsync();
        var resp = await client.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug = "ADMIN", whatsAppPhone = TestPhone.NewE164()
        });
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Put_intake_form_returns_400_for_invalid_phone()
    {
        var (client, _) = await CreateAuthedClientAsync();
        var resp = await client.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug = $"s-{Guid.NewGuid():N}"[..10], whatsAppPhone = "abc"
        });
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Put_intake_form_returns_409_for_slug_taken_by_another_customer()
    {
        var (client1, _) = await CreateAuthedClientAsync();
        var (client2, _) = await CreateAuthedClientAsync();
        var slug = $"s-{Guid.NewGuid():N}"[..10];

        var first = await client1.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug, whatsAppPhone = TestPhone.NewE164()
        });
        first.StatusCode.Should().Be(HttpStatusCode.OK);

        var second = await client2.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug, whatsAppPhone = TestPhone.NewE164()
        });
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Get_form_submissions_returns_empty_array_initially_then_includes_new_after_seed()
    {
        var (client, customerId) = await CreateAuthedClientAsync();
        var slug = $"s-{Guid.NewGuid():N}"[..10];
        await client.PutAsJsonAsync("/api/v1/me/intake-form",
            new { slug, whatsAppPhone = TestPhone.NewE164() });

        // Initial: empty
        var resp1 = await client.GetAsync("/api/v1/me/form-submissions");
        resp1.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows1 = await resp1.Content.ReadFromJsonAsync<List<SubmissionBody>>();
        rows1!.Count.Should().Be(0);

        // Seed submission
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var cfg = await db.IntakeFormConfigs.FirstAsync(c => c.CustomerId == customerId);
            db.IntakeFormSubmissions.Add(new IntakeFormSubmission
            {
                Id = Guid.NewGuid(),
                IntakeFormConfigId = cfg.Id,
                Username = "uname",
                FullName = "Full Name",
                Address = "Test Address",
                // Kararlılık ufkunun gerisinde: uç, son saniyelerde yazılan
                // satırları bilerek okumuyor (bkz. ReverseSyncCursor).
                SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var resp2 = await client.GetAsync("/api/v1/me/form-submissions");
        var rows2 = await resp2.Content.ReadFromJsonAsync<List<SubmissionBody>>();
        rows2!.Count.Should().Be(1);
        rows2[0].username.Should().Be("uname");
    }

    /// <summary>Akışın ad alanları yazım düzeltmesinden geçer (spec 2026-12-22 §9 #6) ama yalnız düzeltme kaydının
    /// listesindeki gönderimde değişir: listede olmayan gönderimin altı ad alanı kayıtlı hâliyle, kendi yerinde gelir.
    /// Kapatma anahtarı kapalıdır; akışın yeniden yazımı ondan bağımsızdır.</summary>
    [Fact]
    public async Task Get_form_submissions_listede_olmayan_gonderimin_ad_alanlari_aynen_gelir()
    {
        _factory.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("akışın yeniden yazımı kapatma anahtarından bağımsızdır; test anahtar kapalıyken koşar");
        var (client, customerId) = await CreateAuthedClientAsync();
        await client.PutAsJsonAsync("/api/v1/me/intake-form",
            new { slug = $"s-{Guid.NewGuid():N}"[..10], whatsAppPhone = TestPhone.NewE164() });
        var suffix = Guid.NewGuid().ToString("N");
        var submission = new IntakeFormSubmission
        {
            Id = Guid.NewGuid(),
            Username = $"@yt{suffix}",
            YouTubeUsername = $"@yt{suffix}",
            YouTubeChannelId = "UC" + suffix[..22],
            InstagramUsername = $"ig{suffix}",
            FacebookUsername = $"fb{suffix}",
            TikTokUsername = $"tt{suffix}",
            FullName = $"ad-{suffix}",
            Address = "-",
            SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            submission.IntakeFormConfigId = (await db.IntakeFormConfigs.FirstAsync(c => c.CustomerId == customerId)).Id;
            db.IntakeFormSubmissions.Add(submission);
            await db.SaveChangesAsync();
        }

        var rows = await (await client.GetAsync("/api/v1/me/form-submissions")).Content
            .ReadFromJsonAsync<List<SubmissionNamesBody>>();

        rows.Should().ContainSingle().Which.Should().Be(new SubmissionNamesBody(
            submission.Id, submission.Username, submission.YouTubeUsername, submission.InstagramUsername,
            submission.FacebookUsername, submission.TikTokUsername, submission.YouTubeChannelId));
    }

    /// <summary>Şirket adına fatura (spec 2026-12-23 §7): akış gönderimin fatura bloğunu sona ekli sekiz alanla verir;
    /// vergi no bugünkü TCKN gibi çözülmüş gider (masaüstü kendi kolonuna düz yazar).</summary>
    [Fact]
    public async Task Get_form_submissions_fatura_alanlarini_vergi_nosu_cozulmus_doner()
    {
        var (client, customerId) = await CreateAuthedClientAsync();
        await client.PutAsJsonAsync("/api/v1/me/intake-form",
            new { slug = $"s-{Guid.NewGuid():N}"[..10], whatsAppPhone = TestPhone.NewE164() });
        var vkn = TestVkn.NewValid();
        var id = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.IntakeFormSubmissions.Add(new IntakeFormSubmission
            {
                Id = id,
                IntakeFormConfigId = (await db.IntakeFormConfigs.FirstAsync(c => c.CustomerId == customerId)).Id,
                Username = "ornek_hesap",
                FullName = "Örnek Müşteri",
                Address = "Atatürk Cad. No:12",
                SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                InvoiceTitle = "Örnek Tekstil Ltd. Şti.",
                InvoiceTaxNumberProtected = scope.ServiceProvider.GetRequiredService<TcknProtector>().Protect(vkn),
                InvoiceTaxOffice = "Kozyatağı",
                InvoiceEInvoiceDeclared = true,
                InvoiceAddressSameAsShipping = false,
                InvoiceCity = "Ankara",
                InvoiceDistrict = "Çankaya",
                InvoiceAddress = "Fatura Sk. No:3",
            });
            await db.SaveChangesAsync();
        }

        var rows = await (await client.GetAsync("/api/v1/me/form-submissions")).Content
            .ReadFromJsonAsync<List<SubmissionInvoiceBody>>();

        rows.Should().ContainSingle().Which.Should().Be(new SubmissionInvoiceBody(
            id, "Örnek Tekstil Ltd. Şti.", vkn, "Kozyatağı", true, false, "Ankara", "Çankaya", "Fatura Sk. No:3"));
    }

    [Fact]
    public async Task Get_form_submissions_faturasiz_gonderimde_alanlar_null()
    {
        var (client, customerId) = await CreateAuthedClientAsync();
        await client.PutAsJsonAsync("/api/v1/me/intake-form",
            new { slug = $"s-{Guid.NewGuid():N}"[..10], whatsAppPhone = TestPhone.NewE164() });
        var id = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.IntakeFormSubmissions.Add(new IntakeFormSubmission
            {
                Id = id,
                IntakeFormConfigId = (await db.IntakeFormConfigs.FirstAsync(c => c.CustomerId == customerId)).Id,
                Username = "ornekhesap",
                FullName = "Örnek Müşteri",
                Address = "Atatürk Cad. No:12",
                SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            });
            await db.SaveChangesAsync();
        }

        using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/v1/me/form-submissions"));

        var row = doc.RootElement.EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("id").GetGuid().Should().Be(id);
        foreach (var field in InvoiceFields)
        {
            row.TryGetProperty(field, out var value).Should().BeTrue($"akış {field} alanını faturasız gönderimde de taşır");
            value.ValueKind.Should().Be(JsonValueKind.Null, $"faturasız gönderimde {field} boş");
        }
    }

    /// <summary>Vergi no çözülemezse (anahtar kaybı ya da bozuk yük: <see cref="TcknProtector.Unprotect"/> null döner)
    /// blok hiç gitmez: sekiz fatura alanının hepsi null, öbür yedisi dolu olsa da (karışık blok yok, plan Global
    /// Constraints). Gönderimin kendi alanları aynen gelir.</summary>
    [Fact]
    public async Task Get_form_submissions_vergi_nosu_cozulemezse_fatura_blogu_hic_gitmez()
    {
        var (client, customerId) = await CreateAuthedClientAsync();
        await client.PutAsJsonAsync("/api/v1/me/intake-form",
            new { slug = $"s-{Guid.NewGuid():N}"[..10], whatsAppPhone = TestPhone.NewE164() });
        var id = Guid.NewGuid();
        var phone = TestPhone.NewE164();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.IntakeFormSubmissions.Add(new IntakeFormSubmission
            {
                Id = id,
                IntakeFormConfigId = (await db.IntakeFormConfigs.FirstAsync(c => c.CustomerId == customerId)).Id,
                Username = "ornek_hesap",
                FullName = "Örnek Müşteri",
                Address = "Atatürk Cad. No:12",
                Phone = phone,
                City = "İstanbul",
                District = "Kadıköy",
                SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                InvoiceTitle = "Örnek Tekstil Ltd. Şti.",
                // Data Protection önekli ama çözülemeyen yük (anahtar halkasında karşılığı yok).
                InvoiceTaxNumberProtected = "CfDJ8" + Guid.NewGuid().ToString("N"),
                InvoiceTaxOffice = "Kozyatağı",
                InvoiceEInvoiceDeclared = true,
                InvoiceAddressSameAsShipping = false,
                InvoiceCity = "Ankara",
                InvoiceDistrict = "Çankaya",
                InvoiceAddress = "Fatura Sk. No:3",
            });
            await db.SaveChangesAsync();
        }

        using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/v1/me/form-submissions"));

        var row = doc.RootElement.EnumerateArray().Should().ContainSingle().Subject;
        foreach (var field in InvoiceFields)
            row.GetProperty(field).ValueKind.Should().Be(JsonValueKind.Null, $"çözülemeyen vergi nolu blokta {field} gitmez");
        row.GetProperty("id").GetGuid().Should().Be(id);
        row.GetProperty("username").GetString().Should().Be("ornek_hesap");
        row.GetProperty("fullName").GetString().Should().Be("Örnek Müşteri");
        row.GetProperty("address").GetString().Should().Be("Atatürk Cad. No:12");
        row.GetProperty("phone").GetString().Should().Be(phone);
        row.GetProperty("city").GetString().Should().Be("İstanbul");
        row.GetProperty("district").GetString().Should().Be("Kadıköy");
    }

    /// <summary>Akışın fatura alanları, tel adlarıyla (masaüstünün <c>IntakeFormSubmissionDto</c>'su aynı adları okur).</summary>
    private static readonly string[] InvoiceFields =
    {
        "invoiceTitle", "invoiceTaxNumber", "invoiceTaxOffice", "invoiceEInvoiceDeclared",
        "invoiceAddressSameAsShipping", "invoiceCity", "invoiceDistrict", "invoiceAddress",
    };

    [Fact]
    public async Task Put_InstagramDmBotEnabled_true_then_Get_returns_true_and_persists_in_db()
    {
        var (client, customerId) = await CreateAuthedClientAsync();
        var slug = $"s-{Guid.NewGuid():N}"[..10];

        var putResp = await client.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug,
            whatsAppPhone = TestPhone.NewE164(),
            isActive = true,
            instagramDmBotEnabled = true
        });
        putResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var putBody = await putResp.Content.ReadFromJsonAsync<IntakeFormBody>();
        putBody!.instagramDmBotEnabled.Should().BeTrue();

        var getResp = await client.GetAsync("/api/v1/me/intake-form");
        getResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var getBody = await getResp.Content.ReadFromJsonAsync<IntakeFormBody>();
        getBody!.instagramDmBotEnabled.Should().BeTrue();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var cfg = await db.IntakeFormConfigs.FirstAsync(c => c.CustomerId == customerId);
        cfg.InstagramDmBotEnabled.Should().BeTrue();
    }

    /// <summary>Bu uca yazan tek istemci WPF'in Ayarlar → Kayıt formu → Kaydet'i ve
    /// gövdesinde bayrak hiç yok (<c>IntakeFormUpsertRequest</c>). Eksik alan
    /// "değiştirme" demektir: kayıt kendi alanlarını yazar, açık bot kapanmaz.
    /// Eski sözleşmede eksik alan false sayılıyordu ve her Kaydet botu sessizce
    /// kapatıyordu (panel bu ucu hiç çağırmadı).</summary>
    [Fact]
    public async Task Put_bayragi_gondermezse_mevcut_deger_korunur()
    {
        var (client, customerId) = await CreateAuthedClientAsync();
        var slug = $"s-{Guid.NewGuid():N}"[..10];
        var phone = TestPhone.NewE164();

        await client.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug,
            whatsAppPhone = phone,
            isActive = true,
            instagramDmBotEnabled = true
        });

        // WPF gövdesinin birebiri: bu dört alan var, bayrak yok.
        var putResp = await client.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug,
            whatsAppPhone = phone,
            customTitle = "Yeni başlık",
            isActive = true
        });
        putResp.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var cfg = await db.IntakeFormConfigs.FirstAsync(c => c.CustomerId == customerId);
        cfg.CustomTitle.Should().Be("Yeni başlık");
        cfg.InstagramDmBotEnabled.Should().BeTrue();
    }

    /// <summary>Eksik alanın korunması kapatma yolunu kapatmaz: bayrak gövdede
    /// açıkça false gelirse bot kapanır.</summary>
    [Fact]
    public async Task Put_bayrak_acikca_false_gelirse_kapanir()
    {
        var (client, customerId) = await CreateAuthedClientAsync();
        var slug = $"s-{Guid.NewGuid():N}"[..10];
        var phone = TestPhone.NewE164();

        await client.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug,
            whatsAppPhone = phone,
            isActive = true,
            instagramDmBotEnabled = true
        });

        var putResp = await client.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug,
            whatsAppPhone = phone,
            isActive = true,
            instagramDmBotEnabled = false
        });
        putResp.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var cfg = await db.IntakeFormConfigs.FirstAsync(c => c.CustomerId == customerId);
        cfg.InstagramDmBotEnabled.Should().BeFalse();
    }

    /// <summary>Bot yalnız açık bir true ile açılır (Page token'ı ancak o zaman
    /// sunucuda saklanır): ilk kayıtta bayrak gelmezse kapalı başlar.</summary>
    [Fact]
    public async Task Put_ilk_kayitta_bayrak_gelmezse_kapali_baslar()
    {
        var (client, customerId) = await CreateAuthedClientAsync();
        var slug = $"s-{Guid.NewGuid():N}"[..10];

        var putResp = await client.PutAsJsonAsync("/api/v1/me/intake-form", new
        {
            slug,
            whatsAppPhone = TestPhone.NewE164(),
            customTitle = (string?)null,
            isActive = true
        });
        putResp.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var cfg = await db.IntakeFormConfigs.FirstAsync(c => c.CustomerId == customerId);
        cfg.InstagramDmBotEnabled.Should().BeFalse();
    }

    private sealed record LoginBody(string Token, DateTimeOffset ExpiresAt);
    private sealed record IntakeFormBody(string slug, string whatsAppPhone, string? customTitle, bool isActive, string formUrl, bool instagramDmBotEnabled);
    private sealed record SubmissionBody(Guid id, string username, string fullName, string address, DateTimeOffset submittedAt);
    private sealed record SubmissionNamesBody(
        Guid id, string username, string? youTubeUsername, string? instagramUsername, string? facebookUsername,
        string? tikTokUsername, string? youTubeChannelId);
    private sealed record SubmissionInvoiceBody(
        Guid id, string? invoiceTitle, string? invoiceTaxNumber, string? invoiceTaxOffice, bool? invoiceEInvoiceDeclared,
        bool? invoiceAddressSameAsShipping, string? invoiceCity, string? invoiceDistrict, string? invoiceAddress);
}
