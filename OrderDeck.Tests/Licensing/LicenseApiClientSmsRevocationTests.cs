using System.Text.Json;
using FluentAssertions;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.Licensing;

/// <summary>
/// Yayıncının girdiği SMS reddinin istemci sözleşmesi. Alan adları sunucudaki
/// <c>LicensesSmsRevocationsController</c> kayıtlarıyla birebir; biri değişirse iki taraf birlikte değişmeli.
/// </summary>
public sealed class LicenseApiClientSmsRevocationTests
{
    private static readonly Guid TestLicenseId = Guid.NewGuid();

    private static LicenseApiClient BuildClient(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var http = new HttpClient(new FakeHttpMessageHandler(responder)) { BaseAddress = new Uri("https://test.local") };
        return new LicenseApiClient(http, new LicenseTokenStore());
    }

    [Fact]
    public async Task RecordSmsRevocationAsync_sunucu_alanlariyla_birebir_gonderir_ve_sonucu_cozer()
    {
        string? path = null, body = null;
        HttpMethod? method = null;
        var client = BuildClient(req =>
        {
            method = req.Method;
            path = req.RequestUri!.PathAndQuery;
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return FakeHttpMessageHandler.Json(200, """{"outcome":"no-brand"}""");
        });
        var requestId = Guid.NewGuid();
        var phone = TestPhone.NewE164();
        var recordedAt = new DateTimeOffset(2026, 12, 25, 11, 30, 5, TimeSpan.Zero);

        var resp = await client.RecordSmsRevocationAsync(
            TestLicenseId, new SmsRevocationRequest(requestId, phone, recordedAt));

        method.Should().Be(HttpMethod.Post);
        path.Should().Be($"/api/v1/licenses/{TestLicenseId}/sms-revocations");
        using var doc = JsonDocument.Parse(body!);
        doc.RootElement.EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo("requestId", "phone", "recordedAt");
        doc.RootElement.GetProperty("requestId").GetGuid().Should().Be(requestId);
        doc.RootElement.GetProperty("phone").GetString().Should().Be(phone);
        doc.RootElement.GetProperty("recordedAt").GetDateTimeOffset().Should().Be(recordedAt);
        resp.Outcome.Should().Be("no-brand");
    }

    [Fact]
    public async Task GetSmsRevocationStatusAsync_telefonu_adreste_degil_govdede_gonderir()
    {
        string? path = null, body = null;
        var revokedAt = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
        var client = BuildClient(req =>
        {
            path = req.RequestUri!.PathAndQuery;
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return FakeHttpMessageHandler.Json(200, $$"""{"revoked":true,"revokedAt":"{{revokedAt:O}}"}""");
        });
        var phone = TestPhone.NewE164();

        var status = await client.GetSmsRevocationStatusAsync(TestLicenseId, phone);

        // İstek günlükleri adresi yazar; telefon orada görünmemeli.
        path.Should().Be($"/api/v1/licenses/{TestLicenseId}/sms-revocations/status");
        using var doc = JsonDocument.Parse(body!);
        doc.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("phone");
        doc.RootElement.GetProperty("phone").GetString().Should().Be(phone);
        status.Revoked.Should().BeTrue();
        status.RevokedAt.Should().Be(revokedAt);
    }

    [Fact]
    public async Task RecordSmsRevocationAsync_bozuk_govdeyi_basari_saymaz()
    {
        // Kuyruk 200'ü "kabul edildi" sayıp kalemi siliyor: gövdesiz 200 sessizce başarı olsaydı
        // ret hiçbir yere yazılmadan kaybolurdu.
        var client = BuildClient(_ => FakeHttpMessageHandler.Json(200, "null"));

        var act = () => client.RecordSmsRevocationAsync(
            TestLicenseId, new SmsRevocationRequest(Guid.NewGuid(), TestPhone.NewE164(), DateTimeOffset.UtcNow));

        await act.Should().ThrowAsync<LicenseApiException>();
    }
}
