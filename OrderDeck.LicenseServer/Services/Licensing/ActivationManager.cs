using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Services.Sync;

namespace OrderDeck.LicenseServer.Services.Licensing;

public sealed class ActivationManager
{
    /// <summary>How many times to retry a SaveChanges that lost the RowVersion race
    /// before surrendering. Above ~3 retries we have bigger problems than concurrency.</summary>
    private const int MaxConcurrencyRetries = 3;

    private readonly LicenseDbContext _db;

    public ActivationManager(LicenseDbContext db) => _db = db;

    public sealed class ActivationException : Exception
    {
        public string Code { get; }
        public ActivationException(string code, string message) : base(message) => Code = code;
    }

    public Task<Activation> ActivateAsync(
        string licenseKey, Guid customerId, string hardwareFingerprint, string? machineName,
        CancellationToken ct = default)
        => ActivateAsync(licenseKey, customerId, hardwareFingerprint, machineName, legacyFingerprint: null, ct);

    /// <summary>Phase 5d: callers can pass the legacy (username-based) fingerprint
    /// alongside the new (SID-based) one. If a row exists for the legacy hash
    /// we silently migrate it forward — the customer keeps their slot without
    /// re-activating after a username rename.</summary>
    public async Task<Activation> ActivateAsync(
        string licenseKey, Guid customerId, string hardwareFingerprint, string? machineName,
        string? legacyFingerprint,
        CancellationToken ct = default)
    {
        // Retry loop guards the slot-allocation race: if two devices try to claim the
        // last slot simultaneously, both load the License with the same RowVersion;
        // whichever SaveChanges first wins, the other gets DbUpdateConcurrencyException
        // and reloads to re-validate the slot count.
        for (var attempt = 0; ; attempt++)
        {
            // Detached state per attempt — Reload doesn't help when we need fresh
            // Activations collection too.
            foreach (var entry in _db.ChangeTracker.Entries().ToList())
                entry.State = EntityState.Detached;

            var license = await _db.Licenses
                .Include(l => l.Activations)
                .FirstOrDefaultAsync(l => l.LicenseKey == licenseKey && l.CustomerId == customerId, ct);

            if (license is null)
                throw new ActivationException("license-not-found", "Lisans bulunamadı");

            if (license.RevokedAt is not null)
                throw new ActivationException("license-revoked", "Lisans iptal edilmiş");

            if (license.ExpiresAt < DateTimeOffset.UtcNow)
                throw new ActivationException("license-expired", "Lisans süresi dolmuş");

            // Same device already active? Update LastSeenAt — no slot impact, no race.
            var existing = license.Activations
                .FirstOrDefault(a => a.HardwareFingerprint == hardwareFingerprint && a.DeactivatedAt is null);

            // Phase 5d transition: if the new hash didn't match but the legacy one
            // does, migrate that row forward to the new fingerprint. This is the
            // only place we mutate HardwareFingerprint after creation.
            if (existing is null && !string.IsNullOrEmpty(legacyFingerprint))
            {
                existing = license.Activations
                    .FirstOrDefault(a => a.HardwareFingerprint == legacyFingerprint && a.DeactivatedAt is null);
                if (existing is not null)
                {
                    existing.HardwareFingerprint = hardwareFingerprint;
                }
            }

            if (existing is not null)
            {
                // G38: yeniden etkinleştirme sürüm bildirmez; cihazın önceki iade kanıtı aynı yazımda düşer. Cihaz yeniden
                // kanıt vermek için sürümlü validate ya da heartbeat'i başarıyla kaydettirmeli.
                existing.LastSeenAt = DateTimeOffset.UtcNow;
                existing.OrderReturnsVersionAt = null;
                try { await _db.SaveChangesAsync(ct); return existing; }
                catch (DbUpdateConcurrencyException) when (attempt < MaxConcurrencyRetries) { continue; }
            }

            var activeCount = license.Activations.Count(a => a.DeactivatedAt is null);
            if (activeCount >= license.ActivationSlots)
                throw new ActivationException("slot-full", $"Slot dolu ({activeCount}/{license.ActivationSlots})");

            var activation = new Activation
            {
                Id = Guid.NewGuid(),
                LicenseId = license.Id,
                HardwareFingerprint = hardwareFingerprint,
                MachineName = machineName,
                ActivatedAt = DateTimeOffset.UtcNow,
                LastSeenAt = DateTimeOffset.UtcNow,
                DeactivatedAt = null
            };
            _db.Activations.Add(activation);
            // Touch License so its RowVersion is checked — without this, a parallel
            // INSERT on Activations alone wouldn't detect the slot race.
            license.LastActivationAt = DateTimeOffset.UtcNow;

            try
            {
                await _db.SaveChangesAsync(ct);
                return activation;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxConcurrencyRetries)
            {
                // Another activation got there first — reload and re-check slot count.
                continue;
            }
        }
    }

    public Task<bool> DeactivateAsync(
        string licenseKey, Guid customerId, string hardwareFingerprint, CancellationToken ct = default)
        => DeactivateAsync(licenseKey, customerId, hardwareFingerprint, legacyFingerprint: null, ct);

