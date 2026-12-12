using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.Licensing;

public sealed class LicenseApiClientBankDecisionTests
{
    private const string BankHeader = "X-OrderDeck-Bank-License";
    private const long CurrentGeneration = 17;
    private const int Revision = 7;

    [Theory]
    [InlineData("confirm", "approved")]
    [InlineData("decline", "unmatched")]
    [InlineData("dismiss", "dismissed")]
    [InlineData("restore", "unmatched")]
    public async Task Karar_dogru_uc_ve_govdeyle_gonderilir(string action, string decision)
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200,
            $$"""{"decision":"{{decision}}","decisionRevision":{{Revision + 1}}}"""));

        var result = await fixture.SendAsync(action);

        Assert.Equal(new BankApiResult<BankDecisionResultDto>(new(decision, Revision + 1), 200, null), result);
        var request = Assert.Single(fixture.Bank.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"/api/panel/bank-transfers/{fixture.TransferId:D}/{action}", request.RequestUri!.PathAndQuery);
        Assert.Equal(fixture.LicenseId.ToString("D"), Assert.Single(request.Headers.GetValues(BankHeader)));
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(fixture.Auth.Token, request.Headers.Authorization?.Parameter);
        Assert.Empty(fixture.General.Requests);

        using var body = JsonDocument.Parse(Assert.Single(fixture.Bodies));
        using var expected = JsonDocument.Parse(fixture.ExpectedBody(action));
        Assert.True(JsonElement.DeepEquals(expected.RootElement, body.RootElement));
    }

    public static TheoryData<string, int, string> UnretriedFailures => new()
    {
        { "confirm", 409, "stale" },
        { "decline", 409, "stale" },
        { "dismiss", 409, "stale" },
        { "restore", 409, "stale" },
        { "confirm", 503, "unavailable" },
        { "decline", 503, "unavailable" },
        { "dismiss", 503, "unavailable" },
        { "restore", 503, "unavailable" },
        { "confirm", 0, "network" },
        { "decline", 0, "network" },
        { "dismiss", 0, "network" },
        { "restore", 0, "network" }
    };

    [Theory]
    [MemberData(nameof(UnretriedFailures))]
    public async Task Cakisma_sunucu_hatasi_veya_ag_kopmasinda_karar_tekrarlanmaz(string action, int status, string code)
    {
        using var fixture = new Fixture(_ => status == 0
            ? throw new HttpRequestException()
            : FakeHttpMessageHandler.Problem(status, code));

        var result = await fixture.SendAsync(action);

        Assert.Equal(new BankApiResult<BankDecisionResultDto>(null, status, code), result);
        Assert.Single(fixture.Bank.Requests);
        Assert.Empty(fixture.General.Requests);
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("decline")]
    [InlineData("dismiss")]
    [InlineData("restore")]
    public async Task Eski_oturuma_ait_karar_gonderilmez(string action)
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException());

        var result = await fixture.SendAsync(action, expectedAuthGeneration: CurrentGeneration - 1);

        Assert.Equal(new BankApiResult<BankDecisionResultDto>(null, 0, "account-changed"), result);
        Assert.Empty(fixture.Bank.Requests);
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Ilk_401_sonrasi_karar_ayni_govdeyle_bir_kez_gonderilir()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Problem(401, "bank-unauthorized"));
        var original = fixture.Auth;
        var refreshed = original with { Token = NewToken() };
        fixture.Client.OnSessionUnauthorized = (generation, rejected, _) =>
        {
            Assert.Equal(CurrentGeneration, generation);
            Assert.Equal(original.Token, rejected);
            fixture.Auth = refreshed;
            return Task.FromResult<string?>(refreshed.Token);
        };

        var result = await fixture.SendAsync("confirm");

        Assert.Equal(new BankApiResult<BankDecisionResultDto>(null, 401, "bank-unauthorized"), result);
        Assert.Collection(fixture.Bank.Requests,
            first => Assert.Equal(original.Token, first.Headers.Authorization?.Parameter),
            second => Assert.Equal(refreshed.Token, second.Headers.Authorization?.Parameter));
        Assert.Equal(fixture.Bank.Requests[0].RequestUri, fixture.Bank.Requests[1].RequestUri);
        Assert.Equal(fixture.LicenseId.ToString("D"), Assert.Single(fixture.Bank.Requests[1].Headers.GetValues(BankHeader)));
        Assert.Equal(fixture.Bodies[0], fixture.Bodies[1]);
        Assert.Empty(fixture.General.Requests);
    }

    private static string NewToken() => $"fixture-{Guid.NewGuid():N}";

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly Guid _requestId = Guid.NewGuid();
        private readonly Guid _receiptId = Guid.NewGuid();
        private readonly Guid _recordId = Guid.NewGuid();
        private readonly string _customerId = Guid.NewGuid().ToString("N");

        public Guid LicenseId { get; } = Guid.NewGuid();
        public Guid TransferId { get; } = Guid.NewGuid();
        public AuthRecord Auth { get; set; } = new(Guid.NewGuid(), "", "", NewToken(), DateTimeOffset.UtcNow.AddHours(1));
        public List<byte[]> Bodies { get; } = [];
        public FakeHttpMessageHandler Bank { get; }
        public FakeHttpMessageHandler General { get; } = new(_ => FakeHttpMessageHandler.Empty(418));
        public LicenseApiClient Client { get; }

        public Fixture(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            Bank = new FakeHttpMessageHandler(async request =>
            {
                Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);
                Bodies.Add(await request.Content!.ReadAsByteArrayAsync());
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
            Client.GetBankAuthSnapshot = () => (Auth, CurrentGeneration);
            Client.StartBankRetry = (generation, send) => generation == CurrentGeneration ? send(Auth) : null;
        }

        public Task<BankApiResult<BankDecisionResultDto>> SendAsync(string action, long expectedAuthGeneration = CurrentGeneration)
        {
            var decision = new BankDecisionRequest(Revision, _requestId);
            return action switch
            {
                "confirm" => Client.ConfirmBankTransferAsync(LicenseId, TransferId,
                    new BankConfirmRequest(_customerId, Revision, _requestId, _receiptId, "pending", [new(_recordId, 3)]),
                    expectedAuthGeneration, CancellationToken.None),
                "decline" => Client.DeclineBankTransferAsync(LicenseId, TransferId, decision,
                    expectedAuthGeneration, CancellationToken.None),
                "dismiss" => Client.DismissBankTransferAsync(LicenseId, TransferId,
                    new BankDismissRequest("other", "fixture-note", Revision, _requestId),
                    expectedAuthGeneration, CancellationToken.None),
                "restore" => Client.RestoreBankTransferAsync(LicenseId, TransferId, decision,
                    expectedAuthGeneration, CancellationToken.None),
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };
        }

        public string ExpectedBody(string action) => action switch
        {
            "confirm" => $$"""
                {"wpfCustomerId":"{{_customerId}}","decisionRevision":{{Revision}},"requestId":"{{_requestId}}",
                 "receiptPaymentId":"{{_receiptId}}","receiptStatus":"pending","paymentRequests":[{"id":"{{_recordId}}","version":3}]}
                """,
            "dismiss" => $$"""{"reason":"other","note":"fixture-note","decisionRevision":{{Revision}},"requestId":"{{_requestId}}"}""",
            _ => $$"""{"decisionRevision":{{Revision}},"requestId":"{{_requestId}}"}"""
        };

        public void Dispose() => _services.Dispose();
    }
}
