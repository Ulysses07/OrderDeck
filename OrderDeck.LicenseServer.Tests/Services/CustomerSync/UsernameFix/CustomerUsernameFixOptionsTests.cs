using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmesinin kapatma anahtarı (spec 2026-12-22 §17): <c>CustomerUsernameFix:Enabled</c>, varsayılan kapalı,
/// <see cref="IOptionsMonitor{TOptions}"/> ile okunur. Prod'da license-server'ın <c>env_file</c>'ı yok: <c>.env</c>'deki
/// değer container'a yalnız compose'un <c>environment:</c> eşlemesindeki satırla geçer. Aynı bölümün kilit bütçeleri
/// üretimde varsayılanında (2 sn) kalır.
/// </summary>
public sealed class CustomerUsernameFixOptionsTests : IClassFixture<ApiFactory>
{
    private const string ComposeLine = "      CustomerUsernameFix__Enabled: \"${CustomerUsernameFix__Enabled:-false}\"";

    private readonly ApiFactory _factory;

    public CustomerUsernameFixOptionsTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public void Varsayilan_kapali()
    {
        new CustomerUsernameFixOptions().Enabled.Should().BeFalse();
        Enabled(_factory).Should().BeFalse("uygulamanın yapılandırmasında CustomerUsernameFix bölümü yok");

        // Bölüm gerçekten bağlı: aynı uygulama ayar verilince açılır. Bağlama olmasaydı yukarıdaki false hiçbir şey
        // kanıtlamazdı.
        using var configured = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting($"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}", "true"));
        Enabled(configured).Should().BeTrue();
    }

    /// <summary>
    /// Kilit bütçeleri seçenekten okunur, üretim varsayılanı 2 sn'dir ve değişmez (spec §10, §20): düzeltmenin (Kaldır ve
    /// süpürme dahil) ve ödeme isteğinin müşteri kilidi beklemesi. Uygulamanın yapılandırmasında bölüm yoktur, varsayılan
    /// geçerlidir; bölüm gerçekten bağlıdır: ayar verilince değer okunur (testlerin geniş bütçesi bu yoldan gelir).
    /// </summary>
    [Fact]
    public void Kilit_butceleri_varsayilan_2_sn_ve_yapilandirmadan_okunur()
    {
        var production = TimeSpan.FromSeconds(2);
        (UsernameFixService.CustomerLockTimeout, PaymentRequestRules.CustomerLockTimeout).Should().Be((production, production));
        var defaults = new CustomerUsernameFixOptions();
        (defaults.LockTimeout, defaults.PaymentRequestLockTimeout).Should().Be((production, production));
        var bound = Options(_factory);
        (bound.LockTimeout, bound.PaymentRequestLockTimeout).Should().Be((production, production),
            "uygulamanın yapılandırmasında bütçe yok");

        using var configured = _factory.WithWebHostBuilder(builder => builder
            .UseSetting($"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.LockTimeout)}", "00:00:15")
            .UseSetting($"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.PaymentRequestLockTimeout)}",
                "00:00:07"));
        var read = Options(configured);
        (read.LockTimeout, read.PaymentRequestLockTimeout).Should().Be((TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(7)));
    }

    [Fact]
    public void Compose_ortam_degiskeni_varsayilani_false()
    {
        var compose = File.ReadAllText(FindRepoFile("deploy/docker-compose.yml"));

        compose.Should().Contain(
            ComposeLine,
            "deploy/docker-compose.yml license-server environment: bloğunda anahtarın satırı \"false\" varsayılanla olmalı");
        ComposeLine.Should().Contain(
            $" {CustomerUsernameFixOptions.Section}__{nameof(CustomerUsernameFixOptions.Enabled)}: ",
            "compose anahtarı seçenek sınıfının bölümü ve özelliğinden türemeli; yoksa değer sessizce bağlanmaz");
    }

    private static bool Enabled(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory) =>
        Options(factory).Enabled;

    private static CustomerUsernameFixOptions Options(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory) =>
        factory.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue;

    /// <summary>Testler bin klasöründen koşuyor; repo kökünü yukarı yürüyerek buluyoruz (PersonBalanceDeployTests gibi).</summary>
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
