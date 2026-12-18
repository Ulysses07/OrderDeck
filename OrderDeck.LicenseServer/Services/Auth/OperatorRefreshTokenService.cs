using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Auth;

public sealed record OperatorGrant(OperatorUser Operator, string Raw, DateTimeOffset ExpiresAt);

public sealed class OperatorRefreshTokenService(
    LicenseDbContext db, IOptions<JwtOptions> options, OperatorPanelVersion panelVersions)
{
    public async Task<OperatorGrant> IssueAsync(OperatorUser op, CancellationToken ct)
    {
        var session = new OperatorRefreshSession
        {
            Id = Guid.NewGuid(),
            OperatorId = op.Id,
            LicenseId = op.LicenseId,
            CustomerId = op.License.CustomerId
        };
        db.OperatorRefreshSessions.Add(session);
        var grant = AddToken(op, session.Id, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
        return grant;
    }

    private OperatorGrant AddToken(OperatorUser op, Guid sessionId, DateTimeOffset now)
    {
        var raw = RefreshTokenService.GenerateRawToken();
        var days = options.Value.RefreshTokenLifetimeDays;
        var token = new OperatorRefreshToken
        {
            TokenHash = RefreshTokenService.HashToken(raw),
            SessionId = sessionId,
            CreatedAt = now,
            ExpiresAt = now.AddDays(days > 0 ? days : 30)
        };
        db.OperatorRefreshTokens.Add(token);
        return new OperatorGrant(op, raw, token.ExpiresAt);
    }

    public Task<OperatorGrant?> RotateAsync(string raw, CancellationToken ct, string? panelVersion = null)
        => ChangeSessionAsync(raw, revoke: false, ct, panelVersion);

    public Task RevokeSessionAsync(string raw, CancellationToken ct)
        => ChangeSessionAsync(raw, revoke: true, ct);

    private async Task<OperatorGrant?> ChangeSessionAsync(string raw, bool revoke, CancellationToken ct,
        string? panelVersion = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        // Tüketilmiş bir değer de çıkışta aynı oturumu bulmalı.
        var hash = RefreshTokenService.HashToken(raw);
        var sessionId = await db.OperatorRefreshTokens
            .Where(t => t.TokenHash == hash)
            .Select(t => (Guid?)t.SessionId)
            .SingleOrDefaultAsync(ct);
        if (sessionId is not Guid id) return null;

        await using var transaction = db.Database.IsSqlServer()
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        var sessions = transaction is null
            ? db.OperatorRefreshSessions.Where(s => s.Id == id)
            : db.OperatorRefreshSessions.FromSql(
                $"SELECT * FROM [OperatorRefreshSessions] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {id}");
        // İki işlem de aynı satırda sıralanır. Karar için yalnız kilit alındıktan
        // sonraki veriyi kullan, aynı kapsamda izlenen nesneye yalnız sonucu yaz.
        var session = await sessions.AsNoTracking().SingleOrDefaultAsync(ct);
        if (session is null || session.RevokedAt != null) return null;

        var token = await db.OperatorRefreshTokens.AsNoTracking()
            .SingleOrDefaultAsync(t => t.TokenHash == hash && t.SessionId == id, ct);
        if (token is null) return null;

        var now = DateTimeOffset.UtcNow;
        OperatorGrant? grant = null;
        if (revoke)
        {
            var entry = db.OperatorRefreshSessions.Local.FindEntry(id) ?? db.OperatorRefreshSessions.Attach(session);
            entry.Entity.RevokedAt = now;
        }
        else
        {
            if (token.ConsumedAt != null || token.RevokedAt != null || token.ExpiresAt <= now) return null;

            var op = await db.OperatorUsers.AsNoTracking().Include(o => o.License)
                .SingleOrDefaultAsync(o => o.Id == session.OperatorId && o.RevokedAt == null
                    && o.LicenseId == session.LicenseId && o.License.CustomerId == session.CustomerId
                    && o.License.RevokedAt == null && o.License.ExpiresAt > now, ct);
            if (op is null || !OperatorRoles.IsAssignable(op.Role)) return null;
            // Sürüm kararı elemanın bağlı lisansından. Ret geçersiz oturumdan ayrıdır ve hiçbir şey yazmaz:
            // işlem kaydedilmeden kapanır, değer tüketilmez, yeni değer üretilmez.
            if (op.License.OperatorSectionsEnabledAt != null && !panelVersions.IsCurrent(panelVersion))
                throw new PanelUpdateRequiredException();

            var entry = db.OperatorRefreshTokens.Local.FindEntry(hash) ?? db.OperatorRefreshTokens.Attach(token);
            entry.Entity.ConsumedAt = now;
            grant = AddToken(op, id, now);
        }

        await db.SaveChangesAsync(ct);
        if (transaction != null) await transaction.CommitAsync(ct);
        return grant;
    }
}
