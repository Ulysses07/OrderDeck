using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Services;
using OrderDeck.Licensing.Storage;
using OrderDeck.Licensing.Trial;
using OrderDeck.Tests.TestHelpers;
using Polly.CircuitBreaker;
using Xunit;

namespace OrderDeck.Tests.Licensing;

public sealed class LicenseApiClientBankTests
{
    private const string BankHeader = "X-OrderDeck-Bank-License";
    private const string EmptyPage = """{"items":[],"nextCursor":null}""";
    private const string EmptyRequests = """{"requestInProgress":false,"rows":[],"receipts":[],"allocations":[]}""";
    private const string SalesState = """
        {"mode":1,"minClientVersion":"2.0","forceEndSilenceMinutes":12,"shipping":{"version":3,"fee":42}}
        """;
    private const string BankCount = """
        {"enabled":true,"stopped":false,"revertable":true,"awaiting":2,"unmatched":1,
         "lastBankDataAt":null,"stuckCount":0,"shippingPending":3,"feedStale":true}
        """;

    [Fact]
    public async Task Banka_istegi_beklenen_lisansi_yalniz_kendi_isteginde_tasir()
    {
        using var fixture = new Fixture(req => FakeHttpMessageHandler.Json(200,
            req.Method == HttpMethod.Post ? "[]" :
            req.RequestUri!.AbsolutePath.EndsWith("/requests") ? EmptyRequests : EmptyPage));
        var license = Guid.NewGuid();
        var secondLicense = Guid.NewGuid();
        var transfer = Guid.NewGuid();
        var customer = Guid.NewGuid();
        const string cursor = "d+/= &?";
        var query = $"fixture-{Guid.NewGuid():N}";

        Assert.NotNull((await fixture.Client.GetBankTransfersAsync(license, "awaiting", cursor)).Value);
        Assert.NotNull((await fixture.Client.GetBankRequestsAsync(secondLicense, transfer, customer)).Value);
        Assert.Empty((await fixture.Client.SearchBankCustomersAsync(license, query)).Value!);
        await fixture.Client.GetSalesStateAsync(license, Guid.NewGuid(), 1);
        Assert.NotNull((await fixture.Client.GetBankTransfersAsync(secondLicense, "approved", "")).Value);

        var requests = fixture.Bank.Requests;
        Assert.Collection(requests,
            req => AssertBankRequest(req, license, HttpMethod.Get,
                "/api/panel/bank-transfers?state=awaiting&take=50&cursor=d%2B%2F%3D%20%26%3F"),
            req => AssertBankRequest(req, secondLicense, HttpMethod.Get,
                $"/api/panel/bank-transfers/{transfer:D}/requests?wpfCustomerId={customer:D}"),
            req => AssertBankRequest(req, license, HttpMethod.Post, "/api/panel/bank-transfers/customers"),
            req => AssertBankRequest(req, secondLicense, HttpMethod.Get,
                "/api/panel/bank-transfers?state=approved&take=50"));
        using var searchBody = JsonDocument.Parse(Assert.Single(fixture.BankBodies));
        var property = Assert.Single(searchBody.RootElement.EnumerateObject());
        Assert.Equal("q", property.Name);
        Assert.Equal(query, property.Value.GetString());
        var salesRequest = Assert.Single(fixture.General.Requests);
        Assert.False(salesRequest.Headers.Contains(BankHeader));
        Assert.Equal(salesRequest.Headers.UserAgent.ToString(), requests[0].Headers.UserAgent.ToString());
        Assert.StartsWith("OrderDeck-WPF/", requests[0].Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task Elle_gir_ham_musteri_anahtarini_ve_kopyayi_yalniz_Post_govdesinde_tasir()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200,
            """{"orders":[],"canSuggestSelection":false}"""));
        var license = Guid.NewGuid();
        var replica = Guid.NewGuid();
        var customer = $"Yerel/Alıcı+{Guid.NewGuid():N}";

        var result = await fixture.Client.GetManualShipmentCandidateProofAsync(
            license, replica, fixture.Generation, customer, CancellationToken.None);