    public async Task<bool> DeactivateAsync(
        string licenseKey, Guid customerId, string hardwareFingerprint, string? legacyFingerprint,
        CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            // Phase 5d: accept either fingerprint and migrate the row forward.
            var activation = await FindActivationAsync(licenseKey, customerId, hardwareFingerprint, ct);
            if (activation is null && !string.IsNullOrEmpty(legacyFingerprint))
            {
                activation = await FindActivationAsync(licenseKey, customerId, legacyFingerprint, ct);
                if (activation is not null) activation.HardwareFingerprint = hardwareFingerprint;
            }

            if (activation is null) return false;

            activation.DeactivatedAt = DateTimeOffset.UtcNow;
            // Bump License so a concurrent slot claim sees the freed slot via fresh
            // RowVersion on its next retry.
            activation.License.LastActivationAt = DateTimeOffset.UtcNow;
            try { await _db.SaveChangesAsync(ct); return true; }
            catch (DbUpdateConcurrencyException) when (attempt < MaxConcurrencyRetries)
            {
                foreach (var entry in _db.ChangeTracker.Entries().ToList())
                    entry.State = EntityState.Detached;
                continue;
            }
        }
    }

    public Task<bool> HeartbeatAsync(
        string licenseKey, Guid customerId, string hardwareFingerprint, CancellationToken ct = default)
        => HeartbeatAsync(licenseKey, customerId, hardwareFingerprint, legacyFingerprint: null,
            appVersion: null, ct);

    /// <summary>
    /// Cihazın bildirimi (<c>validate</c> ve <c>heartbeat</c>): <c>LastSeenAt</c>, <c>AppVersion</c> ve eski parmak izi
    /// göçü. İade planı G38: önce yalnız bu satırın <see cref="Activation.OrderReturnsVersionAt"/> kanıtı ayrı, koşullu
    /// (satır sürümüyle) bir yazımla temizlenir ve kesinleşir; kanıt zaten boşsa da yazım satır sürümünü ilerletir. Ardından
    /// telemetri, dönen satır sürümüyle koşullu yazılır; kanıt yalnız bu isteğin sürümü ayrıştırılabiliyorsa
    /// <c>LastSeenAt</c> ile aynı sunucu anıyla dolar (eski sürüm de kaydedilir, açılış onu karşılaştırır). Sürümsüz ya da
    /// bozuk bildirimde kanıt boş kalır, <c>AppVersion</c> bugünkü gibi korunur.
    /// <para>İkinci yazım başarısız olursa ilk temizleme geri alınmaz (hata çağırana gider; <c>validate</c> onu yutar ve
    /// 200 döner). Araya başka bir bildirim girip satır sürümünü değiştirdiyse geciken istek yeniden denemez: eski kanıtı
    /// daha yeni bir bildirimin üstüne canlandırmaz; satır hâlâ etkinse true döner.</para>
    /// </summary>
    public async Task<bool> HeartbeatAsync(
        string licenseKey, Guid customerId, string hardwareFingerprint, string? legacyFingerprint,
        string? appVersion = null, CancellationToken ct = default)
    {
        Activation? activation;
        var migrate = false;
        for (var attempt = 0; ; attempt++)
        {
            foreach (var entry in _db.ChangeTracker.Entries().ToList())
                entry.State = EntityState.Detached;

            activation = await FindActivationAsync(licenseKey, customerId, hardwareFingerprint, ct);
            migrate = false;
            if (activation is null && !string.IsNullOrEmpty(legacyFingerprint))
            {
                activation = await FindActivationAsync(licenseKey, customerId, legacyFingerprint, ct);
                migrate = activation is not null;
            }

            if (activation is null) return false;

            // 1. Kanıtı temizle: yalnız bu alan, okunan satır sürümüyle; değer aynı olsa da yazılır (satır sürümü ilerler).
            activation.OrderReturnsVersionAt = null;
            _db.Entry(activation).Property(a => a.OrderReturnsVersionAt).IsModified = true;
            try
            {
                await _db.SaveChangesAsync(ct);
                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxConcurrencyRetries)
            {
                // Temizleme her zaman güvenlidir: güncel satırla yeniden dene.
            }
        }

        // 2. Telemetri ve kanıt: temizlemenin döndürdüğü satır sürümüyle koşullu.
        var now = DateTimeOffset.UtcNow;
        activation.LastSeenAt = now;
        if (appVersion is not null) activation.AppVersion = appVersion;
        if (migrate) activation.HardwareFingerprint = hardwareFingerprint;
        if (ClientVersion.Parse(appVersion) is not null) activation.OrderReturnsVersionAt = now;
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Daha yeni bir bildirim (ya da devre dışı bırakma) satırı değiştirdi; geciken yazım yinelenmez.
            var id = activation.Id;
            foreach (var entry in _db.ChangeTracker.Entries().ToList())
                entry.State = EntityState.Detached;
            return await _db.Activations.AsNoTracking().AnyAsync(a => a.Id == id && a.DeactivatedAt == null, ct);
        }
    }

    private Task<Activation?> FindActivationAsync(
        string licenseKey, Guid customerId, string hardwareFingerprint, CancellationToken ct)
        => _db.Activations
            .Include(a => a.License)
            .FirstOrDefaultAsync(a =>
                a.License.LicenseKey == licenseKey &&
                a.License.CustomerId == customerId &&
                a.HardwareFingerprint == hardwareFingerprint &&
                a.DeactivatedAt == null, ct);

    public async Task<bool> ForceDeactivateAsync(Guid activationId, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var activation = await _db.Activations
                .Include(a => a.License)
                .FirstOrDefaultAsync(a => a.Id == activationId, ct);
            if (activation is null || activation.DeactivatedAt is not null) return false;
            activation.DeactivatedAt = DateTimeOffset.UtcNow;
            activation.License.LastActivationAt = DateTimeOffset.UtcNow;
            try { await _db.SaveChangesAsync(ct); return true; }
            catch (DbUpdateConcurrencyException) when (attempt < MaxConcurrencyRetries)
            {
                foreach (var entry in _db.ChangeTracker.Entries().ToList())
                    entry.State = EntityState.Detached;
                continue;
            }
        }
    }
}
