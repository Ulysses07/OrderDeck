using OrderDeck.Core.Chat;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;
using OrderDeck.Licensing.Trial;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace OrderDeck.Licensing.Services;

/// <summary>
/// State machine controller. Loads cached auth/license, calls /licenses/validate,
/// and emits a <see cref="LicenseStatus"/> for the UI to bind to.
/// Implements <see cref="ITrialModeProbe"/> so the chat bridge can drop non-Instagram
/// messages when the app is in trial mode.
/// </summary>
public sealed class LicenseService : ITrialModeProbe
{
    private readonly LicenseApiClient _api;
    private readonly AuthStore _authStore;
    private readonly LicenseStateStore _licenseStore;
    private readonly IHardwareIdProvider _hwId;
    private readonly LicensingOptions _opt;
    private readonly TrialService _trial;
    private readonly ILogger<LicenseService> _log;
    private readonly object _authLock = new();
    private volatile AuthSnapshot _auth = new(null, 0);

    public LicenseService(
        LicenseApiClient api,
        AuthStore authStore,
        LicenseStateStore licenseStore,
        IHardwareIdProvider hwId,
        IOptions<LicensingOptions> opt,
        TrialService trial,
        ILogger<LicenseService> log)
    {
        _api = api;
        _authStore = authStore;
        _licenseStore = licenseStore;
        _hwId = hwId;
        _opt = opt.Value;
        _trial = trial;
        _log = log;
    }

    public LicenseStatus CurrentStatus { get; private set; } = LicenseStatus.Initializing;

    /// <summary>Sunucuya ulaşılamazken son başarılı doğrulamadan sonra yazmanın açık kaldığı gün sayısı.</summary>
    public int OfflineGraceDays => _opt.OfflineGraceDays;

    // ── Heartbeat health (set by HeartbeatHostedService) ──────────────
    // Surfaces "license server unreachable" to the WPF UI so the operator
    // has visible warning during a live. Without this the heartbeat's
    // LogWarning was the only signal — invisible to non-developers.
    public DateTimeOffset? LastHeartbeatSuccessAt { get; private set; }
    public DateTimeOffset? LastHeartbeatAttemptAt { get; private set; }
    public int ConsecutiveHeartbeatFailures { get; private set; }
    public string? LastHeartbeatError { get; private set; }
    public event EventHandler? HeartbeatStateChanged;

