using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using Microsoft.Extensions.Logging;

namespace OrderDeck.Licensing.Services;

/// <summary>
/// Single-flight refresh-token rotation. Multiple concurrent 401s from different
/// HTTP clients converge on a single network call; everyone else waits and reuses
/// the new pair. Without the gate, a flurry of parallel requests after token
/// expiry would each attempt their own /refresh, racing the rotation chain and
/// invalidating each other.
/// </summary>
public sealed class TokenRefresher
{
    private readonly LicenseApiClient _api;
    private readonly LicenseService _license;
    private readonly ILogger<TokenRefresher> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TokenRefresher(LicenseApiClient api, LicenseService license, ILogger<TokenRefresher> log)
    {
        _api = api;
        _license = license;
        _log = log;
    }

    /// <summary>Returns the (possibly-just-refreshed) bearer token, or null if no
    /// refresh-token is on disk or rotation failed terminally.</summary>
    public Task<string?> TryRefreshAsync(CancellationToken ct = default) =>
        TryRefreshSessionAsync(_license.GetAuthSnapshot().Generation, rejectedToken: null, ct);

    public async Task<string?> TryRefreshSessionAsync(long generation, string? rejectedToken, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var auth = _license.ReadAuthForSession(generation);
            if (auth?.RefreshToken is null)
                return null;

            // Race: another caller refreshed while we waited on the gate. If the
            // current access token is now valid (>30s remaining), reuse it.
            if (auth.TokenExpiresAt > DateTimeOffset.UtcNow.AddSeconds(30) && auth.Token != rejectedToken)
            {
                ct.ThrowIfCancellationRequested();
                return _license.TryPublishRefresh(generation, auth, auth, persist: false) ? auth.Token : null;
            }

            try
            {
                var fresh = await _api.RefreshAsync(new RefreshRequest(auth.RefreshToken), ct);
                ct.ThrowIfCancellationRequested();
                if (fresh is null || !IsBearerToken(fresh.Token) || fresh.ExpiresAt == default
                    || (fresh.CustomerId is { } customerId && customerId != auth.CustomerId)
                    || (fresh.RefreshToken is { } refreshToken && !IsBearerToken(refreshToken)))
                    return null;

                var updated = auth with
                {
                    Token = fresh.Token,
                    TokenExpiresAt = fresh.ExpiresAt,
                    RefreshToken = fresh.RefreshToken ?? auth.RefreshToken,
                    RefreshExpiresAt = fresh.RefreshExpiresAt ?? auth.RefreshExpiresAt
                };
                return _license.TryPublishRefresh(generation, auth, updated) ? updated.Token : null;
            }
            catch (InvalidCredentialsException)
            {
                // Refresh token rejected — likely revoked, expired, or session
                // ended elsewhere. Clear local auth so caller falls through to
                // re-login UX rather than looping refresh forever.
                ct.ThrowIfCancellationRequested();
                if (_license.TryPublishRefresh(generation, auth, null))
                    _log.LogInformation("Refresh token rejected; cleared local auth.");
                return null;
            }
            catch (LicenseApiNetworkException ex)
            {
                // Transient — keep existing token (Polly should have already
                // retried). Surface null so caller knows refresh didn't happen.
                _log.LogWarning(ex, "Token refresh failed (network); keeping current token.");
                return null;
            }
        }
        finally { _gate.Release(); }
    }

    private static bool IsBearerToken(string? token)
    {
        // Bearer token68: "=" yalnız sonda olabilir, boşluk parametrenin parçası değildir.
        var content = token.AsSpan().TrimEnd('=');
        if (content.IsEmpty)
            return false;
        foreach (var character in content)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '.' or '_' or '~' or '+' or '/'))
                return false;
        }
        return true;
    }
}
