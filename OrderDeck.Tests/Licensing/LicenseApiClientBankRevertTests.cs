using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.Licensing;

public sealed class LicenseApiClientBankRevertTests
{
    private const string BankHeader = "X-OrderDeck-Bank-License";
    private const long CurrentGeneration = 19;

    [Theory]
    [InlineData(7, "unmatched", 8, "approved", true, false, true)]
    [InlineData(7, "unmatched", 8, "rejected", true, true, false)]
    [InlineData(null, null, null, "pending", false, false, false)]
    public async Task Havale_kendi_islem_kimligi_ve_nullable_karar_jetonuyla_geri_alinir(
        int? revision, string? decision, int? resultRevision, string paymentStatus,
        bool shipmentDecisionKept, bool shipped, bool recipientPaysFlagSet)
    {
        var responseBody = JsonSerializer.Serialize(new
        {
            decision,
            decisionRevision = resultRevision,
            paymentStatus,
            shipmentDecisionKept,
            shipped,
            recipientPaysFlagSet
        });
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200, responseBody));

        var result = await fixture.RevertAsync(revision);

        Assert.Equal(new BankApiResult<BankRevertResultDto>(
            new(decision, resultRevision, paymentStatus, shipmentDecisionKept, shipped, recipientPaysFlagSet), 200, null), result);
        fixture.AssertPost(Assert.Single(fixture.Bank.Requests), fixture.RevertPath, fixture.Auth.Token);
        using var body = JsonDocument.Parse(Assert.Single(fixture.Bodies));
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new
        {
            reason = "wrong-customer",
            decisionRevision = revision,
            requestId = fixture.RequestId
        }), body.RootElement));
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Tek_tahsis_kendi_ucuna_yalniz_istek_kimligiyle_gonderilir()
    {
        var allocationId = Guid.NewGuid();
        var reversedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200,
            $$"""{"allocationId":"{{allocationId}}","reversedAt":"{{reversedAt:O}}"}"""))
        {
            AllocationId = allocationId
        };

        var result = await fixture.ReverseAllocationAsync();

        Assert.Equal(new BankApiResult<AllocationReverseResultDto>(new(fixture.AllocationId, reversedAt), 200, null), result);
        fixture.AssertPost(Assert.Single(fixture.Bank.Requests), fixture.ReversePath, fixture.Auth.Token);
        using var body = JsonDocument.Parse(Assert.Single(fixture.Bodies));
        var expectedBody = JsonSerializer.SerializeToElement(new { requestId = fixture.RequestId });
        Assert.True(JsonElement.DeepEquals(expectedBody, body.RootElement));
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Banka_tahsisi_cakismasi_use_bank_revert_kodunu_dondurur()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Problem(409, "use-bank-revert", "fixture-detail"));

        var result = await fixture.ReverseAllocationAsync();

        Assert.Equal(new BankApiResult<AllocationReverseResultDto>(null, 409, "use-bank-revert"), result);
        fixture.AssertPost(Assert.Single(fixture.Bank.Requests), fixture.ReversePath, fixture.Auth.Token);
        Assert.Empty(fixture.General.Requests);
    }

    [Theory]
    [InlineData(0, "network")]
    [InlineData(409, "stale")]
    [InlineData(503, "unavailable")]
    public async Task Cakisma_sunucu_hatasi_veya_ag_kopmasinda_yazimlar_tekrarlanmaz(int status, string code)
    {
        using var fixture = new Fixture(_ => status == 0
            ? throw new HttpRequestException()
            : FakeHttpMessageHandler.Problem(status, code));

        Assert.Equal(new BankApiResult<BankRevertResultDto>(null, status, code), await fixture.RevertAsync(7));
        Assert.Equal(new BankApiResult<AllocationReverseResultDto>(null, status, code), await fixture.ReverseAllocationAsync());

        Assert.Collection(fixture.Bank.Requests,
            first => fixture.AssertPost(first, fixture.RevertPath, fixture.Auth.Token),
            second => fixture.AssertPost(second, fixture.ReversePath, fixture.Auth.Token));
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Eksik_basari_govdesi_geri_alma_sonucu_sayilmaz()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200, "{}"));

        Assert.Equal(new BankApiResult<BankRevertResultDto>(null, 200, "invalid-response"), await fixture.RevertAsync(7));
        Assert.Equal(new BankApiResult<AllocationReverseResultDto>(null, 200, "invalid-response"),
            await fixture.ReverseAllocationAsync());

        Assert.Equal(2, fixture.Bank.Requests.Count);
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Eski_nesle_ait_geri_alma_yazimlari_gonderilmez()
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException());

        Assert.Equal(new BankApiResult<BankRevertResultDto>(null, 0, "account-changed"),
            await fixture.RevertAsync(7, expectedAuthGeneration: CurrentGeneration - 1));
        Assert.Equal(new BankApiResult<AllocationReverseResultDto>(null, 0, "account-changed"),
            await fixture.ReverseAllocationAsync(expectedAuthGeneration: CurrentGeneration - 1));

        Assert.Empty(fixture.Bank.Requests);
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Ayni_nesilde_401_sonrasi_ayni_govde_bir_kez_daha_gonderilir()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Problem(401, "bank-unauthorized"));
        var original = fixture.Auth;
        var refreshed = original with { Token = NewToken() };
        var refreshCalls = 0;
        fixture.Client.OnSessionUnauthorized = (generation, rejected, _) =>
        {
            refreshCalls++;
            Assert.Equal(CurrentGeneration, generation);
            Assert.Equal(original.Token, rejected);
            fixture.Auth = refreshed;
            return Task.FromResult<string?>(refreshed.Token);
        };

        var result = await fixture.RevertAsync(revision: null);

        Assert.Equal(new BankApiResult<BankRevertResultDto>(null, 401, "bank-unauthorized"), result);
        Assert.Equal(1, refreshCalls);
        Assert.Collection(fixture.Bank.Requests,
            first => fixture.AssertPost(first, fixture.RevertPath, original.Token),
            second => fixture.AssertPost(second, fixture.RevertPath, refreshed.Token));
        Assert.Equal(fixture.Bodies[0], fixture.Bodies[1]);
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Ayni_hesapta_nesil_degistiyse_401_sonrasi_tahsis_tekrarlanmaz()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Problem(401, "bank-unauthorized"));
        var original = fixture.Auth;
        fixture.Client.OnSessionUnauthorized = (generation, rejected, _) =>
        {
            Assert.Equal(CurrentGeneration, generation);
            Assert.Equal(original.Token, rejected);
            fixture.Generation++;
            fixture.Auth = original with { Token = NewToken() };
            return Task.FromResult<string?>(fixture.Auth.Token);
        };

        var result = await fixture.ReverseAllocationAsync();

        Assert.Equal(new BankApiResult<AllocationReverseResultDto>(null, 401, "bank-unauthorized"), result);
        Assert.Equal(CurrentGeneration + 1, fixture.Generation);
        fixture.AssertPost(Assert.Single(fixture.Bank.Requests), fixture.ReversePath, original.Token);
        Assert.Empty(fixture.General.Requests);
    }

    private static string NewToken() => $"fixture-{Guid.NewGuid():N}";

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly Guid _licenseId = Guid.NewGuid();
        private readonly Guid _transferId = Guid.NewGuid();

        public Guid AllocationId { get; init; } = Guid.NewGuid();
        public Guid RequestId { get; } = Guid.NewGuid();
        public AuthRecord Auth { get; set; } = new(Guid.NewGuid(), "", "", NewToken(), DateTimeOffset.UtcNow.AddHours(1));
        public long Generation { get; set; } = CurrentGeneration;
        public string RevertPath => $"/api/panel/bank-transfers/{_transferId:D}/revert";
        public string ReversePath => $"/api/panel/payment-expectations/allocations/{AllocationId:D}/reverse";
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
            Client.GetBankAuthSnapshot = () => (Auth, Generation);
            Client.StartBankRetry = (generation, send) => generation == Generation ? send(Auth) : null;
        }

        public Task<BankApiResult<BankRevertResultDto>> RevertAsync(int? revision, long expectedAuthGeneration = CurrentGeneration) =>
            Client.RevertBankTransferAsync(_licenseId, _transferId, new BankRevertRequest("wrong-customer", revision, RequestId),
                expectedAuthGeneration, CancellationToken.None);

        public Task<BankApiResult<AllocationReverseResultDto>> ReverseAllocationAsync(long expectedAuthGeneration = CurrentGeneration) =>
            Client.ReverseBankAllocationAsync(_licenseId, AllocationId, new AllocationReverseRequest(RequestId),
                expectedAuthGeneration, CancellationToken.None);

        public void AssertPost(HttpRequestMessage request, string path, string token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(path, request.RequestUri!.PathAndQuery);
            Assert.Equal(_licenseId.ToString("D"), Assert.Single(request.Headers.GetValues(BankHeader)));
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(token, request.Headers.Authorization?.Parameter);
            Assert.Contains(request.Headers.UserAgent, agent => agent.Product?.Name == "OrderDeck-WPF");
        }

        public void Dispose() => _services.Dispose();
    }
}