    /// <summary>Called by HeartbeatHostedService after a successful
    /// /licenses/validate round-trip.</summary>
    public void RecordHeartbeatSuccess()
    {
        var now = DateTimeOffset.UtcNow;
        LastHeartbeatSuccessAt = now;
        LastHeartbeatAttemptAt = now;
        ConsecutiveHeartbeatFailures = 0;
        LastHeartbeatError = null;
        HeartbeatStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Called by HeartbeatHostedService when /licenses/validate
    /// throws (network down, TLS fail, etc.). Distinct from license
    /// validation rejections — those flow through StatusChanged as
    /// OfflineGrace / OfflineExpired.</summary>
    public void RecordHeartbeatFailure(Exception error)
    {
        LastHeartbeatAttemptAt = DateTimeOffset.UtcNow;
        ConsecutiveHeartbeatFailures++;
        LastHeartbeatError = error.GetType().Name + ": " + error.Message;
        HeartbeatStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc cref="ITrialModeProbe.IsTrialMode"/>
    public bool IsTrialMode => CurrentStatus.IsTrialMode();

    public AuthRecord? CurrentAuth => _auth.Auth;

    /// <summary>Hesabı ve belirtecini birlikte okur. Oturum nesli girişte ve çıkışta ilerler.</summary>
    public (AuthRecord? Auth, long Generation) GetAuthSnapshot()
    {
        var snapshot = _auth;
        return (snapshot.Auth, snapshot.Generation);
    }

    public Task<HttpResponseMessage>? TryStartBankRetry(long generation, Func<AuthRecord, Task<HttpResponseMessage>?> send)
    {
        lock (_authLock)
        {
            // SendAsync hattı burada başlar. Ağ yanıtını beklemek çağıranın işi.
            return _auth.Generation == generation && _auth.Auth is { } auth ? send(auth) : null;
        }
    }

    // Çağıran _authLock'u tutar. Kalıcı kayıt ve oturum yayını aynı sırada değişir.
    private void PublishAuth(AuthRecord? auth, bool newSession = false)
    {
        var previous = _auth;
        var generation = newSession || previous.Auth?.CustomerId != auth?.CustomerId
            ? previous.Generation + 1 : previous.Generation;
        _api.SetAuthToken(auth?.Token);
        _auth = new AuthSnapshot(auth, generation);
    }

    internal bool TryCompleteLogin(long generation, AuthRecord auth)
    {
        lock (_authLock)
        {
            if (_auth.Generation != generation)
                return false;

            _authStore.Save(auth);
            PublishAuth(auth, newSession: true);
            return true;
        }
    }

    internal AuthRecord? ClearAuth()
    {
        lock (_authLock)
        {
            var previous = _auth.Auth;
            _authStore.Clear();
            PublishAuth(null, newSession: true);
            return previous;
        }
    }

    internal AuthRecord? ReadAuthForSession(long generation)
    {
        lock (_authLock)
            return _auth.Generation == generation ? _authStore.Load() : null;
    }

    internal bool TryPublishRefresh(long generation, AuthRecord expected, AuthRecord? updated, bool persist = true)
    {
        lock (_authLock)
        {
            if (_auth.Generation != generation || _authStore.Load() != expected)
                return false;

            if (updated is null)
                _authStore.Clear();
            else if (persist)
                _authStore.Save(updated);
            PublishAuth(updated);
            return true;
        }
    }

    private sealed record AuthSnapshot(AuthRecord? Auth, long Generation);

    /// <summary>Re-reads the persisted auth and updates the active access token.</summary>
    public void ReloadAuthFromStore()
    {
        lock (_authLock)
            PublishAuth(_authStore.Load());
    }

    /// <summary>
    /// Cold-start refresh used by <see cref="InitializeAsync"/> when the cached
    /// access token has expired. Returns the refreshed record on success.
    /// On failure returns (null, keepAuth): <c>keepAuth=true</c> means the server
    /// gave no verdict (<see cref="IsServerUnavailable"/>) — the session is kept and
    /// the caller decides from the cached license, like the running app does on a
    /// network failure; <c>keepAuth=false</c> means the refresh is impossible/rejected
    /// — caller should clear + re-login.
    /// </summary>
    private async Task<(AuthRecord? refreshed, bool keepAuth)> TryColdRefreshAsync(
        AuthRecord auth, CancellationToken ct)
    {
        if (auth.RefreshToken is null)
            return (null, false); // legacy auth.dat (pre-refresh feature) → clear + relogin
        if (auth.RefreshExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow)
            return (null, false); // refresh token itself expired → clear + relogin

        try
        {
            var fresh = await _api.RefreshAsync(new RefreshRequest(auth.RefreshToken), ct);
            var updated = auth with
            {
                Token = fresh.Token,
                TokenExpiresAt = fresh.ExpiresAt,
                RefreshToken = fresh.RefreshToken ?? auth.RefreshToken,
                RefreshExpiresAt = fresh.RefreshExpiresAt ?? auth.RefreshExpiresAt
            };
            return (updated, false);
        }
        catch (InvalidCredentialsException)
        {
            // Refresh token revoked/expired server-side → clear + relogin.
            _log.LogInformation("Refresh token rejected at startup.");
            return (null, false);
        }
        catch (Exception ex) when (IsServerUnavailable(ex))
        {
            // Sunucuya ulaşılamadı ya da karar vermedi: oturum silinmez.
            _log.LogWarning(ex, "Cold-start refresh failed ({ErrorType}); auth kept.", ex.GetType().Name);
            return (null, true);
        }
    }

    /// <summary>
    /// Sunucunun oturum ya da lisans hakkında karar vermediği hatalar: bağlantı ve zaman aşımı, 5xx (ör. Caddy
    /// ayakta, lisans kapsayıcısı kapalı: 502) ve dayanıklılık katmanının reddi. 401/403, iptal ve süre dolumu
    /// sunucunun kararıdır; buraya girmez.
    /// </summary>
    private static bool IsServerUnavailable(Exception ex) =>
        ex is LicenseApiNetworkException
            or LicenseApiUnknownException { StatusCode: >= 500 }
            or ExecutionRejectedException;

    private sealed record LicenseSelection(LicenseRecord? Record, long Generation);
    private volatile LicenseSelection _licenseSelection = new(null, 0);

    public LicenseRecord? CurrentLicense
    {
        get => _licenseSelection.Record;
        private set
        {
            lock (_authLock)
            {
                var previous = _licenseSelection;
                var generation = string.Equals(previous.Record?.LicenseKey, value?.LicenseKey, StringComparison.Ordinal)
                    ? previous.Generation : previous.Generation + 1;
                _licenseSelection = new LicenseSelection(value, generation);
            }
        }
    }

    /// <summary>Lisans kimliği her değiştiğinde nesil ilerler. Aynı lisansın doğrulanması nesli korur.</summary>
    public (string? Key, long Generation) GetLicenseSelection()
    {
        var selection = _licenseSelection;
        return (selection.Record?.LicenseKey, selection.Generation);
    }

    public event EventHandler<LicenseStatus>? StatusChanged;

    public TrialState? CurrentTrial { get; private set; }
    public bool JustStartedTrial { get; private set; }

    /// <summary>
    /// Called once at app startup. Loads cached auth, attempts online validate, falls back to offline grace.
    /// If no auth is present, falls through to trial path. A stored session never goes down the trial
    /// path because the server is unreachable: only a server verdict (rejected refresh) clears it.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var generation = _auth.Generation;
        var stored = ReadAuthForSession(generation);
        if (stored is null)
        {
            if (_auth.Generation == generation)
                await InitializeTrialPathAsync();
            return;
        }

        var auth = stored;
        if (auth.TokenExpiresAt <= DateTimeOffset.UtcNow)
        {
            // Access token expired while the app was closed. Before forcing a
            // re-login, attempt a cold-start refresh — the refresh token is
            // long-lived, so this keeps the operator signed in across restarts
            // instead of every launch. (TokenRefresher only covers 401s while
            // the app is already running.)
            var (refreshed, keepAuth) = await TryColdRefreshAsync(auth, ct);
            if (refreshed is not null)
            {
                auth = refreshed;
            }
            else if (!keepAuth)
            {
                if (!TryPublishRefresh(generation, stored, null))
                    return;
                _log.LogInformation("Saved auth token expired and not refreshable; clearing.");
                await InitializeTrialPathAsync();
                return;
            }
            // keepAuth: sunucu oturum hakkında karar vermedi. Oturum korunur, deneme yoluna girilmez;
            // aşağıdaki doğrulama da sunucuya ulaşamazsa çalışan uygulamanın kuralı uygulanır.
        }

        // Süresi geçmiş erişim belirteci de yayınlanır: çalışan uygulamada olduğu gibi sunucuya yeniden
        // ulaşılınca ilk 401'de TokenRefresher yeniler. Yayınlanmasa sonraki heartbeat oturumu yok sayardı.
        if (!TryPublishRefresh(generation, stored, auth, persist: auth != stored))
            return;
        if (auth != stored)
            _log.LogInformation("Cold-start refresh succeeded; session restored without re-login.");
        var sessionGeneration = _auth.Generation;

        var license = _licenseStore.Load();
        CurrentLicense = license;
        if (license is null)
        {
            // Auth present but no local license file — common after a fresh install
            // following an admin-issued license. Probe /me/licenses; if the server
            // says the customer has an active (non-revoked, non-expired) license
            // bind it automatically so the user doesn't sit in trial mode while
            // the admin panel says "lisansı var".
            var bound = await TryAutoBindLicenseAsync(ct);
            if (bound) return;

            // Still nothing — fall through to trial fallback. We deliberately do
            // not auto-START a trial for logged-in users; only honor an existing one.
            var trialState = _trial.GetState();
            if (trialState is TrialState.Active a)
            {
                CurrentTrial = a;
                SetStatus(LicenseStatus.TrialActive);
            }
            else if (trialState is TrialState.Expired e)
            {
                CurrentTrial = e;
                SetStatus(LicenseStatus.TrialExpired);
            }
            else
            {
                // NoTrial — logged-in user has no license and no trial; do not auto-start trial
                SetStatus(LicenseStatus.NoLicense);
            }
            return;
        }

        var selection = _licenseSelection;
        try
        {
            await RefreshAsync(ct);
        }
        catch (Exception ex) when (IsServerUnavailable(ex))
        {
            // Ağ hatasını RefreshAsync kendisi karşılar. 5xx ve dayanıklılık reddinde çalışan uygulama mevcut
            // durumu korur; açılışta korunacak durum yok (Initializing yazmayı kapatır), aynı önbellek kuralı uygulanır.
            _log.LogWarning(ex, "License validation unavailable at startup; status from cached license.");
            ApplyOfflineStatus(license, sessionGeneration, selection);
        }
    }

    /// <summary>
    /// No license.dat on disk → ask the server "does this customer have any
    /// active license?". If yes, run the same Activate flow we'd run if the
    /// user manually pasted the key in the Account dialog. Returns true on
    /// successful bind (caller skips trial fallback).
    ///
    /// Picks the latest active (non-revoked, non-expired) license when more
    /// than one is returned — extremely uncommon but possible if an admin
    /// issued a renewal before revoking the old one.
    /// </summary>
    private async Task<bool> TryAutoBindLicenseAsync(CancellationToken ct)
    {
        try
        {
            var licenses = await _api.GetMyLicensesAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var candidate = licenses
                .Where(l => l.RevokedAt is null && l.ExpiresAt > now)
                .OrderByDescending(l => l.ExpiresAt)
                .FirstOrDefault();
            if (candidate is null) return false;

            _log.LogInformation(
                "Auto-binding server-side license {Key} (sku={Sku}, expires={Expires})",
                MaskKey(candidate.LicenseKey), candidate.SkuCode, candidate.ExpiresAt);

            await ActivateAsync(candidate.LicenseKey, machineName: Environment.MachineName, ct);
            return CurrentStatus == LicenseStatus.Active;
        }
        catch (LicenseApiNetworkException ex)
        {
            _log.LogWarning(ex, "Auto-bind skipped — server unreachable");
            return false;
        }
        catch (Exception ex)
        {
            // Anything else (slot full, license revoked between fetch and activate,
            // etc.) → log and fall through to the existing trial-fallback path so
            // the user still gets a meaningful state on screen.
            _log.LogWarning(ex, "Auto-bind failed");
            return false;
        }
    }

    // Günlük dosyası destek için paylaşılıyor: anahtarın yalnız son 4 karakteri yazılır,
    // hangi lisansın bağlandığını ayırt etmeye yeter. Kısa değerde de fırlatmaz.
    private static string MaskKey(string key) => "…" + key[^Math.Min(4, key.Length)..];

    private Task InitializeTrialPathAsync()
    {
        var state = _trial.GetState();
        if (state is TrialState.NoTrial)
        {
            state = _trial.StartNewTrial();
            JustStartedTrial = true;
            _log.LogInformation("Trial started for new user.");
        }

        CurrentTrial = state;
        SetStatus(state switch
        {
            TrialState.Active   => LicenseStatus.TrialActive,
            TrialState.Expired  => LicenseStatus.TrialExpired,
            _                   => LicenseStatus.NoLicense
        });
        return Task.CompletedTask;
    }

    /// <summary>
    /// Re-validates the current license against the server. Called on startup and from heartbeat.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var (auth, generation) = GetAuthSnapshot();
        var selection = _licenseSelection;
        var license = selection.Record ?? _licenseStore.Load();
        if (license is null || auth is null)
        {
            SetStatus(LicenseStatus.NoLicense);
            return;
        }

        try
        {
            var (response, rejectedToken) = await _api.ValidateSessionAsync(
                new ValidateRequest(license.LicenseKey, _hwId.GetHardwareId(), _hwId.GetLegacyHardwareId()),
                auth, generation, GetAuthSnapshot, ct);

            if (rejectedToken is not null)
            {
                ClearRejectedValidation(generation, rejectedToken);
                return;
            }
            if (_auth.Generation != generation)
                return;

            if (response is null)
            {
                // 404 — license not found for this customer
                _licenseStore.Clear();
                CurrentLicense = null;
                SetStatus(LicenseStatus.NoLicense);
                return;
            }

            HandleValidateResponse(license, response);
        }
        catch (LicenseApiNetworkException)
        {
            ApplyOfflineStatus(license, generation, selection);
        }
    }

