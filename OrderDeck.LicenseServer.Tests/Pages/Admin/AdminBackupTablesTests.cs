using FluentAssertions;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Pages.Admin;

public class AdminBackupTablesTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public AdminBackupTablesTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public async Task GetCustomers_RendersTable_WithSeedData()
    {
        var (customerId, backupId) = await BackupSeedHelper.SeedSampleBackupAsync(_factory);
        var client = await _factory.CreateLoggedInAdminClientAsync();
        var resp = await client.GetAsync($"/Admin/Customers/{customerId}/backups/{backupId}/customers");
        resp.EnsureSuccessStatusCode();
        var html = await resp.Content.ReadAsStringAsync();
        html.Should().Contain("alice");
        html.Should().Contain(BackupSeedHelper.SamplePhone);
    }

    /// <summary>Müşteriler tablosunun kalın sütunu gösterilen tanıtıcıdır (ortak sözleşme 2026-12-19): YouTube kanal kimliğiyle
    /// kayıtlı müşteride yedekteki görünen ad, görünen adı yoksa <c>YouTube …XXXX</c>; kanal kimliği sayfaya çıkmaz. Görünen
    /// adı da kimlik biçiminde olan kanal kimlikli satırda "Display Name" sütunu onu basmaz. Başka platformun müşterisi
    /// bugünkü gibi kullanıcı adıyla.</summary>
    [Fact]
    public async Task GetCustomers_kanal_kimlikli_musteriyi_gorunen_adiyla_basar_kanal_kimligi_sayfaya_cikmaz()
    {
        var channelId = "UC" + $"{Guid.NewGuid():N}"[..22];
        var bareChannelId = "UC" + $"{Guid.NewGuid():N}"[..22];
        var shapedChannelId = "UC" + $"{Guid.NewGuid():N}"[..22];
        var handle = $"@kanal{Guid.NewGuid():N}"[..18];
        var (customerId, backupId) = await BackupSeedHelper.SeedSampleBackupAsync(_factory, $@"
                INSERT INTO Customer VALUES
                    ('c4','youtube','{shapedChannelId}',' {shapedChannelId} ',NULL,1000,2040,0,NULL,NULL,1,5.0,NULL,NULL,NULL);
                INSERT INTO Customer VALUES
                    ('c2','youtube','{channelId}','{handle}',NULL,1000,2100,0,NULL,NULL,1,500.0,NULL,NULL,NULL);
                INSERT INTO Customer VALUES
                    ('c3','youtube','{bareChannelId}',NULL,NULL,1000,2050,0,NULL,NULL,1,10.0,NULL,NULL,NULL);");
        var client = await _factory.CreateLoggedInAdminClientAsync();

        var resp = await client.GetAsync($"/Admin/Customers/{customerId}/backups/{backupId}/customers");

        resp.EnsureSuccessStatusCode();
        var html = System.Net.WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());
        html.Should().Contain($"<strong>{handle}</strong>");
        html.Should().Contain($"<strong>YouTube …{bareChannelId[^4..]}</strong>");
        html.Should().Contain("<strong>alice</strong>", "başka platform bugünkü gibi");
        html.Should().Contain($"<strong>YouTube …{shapedChannelId[^4..]}</strong>", "kimlik biçimindeki görünen ad boş sayılır");
        html.Should().Contain("<td>Alice</td>", "öbür satırın görünen adı aynen");
        foreach (var id in new[] { channelId, bareChannelId, shapedChannelId })
            html.Should().NotContain(id, "kanal kimliği sayfaya çıkmaz (Display Name sütununda da)");
    }

    [Fact]
    public async Task GetSessions_RendersTable_WithAggregates()
    {
        var (customerId, backupId) = await BackupSeedHelper.SeedSampleBackupAsync(_factory);
        var client = await _factory.CreateLoggedInAdminClientAsync();
        var resp = await client.GetAsync($"/Admin/Customers/{customerId}/backups/{backupId}/sessions");
        resp.EnsureSuccessStatusCode();
        var html = await resp.Content.ReadAsStringAsync();
        html.Should().Contain("Yayın #1");
        html.Should().Contain("150,00 TL");
    }

    [Fact]
    public async Task GetCustomers_WithSearchFilter_FiltersRows()
    {
        var (customerId, backupId) = await BackupSeedHelper.SeedSampleBackupAsync(_factory);
        var client = await _factory.CreateLoggedInAdminClientAsync();
        var resp = await client.GetAsync(
            $"/Admin/Customers/{customerId}/backups/{backupId}/customers?search=alice");
        resp.EnsureSuccessStatusCode();
        var html = await resp.Content.ReadAsStringAsync();
        html.Should().Contain("alice");
    }
}
