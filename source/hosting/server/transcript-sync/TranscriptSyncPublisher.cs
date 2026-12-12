using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

// One producer per chat, at most two producers executing. Notices only mark work; neither writers
// nor session callbacks read, format, serialize, or await an SSE subscriber.
internal sealed partial class TranscriptSyncPublisher(UrdStore store, SessionManager sessions,
    Action<Guid, Exception> reportFailure, TimeSpan? reconciliationInterval = null,
    Action<Guid, bool, CancellationToken>? beforeFormatting = null) : IAsyncDisposable {
  private static readonly TranscriptFoldOptions ClosedFolds = new(new HashSet<Guid>());
  private const int MaxWatches = 32;
  private const int MaxIdleChats = 32;
  private readonly Lock gate = new();
  private readonly Dictionary<Guid, Chat> chats = new();
  private readonly Channel<Chat> ready = Channel.CreateBounded<Chat>(MaxWatches + MaxIdleChats);
  private readonly CancellationTokenSource stopping = new();
  private readonly Action<Guid, Exception> onFailure = reportFailure;
  private TranscriptProjectionReader? projection;
  private Task[] tasks = [];
  private int watches;
  private bool disposed;

  internal Task<bool> IsChildAsync(Guid root, Guid session, CancellationToken cancellation) =>
      sessions.IsChildTranscriptAsync(root, session, cancellation);

  internal bool TryWatch(SessionEventQueue queue, TranscriptWatchRequest request, Watch? replacing, out Watch? watch) {
    lock (gate) {
      watch = null;
      if (disposed || (watches >= MaxWatches && replacing is null))
        return false;
      Start();
      if (!chats.TryGetValue(request.Session, out Chat? chat)) {
        TrimIdle(MaxIdleChats - 1);
        chat = new(request.Session);
        chats.Add(chat.Session, chat);
      }
      watch = new(this, chat, queue, request);
      chat.Watches.Add(watch);
      watches++;
      if (replacing is not null)
        Remove(replacing);
      Mark(chat, reconcile: chat.Subscription is null);
      return true;
    }
  }

  internal void RetainRegisteredBoards(Watch watch, IReadOnlySet<Guid> registered) {
    lock (gate)
      watch.Retained = watch.Retained.Where(board => registered.Contains(board.Root ?? board.Session)).ToArray();
  }

  private void Start() {
    if (projection is not null)
      return;
    projection = TranscriptProjectionReader.Open(store, beforeFormatting);
    projection.ReadChanged += ObserveReadChange;
    store.HistoryRetracted += ObserveRetraction;
    store.ChildSummaryChanged += ObserveRowFactsChange;
    store.MarkdownImageStored += ObserveRowFactsChange;
    store.Usage.Changed += ObserveUsage;
    store.Usage.DescendantChanged += ObserveRowFactsChange;
    tasks = [Task.Run(WorkAsync, CancellationToken.None), Task.Run(WorkAsync, CancellationToken.None),
        Task.Run(HeartbeatsAsync, CancellationToken.None)];
  }

  private void ObserveRetraction(Guid session) {
    lock (gate) {
      if (chats.TryGetValue(session, out Chat? direct))
        Invalidate(direct);
      foreach (Chat chat in chats.Values.Where(chat => chat.Watches.Any(watch =>
          (!watch.Blocked && watch.Latest?.Children.Contains(session) == true)
          || watch.Retained.Any(board => board.Session == session))))
        Mark(chat, reconcile: true);
    }
  }

  // Row facts can change without advancing the source cursor.
  private void ObserveRowFactsChange(Guid session) {
    lock (gate) {
      if (chats.TryGetValue(session, out Chat? chat))
        Mark(chat, reconcile: true);
    }
  }

  // Called under the publisher gate. A generation is not consumed by Begin(), unlike the dirty flag.
  private void Invalidate(Chat chat) {
    chat.Fence++;
    chat.Invalidated = true;
    foreach (Watch watch in chat.Watches) {
      // Blocked watches have only notices queued, not stale bodies.
      if (!watch.Blocked)
        watch.Queue.RemoveTranscript(watch.Request.RequestId, keepInvalidations: true);
      watch.ProjectionPending = false;
    }
    Mark(chat, reconcile: true);
  }

  private void ObserveUsage(Guid session) {
    lock (gate) {
      if (chats.TryGetValue(session, out Chat? chat)) {
        chat.UsageDirty = true;
        Mark(chat);
      }
    }
  }

  private void OnLiveChange(Chat chat, SessionChange change) {
    if (change.ToolProgress is not null)
      return;
    lock (gate) {
      if (change.RowFactsDirty)
        chat.RowFactsDirty = true;
      Mark(chat);
    }
  }

  // Callers hold the publisher gate. No notices are queued twice for a chat.
  private void Mark(Chat chat, bool reconcile = false) {
    if (disposed || !chat.HasListeners)
      return;
    chat.Dirty = true;
    chat.Reconcile |= reconcile;
    Schedule(chat);
  }

  private void Schedule(Chat chat) {
    if (!disposed && !chat.Running && !chat.Queued && chat.HasListeners && chat.Dirty) {
      chat.Queued = ready.Writer.TryWrite(chat);
      if (!chat.Queued)
        chat.Reconcile = true; // The next heartbeat retries admission; never wait under a commit callback.
    }
  }

  private async Task HeartbeatsAsync() {
    using var timer = new PeriodicTimer(reconciliationInterval ?? TimeSpan.FromSeconds(10));
    try {
      while (await timer.WaitForNextTickAsync(stopping.Token))
        Reconcile();
    } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
      // The stream and workers are drained before the backing store.
    }
  }

  internal void Reconcile() {
    lock (gate) {
      foreach (Chat chat in chats.Values) {
        chat.Heartbeat = true;
        Mark(chat, reconcile: true);
      }
    }
  }

  private async Task WorkAsync() {
    try {
      await foreach (Chat chat in ready.Reader.ReadAllAsync(stopping.Token)) {
        Run? run = Begin(chat);
        if (run is not null)
          await ProcessAsync(chat, run);
      }
    } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
      // Shutdown releases all waiters and discards derived work.
    }
  }

  private Run? Begin(Chat chat) {
    lock (gate) {
      chat.Queued = false;
      if (disposed || !chat.HasListeners)
        return null;
      var run = new Run(chat.Fence, chat.Invalidated, chat.Reconcile, chat.UsageDirty, chat.Heartbeat,
          chat.RowFactsDirty, CancellationTokenSource.CreateLinkedTokenSource(stopping.Token));
      chat.Running = true;
      chat.ActiveWork = run.Cancellation;
      chat.Dirty = chat.Invalidated = chat.Reconcile = chat.UsageDirty = chat.Heartbeat = chat.RowFactsDirty = false;
      return run;
    }
  }

  private async Task ProcessAsync(Chat chat, Run run) {
    try {
      await ProjectAsync(chat, run);
    } catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested) {
      // Closing the last view abandons its viewport before it consumes another scheduling turn.
    } catch (HistoryRevisionConflictException) {
      Retry(chat, run);
    } catch (KeyNotFoundException) {
      lock (gate) {
        if (!run.Cancellation.IsCancellationRequested)
          ResetChat(chat, "historyChanged");
      }
    } catch (Exception error) when (error is SqliteException or InvalidDataException or ArgumentException or InvalidOperationException) {
      onFailure(chat.Session, error);
      lock (gate) {
        if (!run.Cancellation.IsCancellationRequested)
          ResetChat(chat, error is InvalidDataException ? "frameTooLarge" : "readFailed");
      }
    } finally {
      Task? cancellationDrain;
      lock (gate) {
        chat.Running = false;
        chat.ActiveWork = null;
        cancellationDrain = chat.CancellationDrain;
        chat.CancellationDrain = null;
        if (!chat.HasListeners)
          ReleaseIdle(chat);
        Schedule(chat);
        TrimIdle(MaxIdleChats);
      }
      try {
        if (cancellationDrain is not null)
          await cancellationDrain;
      } finally {
        run.Cancellation.Dispose();
      }
    }
  }

  private async Task ProjectAsync(Chat chat, Run run) {
    CancellationToken token = run.Cancellation.Token;
    var (session, retained, changed) = await SessionAsync(chat, token);
    TranscriptSyncSource source = store.ReadTranscriptSyncSource(chat.Session)
        ?? throw new KeyNotFoundException("The transcript no longer exists.");
    Watch[] current;
    lock (gate)
      current = chat.Watches.Where(watch => watch.NeedsReconciliation).ToArray();
    foreach (Watch watch in current)
      await ProjectWatchAsync(watch, session, retained, changed, run, source);
  }

  private void CheckRetained(Watch watch, TranscriptSyncSource source) {
    Guid[] discarded = watch.Retained
        .Where(board => !store.HasTranscriptBoardSource(board.Session, board.HistoryRevision, board.Ordinals))
        .Select(board => board.Session).ToArray();
    if (discarded.Length == 0)
      return;
    lock (gate) {
      if (!watch.IsRegistered || !watch.NeedsReconciliation || watch.Chat.Invalidated)
        return;
      watch.Retained = watch.Retained.Where(board => !discarded.Contains(board.Session)).ToArray();
      var cursor = new TranscriptFrameCursor(watch.Chat.Session, watch.Epoch, source.HistoryRevision, 0);
      var notice = TranscriptFrame.Invalidate(cursor, discarded, watch.FormatterVersion);
      if (!watch.Queue.EnqueueTranscript(watch.Request.RequestId, [notice]))
        watch.Queue.Close(); // Reconnect must revalidate the retained boards before reuse.
    }
  }

  private bool SourceMatches(Guid session, TranscriptSyncSource source) => store.ReadTranscriptSyncSource(session) == source;

  private bool Retracted(Guid session, Publication previous, TranscriptSyncSource source) =>
      source.HistoryRevision != previous.Source.HistoryRevision || (source != previous.Source
          && !store.HasTranscriptBoardSource(session, source.HistoryRevision, previous.Ordinals));

  private void Retry(Chat chat, Run run) {
    lock (gate) {
      chat.Heartbeat |= run.Heartbeat;
      chat.UsageDirty |= run.UsageDirty;
      chat.RowFactsDirty |= run.RowFactsDirty;
      Mark(chat, reconcile: run.Reconcile);
    }
  }

  private async Task<(SessionBase? Live, SessionSnapshot? Retained, bool Changed)> SessionAsync(Chat chat, CancellationToken token) {
    Guid? root;
    lock (gate)
      root = chat.Watches.FirstOrDefault()?.Request.Root;
    SessionBase? session;
    SessionSnapshot? retained = null;
    if (root is { } primary) {
      var child = await sessions.FindChildTranscriptAsync(primary, chat.Session, token)
          ?? throw new KeyNotFoundException("The child transcript no longer exists.");
      session = child.Live;
      retained = child.RetainedSnapshot;
    } else {
      session = chat.LiveSession ?? await sessions.FindPrimaryAsync(chat.Session, token)
          ?? throw new KeyNotFoundException("The primary transcript no longer exists.");
    }
    if (ReferenceEquals(session, chat.LiveSession))
      return (session, retained, false);
    IDisposable? subscription;
    try {
      subscription = session is null ? null
          : await session.SubscribeAsync(change => OnLiveChange(chat, change), watched: true, token);
    } catch (KeyNotFoundException) when (root is not null && session is { IsClosed: true }) {
      // A finishing child can leave the live registry between lookup and subscription.
      return await SessionAsync(chat, token);
    }
    lock (gate) {
      if (disposed || token.IsCancellationRequested) {
        subscription?.Dispose();
        token.ThrowIfCancellationRequested();
        throw new OperationCanceledException(token);
      }
      chat.Subscription?.Dispose();
      chat.LiveSession = session;
      chat.Subscription = subscription;
      return (session, retained, true);
    }
  }

  private async Task<TranscriptControlFrame> ReadControlAsync(Guid id, SessionBase? session, SessionSnapshot? retained,
      TranscriptSyncSource source, Publication? previous, Run run, bool readSnapshot, CancellationToken token) {
    TranscriptControlFrame? last = previous?.Control;
    long? knownVersion = readSnapshot ? null : last?.SnapshotVersion;
    TranscriptSyncControl current = session is null
        ? new(retained ?? throw new KeyNotFoundException("The child transcript no longer exists."),
            source.PositionVersion, 0, "fenced", false, [])
        : await session.ReadTranscriptSyncAsync(knownVersion, token);
    SessionSnapshot snapshot = current.Snapshot ?? last!.Snapshot;
    var status = new TranscriptStatusFrame(id, sessions.BootId, current.SnapshotVersion, current.Status,
        snapshot.Title, current.HasPendingUserQuestion, snapshot.Pauses);
    TranscriptDraftFrame[] drafts = current.Drafts.Select(draft => new TranscriptDraftFrame(id, sessions.BootId,
        current.SnapshotVersion, draft.ExecutionId, draft.RequestId, draft.EntryId, draft.CallId, draft.Name,
        draft.Order, draft.State, draft.ArgumentBytes, draft.Head, draft.Tail, draft.Field)).ToArray();
    SessionMetricsUpdate metrics = ReadMetrics(id, snapshot, last?.Metrics, run);
    IReadOnlyList<Guid> placements = previous?.Source == source && last is not null ? last.PlacedInputIds
        : store.ReadTranscriptSyncPlacements(id, source.HistoryRevision);
    string snapshotStamp;
    if (current.Snapshot is null)
      snapshotStamp = last!.SnapshotStamp;
    else
      snapshotStamp = TranscriptFrameEncoding.Stamp([snapshot]);
    return new(snapshot, current.SnapshotVersion, current.QuestionsVersion, status, drafts, metrics, placements, snapshotStamp);
  }

  private SessionMetricsUpdate ReadMetrics(Guid session, SessionSnapshot snapshot, SessionMetricsUpdate? last, Run run) {
    SessionCostMetrics? usage = last?.Usage;
    if (usage is null || run.UsageDirty || run.Reconcile) {
      var summary = store.ReadUsage(session, detail: false);
      usage = new(summary.Totals, summary.TotalsComplete);
    }
    var working = snapshot.WorkingTime;
    var metrics = new SessionMetrics(snapshot.AdmissionFenced,
        new(working?.CompletedMilliseconds ?? 0, working?.StartedAt, working?.HasUnknownDuration == true),
        snapshot.ContextUsage, snapshot.LatestLlmSelection?.ContextWindow);
    return new(metrics, usage, SnapshotFailed: false, UsageFailed: false);
  }

  private static bool SameControl(TranscriptControlFrame left, TranscriptControlFrame right) =>
      left.SnapshotVersion == right.SnapshotVersion && left.QuestionsVersion == right.QuestionsVersion
      && left.Status.Status == right.Status.Status && left.Status.HasPendingUserQuestion == right.Status.HasPendingUserQuestion
      && left.Status.Title == right.Status.Title && left.SnapshotStamp == right.SnapshotStamp
      && left.Metrics == right.Metrics && left.Drafts.SequenceEqual(right.Drafts);

  private static HashSet<Guid> ReadChildIds(TranscriptBlockWindow viewport) =>
      viewport.Rows.Where(row => row.Child is not null).Select(row => row.Child!.SessionId).ToHashSet();

  private static void SendNotice(Watch watch, TranscriptFrameCursor cursor, TranscriptFrame notice) {
    if (!watch.Queue.EnqueueTranscript(watch.Request.RequestId, [notice]))
      Reset(watch, cursor, "slowSubscriber");
  }

  private static void Reset(Watch watch, TranscriptFrameCursor cursor, string reason) {
    bool retract = reason == "historyChanged";
    if (!watch.IsRegistered || (watch.Blocked && !(retract && watch.Latest is not null)))
      return;
    if (retract)
      watch.Latest = null;
    watch.Blocked = true;
    watch.Queue.RemoveTranscript(watch.Request.RequestId, keepInvalidations: true);
    watch.Queue.EnqueueTranscript(watch.Request.RequestId, [TranscriptFrame.Reset(cursor, reason, watch.FormatterVersion)]);
  }

  private static void ResetChat(Chat chat, string reason) {
    foreach (Watch watch in chat.Watches)
      Reset(watch, watch.Latest?.Cursor ?? new(chat.Session, watch.Epoch, 0, 0), reason);
  }

  private void Remove(Watch watch) {
    lock (gate) {
      if (!watch.Chat.Watches.Remove(watch))
        return;
      watches--;
      watch.Queue.RemoveTranscript(watch.Request.RequestId);
      if (watch.Chat.Watches.Count != 0)
        return;
      if (watch.Chat.ActiveWork is { } work)
        watch.Chat.CancellationDrain ??= work.CancelAsync();
      ReleaseIdle(watch.Chat);
      TrimIdle(MaxIdleChats);
    }
  }

  private static void ReleaseIdle(Chat chat) {
    chat.Subscription?.Dispose();
    chat.Subscription = null;
    chat.LiveSession = null;
  }

  private void TrimIdle(int maximum) {
    Guid[] idle = chats.Values.Where(chat => chat.Watches.Count == 0 && !chat.Running && !chat.Queued)
        .Select(chat => chat.Session).ToArray();
    foreach (Guid session in idle.Take(Math.Max(0, idle.Length - maximum)))
      chats.Remove(session);
  }

  public async ValueTask DisposeAsync() {
    lock (gate) {
      if (disposed)
        return;
      disposed = true;
      store.HistoryRetracted -= ObserveRetraction;
      store.ChildSummaryChanged -= ObserveRowFactsChange;
      store.MarkdownImageStored -= ObserveRowFactsChange;
      store.Usage.Changed -= ObserveUsage;
      store.Usage.DescendantChanged -= ObserveRowFactsChange;
      if (projection is not null)
        projection.ReadChanged -= ObserveReadChange;
      foreach (Chat chat in chats.Values)
        ReleaseIdle(chat);
      ready.Writer.TryComplete();
    }
    try {
      try {
        await stopping.CancelAsync();
      } finally {
        await Task.WhenAll(tasks);
      }
    } finally {
      try {
        if (projection is not null)
          await projection.DisposeAsync();
      } finally {
        stopping.Dispose();
      }
    }
  }

  internal sealed class Watch(TranscriptSyncPublisher owner, Chat chat, SessionEventQueue queue, TranscriptWatchRequest request)
      : IDisposable {
    internal Chat Chat { get; } = chat;
    internal SessionEventQueue Queue { get; } = queue;
    internal TranscriptWatchRequest Request { get; } = request;
    internal TranscriptWatchTarget Target { get; } = request.Target ?? throw new ArgumentException("A watch needs a target.");
    internal TranscriptFoldOptions Folds { get; } = request.OpenWork is { Length: > 0 } openWork
        ? new(openWork.ToHashSet()) : ClosedFolds;
    internal bool Blocked { get; set; }
    internal bool IsRegistered => Chat.Watches.Contains(this);
    internal bool IsActive => !Blocked && IsRegistered;
    internal Guid Epoch { get; } = Guid.NewGuid();
    internal Publication? Latest { get; set; }
    internal TranscriptRetainedBoard[] Retained { get; set; } = request.RetainedBoards ?? [];
    internal bool NeedsReconciliation => !Blocked || Latest is not null || Retained.Length != 0;
    internal bool RetryFormatting { get; set; } = request.Retry;
    // Notices before the first board have no formatter version yet (wire sentinel 0).
    internal int FormatterVersion { get; set; }
    internal bool ProjectionPending { get; set; }
    internal TranscriptProjectionError? ProjectionError { get; set; }
    public void Dispose() => owner.Remove(this);
  }

  internal sealed class Chat(Guid session) {
    internal Guid Session { get; } = session;
    internal List<Watch> Watches { get; } = [];
    internal bool HasListeners => Watches.Any(watch => watch.NeedsReconciliation);
    internal SessionBase? LiveSession { get; set; }
    internal IDisposable? Subscription { get; set; }
    internal CancellationTokenSource? ActiveWork { get; set; }
    internal Task? CancellationDrain { get; set; }
    internal bool Running { get; set; }
    internal bool Queued { get; set; }
    internal bool Dirty { get; set; }
    internal bool Invalidated { get; set; }
    internal long Fence { get; set; }
    internal bool Reconcile { get; set; }
    internal bool UsageDirty { get; set; }
    internal bool Heartbeat { get; set; }
    internal bool RowFactsDirty { get; set; }
  }

  internal sealed record Publication(TranscriptFrameCursor Cursor, TranscriptSyncSource Source,
      TranscriptBlockVersion[] Versions, string RowStamp, string[]? RowVersions,
      TranscriptControlFrame Control, long[] Ordinals, TranscriptSourceAnchor? Anchor, long EntryCount,
      HashSet<Guid> Children);

  private sealed record Run(long Fence, bool Invalidated, bool Reconcile, bool UsageDirty,
      bool Heartbeat, bool RowFactsDirty, CancellationTokenSource Cancellation) {
    internal TailRead? SharedTail { get; set; }
  }
}
