using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.Licensing;

public sealed class LicenseApiClientSalesCommandScopeTests
{
    private const long Generation = 17;

    [Fact]
    public async Task Eski_oturuma_ait_satis_komutu_gonderilmez()
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException());

        var result = await fixture.Client.PostSalesCommandAsync(
            fixture.LicenseId, Request(), expectedAuthGeneration: Generation - 1);

        Assert.Equal(new SalesCommandHttpResult(SalesCommandTransport.Failed, 0, Error: "account-changed"), result);
        Assert.Empty(fixture.General.Requests);
        Assert.Empty(fixture.Bank.Requests);
    }

    [Fact]
    public async Task Dogrulanmis_oturumun_belirteci_ve_komut_govdesi_gonderilir()
    {
        byte[]? body = null;
        using var fixture = new Fixture(async request =>
        {
            body = await request.Content!.ReadAsByteArrayAsync();
            return FakeHttpMessageHandler.Json(200, """{"status":"applied","orders":[],"shipments":[],"sessions":[],"result":{}}""");
        });
        var command = Request();

        var result = await fixture.Client.PostSalesCommandAsync(
            fixture.LicenseId, command, expectedAuthGeneration: Generation);

        Assert.Equal(SalesCommandTransport.Ok, result.Transport);
        Assert.Empty(fixture.General.Requests);
        var request = Assert.Single(fixture.Bank.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"/api/v1/licenses/{fixture.LicenseId:D}/sales/commands", request.RequestUri!.PathAndQuery);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(fixture.Auth.Token, request.Headers.Authorization?.Parameter);
        using var json = JsonDocument.Parse(Assert.IsType<byte[]>(body));
        Assert.Equal(command.CommandId, json.RootElement.GetProperty("commandId").GetGuid());
        Assert.True(json.RootElement.GetProperty("payload").GetProperty("subset").GetBoolean());
    }

    [Theory]
    [InlineData(401, SalesCommandTransport.Failed)]
    [InlineData(503, SalesCommandTransport.Failed)]
    [InlineData(0, SalesCommandTransport.Offline)]
    public async Task Oturuma_bagli_komut_yenileme_ve_otomatik_tekrar_yapmaz(int status, SalesCommandTransport transport)
    {
        using var fixture = new Fixture(_ => status == 0
            ? throw new HttpRequestException()
            : Task.FromResult(FakeHttpMessageHandler.Empty(status)));
        fixture.Client.OnUnauthorized = _ => throw new InvalidOperationException("Belirteç yenilemesi çağrıldı.");
        fixture.Client.OnSessionUnauthorized = (_, _, _) => throw new InvalidOperationException("Oturum yenilemesi çağrıldı.");

        var result = await fixture.Client.PostSalesCommandAsync(
            fixture.LicenseId, Request(), expectedAuthGeneration: Generation);

        Assert.Equal(transport, result.Transport);
        Assert.Equal(status, result.StatusCode);
        Assert.Single(fixture.Bank.Requests);
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Oturum_nesli_verilmezse_genel_hattin_401_yenilemesi_korunur()
    {
        var sends = 0;
        using var fixture = new Fixture(_ => throw new InvalidOperationException(),
            _ => FakeHttpMessageHandler.Empty(++sends == 1 ? 401 : 404));
        var refreshed = NewToken();
        fixture.Client.StartBankRetry = (_, _) => throw new InvalidOperationException("Oturum kilidi çağrıldı.");
        fixture.Client.OnUnauthorized = _ =>
        {
            fixture.Client.SetAuthToken(refreshed);
            return Task.FromResult<string?>(refreshed);
        };

        var result = await fixture.Client.PostSalesCommandAsync(fixture.LicenseId, Request());

        Assert.Equal(SalesCommandTransport.EndpointMissing, result.Transport);
        Assert.Collection(fixture.General.Requests,
            request => Assert.Equal(fixture.GeneralToken, request.Headers.Authorization?.Parameter),
            request => Assert.Equal(refreshed, request.Headers.Authorization?.Parameter));
        Assert.Empty(fixture.Bank.Requests);
    }

    private static SalesCommandRequest Request()
    {
        var payload = new SalesAttachShipmentPayload(Guid.NewGuid().ToString("N"), Guid.NewGuid(), Subset: true);
        using var document = JsonDocument.Parse(payload.ToWireJson());
        return new SalesCommandRequest(Guid.NewGuid(), Guid.NewGuid(), 2, 1, payload.Kind,
            document.RootElement.Clone(), [new(Guid.NewGuid(), 0)]);
    }

    private static string NewToken() => $"fixture-{Guid.NewGuid():N}";

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider _services;

        public Fixture(Func<HttpRequestMessage, Task<HttpResponseMessage>> bankResponse,
            Func<HttpRequestMessage, HttpResponseMessage>? generalResponse = null)
        {
            Bank = new FakeHttpMessageHandler(bankResponse);
            General = new FakeHttpMessageHandler(generalResponse ?? (_ => FakeHttpMessageHandler.Empty(418)));
            var services = new ServiceCollection();
            services.AddSingleton(Options.Create(new LicensingOptions { ServerBaseUrl = "https://example.invalid" }));
            OrderDeck.App.AppHost.AddLicensingHttpClients(services);
            services.AddHttpClient(LicenseApiClient.BankHttpClientName).ConfigurePrimaryHttpMessageHandler(() => Bank);
            services.AddHttpClient(nameof(LicenseApiClient)).ConfigurePrimaryHttpMessageHandler(() => General);
            _services = services.BuildServiceProvider();
            Client = _services.GetRequiredService<LicenseApiClient>();
            Client.SetAuthToken(GeneralToken);
            Client.StartBankRetry = (generation, send) => generation == Generation ? send(Auth) : null;
        }

        public Guid LicenseId { get; } = Guid.NewGuid();
        public string GeneralToken { get; } = NewToken();
        public AuthRecord Auth { get; } = new(Guid.NewGuid(), "", "", NewToken(), DateTimeOffset.UtcNow.AddHours(1));
        public FakeHttpMessageHandler Bank { get; }
        public FakeHttpMessageHandler General { get; }
        public LicenseApiClient Client { get; }

        public void Dispose() => _services.Dispose();
    }
}
