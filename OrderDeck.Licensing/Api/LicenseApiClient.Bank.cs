using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;
using Polly;

namespace OrderDeck.Licensing.Api;

public sealed partial class LicenseApiClient
{
    public const string BankHttpClientName = "LicenseApiClient.Bank";
    private const string BankLicenseHeader = "X-OrderDeck-Bank-License";
    private const string BankTransfersPath = "/api/panel/bank-transfers";

    private readonly HttpClient? _bankHttp;

    /// <summary>AppHost, hesap ve belirteci tek oturum görüntüsü olarak sağlar.</summary>
    public Func<(AuthRecord? Auth, long Generation)>? GetBankAuthSnapshot { private get; set; }

    /// <summary>Kapsama bağlı ilk istek ve 401 sonrası tekrar, oturum değişimiyle aynı kilitte başlatılır.</summary>
    public Func<long, Func<AuthRecord, Task<HttpResponseMessage>?>, Task<HttpResponseMessage>?>? StartBankRetry
    { private get; set; }

    public Task<BankApiResult<BankTransferPage>> GetBankTransfersAsync(
        Guid licenseId, string state, string? cursor, CancellationToken ct = default) =>
        GetBankTransfersAsync(licenseId, state, cursor, ct, expectedAuthGeneration: null);

    public Task<BankApiResult<BankTransferPage>> GetBankTransfersAsync(
        Guid licenseId, string state, string? cursor, CancellationToken ct, long? expectedAuthGeneration)
    {
        var path = $"{BankTransfersPath}?state={Uri.EscapeDataString(state)}&take=50";
        if (!string.IsNullOrWhiteSpace(cursor))
            path += $"&cursor={Uri.EscapeDataString(cursor)}";

        return SendBankAsync<BankTransferPage>(licenseId, HttpMethod.Get, path, ct,
            isValid: page => page.Items.All(item => item is not null && item.Id != Guid.Empty
                && HasNoNulls(item.Candidates) && HasNoNulls(item.AskReasons)
                && (item.Requests is null || IsValidBankRequests(item.Requests))),
            expectedAuthGeneration: expectedAuthGeneration);
    }

    public Task<BankApiResult<BankRequestsDto>> GetBankRequestsAsync(
        Guid licenseId, Guid id, Guid wpfCustomerId, CancellationToken ct = default) =>
        GetBankRequestsAsync(licenseId, id, wpfCustomerId, ct, expectedAuthGeneration: null);

    public Task<BankApiResult<BankRequestsDto>> GetBankRequestsAsync(
        Guid licenseId, Guid id, Guid wpfCustomerId, CancellationToken ct, long? expectedAuthGeneration)
    {
        ct.ThrowIfCancellationRequested();
        if (id == Guid.Empty || wpfCustomerId == Guid.Empty)
            return Task.FromResult(new BankApiResult<BankRequestsDto>(null, 0, "invalid-id"));

        return SendBankAsync<BankRequestsDto>(licenseId, HttpMethod.Get,
            $"{BankTransfersPath}/{id:D}/requests?wpfCustomerId={wpfCustomerId:D}", ct,
            isValid: IsValidBankRequests, expectedAuthGeneration: expectedAuthGeneration);
    }

    public Task<BankApiResult<IReadOnlyList<BankCustomerHitDto>>> SearchBankCustomersAsync(
        Guid licenseId, string q, CancellationToken ct = default) =>
        SearchBankCustomersAsync(licenseId, q, ct, expectedAuthGeneration: null);

    public Task<BankApiResult<IReadOnlyList<BankCustomerHitDto>>> SearchBankCustomersAsync(
        Guid licenseId, string q, CancellationToken ct, long? expectedAuthGeneration) =>
        SendBankAsync<IReadOnlyList<BankCustomerHitDto>>(licenseId, HttpMethod.Post,
            $"{BankTransfersPath}/customers", ct, new BankCustomerSearchRequest(q), HasNoNulls,
            expectedAuthGeneration);

    private static bool IsValidBankRequests(BankRequestsDto requests) =>
        HasNoNulls(requests.Rows) && HasNoNulls(requests.Receipts) && HasNoNulls(requests.Allocations);

    private static bool HasNoNulls<T>(IReadOnlyList<T> items) where T : class =>
        items.All(item => item is not null);

    public Task<BankApiResult<ManualShipmentCandidatesDto>> GetManualShipmentCandidateProofAsync(
        Guid licenseId, Guid replicaId, long authGeneration, string customerId, CancellationToken ct)
    {
        // Eski müşteri anahtarları kişisel veri içerebilir. Erişim günlüğüne girmemesi için gövdede taşı.
        var path = $"/api/v1/licenses/{licenseId:D}/sales/manual-shipment-candidates";
        return SendBankAsync<ManualShipmentCandidatesDto>(licenseId, HttpMethod.Post, path, ct,
            new { customerId, replicaId },
            isValid: value => value.Orders is { } orders
                && orders.All(row => row is not null && row.OrderId != Guid.Empty
                    && row.SessionId != Guid.Empty && row.Version >= 0)
                && orders.Select(row => row.OrderId).Distinct().Count() == orders.Count,
            expectedAuthGeneration: authGeneration);
    }

