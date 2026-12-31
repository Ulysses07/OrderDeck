using System.Text.RegularExpressions;
using FluentAssertions;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.Data;
using OrderDeck.LicenseServer.Tools;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Catalog;

/// <summary>
/// Ürün barkodunun dağıtım yüzeyi (tasarım 2026-12-28 §5.5, §6 Adımlar 1; saf, fikstürsüz; desen
/// <c>PersonBalanceDeployTests</c>). Prod'da license-server'ın <c>env_file</c>'ı yok: <c>.env</c>'deki
/// <c>ProductBarcodes__Enabled</c> container'a yalnız compose'un <c>environment:</c> eşlemesindeki satırla geçer.
/// Varsayılan <c>false</c>, öbür hoşgörülü bayraklarla aynı kalıp (<c>IntakeForm__CompanyInvoiceEnabled</c>,
/// <c>CustomerUsernameFix__Enabled</c>): boş varsayılan da uyarısız kapalı okunurdu, açık <c>false</c> ise <c>.env</c>
/// şablonuyla aynı yazılır; <c>:?</c> eksik <c>.env</c> satırında CI'ın <c>docker compose config -q</c> kapısını düşürüp
/// her deploy'u kilitlerdi. README'nin
/// <c>.env</c> şablonu, geri alma UYARI bloğu ve bayrağın açılış adımları da burada sabitlenir.
/// </summary>
public sealed class ProductBarcodeDeployTests
{
    private static readonly string Key = $"{ProductBarcodeOptions.Section}__{nameof(ProductBarcodeOptions.Enabled)}";
    private static string Read(string path) => File.ReadAllText(OperatorScopePreflight.FindRepoFile(path));

    [Fact]
    public void Compose_bayrak_satiri_false_varsayilanla_var()
    {
        var compose = Read("deploy/docker-compose.yml");
        compose.Should().Contain($"      {Key}: \"${{{Key}:-false}}\"").And.NotContain($"${{{Key}:?").And.NotContain($"${{{Key}:-}}");
    }

    [Fact]
    public void README_env_sablonu_geri_alma_blogu_ve_acilis_adimlari()
    {
        var readme = Read("deploy/README.md");
        Regex.IsMatch(readme, $"^{Regex.Escape(Key)}=false", RegexOptions.Multiline).Should().BeTrue();
        readme.Should().Contain("UYARI — Ürün barkodu tabanı").And.Contain(ProductBarcodeRepairJob.JobId)
            .And.Contain($"{ProductBarcodeReadiness.Command} --min-version").And.Contain($"{Key}=true");
    }
}