    /// <summary>
    /// Sunucu karar vermediğinde önbellekteki lisansın son sunucu durumu geçerlidir; "active" ise son başarılı
    /// doğrulamadan bu yana <see cref="LicensingOptions.OfflineGraceDays"/> gün <see cref="LicenseStatus.OfflineGrace"/>,
    /// sonra <see cref="LicenseStatus.OfflineExpired"/>. Çalışan uygulama da açılış da bu kuralı kullanır.
    /// </summary>
    private void ApplyOfflineStatus(LicenseRecord license, long generation, LicenseSelection selection)
    {
        // İptal ve süre dolumu da son başarılı doğrulamanın tarihini taşır.
        var status = MapServerStatus(license.LastKnownStatus);
        if (status == LicenseStatus.Active)
        {
            var elapsed = DateTimeOffset.UtcNow - license.LastSuccessfulOnlineAt;
            status = elapsed <= TimeSpan.FromDays(_opt.OfflineGraceDays)
                ? LicenseStatus.OfflineGrace : LicenseStatus.OfflineExpired;
        }

        lock (_authLock)
        {
            // Aynı lisans için bile daha yeni bir karar geldiyse eski hata onu değiştiremez.
            if (_auth.Generation != generation || !ReferenceEquals(_licenseSelection, selection)
                || CurrentStatus == status) return;
            CurrentStatus = status;
        }
        StatusChanged?.Invoke(this, status);
    }

