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
  private readonly TranscriptSyncPublisher? transcriptPublisher;
  private TranscriptSyncPublisher.Watch? transcript;
  private long simpleCommand;
  private Guid simpleRequest;
  private bool simpleMode;
  private bool disposed;

  internal SessionEventPage(Guid boot, Action<SessionEventPage> remove, SessionMetricsPublisher? metricsPublisher = null,
      TranscriptSyncPublisher? transcriptPublisher = null) {
    this.boot = boot;
    this.remove = remove;
    this.metricsPublisher = metricsPublisher;
    this.transcriptPublisher = transcriptPublisher;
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

  internal async Task<int> UpdateAsync(SessionManager sessions, Guid[] open, Guid[] watched, CancellationToken cancellation,
      Guid[]? metrics = null, TranscriptWatchRequest? simple = null) {
    await updateGate.WaitAsync(cancellation);
    try {
      if (IsClosed)
        throw new KeyNotFoundException("The event stream is closed.");
      if (simple is not null && !BeginSimpleCommand(simple))
        return StatusCodes.Status409Conflict;

      var opened = new Dictionary<Guid, PrimarySession?>(open.Length);
      foreach (Guid sessionId in open) {
        cancellation.ThrowIfCancellationRequested();
        try {
          opened.Add(sessionId, await sessions.GetPrimaryAsync(sessionId));
        } catch (KeyNotFoundException) {
          opened.Add(sessionId, null);
        }
      }

      if (simple is { ClearsSimple: false } && opened.GetValueOrDefault(simple.Session) is null)
        return StatusCodes.Status403Forbidden;
      var refresh = new List<(PrimarySession? Session, Registration Registration)>();
      var watchedIds = watched.ToHashSet();
      var metricsIds = (metrics ?? []).ToHashSet();
      lock (gate) {
        if (disposed || queue.IsClosed)
          throw new KeyNotFoundException("The event stream is closed.");

        if (transcript is { Request.IsSimple: true } && opened.GetValueOrDefault(transcript.Request.Session) is null) {
          transcript.Dispose();
          transcript = null;
        }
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
          registration.Initializing = true;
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
        lock (gate) {
          if (disposed || queue.IsClosed)
            return simple is null ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound;
          // The initial status callbacks are synchronous with SubscribeAsync. Register their
          // current qualifying interests together after queuing status, without waiting for data.
          foreach (var (_, registration) in refresh)
            registration.Initializing = false;
          StartMetrics(refresh.Select(item => item.Registration).Where(NeedsMetrics).ToArray());
        }
      } catch {
        Dispose();
        throw;
      }
      return simple is null ? StatusCodes.Status204NoContent : SetSimpleTranscript(simple);
    } finally {
      updateGate.Release();
    }
  }

  internal async Task<int> SetSimpleTranscriptAsync(TranscriptWatchRequest request, CancellationToken cancellation) {
    await updateGate.WaitAsync(cancellation);
    try {
      return BeginSimpleCommand(request) ? SetSimpleTranscript(request) : StatusCodes.Status409Conflict;
    } finally {
      updateGate.Release();
    }
  }

  // The registration gate orders dedicated and combined requests, including clear commands.
  private int SetSimpleTranscript(TranscriptWatchRequest request) {
    lock (gate) {
      if (disposed || queue.IsClosed)
        throw new KeyNotFoundException("The event stream is closed.");
      if (!request.ClearsSimple) {
        if (registrations.GetValueOrDefault(request.Session)?.Primary is null)
          return StatusCodes.Status403Forbidden;
        var retained = request.RetainedBoards?.Where(board => registrations.GetValueOrDefault(board.Session)?.Primary is not null).ToArray();
        if (!ReplaceTranscript(request with { RetainedBoards = retained }))
          return StatusCodes.Status503ServiceUnavailable;
        simpleRequest = request.RequestId;
      } else {
        ReplaceTranscript(null);
      }
      simpleMode = true;
      return StatusCodes.Status204NoContent;
    }
  }

  // Even a refused newer command supersedes older commands still in flight.
  private bool BeginSimpleCommand(TranscriptWatchRequest request) {
    long command = request.Command!.Value;
    if (command <= simpleCommand)
      return false;
    simpleCommand = command;
    return request.ClearsSimple || request.RequestId != simpleRequest;
  }

  internal bool SetTranscript(TranscriptWatchRequest? request) {
    lock (gate) {
      if (disposed || queue.IsClosed)
        throw new KeyNotFoundException("The event stream is closed.");
      return !simpleMode && ReplaceTranscript(request);
    }
  }

  private bool ReplaceTranscript(TranscriptWatchRequest? request) {
    if (request is null) {
      transcript?.Dispose();
      transcript = null;
      return true;
    }
    if (transcriptPublisher is null || !transcriptPublisher.TryWatch(queue, request, transcript, out var next))
      return false;
    transcript = next;
    return true;
  }

  internal TranscriptSupportRead OpenTranscriptSupport(Guid request, Guid id) {
    TranscriptSyncPublisher.Watch? watch;
    lock (gate) {
      watch = transcript;
      if (disposed || queue.IsClosed || watch is null || watch.Request.IsSimple || watch.Request.RequestId != request)
        return new(null, TranscriptSupportFailure.Missing, Guid.Empty);
    }
    return transcriptPublisher!.OpenSupport(watch, id);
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
      transcript?.Dispose();
      transcript = null;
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
    if (metricsPublisher is null || !registration.MetricsCandidate)
      return;
    registration.MetricsEligible = !pendingQuestion && status is ("running" or "waiting" or "compacting");
    if (!registration.MetricsEligible) {
      registration.StopMetrics();
      queue.RemoveMetrics(registration.Session);
    } else if (NeedsMetrics(registration)) {
      StartMetrics([registration]);
    }
  }

  private static bool NeedsMetrics(Registration registration) => registration.MetricsEligible
      && !registration.Initializing && registration.Primary is not null && registration.MetricsSubscription is null;

  // Caller holds the page gate. Tokens reject callbacks from interests removed while a read was in flight.
  private void StartMetrics(Registration[] starting) {
    if (starting.Length == 0)
      return;
    var interests = new (PrimarySession, Action<SessionMetricsUpdate>)[starting.Length];
    for (int index = 0; index < starting.Length; index++) {
      Registration registration = starting[index];
      var token = new object();
      registration.MetricsToken = token;
      interests[index] = (registration.Primary!, update => PublishMetrics(registration, token, update));
    }
    var subscriptions = metricsPublisher!.SubscribeBatch(interests);
    for (int index = 0; index < starting.Length; index++) {
      Registration registration = starting[index];
      var (subscription, replay) = subscriptions[index];
      registration.MetricsSubscription = subscription;
      if (replay is not null)
        PublishMetrics(registration, registration.MetricsToken!, replay);
    }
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
    internal bool Initializing { get; set; }
    internal bool MetricsEligible { get; set; }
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
