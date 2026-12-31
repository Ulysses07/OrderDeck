using FluentAssertions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.IntakeForm;

public sealed class IntakeFormServiceTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public IntakeFormServiceTests(ApiFactory factory) => _factory = factory;

    private async Task<Customer> SeedCustomerAsync(bool withActiveLicense = true)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var c = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"if-{Guid.NewGuid():N}@x",
            Name = "If",
            PasswordHash = "x",
            CreatedAt = DateTimeOffset.UtcNow,
            EmailConfirmedAt = DateTimeOffset.UtcNow
        };
        db.Customers.Add(c);
        if (withActiveLicense)
        {
            db.Licenses.Add(new License
            {
                Id = Guid.NewGuid(),
                LicenseKey = "LDK-" + Guid.NewGuid().ToString("N"),
                CustomerId = c.Id,
                SkuCode = "STD",
                ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
            });
        }
        await db.SaveChangesAsync();
        return c;
    }

    [Fact]
    public async Task UpsertConfigAsync_creates_new_config_when_none_exists()
    {
        var customer = await SeedCustomerAsync();
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();

        var slug = $"slug-{Guid.NewGuid():N}"[..15];
        var phone = TestPhone.NewE164();
        var cfg = await svc.UpsertConfigAsync(customer.Id, slug, phone, "Title", true, default);

        cfg.Slug.Should().Be(slug);
        cfg.WhatsAppPhone.Should().Be(phone);
        cfg.IsActive.Should().BeTrue();
        cfg.CreatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task UpsertConfigAsync_updates_existing_config()
    {
        var customer = await SeedCustomerAsync();
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();

        var slug1 = $"slug-{Guid.NewGuid():N}"[..15];
        var slug2 = $"slug-{Guid.NewGuid():N}"[..15];
        // Aynı üretilen gövde, farklı son hane: iki numara kesin farklı.
        var govde = TestPhone.NewNational()[..9];
        var ilkTelefon = $"+90{govde}1";
        var yeniTelefon = $"+90{govde}2";
        await svc.UpsertConfigAsync(customer.Id, slug1, ilkTelefon, null, true, default);
        var updated = await svc.UpsertConfigAsync(customer.Id, slug2, yeniTelefon, "New", false, default);

        updated.Slug.Should().Be(slug2);
        updated.WhatsAppPhone.Should().Be(yeniTelefon);
        updated.CustomTitle.Should().Be("New");
        updated.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task UpsertConfigAsync_throws_SlugAlreadyTaken_when_used_by_another_customer()
    {
        var c1 = await SeedCustomerAsync();
        var c2 = await SeedCustomerAsync();
        var slug = $"slug-{Guid.NewGuid():N}"[..15];

        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();

        await svc.UpsertConfigAsync(c1.Id, slug, TestPhone.NewE164(), null, true, default);

        var act = async () => await svc.UpsertConfigAsync(c2.Id, slug, TestPhone.NewE164(), null, true, default);
        var ex = await act.Should().ThrowAsync<IntakeFormService.SlugAlreadyTakenException>();
        ex.Which.Slug.Should().Be(slug);
    }

    [Fact]
    public async Task GetActiveBySlugAsync_returns_config_when_license_active_and_form_active()
    {
        var customer = await SeedCustomerAsync(withActiveLicense: true);
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();
        var slug = $"slug-{Guid.NewGuid():N}"[..15];
        await svc.UpsertConfigAsync(customer.Id, slug, TestPhone.NewE164(), null, true, default);

        var loaded = await svc.GetActiveBySlugAsync(slug, default);

        loaded.Should().NotBeNull();
        loaded!.Slug.Should().Be(slug);
    }

    [Fact]
    public async Task GetActiveBySlugAsync_returns_null_when_form_isactive_false()
    {
        var customer = await SeedCustomerAsync(withActiveLicense: true);
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();
        var slug = $"slug-{Guid.NewGuid():N}"[..15];
        await svc.UpsertConfigAsync(customer.Id, slug, TestPhone.NewE164(), null, isActive: false, default);

        var loaded = await svc.GetActiveBySlugAsync(slug, default);

        loaded.Should().BeNull();
    }

    [Fact]
    public async Task GetActiveBySlugAsync_returns_null_when_customer_has_no_active_license()
    {
        var customer = await SeedCustomerAsync(withActiveLicense: false);
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();
        var slug = $"slug-{Guid.NewGuid():N}"[..15];
        await svc.UpsertConfigAsync(customer.Id, slug, TestPhone.NewE164(), null, true, default);

        var loaded = await svc.GetActiveBySlugAsync(slug, default);

        loaded.Should().BeNull();
    }

    [Fact]
    public async Task SaveSubmissionAsync_persists_submission_with_audit_fields()
    {
        var customer = await SeedCustomerAsync();
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();
        var slug = $"slug-{Guid.NewGuid():N}"[..15];
        var cfg = await svc.UpsertConfigAsync(customer.Id, slug, TestPhone.NewE164(), null, true, default);

        var submission = await svc.SaveSubmissionAsync(
            cfg.Id, "uname", "Full Name", "Address",
            "10.0.0.5", "TestAgent/1.0", default);

        submission.Username.Should().Be("uname");
        submission.IpAddress.Should().Be("10.0.0.5");
        submission.UserAgent.Should().Be("TestAgent/1.0");

        using var s2 = _factory.Services.CreateScope();
        var db = s2.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var stored = await db.IntakeFormSubmissions.FirstOrDefaultAsync(s => s.Id == submission.Id);
        stored.Should().NotBeNull();
    }

    /// <summary>KVKK kanıtı ikili: sürüm ve zaman birlikte yazılır, zaman
    /// gönderim damgasıyla aynı okumadan gelir.</summary>
    [Fact]
    public async Task SaveSubmissionAsync_kvkk_surumu_verilince_onay_zamani_gonderim_damgasiyla_yazilir()
    {
        var customer = await SeedCustomerAsync();
        var cfg = await SeedConfigAsync(customer.Id);
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();

        var submission = await svc.SaveSubmissionAsync(
            cfg.Id,
            youTubeUsername: null, instagramUsername: "kvkkservis",
            facebookUsername: null, tikTokUsername: null,
            legacyUsername: "kvkkservis", fullName: "Full Name", address: "Address",
            phone: null, email: null, tckn: null, whatsAppConsent: false, smsConsent: false,
            ipAddress: null, userAgent: null,
            kvkkTextVersion: KvkkNotice.TextVersion);

        using var s2 = _factory.Services.CreateScope();
        var stored = await s2.ServiceProvider.GetRequiredService<LicenseDbContext>()
            .IntakeFormSubmissions.AsNoTracking().SingleAsync(s => s.Id == submission.Id);
        stored.KvkkTextVersion.Should().Be(KvkkNotice.TextVersion);
        stored.KvkkAcknowledgedAt.Should().Be(stored.SubmittedAt);
    }

    /// <summary>Sürüm verilmeyen çağrı (eski aşırı yüklemeler) onay UYDURMAZ:
    /// iki alan da boş kalır.</summary>
    [Fact]
    public async Task SaveSubmissionAsync_kvkk_surumu_yoksa_iki_alan_da_bos_kalir()
    {
        var customer = await SeedCustomerAsync();
        var cfg = await SeedConfigAsync(customer.Id);
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();

        var submission = await svc.SaveSubmissionAsync(
            cfg.Id, "uname", "Full Name", "Address", null, null, default);

        submission.KvkkTextVersion.Should().BeNull();
        submission.KvkkAcknowledgedAt.Should().BeNull();
    }

    /// <summary>Şirket adına fatura (spec 2026-12-23 §7): Kurumsal gönderimin bloğu sekiz kolona yazılır, vergi no
    /// TCKN gibi şifreli (<see cref="OrderDeck.LicenseServer.Services.Privacy.TcknProtector"/>, ortak amaç).</summary>
    [Fact]
    public async Task SaveSubmissionAsync_kurumsal_blogu_sifreli_vergi_noyla_yazar()
    {
        var customer = await SeedCustomerAsync();
        var cfg = await SeedConfigAsync(customer.Id);
        var vkn = TestVkn.NewValid();
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();

        var submission = await svc.SaveSubmissionAsync(
            cfg.Id,
            youTubeUsername: null, instagramUsername: "ornek_hesap",
            facebookUsername: null, tikTokUsername: null,
            legacyUsername: "ornek_hesap", fullName: "Örnek Müşteri", address: "Atatürk Cad. No:12",
            phone: null, email: null, tckn: null, whatsAppConsent: false, smsConsent: false,
            ipAddress: null, userAgent: null,
            invoice: new CompanyInvoice(
                "Örnek Tekstil Ltd. Şti.", vkn, "Kozyatağı", EInvoiceDeclared: true, AddressSameAsShipping: false,
                City: "Ankara", District: "Çankaya", Address: "Fatura Sk. No:3"));

        using var s2 = _factory.Services.CreateScope();
        var stored = await s2.ServiceProvider.GetRequiredService<LicenseDbContext>()
            .IntakeFormSubmissions.AsNoTracking().SingleAsync(s => s.Id == submission.Id);
        stored.InvoiceTitle.Should().Be("Örnek Tekstil Ltd. Şti.");
        stored.InvoiceTaxNumberProtected.Should().StartWith("CfDJ8", "vergi no düz metin saklanmaz")
            .And.NotContain(vkn);
        s2.ServiceProvider.GetRequiredService<OrderDeck.LicenseServer.Services.Privacy.TcknProtector>()
            .Unprotect(stored.InvoiceTaxNumberProtected).Should().Be(vkn);
        stored.InvoiceTaxOffice.Should().Be("Kozyatağı");
        stored.InvoiceEInvoiceDeclared.Should().BeTrue();
        stored.InvoiceAddressSameAsShipping.Should().BeFalse();
        stored.InvoiceCity.Should().Be("Ankara");
        stored.InvoiceDistrict.Should().Be("Çankaya");
        stored.InvoiceAddress.Should().Be("Fatura Sk. No:3");
        stored.TcknProtected.Should().BeNull("vergi no TC Kimlik No kolonuna yazılmaz");
    }

    /// <summary>Faturasız gönderim (Bireysel, anahtar kapalı ya da eski çağrı): sekiz kolon boş; öbür alanlar bugünkü
    /// gibi yazılır.</summary>
    [Fact]
    public async Task SaveSubmissionAsync_fatura_yoksa_sekiz_kolon_bos()
    {
        var customer = await SeedCustomerAsync();
        var cfg = await SeedConfigAsync(customer.Id);
        var tckn = TestTckn.NewValid();
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();

        var submission = await svc.SaveSubmissionAsync(
            cfg.Id,
            youTubeUsername: null, instagramUsername: "ornekhesap",
            facebookUsername: null, tikTokUsername: null,
            legacyUsername: "ornekhesap", fullName: "Örnek Müşteri", address: "Atatürk Cad. No:12",
            phone: null, email: null, tckn: tckn, whatsAppConsent: false, smsConsent: false,
            ipAddress: null, userAgent: null);

        using var s2 = _factory.Services.CreateScope();
        var stored = await s2.ServiceProvider.GetRequiredService<LicenseDbContext>()
            .IntakeFormSubmissions.AsNoTracking().SingleAsync(s => s.Id == submission.Id);
        stored.InvoiceTitle.Should().BeNull();
        stored.InvoiceTaxNumberProtected.Should().BeNull();
        stored.InvoiceTaxOffice.Should().BeNull();
        stored.InvoiceEInvoiceDeclared.Should().BeNull();
        stored.InvoiceAddressSameAsShipping.Should().BeNull();
        stored.InvoiceCity.Should().BeNull();
        stored.InvoiceDistrict.Should().BeNull();
        stored.InvoiceAddress.Should().BeNull();
        s2.ServiceProvider.GetRequiredService<OrderDeck.LicenseServer.Services.Privacy.TcknProtector>()
            .Unprotect(stored.TcknProtected).Should().Be(tckn, "TCKN bugünkü gibi yazılır");
    }

    /// <summary>
    /// <c>SaveSubmissionAsync</c> damgayı kendi koyuyor (hep "şimdi"), o yüzden
    /// imleç testleri satırları doğrudan DB'ye yazıyor: hem damga hem Id kontrol
    /// altında olmalı.
    /// </summary>
    private async Task<Guid> SeedSubmissionAsync(
        Guid configId, Guid id, DateTimeOffset submittedAt, string username)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.IntakeFormSubmissions.Add(new IntakeFormSubmission
        {
            Id = id,
            IntakeFormConfigId = configId,
            Username = username,
            FullName = username,
            Address = "a",
            SubmittedAt = submittedAt
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<IntakeFormConfig> SeedConfigAsync(Guid customerId)
    {
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();
        var slug = $"slug-{Guid.NewGuid():N}"[..15];
        return await svc.UpsertConfigAsync(customerId, slug, TestPhone.NewE164(), null, true, default);
    }

    /// <summary>Kararlılık ufkunun gerisinde kalan bir damga — <c>since</c> ucu
    /// son saniyelerde yazılan satırları bilerek okumuyor (bkz. ReverseSyncCursor).</summary>
    private static DateTimeOffset Settled => DateTimeOffset.UtcNow.AddMinutes(-1);

    [Fact]
    public async Task GetSubmissionsSinceAsync_returns_only_newer_than_cursor_ordered_asc()
    {
        var customer = await SeedCustomerAsync();
        var cfg = await SeedConfigAsync(customer.Id);

        var t2 = Settled.AddMinutes(-5);
        await SeedSubmissionAsync(cfg.Id, Guid.NewGuid(), t2.AddMinutes(-1), "u1");
        await SeedSubmissionAsync(cfg.Id, Guid.NewGuid(), t2.AddMinutes(1), "u2");
        await SeedSubmissionAsync(cfg.Id, Guid.NewGuid(), t2.AddMinutes(2), "u3");

        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();
        var rows = await svc.GetSubmissionsSinceAsync(customer.Id, t2, Guid.Empty, limit: 50, default);

        rows.Should().HaveCount(2);
        rows[0].Username.Should().Be("u2");
        rows[1].Username.Should().Be("u3");
    }

    [Fact]
    public async Task A_row_sharing_the_cursor_timestamp_is_not_skipped_forever()
    {
        // Düzeltilen kusur: imleç yalnız SubmittedAt'ti. WPF sayfanın en büyük
        // damgasını imleç yapıp `> imleç` sorduğu için, aynı milisaniyedeki
        // kardeş satır bir daha HİÇ dönmüyordu. Atlanan satır bir müşteri KAYDI
        // ve gönderim bir daha güncellenmediği için eksik kendiliğinden kapanmaz.
        var customer = await SeedCustomerAsync();
        var cfg = await SeedConfigAsync(customer.Id);

        var sameInstant = Settled;
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }
            .OrderBy(g => g).ToArray();
        await SeedSubmissionAsync(cfg.Id, ids[0], sameInstant, "a");
        await SeedSubmissionAsync(cfg.Id, ids[1], sameInstant, "b");
        await SeedSubmissionAsync(cfg.Id, ids[2], sameInstant, "c");

        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();

        // İlk sayfa kasten eşitlik kümesinin ORTASINDAN kesiliyor.
        var page1 = await svc.GetSubmissionsSinceAsync(
            customer.Id, DateTimeOffset.MinValue, Guid.Empty, limit: 2, default);
        page1.Select(r => r.Id).Should().Equal(ids[0], ids[1]);

        // İmleç son satırdan okunuyor; kalan satır hâlâ geliyor.
        var last = page1[^1];
        var page2 = await svc.GetSubmissionsSinceAsync(
            customer.Id, last.SubmittedAt, last.Id, limit: 2, default);
        page2.Select(r => r.Id).Should().Equal(ids[2]);
    }

    [Fact]
    public async Task Rows_written_in_the_last_seconds_are_held_back()
    {
        // Commit sırası damga sırasına eşit değil: damgasını okuyup geç commit
        // eden bir gönderim, imleç ilerlemişse arkada kalır ve bir daha
        // istenmez. Tavan koyup son saniyeleri hiç okumamak bunu kapatıyor.
        var customer = await SeedCustomerAsync();
        var cfg = await SeedConfigAsync(customer.Id);

        await SeedSubmissionAsync(cfg.Id, Guid.NewGuid(), Settled, "eski");
        await SeedSubmissionAsync(cfg.Id, Guid.NewGuid(), DateTimeOffset.UtcNow, "taze");

        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IntakeFormService>();
        var rows = await svc.GetSubmissionsSinceAsync(
            customer.Id, DateTimeOffset.MinValue, Guid.Empty, limit: 50, default);

        rows.Select(r => r.Username).Should().Equal("eski");
    }
}
