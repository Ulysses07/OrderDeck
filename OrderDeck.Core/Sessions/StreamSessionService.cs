using System;
using System.Collections.Generic;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;

namespace OrderDeck.Core.Sessions;

public sealed class StreamSessionService
{
    private readonly SessionRepository _repo;
    private readonly IClock _clock;

    public StreamSessionService(SessionRepository repo, IClock clock)
    {
        _repo = repo;
        _clock = clock;
    }

    public StreamSession Start(string? title, IReadOnlyList<string> platforms)
    {
        var session = new StreamSession(
            Id: Guid.NewGuid().ToString("N"),
            Title: title,
            StartedAt: _clock.UnixNow(),
            EndedAt: null,
            Platforms: platforms,
            Notes: null);
        _repo.Insert(session);
        SessionStarted?.Invoke(this, new SessionStartedEventArgs(session.Id, session.StartedAt));
        return session;
    }

    public event EventHandler<SessionStartedEventArgs>? SessionStarted;

    public event EventHandler<SessionEndedEventArgs>? SessionEnded;

    public void End(string sessionId)
    {
        var endedAt = _clock.UnixNow();
        _repo.End(sessionId, endedAt);
        SessionEnded?.Invoke(this, new SessionEndedEventArgs(sessionId, endedAt));
    }

    public StreamSession? GetActive() => _repo.GetActive();

    /// <summary>Kimliği verilen oturum (yerel ya da akıştan inmiş); yoksa null. "Basılmamış yayın dışı etiketler"
    /// listesi satırın gününü (<see cref="StreamSession.OffBroadcastDay"/>) buradan okur (plan 2026-12-18 W04).</summary>
    public StreamSession? GetById(string id) => _repo.GetById(id);

    /// <summary>Bu bilgisayarın bitmiş ama sunucuya henüz devredilmemiş bir yayını var mı (spec 2026-10-13 §5.2, §5.7
    /// "Yayın sunucuya devrediliyor…").</summary>
    public bool HasPendingHandover() => _repo.HasPendingHandover();
}