    private void ClearRejectedValidation(long generation, string rejectedToken)
    {
        bool statusChanged;
        lock (_authLock)
        {
            if (_auth.Auth is not null && !TryClearRejectedAuth(generation, rejectedToken))
                return;

            statusChanged = CurrentStatus != LicenseStatus.NoLicense;
            CurrentStatus = LicenseStatus.NoLicense;
        }
        if (statusChanged)
            StatusChanged?.Invoke(this, LicenseStatus.NoLicense);
    }

    // Çağıran _authLock'u tutar. Terminal 401 refresh kaydını değil, gönderilen erişim belirtecini reddeder.
    private bool TryClearRejectedAuth(long generation, string rejectedToken)
    {
        if (_auth.Generation != generation || _auth.Auth is not { } current || current.Token != rejectedToken)
            return false;
        if (_authStore.Load() is not { } stored || stored.CustomerId != current.CustomerId || stored.Token != rejectedToken)
            return false;

        _authStore.Clear();
        PublishAuth(null);
        return true;
    }

    /// <summary>
    /// Called from the UI after the user picks (or auto-binds) a license. Calls /licenses/activate
    /// then /licenses/validate to get fresh state.
    /// </summary>
    public async Task ActivateAsync(string licenseKey, string? machineName, CancellationToken ct = default)
    {
        // If not yet initialized, try to load auth from store (e.g. called directly in tests or after DI resolution).
        lock (_authLock)
        {
            if (CurrentAuth is null)
            {
                var stored = _authStore.Load();
                if (stored is null || stored.TokenExpiresAt <= DateTimeOffset.UtcNow)
                    throw new InvalidOperationException("ActivateAsync requires a logged-in customer.");
                PublishAuth(stored);
            }
        }

        var hwId = _hwId.GetHardwareId();
        var legacyHwId = _hwId.GetLegacyHardwareId();
        await _api.ActivateAsync(new ActivateRequest(licenseKey, hwId, machineName, legacyHwId), ct);

        var validate = await _api.ValidateAsync(new ValidateRequest(licenseKey, hwId, legacyHwId), ct);
        if (validate is null)
        {
            SetStatus(LicenseStatus.NoLicense);
            return;
        }

        var seed = new LicenseRecord(
            LicenseKey: licenseKey,
            SkuCode: validate.Sku ?? "STD",
            ExpiresAt: validate.ExpiresAt ?? DateTimeOffset.UtcNow.AddDays(1),
            RemainingDaysAtLastCheck: validate.RemainingDays ?? 0,
            LastValidatedAt: DateTimeOffset.UtcNow,
            LastSuccessfulOnlineAt: DateTimeOffset.UtcNow,
            LastKnownStatus: validate.Status);
        HandleValidateResponse(seed, validate);
    }

