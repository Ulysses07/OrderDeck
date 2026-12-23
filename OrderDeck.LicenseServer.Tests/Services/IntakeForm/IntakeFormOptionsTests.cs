using System.Net;
using AngleSharp;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.IntakeForm;

/// <summary>
/// Şirket adına faturanın kapatma anahtarı (spec 2026-12-23 §7): <c>IntakeForm:CompanyInvoiceEnabled</c>, varsayılan
/// kapalı, form sayfası <see cref="IOptionsMonitor{TOptions}"/> ile okur. Prod'da license-server'ın <c>env_file</c>'ı yok:
/// <c>.env</c>'deki değer container'a yalnız compose'un <c>environment:</c> eşlemesindeki satırla geçer.
/// </summary>
public sealed class IntakeFormOptionsTests : IClassFixture<ApiFactory>
{
    private const string ComposeLine =
        "      IntakeForm__CompanyInvoiceEnabled: \"${IntakeForm__CompanyInvoiceEnabled:-false}\"";

    private const string Key = IntakeFormOptions.Section + ":" + nameof(IntakeFormOptions.CompanyInvoiceEnabled);

    private readonly ApiFactory _factory;

    public IntakeFormOptionsTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public void Varsayilan_kapali()
    {
        new IntakeFormOptions().CompanyInvoiceEnabled.Should().BeFalse();
        Enabled(_factory).Should().BeFalse("uygulamanın yapılandırmasında IntakeForm bölümü yok");

        // Bölüm gerçekten bağlı: aynı uygulama ayar verilince açılır. Bağlama olmasaydı yukarıdaki false hiçbir şey
        // kanıtlamazdı.
        using var configured = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting($"{IntakeFormOptions.Section}:{nameof(IntakeFormOptions.CompanyInvoiceEnabled)}", "true"));
        Enabled(configured).Should().BeTrue();
    }

    /// <summary>Okunamayan değer (<c>true</c>/<c>false</c> dışı) kapalı sayılır ve formu düşürmez (F1 incelemesi): bağlayıcı
    /// böyle bir değerde her <c>CurrentValue</c> okumasında atardı, form GET ve POST'u 500 dönerdi; form müşterinin tek kayıt
    /// yolu. Açılışta anahtarın adıyla tek uyarı yazılır, istek yenisini yazmaz. Bölüm işaretlemesiyle aranır, ham metinle
    /// değil (KVKK metni "Fatura türü" sözünü geçirebilir): seçici <see cref="CompanyInvoiceFactory.SectionSelector"/>, anahtar
    /// açık sayfada eşleştiği ayrıca iddia ediliyor. Sayfanın iddiaları seçeneğinkinden önce: okuma bozulup değeri açık
    /// sayarsa düşen, bölümün çizilmediği iddiası olur.</summary>
    [Fact]
    public async Task Okunamayan_deger_kapali_sayilir_form_acilir_acilista_tek_uyari()
    {
        var log = new LogRecorderProvider(LogLevel.Warning);
        using var configured = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting(Key, "evet");
            builder.ConfigureLogging(l => l.AddProvider(log));
        });

        var slug = await SeedFormAsync(configured);
        var resp = await configured.CreateClient().GetAsync($"/musteri-kayit/{slug}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "okunamayan anahtar formu düşürmez");
        var page = await ParseAsync(await resp.Content.ReadAsStringAsync());
        page.QuerySelectorAll(CompanyInvoiceFactory.SectionSelector)
            .Should().BeEmpty("kapalı sayılan anahtarla Fatura türü bölümü çizilmez");
        Enabled(configured).Should().BeFalse("okunamayan değer kapalı sayılır");
        KeyWarnings(log).Should().ContainSingle("açılışta tek uyarı, anahtarın adıyla");
    }

    /// <summary>Değer <c>bool.TryParse</c> ile okunur: harf duyarsız. Hoşgörülü bağlama <see cref="IOptionsMonitor{TOptions}"/>'un
    /// değişim izlemesini korur: yapılandırma yeniden yüklenince yeni değer yeniden başlatmadan okunur; okunamayan değer de
    /// orada kapalı sayılır, okuma atmaz. Uyarı yalnız açılışta okunamayan değerdedir: okunabilen değerle açılışta yazılmaz,
    /// yeniden yüklenen değer okunurken de yazılmaz.</summary>
    [Fact]
    public void Deger_harf_duyarsiz_okunur_degisim_izlenir()
    {
        var log = new LogRecorderProvider(LogLevel.Warning);
        using var configured = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting(Key, "TRUE");
            builder.ConfigureLogging(l => l.AddProvider(log));
        });

        Enabled(configured).Should().BeTrue("bool.TryParse harf duyarsız");
        KeyWarnings(log).Should().BeEmpty("okunabilen değerle açılışta uyarı yazılmaz");

        // AngleSharp'ın da IConfiguration'ı var: uygulamanınki tam adla.
        var config = (Microsoft.Extensions.Configuration.IConfigurationRoot)configured.Services
            .GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        config[Key] = "evet";
        config.Reload();

        Enabled(configured).Should().BeFalse("yeniden yüklenen değer izlenir; okunamayan değer kapalı sayılır");
        KeyWarnings(log).Should().BeEmpty("uyarı yalnız açılışta: yeniden yüklenen değerin okunuşu yazmaz");
    }

    /// <summary>Uyarının tetiği ve anahtarın açılışı saf kuraldır (Program.cs ikisini de bunlardan okur): uyarı yalnız
    /// yazılmış ama <c>bool.TryParse</c>'ın okuyamadığı değerde; yok, boş ve okunabilen değer (dış boşluk ve harf farkı
    /// dahil) uyarı istemez. Açan yalnız <c>true</c> okunan değer.</summary>
    [Theory]
    [InlineData("true", false, true)]
    [InlineData("TRUE", false, true)]
    [InlineData(" true ", false, true)]
    [InlineData("FALSE", false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    [InlineData("evet", true, false)]
    [InlineData("1", true, false)]
    public void Yalniz_okunamayan_deger_uyari_ister_yalniz_true_acar(string? raw, bool unreadable, bool enabled)
    {
        IntakeFormOptions.IsUnreadable(raw).Should().Be(unreadable);
        IntakeFormOptions.ReadEnabled(raw).Should().Be(enabled);
    }

    [Fact]
    public void Compose_ortam_degiskeni_varsayilani_false()
    {
        var compose = File.ReadAllText(FindRepoFile("deploy/docker-compose.yml"));

        compose.Should().Contain(
            ComposeLine,
            "deploy/docker-compose.yml license-server environment: bloğunda anahtarın satırı \"false\" varsayılanla olmalı");
        ComposeLine.Should().Contain(
            $" {IntakeFormOptions.Section}__{nameof(IntakeFormOptions.CompanyInvoiceEnabled)}: ",
            "compose anahtarı seçenek sınıfının bölümü ve özelliğinden türemeli; yoksa değer sessizce bağlanmaz");
    }

    private static bool Enabled(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory) =>
        factory.Services.GetRequiredService<IOptionsMonitor<IntakeFormOptions>>().CurrentValue.CompanyInvoiceEnabled;

    /// <summary>Anahtarın adını taşıyan uyarılar (Program.cs'in açılış uyarısı).</summary>
    private static IEnumerable<LogEntry> KeyWarnings(LogRecorderProvider log) =>
        log.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains(Key));

    /// <summary>Etkin lisanslı bir yayıncının açık formu; dönen değer formun adresindeki ad.</summary>
    private static async Task<string> SeedFormAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"io-{Guid.NewGuid():N}@example.test",
            Name = "Io",
            PasswordHash = $"h-{Guid.NewGuid():N}",
            CreatedAt = DateTimeOffset.UtcNow,
            EmailConfirmedAt = DateTimeOffset.UtcNow
        };
        db.Customers.Add(customer);
        db.Licenses.Add(new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = $"LDK-IO-{Guid.NewGuid():N}",
            CustomerId = customer.Id,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        });
        var slug = $"io-{Guid.NewGuid():N}"[..10];
        db.IntakeFormConfigs.Add(new IntakeFormConfig
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            Slug = slug,
            WhatsAppPhone = TestPhone.NewE164(),
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return slug;
    }

    private static async Task<AngleSharp.Dom.IDocument> ParseAsync(string html)
        => await BrowsingContext.New(AngleSharp.Configuration.Default).OpenAsync(r => r.Content(html));

    /// <summary>Testler bin klasöründen koşuyor; repo kökünü yukarı yürüyerek buluyoruz (CustomerUsernameFixOptionsTests
    /// gibi).</summary>
    private static string FindRepoFile(string relativePath)
    {
        var parts = relativePath.Split('/');
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, Path.Combine(parts));
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException(
            $"{relativePath} bulunamadı ({AppContext.BaseDirectory} klasöründen yukarı arandı). " +
            "Dosya taşındıysa bu testi güncelle; testi silme.");
    }
}
