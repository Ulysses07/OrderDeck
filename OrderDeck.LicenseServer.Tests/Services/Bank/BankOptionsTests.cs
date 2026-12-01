using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>Havale onayının iki ayarı (spec 2026-10-10 §2.1, §7; S2a planı Karar 9): ödeme isteğinin ömrü gün, banka
/// verisinin bayatlık eşiği dakika cinsinden. Dakika, çünkü TimeSpan bağlaması <c>=2</c>'yi 2 gün okur. Okuyanı S3a ve
/// S3c.</summary>
public sealed class BankOptionsTests
{
    [Fact]
    public void Varsayilanlar()
    {
        var o = new BankOptions();

        (o.ExpectationTtlDays, o.StaleFeedAfterMinutes, o.StaleFeedAfter).Should().Be((14, 120, TimeSpan.FromHours(2)));
    }

    /// <summary>Prod'da değer compose'un ortam değişkeninden gelir (<c>OrderDeck__Bank__…</c>; sağlayıcı <c>__</c>'yi
    /// <c>:</c>'ya çevirir), bölüm Program.cs'teki <c>OrderDeck:Bank</c>.</summary>
    [Fact]
    public void Ortam_anahtarlari_baglanir()
    {
        var o = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OrderDeck:Bank:ExpectationTtlDays"] = "21",
                ["OrderDeck:Bank:StaleFeedAfterMinutes"] = "30",
            })
            .Build().GetSection("OrderDeck:Bank").Get<BankOptions>()!;

        (o.ExpectationTtlDays, o.StaleFeedAfterMinutes, o.StaleFeedAfter).Should().Be((21, 30, TimeSpan.FromMinutes(30)));
    }

    /// <summary>
    /// (koruma) İki eşiğin üç kaynağı aynı değeri verir (S2a devri; S3a ilk okuyan PR, S3a planı Karar 17): compose
    /// varsayılanı (prod'da <c>.env</c> satırı yoksa), sınıf varsayılanı (yapılandırma yoksa) ve appsettings.json'dan
    /// bağlanan değer (ApiFactory, Program.cs'in <c>OrderDeck:Bank</c> bölümü). Biri ayrışırsa sınıf varsayılanıyla
    /// kurulan testler yeşil kalır, prod başka eşikle çalışır, hata da vermez (<c>GraphApiVersionSingleSourceTests</c>
    /// dersi). Değeri değiştiren üçünü birlikte değiştirir.
    /// </summary>
    [Fact]
    public void Bekleme_ve_bayatlik_esikleri_compose_sinif_ve_appsettings_te_ayni()
    {
        var compose = File.ReadAllText(FindRepoFile("deploy/docker-compose.yml"));
        var defaults = new BankOptions();
        using var factory = new ApiFactory();
        var bound = factory.Services.GetRequiredService<IOptions<BankOptions>>().Value;

        compose.Should().Contain("${OrderDeck__Bank__ExpectationTtlDays:-14}", "compose'un varsayılanı sınıfınkiyle aynı olmalı")
            .And.Contain("${OrderDeck__Bank__StaleFeedAfterMinutes:-120}", "compose'un varsayılanı sınıfınkiyle aynı olmalı");
        (defaults.ExpectationTtlDays, defaults.StaleFeedAfterMinutes).Should().Be((14, 120));
        (bound.ExpectationTtlDays, bound.StaleFeedAfterMinutes)
            .Should().Be((14, 120), "appsettings.json sınıf varsayılanını başka bir değerle ezmemeli");
    }

    /// <summary>Testler bin klasöründen koşuyor; repo kökünü yukarı yürüyerek buluyoruz. Bulunamazsa sessizce geçmek yerine
    /// patlar: bulunamayan dosya yüzünden yeşil kalan test, testin hiç olmamasından beterdir.</summary>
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
