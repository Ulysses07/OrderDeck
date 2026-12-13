using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _flightLock = new();
    private (long Generation, string? RejectedToken, Lazy<Task<string?>> Work)? _flight;

    public TokenRefresher(LicenseApiClient api, LicenseService license, ILogger<TokenRefresher> log,
        IOptions<LicensingOptions>? options = null)
    {
        _api = api;
        _license = license;
        _log = log;
        _timeout = TimeSpan.FromSeconds((options?.Value ?? new LicensingOptions()).RequestTimeoutSeconds);
    }

    /// <summary>Returns the (possibly-just-refreshed) bearer token, or null if no
    /// refresh-token is on disk or rotation failed terminally.</summary>
    public Task<string?> TryRefreshAsync(CancellationToken ct = default) =>
        TryRefreshSessionAsync(_license.GetAuthSnapshot().Generation, rejectedToken: null, ct);

    public async Task<string?> TryRefreshSessionAsync(long generation, string? rejectedToken, CancellationToken ct)
    {
        Lazy<Task<string?>> work;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            lock (_flightLock)
            {
                if (_license.GetAuthSnapshot().Generation != generation)
                    return null;

                if (_flight is not { } flight || flight.Generation != generation)
                {
                    work = new(() => RefreshSessionAsync(generation, rejectedToken));
                    _flight = (generation, rejectedToken, work);
                    break;
                }

                work = flight.Work;
                if (rejectedToken is null || rejectedToken == flight.RejectedToken)
                    break;
            }

            // Bu iş reddettiğimiz belirteci geçerli sayabilir. Yalnız bitmesini bekle,
            // ardından iptali ve oturumu yeniden denetleyip kendi reddimizle ilerle.
            Task pending = work.Value;
            await pending.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        // Ekran yalnız kendi bekleyişini bırakır. Sunucu eski çifti geçersiz kılmış olabilir.
        var rotation = work.Value;
        try { return await rotation.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Bekleyen kalmasa da geç gelen hatanın ayrıntıları genel hata günlüğüne düşmesin.
            _ = rotation.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private async Task<string?> RefreshSessionAsync(long generation, string? rejectedToken)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var auth = _license.ReadAuthForSession(generation);
            if (auth?.RefreshToken is null)
                return null;

            // Race: another caller refreshed while we waited on the gate. If the
            // current access token is now valid (>30s remaining), reuse it.
            if (auth.TokenExpiresAt > DateTimeOffset.UtcNow.AddSeconds(30) && auth.Token != rejectedToken)
                return _license.TryPublishRefresh(generation, auth, auth, persist: false) ? auth.Token : null;

            try
            {
                using var timeout = new CancellationTokenSource(_timeout);
                var fresh = await _api.RefreshAsync(new RefreshRequest(auth.RefreshToken), timeout.Token)
                    .ConfigureAwait(false);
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
                if (_license.TryPublishRefresh(generation, auth, null))
                    _log.LogInformation("Refresh token rejected; cleared local auth.");
                return null;
            }
            catch (Exception ex) when (ex is LicenseApiNetworkException or OperationCanceledException)
            {
                // Transient — keep existing token (Polly should have already
                // retried). Surface null so caller knows refresh didn't happen.
                _log.LogWarning("Oturum yenilenemedi, mevcut belirteç korundu ({ErrorType}).", ex.GetType().Name);
                return null;
            }
        }
        finally
        {
            lock (_flightLock)
            {
                if (_flight?.Generation == generation)
                    _flight = null;
            }
            _gate.Release();
        }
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