    /// <summary>UI calls this once after showing the trial-start banner so it's not shown again.</summary>
    public void AcknowledgeTrialStartBanner()
    {
        JustStartedTrial = false;
    }

    /// <summary>Logout: clear caches and force NoLicense state. Trial storage is NOT cleared.</summary>
    public void Logout()
    {
        ClearAuth();
        _licenseStore.Clear();
        CurrentLicense = null;
        CurrentTrial = null;
        JustStartedTrial = false;
        SetStatus(LicenseStatus.NoLicense);
        // Trial storage NOT cleared — anti-reset preserves trial state across logout
    }

    private void HandleValidateResponse(LicenseRecord prior, ValidateResponse response)
    {
        var status = MapServerStatus(response.Status);

        if (status == LicenseStatus.NoLicense)
        {
            _licenseStore.Clear();
            CurrentLicense = null;
            SetStatus(LicenseStatus.NoLicense);
            return;
        }

        var isOnlineSuccess = status == LicenseStatus.Active;
        var lastOnline = isOnlineSuccess ? DateTimeOffset.UtcNow : prior.LastSuccessfulOnlineAt;

        var updated = new LicenseRecord(
            LicenseKey: prior.LicenseKey,
            SkuCode: response.Sku ?? prior.SkuCode,
            ExpiresAt: response.ExpiresAt ?? prior.ExpiresAt,
            RemainingDaysAtLastCheck: response.RemainingDays ?? prior.RemainingDaysAtLastCheck,
            LastValidatedAt: DateTimeOffset.UtcNow,
            LastSuccessfulOnlineAt: lastOnline,
            LastKnownStatus: response.Status);
        _licenseStore.Save(updated);
        CurrentLicense = updated;
        SetStatus(status);
    }

    private static LicenseStatus MapServerStatus(string serverStatus) =>
        serverStatus.ToLowerInvariant() switch
        {
            "active" => LicenseStatus.Active,
            "revoked" => LicenseStatus.Revoked,
            "expired" => LicenseStatus.ExpiredOnline,
            "notactivated" => LicenseStatus.NoLicense,
            _ => LicenseStatus.NoLicense
        };

    private void SetStatus(LicenseStatus status)
    {
        if (CurrentStatus == status) return;
        CurrentStatus = status;
        StatusChanged?.Invoke(this, status);
    }
}
