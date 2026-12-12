using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.Licensing;

public sealed class LicenseApiClientBankShippingTests
{
    private const string ShippingPath = "/api/panel/bank-transfers/shipping-steps";
    private const long Generation = 17;

    [Fact]
    public async Task Bekleyen_liste_dosya_ve_sifir_tutarlari_korur()
    {
        var stepId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        var shipmentId = Guid.NewGuid();
        var customerKey = Guid.NewGuid().ToString("N");
        var changedAt = DateTimeOffset.UnixEpoch;
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200, $$"""
            {"items":[{"id":"{{stepId:D}}","version":0,"state":"boundneedsdecision","reason":"threshold",
              "decision":null,"paymentId":"{{paymentId:D}}","amount":0,
              "customer":{"id":"{{customerKey}}","username":null,"platform":null},
              "shipment":{"id":"{{shipmentId:D}}","version":3,"status":"held","amount":0},
              "orderCount":0,"live":false,"selectable":false,"allowedDecisions":["ship-now","hold"],
              "debt":null,"pool":0,"stateChangedAt":"{{changedAt:O}}"}]}
            """));

        var result = await fixture.Client.GetBankShippingStepsAsync(fixture.LicenseId, CancellationToken.None);

        fixture.AssertRequest(HttpMethod.Get, $"{ShippingPath}?state=pending");
        Assert.Equal(200, result.Status);
        Assert.Null(result.Code);
        var item = Assert.Single(Assert.IsType<ShippingStepListDto>(result.Value).Items);
        Assert.Equal(stepId, item.Id);
        Assert.Equal(paymentId, item.PaymentId);
        Assert.Equal(0, item.Version);
        Assert.Equal(0m, item.Amount);
        Assert.Equal(0m, item.Pool);
        Assert.Null(item.Debt);
        Assert.Equal(new BankCustomerRef(customerKey, null, null), item.Customer);
        Assert.Equal(new ShippingStepShipmentDto(shipmentId, 3, "held", 0m), item.Shipment);
        Assert.Equal(changedAt, item.StateChangedAt);
        Assert.Equal(new[] { "ship-now", "hold" }, item.AllowedDecisions);
    }

    [Theory]
    [InlineData("", "invalid-response")]
    [InlineData("{}", "invalid-response")]
    [InlineData("""{"items":null}""", "invalid-response")]
    [InlineData("""{"items":[null]}""", "invalid-response")]
    [InlineData("""{"items":[]}""", null)]
    public async Task Bos_liste_ile_bozuk_yanit_ayirt_edilir(string json, string? code)
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200, json));

        var result = await fixture.Client.GetBankShippingStepsAsync(fixture.LicenseId, CancellationToken.None);

        Assert.Equal(200, result.Status);
        Assert.Equal(code, result.Code);
        if (code is null)
            Assert.Empty(Assert.IsType<ShippingStepListDto>(result.Value).Items);
        else
            Assert.Null(result.Value);
    }

    [Fact]
    public async Task Adaylar_yayinlari_siparis_jetonlarini_ve_on_isareti_korur()
    {
        var streamId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid().ToString("N");
        var startedAt = DateTimeOffset.UnixEpoch;
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200, $$"""
            {"stepVersion":8,"reason":"orderschanged","payment":280,
             "shipping":{"threshold":null,"fee":0,"recipientPays":true},
             "streams":[{"id":"{{streamId:D}}","startedAt":"{{startedAt:O}}","live":true,"orderCount":1,"total":280}],
             "orders":[{"id":"{{orderId:D}}","version":0,"customerId":"{{customerId}}","platform":"tiktok",
                        "code":null,"price":280,"streamId":"{{streamId:D}}","isShippingFee":false,
                        "inRequest":true,"unallocatedRequest":true,"paidRequest":false,"blocked":false,"live":true}],
             "preMarked":{"kind":"request","orderIds":["{{orderId:D}}"]},"shortBy":null,
             "oldestPrefix":{"orderCount":1,"productTotal":280,"fee":0},
             "lastStream":{"streamId":"{{streamId:D}}","productTotal":280,"fee":0,"difference":0}
            }
            """));

        var result = await fixture.Client.GetBankShippingCandidatesAsync(
            fixture.LicenseId, fixture.StepId, CancellationToken.None, Generation);

        fixture.AssertRequest(HttpMethod.Get, $"{ShippingPath}/{fixture.StepId:D}/candidates");
        Assert.Equal(200, result.Status);
        Assert.Null(result.Code);
        var candidates = Assert.IsType<ShippingCandidatesDto>(result.Value);
        Assert.Equal(8, candidates.StepVersion);
        Assert.Equal(280m, candidates.Payment);
        Assert.Equal(new ShippingRulesDto(null, 0m, true), candidates.Shipping);
        Assert.Equal(new ShippingStreamDto(streamId, startedAt, true, 1, 280m), Assert.Single(candidates.Streams));
        Assert.Equal(new ShippingCandidateDto(orderId, 0, customerId, "tiktok", null, 280m, streamId,
            false, true, true, false, false, true), Assert.Single(candidates.Orders));
        var preMarked = Assert.IsType<ShippingPreMarkDto>(candidates.PreMarked);
        Assert.Equal("request", preMarked.Kind);
        Assert.Equal(orderId, Assert.Single(preMarked.OrderIds));
        Assert.Null(candidates.ShortBy);
        Assert.Equal(new ShippingPrefixDto(1, 280m, 0m), candidates.OldestPrefix);
        Assert.Equal(new ShippingLastStreamDto(streamId, 280m, 0m, 0m), candidates.LastStream);
    }

    [Fact]
    public async Task Aday_cakismasinin_kodu_korunur()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Problem(409, "too-many-candidates"));

        var result = await fixture.Client.GetBankShippingCandidatesAsync(
            fixture.LicenseId, fixture.StepId, CancellationToken.None);

        Assert.Equal(new BankApiResult<ShippingCandidatesDto>(null, 409, "too-many-candidates"), result);
        Assert.Single(fixture.Bank.Requests);
    }

    [Theory]
    [InlineData(null, "waiting", null, true)]
    [InlineData(0, "bound", null, false)]
    [InlineData(1, "waiting", "sessionlive", true)]
    public async Task Secimsiz_alan_atlanir_bos_ve_dolu_secim_dizi_olarak_gonderilir(
        int? selectedCount, string state, string? reason, bool stored)
    {
        var orderId = Guid.NewGuid();
        IReadOnlyList<ShippingOrderTokenDto>? orders = selectedCount switch
        {
            null => null,
            0 => [],
            _ => [new(orderId, 0)]
        };
        var customerKey = Guid.NewGuid().ToString("N");
        decimal? difference = selectedCount is null ? null : 0m;
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200, $$"""
            {"state":"{{state}}","reason":{{JsonSerializer.Serialize(reason)}},"stepVersion":9,
             "stored":{{JsonSerializer.Serialize(stored)}},"shipped":false,
             "shipmentId":null,"shipmentVersion":null,"pool":0,"customerKey":"{{customerKey}}",
             "decision":"normal","difference":{{JsonSerializer.Serialize(difference)}}}
            """));
        var decision = new ShippingDecideRequest("normal", 8, selectedCount is null ? 0 : null, Guid.NewGuid(), orders);

        var result = await fixture.DecideAsync(decision);

        var request = fixture.AssertRequest(HttpMethod.Post, $"{ShippingPath}/{fixture.StepId:D}/decide");
        Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(Assert.Single(fixture.Bodies));
        var body = document.RootElement;
        Assert.Equal("normal", body.GetProperty("decision").GetString());
        Assert.Equal(8, body.GetProperty("stepVersion").GetInt32());
        Assert.Equal(decision.RequestId, body.GetProperty("requestId").GetGuid());
        if (selectedCount is null)
        {
            Assert.False(body.TryGetProperty("orderIds", out _));
            Assert.Equal(0, body.GetProperty("shipmentVersion").GetInt32());
        }
        else
        {
            Assert.False(body.TryGetProperty("shipmentVersion", out _));
            var tokens = body.GetProperty("orderIds");
            Assert.Equal(selectedCount.Value, tokens.GetArrayLength());
            if (selectedCount == 1)
            {
                Assert.Equal(orderId, tokens[0].GetProperty("id").GetGuid());
                Assert.Equal(0, tokens[0].GetProperty("version").GetInt32());
            }
        }
        Assert.Equal(new BankApiResult<ShippingDecideResultDto>(
            new(state, reason, 9, stored, false, null, null, 0m, customerKey, "normal", difference), 200, null), result);
    }

    [Theory]
    [InlineData(409, "stale")]
    [InlineData(409, "mode-off")]
    [InlineData(409, "sibling-pending")]
    [InlineData(400, "orders-not-allowed")]
    [InlineData(400, "invalid-request")]
    [InlineData(400, "invalid-decision")]
    [InlineData(404, null)]
    [InlineData(503, "unavailable")]
    [InlineData(0, "network")]
    public async Task Karar_hatasi_tekrarsiz_aktarilir(int status, string? code)
    {
        using var fixture = new Fixture(_ => code switch
        {
            "network" => throw new HttpRequestException(),
            null => FakeHttpMessageHandler.Empty(status),
            _ => FakeHttpMessageHandler.Problem(status, code)
        });

        var result = await fixture.DecideAsync(new("normal", 8, null, Guid.NewGuid(), []));

        Assert.Equal(new BankApiResult<ShippingDecideResultDto>(null, status, code), result);
        Assert.Single(fixture.Bank.Requests);
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Eski_oturumla_kargo_istekleri_gonderilmez()
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException());
        const long previousGeneration = Generation - 1;

        var list = await fixture.Client.GetBankShippingStepsAsync(
            fixture.LicenseId, CancellationToken.None, previousGeneration);
        var candidates = await fixture.Client.GetBankShippingCandidatesAsync(
            fixture.LicenseId, fixture.StepId, CancellationToken.None, previousGeneration);
        var decision = await fixture.DecideAsync(new("normal", 8, null, Guid.NewGuid(), []), previousGeneration);

        Assert.Equal(new BankApiResult<ShippingStepListDto>(null, 0, "account-changed"), list);
        Assert.Equal(new BankApiResult<ShippingCandidatesDto>(null, 0, "account-changed"), candidates);
        Assert.Equal(new BankApiResult<ShippingDecideResultDto>(null, 0, "account-changed"), decision);
        Assert.Empty(fixture.Bank.Requests);
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Ilk_401_sonrasi_ayni_karar_govdesi_ve_lisans_bir_kez_gonderilir()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Problem(401, "bank-unauthorized"));
        var original = fixture.Auth;
        var refreshed = original with { Token = NewToken() };
        fixture.Client.OnSessionUnauthorized = (generation, rejected, _) =>
        {
            Assert.Equal(Generation, generation);
            Assert.Equal(original.Token, rejected);
            fixture.Auth = refreshed;
            return Task.FromResult<string?>(refreshed.Token);
        };

        var result = await fixture.DecideAsync(new("normal", 8, null, Guid.NewGuid(), [new(Guid.NewGuid(), 0)]));

        Assert.Equal(new BankApiResult<ShippingDecideResultDto>(null, 401, "bank-unauthorized"), result);
        Assert.Collection(fixture.Bank.Requests,
            first => Assert.Equal(original.Token, first.Headers.Authorization?.Parameter),
            second => Assert.Equal(refreshed.Token, second.Headers.Authorization?.Parameter));
        Assert.Equal(fixture.Bank.Requests[0].RequestUri, fixture.Bank.Requests[1].RequestUri);
        Assert.Equal(fixture.LicenseId.ToString("D"),
            Assert.Single(fixture.Bank.Requests[1].Headers.GetValues("X-OrderDeck-Bank-License")));
        Assert.Equal(fixture.Bodies[0], fixture.Bodies[1]);
        Assert.Empty(fixture.General.Requests);
    }

    private static string NewToken() => $"fixture-{Guid.NewGuid():N}";

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider _services;

        public Guid LicenseId { get; } = Guid.NewGuid();
        public Guid StepId { get; } = Guid.NewGuid();
        public AuthRecord Auth { get; set; } = new(Guid.NewGuid(), "", "", NewToken(), DateTimeOffset.UtcNow.AddHours(1));
        public List<byte[]> Bodies { get; } = [];
        public FakeHttpMessageHandler Bank { get; }
        public FakeHttpMessageHandler General { get; } = new(_ => FakeHttpMessageHandler.Empty(418));
        public LicenseApiClient Client { get; }

        public Fixture(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            Bank = new FakeHttpMessageHandler(async request =>
            {
                if (request.Content is { } content)
                    Bodies.Add(await content.ReadAsByteArrayAsync());
                return respond(request);
            });
            var services = new ServiceCollection();
            services.AddSingleton(Options.Create(new LicensingOptions { ServerBaseUrl = "https://example.invalid" }));
            OrderDeck.App.AppHost.AddLicensingHttpClients(services);
            services.AddHttpClient(LicenseApiClient.BankHttpClientName).ConfigurePrimaryHttpMessageHandler(() => Bank);
            services.AddHttpClient(nameof(LicenseApiClient)).ConfigurePrimaryHttpMessageHandler(() => General);
            _services = services.BuildServiceProvider();
            Client = _services.GetRequiredService<LicenseApiClient>();
            Client.SetAuthToken(NewToken());
            Client.GetBankAuthSnapshot = () => (Auth, Generation);
            Client.StartBankRetry = (generation, send) => generation == Generation ? send(Auth) : null;
        }

        public Task<BankApiResult<ShippingDecideResultDto>> DecideAsync(
            ShippingDecideRequest decision, long expectedAuthGeneration = Generation) =>
            Client.DecideBankShippingStepAsync(LicenseId, StepId, decision, expectedAuthGeneration, CancellationToken.None);

        public HttpRequestMessage AssertRequest(HttpMethod method, string path)
        {
            var request = Assert.Single(Bank.Requests);
            Assert.Equal(method, request.Method);
            Assert.Equal(path, request.RequestUri!.PathAndQuery);
            Assert.Equal(LicenseId.ToString("D"), Assert.Single(request.Headers.GetValues("X-OrderDeck-Bank-License")));
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Auth.Token, request.Headers.Authorization?.Parameter);
            Assert.Empty(General.Requests);
            return request;
        }

        public void Dispose() => _services.Dispose();
    }
}
