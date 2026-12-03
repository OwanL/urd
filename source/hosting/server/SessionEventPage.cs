using Urd.Core.Sessions;

namespace Urd.Server;

// One browser page's multiplexed stream and mutable open/watch subscriptions.
internal sealed class SessionEventPage : IDisposable {
  internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);
  private readonly object gate = new();
  private readonly SemaphoreSlim updateGate = new(1, 1);
  private readonly Dictionary<Guid, Registration> registrations = new();
  private readonly SessionEventQueue queue = new();
  private readonly Guid boot;
  private readonly Action<SessionEventPage> remove;
  private readonly SessionMetricsPublisher? metricsPublisher;
  private bool disposed;

  internal SessionEventPage(Guid boot, Action<SessionEventPage> remove, SessionMetricsPublisher? metricsPublisher = null) {
    this.boot = boot;
    this.remove = remove;
    this.metricsPublisher = metricsPublisher;
  }

  internal Guid Id { get; } = Guid.NewGuid();
  internal Guid Boot => boot;
  internal MarkdownPageLeases MarkdownLeases { get; } = new();
  internal bool IsClosed {
    get {
      lock (gate)
        return disposed || queue.IsClosed;
    }
  }

  internal void EnqueueBroadcast(SessionSseEvent message) => queue.Enqueue(message);

  internal void EnqueueBrowserChange(Guid session) {
    lock (gate) {
      if (!disposed && registrations.ContainsKey(session))
        queue.Enqueue(new SessionSseEvent("browser", session, new { session }));
    }
  }

  internal async Task UpdateAsync(SessionManager sessions, Guid[] open, Guid[] watched, CancellationToken cancellation,
      Guid[]? metrics = null) {
    await updateGate.WaitAsync(cancellation);
    try {
      if (IsClosed)
        throw new KeyNotFoundException("The event stream is closed.");

      var opened = new Dictionary<Guid, PrimarySession?>(open.Length);
      foreach (Guid sessionId in open) {
        cancellation.ThrowIfCancellationRequested();
        try {
          opened.Add(sessionId, await sessions.GetPrimaryAsync(sessionId));
        } catch (KeyNotFoundException) {
          opened.Add(sessionId, null);
        }
      }

      var refresh = new List<(PrimarySession? Session, Registration Registration)>();
      var watchedIds = watched.ToHashSet();
      var metricsIds = (metrics ?? []).ToHashSet();
      lock (gate) {
        if (disposed || queue.IsClosed)
          throw new KeyNotFoundException("The event stream is closed.");

        foreach ((Guid sessionId, Registration registration) in registrations.ToArray()) {
          if (!opened.ContainsKey(sessionId) || registration.Watched != watchedIds.Contains(sessionId)
              || registration.MetricsCandidate != metricsIds.Contains(sessionId)) {
            registrations.Remove(sessionId);
            registration.Deactivate();
            queue.RemoveSessionUpdates(sessionId);
          }
        }

        foreach ((Guid sessionId, PrimarySession? session) in opened) {
          if (!registrations.TryGetValue(sessionId, out Registration? registration)) {
            registration = new Registration(this, sessionId, watchedIds.Contains(sessionId),
                metricsIds.Contains(sessionId), session);
            registrations.Add(sessionId, registration);
            // Reconcile changes that occurred before this registration became visible.
            queue.Enqueue(new SessionSseEvent("browser", sessionId, new { session = sessionId }));
          } else if (session is not null && registration.LiveTabStatus is { } status) {
            // Replay under the publication gate so an older status cannot replace a newer one.
            queue.Enqueue(status);
            if (registration.LatestMetrics is { } metricsReplay)
              queue.Enqueue(metricsReplay);
            continue;
          }
          refresh.Add((session, registration));
        }
      }

      try {
        foreach (var (session, registration) in refresh) {
          if (session is null) {
            registration.Notify(new SessionChange(registration.Session, 0, "unavailable"));
            continue;
          }

          IDisposable subscription = await session.SubscribeAsync(registration.Notify, registration.Watched,
              snapshotHints: registration.MetricsCandidate, cancellation);
          registration.Attach(subscription);
        }
      } catch {
        Dispose();
        throw;
      }
    } finally {
      updateGate.Release();
    }
  }

  internal Task<SessionSseRead> ReadNextAsync(CancellationToken cancellation) =>
      queue.ReadNextAsync(HeartbeatInterval, cancellation);

  public void Dispose() {
    Close();
    remove(this);
  }

  internal void Close() {
    Registration[] current;
    lock (gate) {
      if (disposed)
        return;
      disposed = true;
      current = registrations.Values.ToArray();
      registrations.Clear();
      queue.Close();
    }

    MarkdownLeases.Close();
    foreach (Registration registration in current)
      registration.Deactivate();
  }

  private void OnSessionChange(Registration registration, SessionChange change) {
    lock (gate) {
      if (disposed || queue.IsClosed
          || !registrations.TryGetValue(registration.Session, out Registration? current)
          || !ReferenceEquals(current, registration))
        return;

      if (change.ToolDraft is { } draft && registration.Watched) {
        string key = $"{draft.ExecutionId:N}/{draft.RequestId:N}/{draft.CallId}";
        queue.Enqueue(new SessionSseEvent("tool-draft", change.SessionId,
            new {
              session = change.SessionId, boot, version = change.Version,
              executionId = draft.ExecutionId, requestId = draft.RequestId, callId = draft.CallId,
              entryId = draft.EntryId, name = draft.Name, order = draft.Order, state = draft.State,
              argumentBytes = draft.ArgumentBytes, head = draft.Head, tail = draft.Tail, field = draft.Field
            }, key));
      } else if (change.ToolProgress is not null) {
        return;
      } else if (change.Status is { } status) {
        var message = new SessionSseEvent("status", change.SessionId,
            new {
              session = change.SessionId, boot, version = change.Version, status, title = change.Title,
              hasPendingUserQuestion = change.HasPendingUserQuestion, pauses = change.Pauses
            });
        registration.LiveTabStatus = !registration.Watched && status != "unavailable" ? message : null;
        queue.Enqueue(message);
        UpdateMetricsSubscription(registration, status, change.HasPendingUserQuestion);
      } else if (registration.Watched) {
        queue.Enqueue(new SessionSseEvent("change", change.SessionId,
            new {
              session = change.SessionId, boot, version = change.Version,
              structureVersion = change.StructureVersion, snapshotVersion = change.SnapshotVersion,
              questionsVersion = change.QuestionsVersion,
              transcriptRemovalVersion = change.TranscriptRemovalVersion, tailExtent = change.TailExtent
            }));
      } else if (registration.MetricsSubscription is not null) {
        metricsPublisher!.InvalidateSnapshot(registration.Session, change.SnapshotVersion);
      }
    }
  }

  private void UpdateMetricsSubscription(Registration registration, string status, bool pendingQuestion) {
    if (metricsPublisher is null || !registration.MetricsCandidate || registration.Primary is not { } primary)
      return;
    if (pendingQuestion || status is not ("running" or "waiting" or "compacting")) {
      registration.StopMetrics();
      queue.RemoveMetrics(registration.Session);
      return;
    }
    if (registration.MetricsSubscription is not null)
      return;

    var subscription = new object();
    registration.MetricsToken = subscription;
    registration.MetricsSubscription = metricsPublisher.Subscribe(primary,
        update => PublishMetrics(registration, subscription, update), out SessionMetricsUpdate? replay);
    if (replay is not null)
      PublishMetrics(registration, subscription, replay);
  }

  private void PublishMetrics(Registration registration, object subscription, SessionMetricsUpdate update) {
    lock (gate) {
      if (disposed || !ReferenceEquals(registration.MetricsToken, subscription))
        return;
      var message = new SessionSseEvent("session-metrics", registration.Session,
          new { session = registration.Session, boot, update.Metrics, update.Usage, update.SnapshotFailed, update.UsageFailed });
      registration.LatestMetrics = message;
      queue.Enqueue(message);
    }
  }

  private sealed class Registration(SessionEventPage page, Guid session, bool watched, bool metricsCandidate,
      PrimarySession? primary) {
    private IDisposable? subscription;
    private int active = 1;

    internal Guid Session { get; } = session;
    internal bool Watched { get; } = watched;
    internal bool MetricsCandidate { get; } = metricsCandidate;
    internal PrimarySession? Primary { get; } = primary;
    internal object? MetricsToken { get; set; }
    internal IDisposable? MetricsSubscription { get; set; }
    internal SessionSseEvent? LatestMetrics { get; set; }
    internal SessionSseEvent? LiveTabStatus { get; set; }
    internal void Notify(SessionChange change) {
      if (Volatile.Read(ref active) != 0)
        page.OnSessionChange(this, change);
    }

    internal void Attach(IDisposable value) {
      IDisposable? prior = Interlocked.Exchange(ref subscription, value);
      prior?.Dispose();
      if (Volatile.Read(ref active) == 0)
        Interlocked.Exchange(ref subscription, null)?.Dispose();
    }

    internal void StopMetrics() {
      MetricsToken = null;
      MetricsSubscription?.Dispose();
      MetricsSubscription = null;
      LatestMetrics = null;
    }

    internal void Deactivate() {
      if (Interlocked.Exchange(ref active, 0) == 0)
        return;
      Interlocked.Exchange(ref subscription, null)?.Dispose();
      StopMetrics();
    }
  }
}
