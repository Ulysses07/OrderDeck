using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