    // Bir 401 sonrasında aynı gövde baytları (gelecekteki requestId dahil) ve lisans tekrar kullanılır.
    private async Task<BankApiResult<T>> SendBankAsync<T>(
        Guid licenseId, HttpMethod method, string path, CancellationToken ct,
        object? body = null, Predicate<T>? isValid = null, long? expectedAuthGeneration = null,
        Func<bool>? canRetry = null) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (licenseId == Guid.Empty)
            return new(null, 0, "invalid-license");
        if (_bankHttp is not { } http)
            return new(null, 0, "bank-client-unavailable");

        if (GetBankAuthSnapshot is not { } getAuth)
            return new(null, 0, "account-unavailable");
        var initial = getAuth();
        if (expectedAuthGeneration is { } expected && initial.Generation != expected)
            return new(null, 0, "account-changed");
        if (initial.Auth is not { } auth || auth.CustomerId == Guid.Empty
            || !TryGetBankAuthorization(auth, out var authorization))
            return new(null, 0, "account-unavailable");

        var payload = body is null ? null : JsonSerializer.SerializeToUtf8Bytes(body, JsonOpts);
        var licenseHeader = licenseId.ToString("D");
        try
        {
            Task<HttpResponseMessage>? firstPending;
            if (expectedAuthGeneration is { } pinnedGeneration)
            {
                firstPending = StartBankRetry?.Invoke(pinnedGeneration, currentAuth =>
                {
                    if (currentAuth.CustomerId != auth.CustomerId
                        || !TryGetBankAuthorization(currentAuth, out var currentAuthorization))
                        return null;

                    auth = currentAuth;
                    return SendAsync(currentAuthorization);
                });
            }
            else
            {
                firstPending = SendAsync(authorization);
            }
            if (firstPending is null)
                return new(null, 0, "account-changed");
            using var first = await firstPending.ConfigureAwait(false);
            if (first.StatusCode == HttpStatusCode.Unauthorized
                && OnSessionUnauthorized is { } refresh && StartBankRetry is { } startRetry && IsSameSession(getAuth()))
            {
                var retry = await CheckBankRetryAsync(refresh, initial.Generation, auth.Token, canRetry, ct).ConfigureAwait(false);
                if (retry == BankRetry.Blocked) return new(null, 0, "submission-blocked");
                if (retry == BankRetry.Failed) return await ReadBankResultAsync(first, isValid, ct).ConfigureAwait(false);
                var pending = startRetry(initial.Generation, freshAuth =>
                    freshAuth.CustomerId == auth.CustomerId && freshAuth.Token != auth.Token
                        && TryGetBankAuthorization(freshAuth, out var freshAuthorization)
                    ? SendAsync(freshAuthorization)
                    : null);
                if (pending is not null)
                {
                    using var second = await pending.ConfigureAwait(false);
                    return await ReadBankResultAsync(second, isValid, ct).ConfigureAwait(false);
                }
            }
            return await ReadBankResultAsync(first, isValid, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            return new(null, 0, "network");
        }

        bool IsSameSession((AuthRecord? Auth, long Generation) snapshot) =>
            snapshot.Auth?.CustomerId == auth.CustomerId && snapshot.Generation == initial.Generation;

        async Task<HttpResponseMessage> SendAsync(AuthenticationHeaderValue? header)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add(BankLicenseHeader, licenseHeader);
            request.Headers.Authorization = header;
            if (payload is not null)
            {
                request.Content = new ByteArrayContent(payload);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
            return await http.SendAsync(request, ct).ConfigureAwait(false);
        }
    }

    private static bool TryGetBankAuthorization(AuthRecord auth, out AuthenticationHeaderValue? header)
    {
        header = null;
        return !string.IsNullOrWhiteSpace(auth.Token)
            && AuthenticationHeaderValue.TryParse($"Bearer {auth.Token}", out header);
    }

    private enum BankRetry { Failed, Blocked, Ready }

    // Elle gir ve banka yazımları aynı yenileme yolunu kullanır. Yerel kapsamı
    // oturum kilidine girmeden, yenileme tamamlandıktan sonra yeniden doğrula.
    private static async Task<BankRetry> CheckBankRetryAsync(
        Func<long, string?, CancellationToken, Task<string?>> refresh,
        long generation, string rejectedToken, Func<bool>? canRetry, CancellationToken ct)
    {
        try
        {
            var token = await refresh(generation, rejectedToken, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(token) || token == rejectedToken) return BankRetry.Failed;
        }
        catch (Exception ex) when (ex is LicenseApiException or JsonException or HttpRequestException or ExecutionRejectedException
            or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Yenileme hatasının ayrıntıları tanılamaya taşınmaz; ilk 401 korunur.
            ct.ThrowIfCancellationRequested();
            return BankRetry.Failed;
        }
        return canRetry?.Invoke() == false ? BankRetry.Blocked : BankRetry.Ready;
    }

    private static async Task<BankApiResult<T>> ReadBankResultAsync<T>(
        HttpResponseMessage response, Predicate<T>? isValid, CancellationToken ct) where T : class
    {
        var status = (int)response.StatusCode;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var problem = await JsonSerializer.DeserializeAsync<BankProblem>(stream, JsonOpts, ct).ConfigureAwait(false);
                return new(null, status, problem?.Title);
            }

            var value = await JsonSerializer.DeserializeAsync<T>(stream, BankResponseOptions, ct).ConfigureAwait(false);
            if (value is not null && (isValid is null || isValid(value)))
                return new(value, status, null);
        }
        catch (JsonException) { }

        return new(null, status, response.IsSuccessStatusCode ? "invalid-response" : null);
    }

    private sealed record BankProblem(string? Title);
}