        Assert.NotNull(result.Value);
        AssertBankRequest(Assert.Single(fixture.Bank.Requests), license, HttpMethod.Post,
            $"/api/v1/licenses/{license:D}/sales/manual-shipment-candidates");
        using var body = JsonDocument.Parse(Assert.Single(fixture.BankBodies));
        Assert.Equal(2, body.RootElement.EnumerateObject().Count());
        Assert.Equal(customer, body.RootElement.GetProperty("customerId").GetString());
        Assert.Equal(replica, body.RootElement.GetProperty("replicaId").GetGuid());
    }

    [Fact]
    public async Task Bos_lisans_veya_belirsiz_hesap_istek_gondermez()
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException());
        Assert.Null((await fixture.Client.GetBankTransfersAsync(Guid.Empty, "awaiting", null)).Value);
        Assert.Null((await fixture.Client.GetBankRequestsAsync(Guid.Empty, Guid.NewGuid(), Guid.NewGuid())).Value);
        Assert.Null((await fixture.Client.GetBankRequestsAsync(Guid.NewGuid(), Guid.Empty, Guid.NewGuid())).Value);
        Assert.Null((await fixture.Client.GetBankRequestsAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.Empty)).Value);
        Assert.Null((await fixture.Client.SearchBankCustomersAsync(Guid.Empty, "")).Value);
        fixture.Auth = null;
        Assert.Null((await fixture.Client.SearchBankCustomersAsync(Guid.NewGuid(), "")).Value);
        Assert.Empty(fixture.Bank.Requests);
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Onceki_oturuma_ait_banka_okumasi_yeni_hesaptan_istek_gondermez()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200, EmptyPage));
        var oldGeneration = fixture.Generation;
        var license = Guid.NewGuid();
        fixture.Generation++;

        var rejected = await fixture.Client.GetBankTransfersAsync(license, "awaiting", null,
            CancellationToken.None, oldGeneration);

        Assert.Equal("account-changed", rejected.Code);
        Assert.Empty(fixture.Bank.Requests);
        Assert.NotNull((await fixture.Client.GetBankTransfersAsync(license, "awaiting", null,
            CancellationToken.None, fixture.Generation)).Value);
        Assert.Single(fixture.Bank.Requests);
    }

    [Fact]
    public async Task Kapsamli_istegin_ilk_gonderimi_oturum_kapisindan_gecer()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200, EmptyPage));
        var generation = fixture.Generation;
        fixture.Client.StartBankRetry = (expected, send) =>
        {
            Assert.Equal(generation, expected);
            fixture.Generation++;
            return null;
        };

        var result = await fixture.Client.GetBankTransfersAsync(Guid.NewGuid(), "approved", null,
            CancellationToken.None, generation);

        Assert.Equal("account-changed", result.Code);
        Assert.Empty(fixture.Bank.Requests);
    }

    [Theory]
    [InlineData(409, "stale")]
    [InlineData(403, "forbidden")]
    [InlineData(404, null)]
    [InlineData(503, null)]
    public async Task Http_kodu_ve_yalniz_problem_basligi_doner(int status, string? code)
    {
        using var fixture = new Fixture(_ => code is null
            ? FakeHttpMessageHandler.Json(status, "<html>")
            : FakeHttpMessageHandler.Problem(status, code, Guid.NewGuid().ToString()));

        var result = await fixture.Client.GetBankTransfersAsync(Guid.NewGuid(), "awaiting", null);

        Assert.Equal(status, result.Status);
        Assert.Equal(code, result.Code);
        Assert.Null(result.Value);
        Assert.Single(fixture.Bank.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"items":null,"nextCursor":null}""")]
    [InlineData("""{"items":[null],"nextCursor":null}""")]
    [InlineData("""{"items":[{}],"nextCursor":null}""")]
    [InlineData("""{"items":[],"nextCursor":7}""")]
    [InlineData("""{"items":[]}""")]
    public async Task Gecersiz_200_bos_basarili_liste_sayilmaz(string body)
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200, body));
        var result = await fixture.Client.GetBankTransfersAsync(Guid.NewGuid(), "approved", null);
        Assert.Equal(200, result.Status);
        Assert.Equal("invalid-response", result.Code);
        Assert.Null(result.Value);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("{}")]
    public async Task Gecersiz_arama_dizisi_basarili_sayilmaz(string body)
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200, body));
        var result = await fixture.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");
        Assert.Equal(200, result.Status);
        Assert.Equal("invalid-response", result.Code);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task Sayfa_imleci_ve_silinmis_hareketin_null_alanlari_korunur()
    {
        var transfer = Guid.NewGuid();
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Json(200, $$"""
            {"items":[{"id":"{{transfer}}","decisionRevision":null,"decision":"approved","amount":45,
             "occurredAt":"2026-12-12T10:00:00Z","ibanMasked":null,"description":null,"descriptionPurged":true,
             "proposal":null,"manualCustomer":null,"layer":null,"candidates":[],"askReasons":[],"requests":null,
             "dismissReason":null,"decidedAt":"2026-12-12T11:00:00Z","approvalSource":"bankhuman","approvedBy":null,
             "paymentId":"{{Guid.NewGuid()}}","customer":null,"transactionDeleted":true,
             "shipmentState":null,"shipmentReason":null,"shipmentDifference":null}],"nextCursor":"next+/="}
            """));
        var result = await fixture.Client.GetBankTransfersAsync(Guid.NewGuid(), "approved", null);
        Assert.Null(result.Code);
        var page = Assert.IsType<BankTransferPage>(result.Value);
        Assert.Equal("next+/=", page.NextCursor);
        var item = Assert.Single(page.Items);
        Assert.Equal(transfer, item.Id);
        Assert.True(item.TransactionDeleted);
        Assert.Null(item.DecisionRevision);
        Assert.Null(item.IbanMasked);
        Assert.Null(item.Customer);
        Assert.Null(item.ShipmentDifference);
    }

    [Fact]
    public async Task Ayni_hesapta_401_bir_kez_ayni_govdeyle_yenilenir()
    {
        var calls = 0;
        using var fixture = new Fixture(_ => ++calls == 1
            ? FakeHttpMessageHandler.Empty(401) : FakeHttpMessageHandler.Json(200, "[]"));
        var originalToken = fixture.Auth!.Token;
        var refreshes = 0;
        fixture.Client.OnSessionUnauthorized = (_, _, _) =>
        {
            refreshes++;
            var auth = fixture.Auth! with { Token = NewToken() };
            fixture.Auth = auth;
            return Task.FromResult<string?>(auth.Token);
        };
        var license = Guid.NewGuid();

        var result = await fixture.Client.SearchBankCustomersAsync(license, $"fixture-{Guid.NewGuid():N}");

        Assert.Equal(200, result.Status);
        Assert.Empty(result.Value!);
        Assert.Equal(1, refreshes);
        Assert.Equal(2, fixture.Bank.Requests.Count);
        var first = fixture.Bank.Requests[0];
        var second = fixture.Bank.Requests[1];
        AssertBankRequest(first, license, HttpMethod.Post, "/api/panel/bank-transfers/customers");
        AssertBankRequest(second, license, HttpMethod.Post, "/api/panel/bank-transfers/customers");
        Assert.Equal(originalToken, first.Headers.Authorization?.Parameter);
        Assert.Equal(fixture.Auth!.Token, second.Headers.Authorization?.Parameter);
        Assert.Equal(2, fixture.BankBodies.Count);
        Assert.Equal(fixture.BankBodies[0], fixture.BankBodies[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hesap_degisiminde_ikinci_istek_gonderilmez(bool refreshSirasinda)
    {
        var otherAuth = NewAuth();
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Problem(401, "expired"));
        var refreshes = 0;
        fixture.Client.OnSessionUnauthorized = (_, _, _) =>
        {
            refreshes++;
            fixture.Auth = otherAuth;
            return Task.FromResult<string?>(otherAuth.Token);
        };
        if (!refreshSirasinda)
            fixture.Client.GetBankAuthSnapshot = () => fixture.Bank.Requests.Count == 0
                ? (fixture.Auth, 1) : (otherAuth, 2);

        var result = await fixture.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");

        Assert.Equal(401, result.Status);
        Assert.Equal("expired", result.Code);
        Assert.Null(result.Value);
        Assert.Single(fixture.Bank.Requests);
        Assert.Equal(refreshSirasinda ? 1 : 0, refreshes);
    }

    [Fact]
    public async Task Ayni_hesapla_yeni_oturum_veya_basarisiz_yenileme_istegi_tekrarlamaz()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Empty(401));
        fixture.Client.OnSessionUnauthorized = (_, _, _) => Task.FromResult<string?>(null);
        Assert.Equal(401, (await fixture.Client.SearchBankCustomersAsync(Guid.NewGuid(), "")).Status);
        Assert.Single(fixture.Bank.Requests);

        fixture.Client.OnSessionUnauthorized = (_, _, _) =>
        {
            fixture.Generation++;
            fixture.Auth = fixture.Auth! with { Token = NewToken() };
            return Task.FromResult<string?>(fixture.Auth.Token);
        };
        Assert.Equal(401, (await fixture.Client.SearchBankCustomersAsync(Guid.NewGuid(), "")).Status);
        Assert.Equal(2, fixture.Bank.Requests.Count);
    }

    [Fact]
    public async Task Ikinci_401_yeniden_yenilenmez()
    {
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Empty(401));
        var refreshes = 0;
        fixture.Client.OnSessionUnauthorized = (_, _, _) =>
        {
            refreshes++;
            fixture.Auth = fixture.Auth! with { Token = NewToken() };
            return Task.FromResult<string?>(fixture.Auth.Token);
        };
        Assert.Equal(401, (await fixture.Client.SearchBankCustomersAsync(Guid.NewGuid(), "")).Status);
        Assert.Equal(1, refreshes);
        Assert.Equal(2, fixture.Bank.Requests.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Gec_gelen_yenileme_cikmis_veya_degismis_oturumu_degistirmez(
        bool switchAccount, bool refreshRejected)
    {
        var a = RefreshableAuth();
        var b = RefreshableAuth() with { TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var auth = new AuthFixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/auth/refresh" => WaitForRefresh(),
            "/api/v1/auth/login" => Task.FromResult(AuthResponse(b)),
            "/api/v1/me" => Task.FromResult(ProfileResponse(b)),
            _ => throw new InvalidOperationException()
        });
        auth.Seed(a);
        var bank = auth.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        AuthRecord? expected = null;
        try
        {
            if (switchAccount)
            {
                await auth.Login.LoginAsync("", NewToken());
                expected = Assert.IsType<AuthRecord>(auth.Store.Load());
            }
            else
            {
                auth.License.Logout();
            }
        }
        finally
        {
            complete.SetResult(refreshRejected
                ? FakeHttpMessageHandler.Problem(401, "invalid-credentials")
                : AuthResponse(a with { Token = NewToken(), TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) }));
        }

        var result = await bank;
        Assert.Equal(401, result.Status);
        Assert.Equal("bank-unauthorized", result.Code);
        Assert.Equal(expected, auth.Store.Load());
        Assert.Equal(expected, auth.License.CurrentAuth);
        Assert.Equal(expected?.Token, auth.SharedToken);
        Assert.Single(auth.Bank.Requests);

        Task<HttpResponseMessage> WaitForRefresh()
        {
            started.TrySetResult();
            return complete.Task;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Giris_ayni_hesapta_da_yeni_oturum_yayinlar_ve_lisanssiz_cikis_temizler(bool sameAccount)
    {
        var a = RefreshableAuth();
        var b = RefreshableAuth() with { TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        if (sameAccount)
            b = b with { CustomerId = a.CustomerId };
        var me = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revoked = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var auth = new AuthFixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/auth/login" => Task.FromResult(AuthResponse(b)),
            "/api/v1/me" => WaitForMe(request),
            "/api/v1/licenses/activate" => Task.FromResult(FakeHttpMessageHandler.Json(201,
                $$"""{"activationId":"{{Guid.NewGuid()}}","expiresAt":null}""")),
            "/api/v1/licenses/validate" => Task.FromResult(FakeHttpMessageHandler.Json(200, """{"status":"Active"}""")),
            "/api/v1/me/licenses" => Task.FromResult(FakeHttpMessageHandler.Json(200, "[]")),
            "/api/v1/auth/logout" => Revoke(request),
            _ => throw new InvalidOperationException()
        });
        auth.Seed(a);
        var initial = auth.License.GetAuthSnapshot();
        var login = auth.Login.LoginAsync("", NewToken());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var duringLogin = auth.License.GetAuthSnapshot();
        var sharedDuringLogin = auth.SharedToken;
        me.SetResult(ProfileResponse(b));
        await login;

        Assert.Equal(initial, duringLogin);
        Assert.Equal(a.Token, sharedDuringLogin);
        var signedIn = auth.License.GetAuthSnapshot();
        Assert.Equal(b, signedIn.Auth);
        Assert.True(signedIn.Generation > initial.Generation);

        await auth.License.ActivateAsync(NewToken(), machineName: null);
        Assert.Equal(b.Token, Assert.Single(auth.General.Requests,
            req => req.RequestUri!.AbsolutePath == "/api/v1/licenses/activate").Headers.Authorization?.Parameter);
        Assert.Empty(await auth.Login.GetMyLicensesAsync());
        auth.Login.Logout();

        Assert.Null(auth.License.CurrentAuth);
        Assert.Null(auth.Store.Load());
        Assert.Null(auth.SharedToken);
        Assert.True(auth.License.GetAuthSnapshot().Generation > signedIn.Generation);
        Assert.Equal(b.Token, await revoked.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        Task<HttpResponseMessage> WaitForMe(HttpRequestMessage request)
        {
            Assert.Equal(b.Token, request.Headers.Authorization?.Parameter);
            started.SetResult();
            return me.Task;
        }

        Task<HttpResponseMessage> Revoke(HttpRequestMessage request)
        {
            revoked.SetResult(request.Headers.Authorization?.Parameter);
            return Task.FromResult(FakeHttpMessageHandler.Empty(204));
        }
    }

    [Fact]
    public async Task Suresi_gecerli_ama_reddedilmis_banka_belirteci_yenilenir()
    {
        var original = RefreshableAuth() with { TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var fresh = original with { Token = NewToken(), RefreshToken = NewToken() };
        using var auth = new AuthFixture(_ => Task.FromResult(AuthResponse(fresh)));
        auth.Seed(original);
        var generation = auth.License.GetAuthSnapshot().Generation;

        var result = await auth.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");

        Assert.Equal(200, result.Status);
        Assert.Single(auth.General.Requests);
        Assert.Equal(new[] { original.Token, fresh.Token },
            auth.Bank.Requests.Select(req => req.Headers.Authorization?.Parameter));
        Assert.Equal(fresh, auth.Store.Load());
        Assert.Equal(generation, auth.License.GetAuthSnapshot().Generation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reddedilen_belirtec_farkli_yenilemenin_ardindan_yenilenir(bool firstRejectedOtherToken)
    {
        var original = RefreshableAuth() with { TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var fresh = original with { Token = NewToken(), RefreshToken = NewToken() };
        using var auth = new AuthFixture(_ => Task.FromResult(AuthResponse(fresh)));
        auth.Seed(original);
        var generation = auth.License.GetAuthSnapshot().Generation;
        var refresher = new TokenRefresher(auth.Client, auth.License, NullLogger<TokenRefresher>.Instance);

        // Geçerli belirteci hemen döndürecek ilk çağrıyı, ikinci çağrı gelene kadar beklet.
        var gate = Assert.IsType<SemaphoreSlim>(typeof(TokenRefresher)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(refresher));
        Task<string?> first, second;
        await gate.WaitAsync();
        try
        {
            first = firstRejectedOtherToken
                ? refresher.TryRefreshSessionAsync(generation, NewToken(), CancellationToken.None)
                : refresher.TryRefreshAsync();
            second = refresher.TryRefreshSessionAsync(generation, original.Token, CancellationToken.None);
        }
        finally { gate.Release(); }

        Assert.Equal(original.Token, await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(fresh.Token, await second.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("/api/v1/auth/refresh", Assert.Single(auth.General.Requests).RequestUri!.AbsolutePath);
        Assert.Equal(fresh, auth.Store.Load());
        Assert.Equal(fresh, auth.License.CurrentAuth);
    }

    [Fact]
    public async Task Paralel_yenilemenin_farkli_belirteci_tekrar_yenilenmez()
    {
        var original = RefreshableAuth();
        var fresh = original with { Token = NewToken(), TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var auth = new AuthFixture(_ =>
        {
            started.TrySetResult();
            return complete.Task;
        }, req => req.Headers.Authorization?.Parameter == original.Token
            ? FakeHttpMessageHandler.Problem(401, "bank-unauthorized")
            : FakeHttpMessageHandler.Json(200, "[]"));
        auth.Seed(original);

        var first = auth.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = auth.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");
        complete.SetResult(AuthResponse(fresh));

        Assert.All(await Task.WhenAll(first, second), result => Assert.Equal(200, result.Status));
        Assert.Single(auth.General.Requests);
        Assert.Equal(4, auth.Bank.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Eszamanli_cagrilar_tek_yenilemenin_sonucunu_paylasir(bool cancelSecond)
    {
        using var ct = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var auth = new AuthFixture(async (_, httpCt) =>
        {
            started.TrySetResult();
            await complete.Task.WaitAsync(httpCt);
            return FakeHttpMessageHandler.Json(200, "{}");
        }, _ => FakeHttpMessageHandler.Problem(401, "bank-unauthorized"));
        var original = RefreshableAuth();
        auth.Seed(original);

        var first = auth.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = auth.Client.OnUnauthorized!(ct.Token);
        try
        {
            if (cancelSecond)
            {
                ct.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.False(first.IsCompleted);
            }
        }
        finally { complete.SetResult(); }

        Assert.Equal(401, (await first).Status);
        if (!cancelSecond) Assert.Null(await second);
        Assert.Single(auth.General.Requests);
        Assert.Equal(original, auth.Store.Load());
        Assert.Single(auth.Bank.Requests);
    }

    [Fact]
    public async Task Yenileme_kendi_suresi_dolunca_kaydi_korur_ve_kilidi_birakir()
    {
        var original = RefreshableAuth();
        var fresh = original with { Token = NewToken(), RefreshToken = NewToken(), TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var attempts = 0;
        CancellationToken transport = default;
        using var auth = new AuthFixture(async (_, httpCt) =>
        {
            if (++attempts == 1)
            {
                transport = httpCt;
                await Task.Delay(Timeout.InfiniteTimeSpan, httpCt);
            }
            return AuthResponse(fresh);
        });
        auth.Seed(original);
        // HTTP istemcisinin daha uzun süresini beklemeden yenilemenin kendi sınırı devreye girmeli.
        var refresher = new TokenRefresher(auth.Client, auth.License, NullLogger<TokenRefresher>.Instance,
            Options.Create(new LicensingOptions { RequestTimeoutSeconds = 1 }));

        Assert.Null(await refresher.TryRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(transport.IsCancellationRequested);
        Assert.Equal(original, auth.Store.Load());
        Assert.Equal(original, auth.License.CurrentAuth);
        Assert.Equal(fresh.Token, await refresher.TryRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(fresh, auth.Store.Load());
        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("circuit")]
    [InlineData("invalid-token")]
    [InlineData("invalid-bearer-syntax")]
    [InlineData("invalid-refresh-token")]
    [InlineData("foreign-customer")]
    public async Task Gecersiz_veya_reddedilen_yenilemede_ilk_401_korunur(string response)
    {
        var original = RefreshableAuth();
        using var auth = new AuthFixture(_ => Task.FromResult(response switch
        {
            "circuit" => throw new BrokenCircuitException(),
            "invalid-token" => AuthResponse(original with { Token = NewToken() + "\r\n" + NewToken() }),
            "invalid-bearer-syntax" => AuthResponse(original with { Token = NewToken() + " " + NewToken() }),
            "invalid-refresh-token" => AuthResponse(original with { Token = NewToken(), RefreshToken = NewToken() + " " + NewToken() }),
            "foreign-customer" => AuthResponse(RefreshableAuth()),
            _ => FakeHttpMessageHandler.Json(200, response)
        }));
        auth.Seed(original);

        var result = await auth.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");

        Assert.Equal(401, result.Status);
        Assert.Equal("bank-unauthorized", result.Code);
        Assert.Equal(original, auth.Store.Load());
        Assert.Equal(original, auth.License.CurrentAuth);
        Assert.Single(auth.Bank.Requests);
    }

    [Theory]
    [InlineData("revoked", LicenseStatus.Revoked, false)]
    [InlineData("expired", LicenseStatus.ExpiredOnline, false)]
    [InlineData("revoked", LicenseStatus.Revoked, true)]
    [InlineData("expired", LicenseStatus.ExpiredOnline, true)]
    public async Task Gecici_yenileme_hatasi_son_kesin_lisans_reddini_yazima_acmaz(
        string refusal, LicenseStatus expected, bool alreadyInFlight)
    {
        var initial = NewAuth() with { RefreshToken = NewToken() };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? status = "Active";
        using var auth = new AuthFixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/licenses/activate" => Task.FromResult(FakeHttpMessageHandler.Json(201,
                $$"""{"activationId":"{{Guid.NewGuid()}}","expiresAt":null}""")),
            "/api/v1/licenses/validate" => Task.FromResult(status is null
                ? FakeHttpMessageHandler.Empty(401)
                : FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new { status }))),
            "/api/v1/auth/refresh" => WaitForRefresh(),
            _ => throw new InvalidOperationException()
        });
        auth.Seed(initial);
        await auth.License.ActivateAsync(NewToken(), machineName: null);
        Assert.Equal(LicenseStatus.Active, auth.License.CurrentStatus);
        var generation = auth.License.GetAuthSnapshot().Generation;

        if (!alreadyInFlight) await RejectLicenseAsync();
        status = null;
        var pending = auth.License.RefreshAsync();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (alreadyInFlight) await RejectLicenseAsync();
        }
        finally { refresh.SetException(new TaskCanceledException()); }
        await pending;

        Assert.False(auth.License.CurrentStatus.IsWritable());
        Assert.Equal(expected, auth.License.CurrentStatus);
        Assert.Equal(initial, auth.License.CurrentAuth);
        Assert.Equal(initial, auth.Store.Load());
        Assert.Equal(generation, auth.License.GetAuthSnapshot().Generation);

        async Task RejectLicenseAsync()
        {
            status = refusal;
            await auth.License.RefreshAsync();
            Assert.Equal(expected, auth.License.CurrentStatus);
        }

        Task<HttpResponseMessage> WaitForRefresh()
        {
            started.TrySetResult();
            return refresh.Task;
        }
    }

    [Fact]
    public async Task Yenileme_belirteci_olmayan_oturum_401_sonrasi_tekrar_gondermeden_kapanir()
    {
        var initial = NewAuth();
        var validations = 0;
        using var auth = new AuthFixture(request => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/licenses/activate" => FakeHttpMessageHandler.Json(201,
                $$"""{"activationId":"{{Guid.NewGuid()}}","expiresAt":null}"""),
            "/api/v1/licenses/validate" => ++validations == 1
                ? FakeHttpMessageHandler.Json(200, """{"status":"Active"}""")
                : FakeHttpMessageHandler.Empty(401),
            _ => throw new InvalidOperationException()
        }));
        Assert.Null(initial.RefreshToken);
        auth.Seed(initial);
        await auth.License.ActivateAsync(NewToken(), machineName: null);
        Assert.Equal(LicenseStatus.Active, auth.License.CurrentStatus);

        await auth.License.RefreshAsync();

        Assert.Equal(LicenseStatus.NoLicense, auth.License.CurrentStatus);
        Assert.Null(auth.License.CurrentAuth);
        Assert.Null(auth.Store.Load());
        Assert.Null(auth.SharedToken);
        Assert.Equal(2, validations);
        Assert.DoesNotContain(auth.General.Requests, r => r.RequestUri!.AbsolutePath == "/api/v1/auth/refresh");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Validate_suresi_dolmamis_belirteci_yeniler_ayni_belirtecle_oturumu_silmez(bool sameToken)
    {
        var initial = RefreshableAuth() with { TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var refreshed = initial with { Token = sameToken ? initial.Token : NewToken(), RefreshToken = NewToken() };
        var validations = 0;
        using var auth = new AuthFixture(request => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/licenses/activate" => FakeHttpMessageHandler.Json(201,
                $$"""{"activationId":"{{Guid.NewGuid()}}","expiresAt":null}"""),
            "/api/v1/licenses/validate" => ++validations == 1 || request.Headers.Authorization?.Parameter != initial.Token
                ? FakeHttpMessageHandler.Json(200, """{"status":"Active"}""")
                : FakeHttpMessageHandler.Empty(401),
            "/api/v1/auth/refresh" => AuthResponse(refreshed),
            _ => throw new InvalidOperationException()
        }));
        auth.Seed(initial);
        await auth.License.ActivateAsync(NewToken(), machineName: null);
        var generation = auth.License.GetAuthSnapshot().Generation;

        await auth.License.RefreshAsync();

        Assert.Single(auth.General.Requests, r => r.RequestUri!.AbsolutePath == "/api/v1/auth/refresh");
        Assert.Equal(sameToken ? new[] { initial.Token } : new[] { initial.Token, refreshed.Token },
            auth.General.Requests.Where(r => r.RequestUri!.AbsolutePath == "/api/v1/licenses/validate")
                .Skip(1).Select(r => r.Headers.Authorization?.Parameter));
        Assert.Equal(sameToken ? LicenseStatus.OfflineGrace : LicenseStatus.Active, auth.License.CurrentStatus);
        Assert.Equal(refreshed, auth.License.CurrentAuth);
        Assert.Equal(refreshed, auth.Store.Load());
        Assert.Equal(refreshed.Token, auth.SharedToken);
        Assert.Equal(generation, auth.License.GetAuthSnapshot().Generation);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Validate_yalniz_yeni_belirtecle_tekrar_dener_ve_ikinci_401i_bildirir(
        bool refreshReturnedToken, bool changed)
    {
        var initial = NewAuth() with { RefreshToken = NewToken() };
        using var fixture = new Fixture(_ => throw new InvalidOperationException(),
            general: (_, _) => Task.FromResult(FakeHttpMessageHandler.Empty(401))) { Auth = initial };
        var refreshed = initial with { Token = changed ? NewToken() : initial.Token };
        fixture.Client.OnSessionUnauthorized = (generation, token, _) =>
        {
            Assert.Equal(fixture.Generation, generation);
            Assert.Equal(initial.Token, token);
            if (refreshReturnedToken) fixture.Auth = refreshed;
            return Task.FromResult(refreshReturnedToken ? refreshed.Token : null);
        };

        // Diskte oturum açmadan doğrulamanın kendi 401 sözleşmesini sına.
        var validate = typeof(LicenseApiClient).GetMethod("ValidateSessionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Func<(AuthRecord?, long)> snapshot = () => (fixture.Auth, fixture.Generation);
        var request = new ValidateRequest(NewToken(), NewToken());
        var validation = (Task<(ValidateResponse? Response, string? RejectedToken)>)validate.Invoke(fixture.Client,
            [request, initial, fixture.Generation, snapshot, CancellationToken.None])!;
        if (changed)
            Assert.Equal(refreshed.Token, (await validation).RejectedToken);
        else
            await Assert.ThrowsAsync<LicenseApiNetworkException>(() => validation);
        Assert.Equal(changed ? new[] { initial.Token, refreshed.Token } : new[] { initial.Token },
            fixture.General.Requests.Select(r => r.Headers.Authorization?.Parameter));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("login")]
    [InlineData("rotation")]
    [InlineData("same-bearer-rotation")]
    [InlineData("disk-refresh-only")]
    [InlineData("disk-different-access")]
    public async Task Validate_terminal_401_yalniz_reddedilen_gecerli_oturumu_temizler(string authChange)
    {
        var a = RefreshableAuth();
        var renewed = a with { Token = NewToken(), TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var newest = renewed with
        {
            Token = authChange is "same-bearer-rotation" or "disk-refresh-only" ? renewed.Token : NewToken(),
            RefreshToken = NewToken()
        };
        var b = RefreshableAuth() with { TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var terminalStarted = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeTerminal = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var validationAttempts = 0;
        var refreshAttempts = 0;
        using var auth = new AuthFixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/licenses/activate" => Task.FromResult(FakeHttpMessageHandler.Json(201,
                $$"""{"activationId":"{{Guid.NewGuid()}}","expiresAt":null}""")),
            "/api/v1/licenses/validate" => Validate(request),
            "/api/v1/auth/refresh" => Task.FromResult(AuthResponse(++refreshAttempts == 1 ? renewed : newest)),
            "/api/v1/auth/login" => Task.FromResult(AuthResponse(b)),
            "/api/v1/me" => Task.FromResult(ProfileResponse(b)),
            _ => throw new InvalidOperationException()
        });
        auth.Seed(a);
        await auth.License.ActivateAsync(NewToken(), machineName: null);
        Assert.Equal(LicenseStatus.Active, auth.License.CurrentStatus);

        var validate = auth.License.RefreshAsync();
        var terminalToken = await terminalStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            if (authChange == "login")
                await auth.Login.LoginAsync("", NewToken());
            if (authChange is "rotation" or "same-bearer-rotation")
            {
                var result = await auth.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");
                Assert.Equal(authChange == "rotation" ? 200 : 401, result.Status);
                Assert.Equal(newest, auth.License.CurrentAuth);
            }
            if (authChange is "disk-refresh-only" or "disk-different-access")
            {
                auth.Store.Save(newest);
                Assert.Equal(renewed, auth.License.CurrentAuth);
            }
        }
        finally
        {
            completeTerminal.SetResult(FakeHttpMessageHandler.Problem(401, "token-rejected"));
        }
        await validate;

        Assert.Equal(renewed.Token, terminalToken);
        var expected = authChange switch
        {
            "login" => b,
            "rotation" => newest,
            "disk-different-access" => renewed,
            _ => null
        };
        Assert.Equal(expected, auth.License.CurrentAuth);
        Assert.Equal(authChange == "disk-different-access" ? newest : expected, auth.Store.Load());
        Assert.Equal(expected?.Token, auth.SharedToken);
        Assert.Equal(expected is null ? LicenseStatus.NoLicense : LicenseStatus.Active, auth.License.CurrentStatus);
        Assert.Equal(3, validationAttempts);

        Task<HttpResponseMessage> Validate(HttpRequestMessage request)
        {
            switch (++validationAttempts)
            {
                case 1:
                    return Task.FromResult(FakeHttpMessageHandler.Json(200, """{"status":"Active"}"""));
                case 2:
                    Assert.Equal(a.Token, request.Headers.Authorization?.Parameter);
                    return Task.FromResult(FakeHttpMessageHandler.Problem(401, "token-expired"));
                default:
                    terminalStarted.SetResult(request.Headers.Authorization?.Parameter);
                    return completeTerminal.Task;
            }
        }
    }

    [Fact]
    public async Task Banka_tekrar_kabulu_auth_kilidinde_yanit_kilit_disindadir()
    {
        var original = RefreshableAuth();
        var fresh = original with { Token = NewToken(), TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var admitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        object? authLock = null;
        using var auth = new AuthFixture(_ => Task.FromResult(AuthResponse(fresh)), bankAsync: (request, _) =>
        {
            if (request.Headers.Authorization?.Parameter == original.Token)
                return Task.FromResult(FakeHttpMessageHandler.Problem(401, "bank-unauthorized"));

            // Senkron girişte kilidin sahibi taşıma, asenkron yanıtta ise çıkış ilerleyebilmelidir.
            admitted.SetResult(Monitor.IsEntered(authLock!));
            return complete.Task;
        });
        authLock = typeof(LicenseService).GetField("_authLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(auth.License);
        auth.Seed(original);

        var bank = auth.Client.GetBankTransfersAsync(Guid.NewGuid(), "awaiting", null);
        var heldDuringAdmission = await admitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Task.Run(auth.License.Logout).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(auth.Store.Load());
            Assert.False(bank.IsCompleted);
        }
        finally
        {
            complete.SetResult(FakeHttpMessageHandler.Json(200, EmptyPage));
        }

        Assert.Equal(200, (await bank).Status);
        Assert.Equal(2, auth.Bank.Requests.Count);
        Assert.True(heldDuringAdmission);
    }

    [Fact]
    public async Task Cikis_kabulden_onceyse_banka_tekrari_baslamaz()
    {
        var original = RefreshableAuth();
        var fresh = original with { Token = NewToken(), TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        using var auth = new AuthFixture(_ => Task.FromResult(AuthResponse(fresh)));
        auth.Seed(original);
        auth.Client.StartBankRetry = (generation, send) =>
        {
            auth.License.Logout();
            return auth.License.TryStartBankRetry(generation, send);
        };

        var result = await auth.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");

        Assert.Equal(401, result.Status);
        Assert.Equal("bank-unauthorized", result.Code);
        Assert.Null(auth.Store.Load());
        Assert.Single(auth.Bank.Requests);
    }

    [Fact]
    public async Task Yenileme_ayni_reddedilmis_belirteci_verirse_banka_tekrar_gondermez()
    {
        var original = RefreshableAuth();
        var fresh = original with { TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        using var auth = new AuthFixture(_ => Task.FromResult(AuthResponse(fresh)), _ =>
            FakeHttpMessageHandler.Problem(401, "bank-unauthorized"));
        auth.Seed(original);

        var result = await auth.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");

        Assert.Equal(401, result.Status);
        Assert.Equal("bank-unauthorized", result.Code);
        Assert.Single(auth.General.Requests);
        Assert.Single(auth.Bank.Requests);
    }

    [Fact]
    public async Task Banka_istegi_surerken_ekran_iptali_tasiyiciya_ulasir()
    {
        using var ct = new CancellationTokenSource();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new Fixture(_ => throw new InvalidOperationException(), bankAsync: async (_, httpCt) =>
        {
            started.SetResult(httpCt);
            await Task.Delay(Timeout.InfiniteTimeSpan, httpCt);
            throw new InvalidOperationException();
        });

        var bank = fixture.Client.SearchBankCustomersAsync(Guid.NewGuid(), "", ct.Token);
        var transport = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ct.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bank.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(transport.IsCancellationRequested);
        Assert.Single(fixture.Bank.Requests);
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Banka_okumasi_iptal_edilince_tamamlanan_rotasyon_korunur()
    {
        using var ct = new CancellationTokenSource();
        var original = RefreshableAuth();
        var fresh = original with { Token = NewToken(), RefreshToken = NewToken(), TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var rotated = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var auth = new AuthFixture(async (request, httpCt) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/refresh")
            {
                // Sunucu çifti değiştirdi, yanıt henüz istemciye ulaşmadı.
                rotated.SetResult(httpCt);
                await release.Task.WaitAsync(httpCt);
                return AuthResponse(fresh);
            }
            Assert.EndsWith("/sales/state", request.RequestUri.AbsolutePath);
            return request.Headers.Authorization?.Parameter == fresh.Token
                ? FakeHttpMessageHandler.Json(200, SalesState) : FakeHttpMessageHandler.Empty(401);
        });
        auth.Seed(original);
        var generation = auth.License.GetAuthSnapshot().Generation;
        var refresh = auth.Client.OnUnauthorized!;
        auth.Client.OnUnauthorized = token =>
        {
            var pending = refresh(token);
            waiting.SetResult();
            return pending;
        };

        var license = Guid.NewGuid();
        var bank = auth.Client.SearchBankCustomersAsync(license, "", ct.Token);
        var transport = await rotated.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task<SalesStateDto> sales;
        try
        {
            ct.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bank.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(transport.CanBeCanceled);
            Assert.False(transport.IsCancellationRequested);
            Assert.Equal(original, auth.Store.Load());

            sales = auth.Client.GetSalesStateAsync(license, Guid.NewGuid(), 1);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(sales.IsCompleted);
        }
        finally { release.SetResult(); }

        Assert.Equal(1, (await sales.WaitAsync(TimeSpan.FromSeconds(10))).Mode);
        Assert.Equal(fresh, auth.Store.Load());
        Assert.Equal(fresh, auth.License.CurrentAuth);
        Assert.Equal(fresh.Token, auth.SharedToken);
        Assert.Equal(generation, auth.License.GetAuthSnapshot().Generation);
        Assert.Single(auth.General.Requests, req => req.RequestUri!.AbsolutePath == "/api/v1/auth/refresh");
        Assert.Equal(new[] { original.Token, fresh.Token }, auth.General.Requests
            .Where(req => req.RequestUri!.AbsolutePath.EndsWith("/sales/state"))
            .Select(req => req.Headers.Authorization?.Parameter));
        Assert.Single(auth.Bank.Requests);
    }

    [Theory]
    [InlineData(503)]
    [InlineData(0)]
    public async Task Arama_postu_503_veya_ag_kopmasinda_tekrarlanmaz(int status)
    {
        using var fixture = new Fixture(_ => status == 0
            ? throw new HttpRequestException() : FakeHttpMessageHandler.Empty(status));

        var result = await fixture.Client.SearchBankCustomersAsync(Guid.NewGuid(), "");

        Assert.Equal(status, result.Status);
        Assert.Null(result.Value);
        Assert.Single(fixture.Bank.Requests);
        Assert.Empty(fixture.General.Requests);
    }

    [Fact]
    public async Task Cagiranin_iptali_tasar_zaman_asimi_ag_sonucudur()
    {
        using var fixture = new Fixture(_ => throw new OperationCanceledException());
        Assert.Equal(0, (await fixture.Client.SearchBankCustomersAsync(Guid.NewGuid(), "")).Status);
        using var ct = new CancellationTokenSource();
        ct.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Client.SearchBankCustomersAsync(Guid.NewGuid(), "", ct.Token));
        Assert.Single(fixture.Bank.Requests);
    }

    [Theory]
    [InlineData("", false, false, false)]
    [InlineData(""","bank":null,"supportsShipmentSubset":true""", false, false, true)]
    [InlineData(""","bank":[],"supportsShipmentSubset":true""", false, false, true)]
    [InlineData(""","bank":{"wpfScopeVerified":true}""", false, false, false)]
    [InlineData(""","bank":BANK_COUNT""", true, false, false)]
    [InlineData(""","bank":BANK_COUNT,"supportsShipmentSubset":true""", true, false, true)]
    [InlineData(""","bank":VERIFIED_COUNT,"supportsShipmentSubset":true""", true, true, true)]
    [InlineData(""","bank":INVALID_COUNT,"supportsShipmentSubset":true""", false, false, true)]
    public async Task Banka_alani_yoksa_veya_bozuksa_satis_durumu_okunur(
        string extra, bool hasBank, bool verified, bool supportsSubset)
    {
        extra = extra.Replace("BANK_COUNT", BankCount)
            .Replace("VERIFIED_COUNT", BankCount[..^1] + ""","wpfScopeVerified":true}""")
            .Replace("INVALID_COUNT", BankCount[..^1] + ""","wpfScopeVerified":"true"}""");
        using var fixture = new Fixture(_ => FakeHttpMessageHandler.Empty(500),
            SalesState[..^1] + extra + "}");

        var state = await fixture.Client.GetSalesStateAsync(Guid.NewGuid(), Guid.NewGuid(), 1);

        Assert.Equal(1, state.Mode);
        Assert.Equal("2.0", state.MinClientVersion);
        Assert.Equal(12, state.ForceEndSilenceMinutes);
        Assert.Equal(42m, state.Shipping?.Fee);
        Assert.Equal(hasBank, state.Bank is not null);
        Assert.Equal(verified, state.Bank?.WpfScopeVerified ?? false);
        Assert.Equal(supportsSubset, state.SupportsShipmentSubset);
        if (state.Bank is { } bank)
        {
            Assert.Equal(2, bank.Awaiting);
            Assert.Null(bank.LastBankDataAt);
        }
    }

    private static void AssertBankRequest(HttpRequestMessage request, Guid license, HttpMethod method, string path)
    {
        Assert.Equal(method, request.Method);
        Assert.Equal(path, request.RequestUri!.PathAndQuery);
        Assert.Equal(license.ToString("D"), Assert.Single(request.Headers.GetValues(BankHeader)));
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        if (method == HttpMethod.Get)
            Assert.Null(request.Content);
    }

    private static string NewToken() => $"fixture-{Guid.NewGuid():N}";

    private static AuthRecord NewAuth() => new(Guid.NewGuid(), "", "", NewToken(), DateTimeOffset.UtcNow.AddHours(1));

    private static AuthRecord RefreshableAuth() => NewAuth() with
    {
        TokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        RefreshToken = NewToken()
    };

    private static HttpResponseMessage AuthResponse(AuthRecord auth) => FakeHttpMessageHandler.Json(200,
        JsonSerializer.Serialize(new LoginResponse(auth.Token, auth.TokenExpiresAt, auth.RefreshToken,
            auth.RefreshExpiresAt, auth.CustomerId)));

    private static HttpResponseMessage ProfileResponse(AuthRecord auth) => FakeHttpMessageHandler.Json(200,
        JsonSerializer.Serialize(new MeResponse(auth.CustomerId, auth.Email, auth.Name, null, DateTimeOffset.UtcNow)));

    private sealed class AuthFixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "OrderDeckBankTests", Guid.NewGuid().ToString("N"));
        private readonly Fixture _http;

        public AuthFixture(Func<HttpRequestMessage, Task<HttpResponseMessage>> general,
            Func<HttpRequestMessage, HttpResponseMessage>? bank = null,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? bankAsync = null)
            : this((request, _) => general(request), bank, bankAsync) { }

        public AuthFixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> general,
            Func<HttpRequestMessage, HttpResponseMessage>? bank = null,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? bankAsync = null)
        {
            var responseCount = 0;
            _http = new Fixture(bank ?? (_ => ++responseCount == 1
                ? FakeHttpMessageHandler.Problem(401, "bank-unauthorized")
                : FakeHttpMessageHandler.Json(200, "[]")), general: general, bankAsync: bankAsync, configure: services =>
            {
                services.AddLogging();
                var encryption = new EncryptedStore();
                services.AddSingleton(new AuthStore(encryption, Path.Combine(_directory, "auth.dat")));
                services.AddSingleton(new LicenseStateStore(encryption, Path.Combine(_directory, "license.dat")));
                services.AddSingleton<IHardwareIdProvider, TestHardware>();
                services.AddSingleton(sp => new TrialService(new UnusedTrialStorage(),
                    sp.GetRequiredService<IHardwareIdProvider>(), sp.GetRequiredService<IOptions<LicensingOptions>>(),
                    () => DateTimeOffset.UtcNow, NullLogger<TrialService>.Instance));
                services.AddSingleton<LicenseService>();
                services.AddSingleton<LoginService>();
                services.AddSingleton<TokenRefresher>();
            });
            var refresher = _http.Services.GetRequiredService<TokenRefresher>();
            Client.OnUnauthorized = refresher.TryRefreshAsync;
            Client.OnSessionUnauthorized = refresher.TryRefreshSessionAsync;
            Client.GetBankAuthSnapshot = License.GetAuthSnapshot;
            Client.StartBankRetry = License.TryStartBankRetry;
        }

        public LicenseApiClient Client => _http.Client;
        public FakeHttpMessageHandler Bank => _http.Bank;
        public FakeHttpMessageHandler General => _http.General;
        public AuthStore Store => _http.Services.GetRequiredService<AuthStore>();
        public LicenseService License => _http.Services.GetRequiredService<LicenseService>();
        public LoginService Login => _http.Services.GetRequiredService<LoginService>();
        public string? SharedToken => _http.Services.GetRequiredService<LicenseTokenStore>().CurrentHeader?.Parameter;

        public void Seed(AuthRecord auth)
        {
            Store.Save(auth);
            License.ReloadAuthFromStore();
        }

        public void Dispose()
        {
            _http.Dispose();
            if (Directory.Exists(_directory))
            {
                File.Delete(Path.Combine(_directory, "auth.dat"));
                File.Delete(Path.Combine(_directory, "license.dat"));
                Directory.Delete(_directory);
            }
        }

        private sealed class TestHardware : IHardwareIdProvider
        {
            public string GetHardwareId() => "fixture";
            public string? GetLegacyHardwareId() => null;
        }

        private sealed class UnusedTrialStorage : ITrialStorage
        {
            public string Name => "fixture";
            public TrialRecord? TryRead() => throw new InvalidOperationException();
            public void Write(TrialRecord record) => throw new InvalidOperationException();
            public void Clear() => throw new InvalidOperationException();
        }
    }

    private sealed class Fixture : IDisposable
    {
        public ServiceProvider Services { get; }
        public FakeHttpMessageHandler Bank { get; }
        public FakeHttpMessageHandler General { get; }
        public List<string> BankBodies { get; } = [];
        public LicenseApiClient Client { get; }
        public AuthRecord? Auth { get; set; } = NewAuth();
        public long Generation { get; set; } = 1;

        public Fixture(Func<HttpRequestMessage, HttpResponseMessage> respond, string salesState = SalesState,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? general = null,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? bankAsync = null,
            Action<IServiceCollection>? configure = null)
        {
            Bank = new FakeHttpMessageHandler(async (request, ct) =>
            {
                if (request.Content is { } content)
                    BankBodies.Add(await content.ReadAsStringAsync(ct));
                return bankAsync is null ? respond(request) : await bankAsync(request, ct);
            });
            General = new FakeHttpMessageHandler(general ?? ((_, _) => Task.FromResult(FakeHttpMessageHandler.Json(200, salesState))));
            var services = new ServiceCollection();
            services.AddSingleton(Options.Create(new LicensingOptions { ServerBaseUrl = "https://example.invalid" }));
            OrderDeck.App.AppHost.AddLicensingHttpClients(services);
            services.AddHttpClient(LicenseApiClient.BankHttpClientName).ConfigurePrimaryHttpMessageHandler(() => Bank);
            services.AddHttpClient(nameof(LicenseApiClient)).ConfigurePrimaryHttpMessageHandler(() => General);
            configure?.Invoke(services);
            Services = services.BuildServiceProvider();
            Client = Services.GetRequiredService<LicenseApiClient>();
            Client.SetAuthToken(NewToken()); // Paylaşılan belirteç, bankanın hesap görüntüsüne ait olmayabilir.
            Client.GetBankAuthSnapshot = () => (Auth, Generation);
            Client.StartBankRetry = (generation, send) =>
                Generation == generation && Auth is { } auth ? send(auth) : null;
        }

        public void Dispose() => Services.Dispose();
    }
}
