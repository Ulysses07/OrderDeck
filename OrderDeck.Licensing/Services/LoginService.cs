using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;

namespace OrderDeck.Licensing.Services;

/// <summary>
/// Orchestrates the auth flow: register/resend/login + persisting AuthRecord.
/// License activation lives in <see cref="LicenseService"/>.
/// </summary>
public sealed class LoginService
{
    private readonly LicenseApiClient _api;
    private readonly AuthStore _authStore;
    private readonly LicenseService? _license;

    public LoginService(LicenseApiClient api, AuthStore authStore)
        : this(api, authStore, license: null) { }

    public LoginService(LicenseApiClient api, AuthStore authStore, LicenseService? license)
    {
        _api = api;
        _authStore = authStore;
        _license = license;
    }

    public async Task LoginAsync(string email, string password, CancellationToken ct = default)
    {
        var generation = _license?.GetAuthSnapshot().Generation ?? 0;
        var loginResp = await _api.LoginAsync(new LoginRequest(email, password), ct);
        var me = await _api.GetMeAsync(loginResp.Token, ct);
        ct.ThrowIfCancellationRequested();
        var auth = new AuthRecord(
            CustomerId: me.Id,
            Email: me.Email,
            Name: me.Name,
            Token: loginResp.Token,
            TokenExpiresAt: loginResp.ExpiresAt,
            // Phase 5b — server now returns refresh tokens; old servers leave nulls.
            RefreshToken: loginResp.RefreshToken,
            RefreshExpiresAt: loginResp.RefreshExpiresAt);

        if (_license is null)
        {
            _authStore.Save(auth);
            _api.SetAuthToken(auth.Token);
        }
        else if (!_license.TryCompleteLogin(generation, auth))
        {
            throw new InvalidCredentialsException("Oturum değişti. Yeniden giriş yapın.");
        }
    }

    public Task RegisterAsync(string email, string name, string password, CancellationToken ct = default)
        => _api.RegisterAsync(new RegisterRequest(email, name, password), ct);

    public Task ResendConfirmationAsync(string email, CancellationToken ct = default)
        => _api.ResendConfirmationAsync(new ResendRequest(email), ct);

    /// <summary>Returns the customer's active licenses (uses the token from <see cref="LicenseApiClient.SetAuthToken"/>).</summary>
    public Task<List<LicenseSummary>> GetMyLicensesAsync(CancellationToken ct = default)
        => _api.GetMyLicensesAsync(ct);

    public void Logout()
    {
        AuthRecord? auth;
        if (_license is null)
        {
            auth = _authStore.Load();
            _authStore.Clear();
            _api.SetAuthToken(null);
        }
        else
        {
            auth = _license.ClearAuth();
        }

        if (auth is not { RefreshToken.Length: > 0 })
            return;

        // Sunucudaki iptal, kapanan oturumun belirtecini kullanır ve yerel çıkışı bekletmez.
        _ = Task.Run(async () =>
        {
            try { await _api.LogoutAsync(new LogoutRequest(auth.RefreshToken), auth.Token, CancellationToken.None); }
            catch { /* offline / server down — refresh will expire on its own */ }
        });
    }
}
