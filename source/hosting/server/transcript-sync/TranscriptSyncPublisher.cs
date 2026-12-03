using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

// One producer per chat, at most two producers executing. Notices only mark work; neither writers
// nor session callbacks read, format, serialize, or await an SSE subscriber.
internal sealed class TranscriptSyncPublisher(UrdStore store, SessionManager sessions,
    Action<Guid, Exception> reportFailure, TimeSpan? reconciliationInterval = null) : IAsyncDisposable {
  private static readonly TranscriptFoldOptions ClosedFolds = new(new HashSet<Guid>());
  private const int MaxWatches = 32;
  private const int MaxIdleChats = 32;
  private readonly Lock gate = new();
  private readonly Dictionary<Guid, Chat> chats = new();
  private readonly Channel<Chat> ready = Channel.CreateBounded<Chat>(MaxWatches + MaxIdleChats);
  private readonly CancellationTokenSource stopping = new();
  private readonly TranscriptReplayJournal journal = new();
  private TranscriptProjectionReader? projection;
  private TranscriptViewportReader? viewports;
  private Task[] tasks = [];
  private int watches;
  private bool disposed;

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

  private void Start() {
    if (projection is not null)
      return;
    projection = store.OpenTranscriptProjection();
    viewports = new(store, projection);
    store.TranscriptProjectionChanged += Observe;
    store.Usage.Changed += ObserveUsage;
    tasks = [Task.Run(WorkAsync, CancellationToken.None), Task.Run(WorkAsync, CancellationToken.None),
        Task.Run(HeartbeatsAsync, CancellationToken.None)];
  }

  private void Observe(TranscriptProjectionNotice notice) {
    lock (gate) {
      if (chats.TryGetValue(notice.SessionId, out Chat? direct)) {
        if (notice.Invalidate || notice.Closed) {
          direct.Invalidated = true;
          journal.Remove(direct.Session);
          foreach (Watch watch in direct.Watches)
            watch.Queue.RemoveTranscript(watch.Request.RequestId);
        }
        Mark(direct);
      }
      foreach (Chat chat in chats.Values.Where(chat => chat.Children.Contains(notice.SessionId)))
        Mark(chat, reconcile: true);
    }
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
    lock (gate)
      Mark(chat);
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
      while (await timer.WaitForNextTickAsync(stopping.Token)) {
        lock (gate) {
          foreach (Chat chat in chats.Values) {
            chat.Heartbeat = true;
            Mark(chat, reconcile: true);
          }
        }
      }
    } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
      // The stream and workers are drained before the backing store.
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
      var run = new Run(chat.Latest, chat.Invalidated, chat.Reconcile, chat.UsageDirty, chat.Heartbeat,
          chat.AnchorFactsChanged, CancellationTokenSource.CreateLinkedTokenSource(stopping.Token),
          chat.Watches.Any(watch => watch.Timing is not null) ? new TranscriptRunTiming() : null);
      chat.Running = true;
      chat.ActiveWork = run.Cancellation;
      chat.Dirty = chat.Invalidated = chat.Reconcile = chat.UsageDirty = chat.Heartbeat = chat.AnchorFactsChanged = false;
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
          ResetChat(chat, "unavailable");
      }
    } catch (Exception error) when (error is SqliteException or InvalidDataException or ArgumentException or InvalidOperationException) {
      reportFailure(chat.Session, error);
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
    long started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
    PrimarySession session = await SessionAsync(chat, token);
    if (run.Timing is not null) run.Timing.SessionMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
    TranscriptSyncSource source = store.ReadTranscriptSyncSource(chat.Session)
        ?? throw new KeyNotFoundException("The transcript no longer exists.");
    if (run.Timing is not null) run.Timing.SourceMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    Publication? last = run.Last;
    bool retract = run.Invalidated || (last is not null && Retracted(chat.Session, last, source));
    bool readWindow = run.Reconcile || retract || source != last?.Source || last?.Viewport is null;
    TranscriptViewport? viewport = last?.Viewport;
    if (readWindow) {
      try {
        started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
        viewport = await viewports!.ReadFoldedAsync(chat.Session, source.HistoryRevision, TranscriptWatchTarget.Tail,
            ClosedFolds, TranscriptProjectionReader.WindowBlocks, run.Timing?.Read, token);
        if (run.Timing is not null) run.Timing.ViewportMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
      } catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException
          && !SourceMatches(chat.Session, source)) {
        Retry(chat, run);
        return;
      }
    }
    if (viewport!.Window.State.PositionVersion != source.PositionVersion) {
      Retry(chat, run);
      return;
    }

    bool readSnapshot = run.Reconcile || retract || last?.Viewport?.Window.State.EntryCount != viewport.Window.State.EntryCount;
    started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
    TranscriptControlFrame control = await ReadControlAsync(session, source, run, readSnapshot, token);
    if (run.Timing is not null) run.Timing.ControlMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    if (control.Snapshot.HistoryRevision != source.HistoryRevision) {
      Retry(chat, run);
      return;
    }

    string stamp = readWindow ? Stamp(viewport.Window.Rows) : last!.RowStamp;
    TranscriptBlockVersion[] versions = readWindow ? TranscriptViewportUpdate.Versions(viewport) : last!.Versions;
    bool windowChanged = retract || last is null || source != last.Source || stamp != last.RowStamp
        || (readWindow && !versions.SequenceEqual(last.Versions));
    bool dirty = windowChanged || run.AnchorFactsChanged || last is null || !SameControl(last.Control, control);
    long advance = dirty ? 1 : 0;
    long sequence = retract || last is null ? 1 : last.Cursor.Sequence + advance;
    var cursor = new TranscriptFrameCursor(chat.Session, retract ? Guid.NewGuid() : chat.Epoch, source.HistoryRevision, sequence);
    started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
    TranscriptFrame[] delta = dirty && last is not null && !retract
        ? EncodeTailDelta(cursor, viewport, versions, last, control, windowChanged) : [];
    if (run.Timing is not null) run.Timing.EncodeMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    if (!SourceMatches(chat.Session, source)) {
      Retry(chat, run);
      return;
    }
    long[] ordinals = readWindow ? viewport.Window.Rows.Select(row => row.EntryOrder).ToArray() : last!.Ordinals;
    var published = new Publication(cursor, source, viewport, versions, stamp, control, ordinals);
    if (Commit(chat, run, published, delta, retract))
      await DeliverAsync(chat, published, run, token);
  }

  private static TranscriptFrame[] EncodeTailDelta(TranscriptFrameCursor cursor, TranscriptViewport viewport,
      TranscriptBlockVersion[] versions, Publication previous, TranscriptControlFrame control, bool windowChanged) {
    // Every tail snapshot at the previous sequence has this same board. Replay never depends
    // on a watch's advertised pins or individual encoded snapshot.
    var replacement = windowChanged ? TranscriptViewportUpdate.Replace(viewport, versions, previous.Versions) : null;
    bool includeSnapshot = previous.Control.SnapshotStamp != control.SnapshotStamp
        || previous.Control.SnapshotVersion != control.SnapshotVersion;
    return TranscriptFrame.Batch("transcriptDelta", cursor, replacement, control, includeSnapshot);
  }

  private bool SourceMatches(Guid session, TranscriptSyncSource source) => store.ReadTranscriptSyncSource(session) == source;

  private bool Retracted(Guid session, Publication previous, TranscriptSyncSource source) =>
      source.HistoryRevision != previous.Source.HistoryRevision || (source != previous.Source
          && !store.HasTranscriptSyncEntries(session, source.HistoryRevision, previous.Ordinals));

  private void Retry(Chat chat, Run run) {
    lock (gate) {
      chat.Invalidated |= run.Invalidated;
      chat.Heartbeat |= run.Heartbeat;
      chat.UsageDirty |= run.UsageDirty;
      chat.AnchorFactsChanged |= run.AnchorFactsChanged;
      Mark(chat, reconcile: run.Reconcile);
    }
  }

  private async Task<PrimarySession> SessionAsync(Chat chat, CancellationToken token) {
    if (chat.Primary is { } existing)
      return existing;
    PrimarySession session = await sessions.FindPrimaryAsync(chat.Session, token)
        ?? throw new KeyNotFoundException("The primary transcript no longer exists.");
    IDisposable subscription = await session.SubscribeAsync(change => OnLiveChange(chat, change), watched: true, token);
    lock (gate) {
      if (disposed || token.IsCancellationRequested) {
        subscription.Dispose();
        token.ThrowIfCancellationRequested();
        throw new OperationCanceledException(token);
      }
      chat.Primary = session;
      chat.Subscription = subscription;
      return session;
    }
  }

  private async Task<TranscriptControlFrame> ReadControlAsync(PrimarySession session, TranscriptSyncSource source,
      Run run, bool readSnapshot, CancellationToken token) {
    TranscriptControlFrame? last = run.Last?.Control;
    TranscriptSyncControl current = await session.ReadTranscriptSyncAsync(readSnapshot ? null : last?.SnapshotVersion, token);
    SessionSnapshot snapshot = current.Snapshot ?? last!.Snapshot;
    var status = new TranscriptStatusFrame(session.Id, sessions.BootId, current.SnapshotVersion, current.Status,
        snapshot.Title, current.HasPendingUserQuestion, snapshot.Pauses);
    TranscriptDraftFrame[] drafts = current.Drafts.Select(draft => new TranscriptDraftFrame(session.Id, sessions.BootId,
        current.SnapshotVersion, draft.ExecutionId, draft.RequestId, draft.EntryId, draft.CallId, draft.Name,
        draft.Order, draft.State, draft.ArgumentBytes, draft.Head, draft.Tail, draft.Field)).ToArray();
    SessionMetricsUpdate metrics = ReadMetrics(session.Id, snapshot, last?.Metrics, run);
    IReadOnlyList<Guid> placements = run.Last?.Source == source && last is not null ? last.PlacedInputIds
        : store.ReadTranscriptSyncPlacements(session.Id, source.HistoryRevision);
    return new(snapshot, current.SnapshotVersion, current.QuestionsVersion, status, drafts, metrics, placements,
        current.Snapshot is null ? last!.SnapshotStamp : Stamp(snapshot));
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

  private static string Stamp<T>(T data) =>
      Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data, TranscriptFrame.Json)));

  private bool Commit(Chat chat, Run run, Publication next, TranscriptFrame[] delta, bool retract) {
    lock (gate) {
      if (disposed || run.Cancellation.IsCancellationRequested || !chat.HasListeners || chat.Invalidated) {
        chat.Invalidated |= run.Invalidated;
        return false;
      }
      if (retract) {
        journal.Remove(chat.Session);
        chat.Epoch = next.Cursor.Epoch;
        foreach (Watch watch in chat.Watches.Where(watch => watch.Applied >= 0))
          Reset(watch, next.Cursor, "historyChanged");
      }
      chat.Latest = next;
      SetChildren(chat);
      if (delta.Length != 0)
        journal.Add(next.Cursor, delta);
      return true;
    }
  }

  private async Task DeliverAsync(Chat chat, Publication latest, Run run, CancellationToken token) {
    Watch[] current;
    lock (gate)
      current = chat.Watches.Where(watch => !watch.Blocked).ToArray();
    TranscriptFrame[]? tailSnapshot = null;
    foreach (Watch watch in current.Where(watch => watch.SharedTail)) {
      token.ThrowIfCancellationRequested();
      bool fresh = watch.Applied < 0 && watch.Request.Resume is null;
      var known = watch.Request.KnownBlocks;
      bool personalized = known is { Length: > 0 };
      TranscriptFrame[]? snapshot = fresh && !personalized ? tailSnapshot : null;
      if (fresh && snapshot is null) {
        long started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
        snapshot = TranscriptFrame.Batch("transcriptSnapshot", latest.Cursor,
            TranscriptViewportUpdate.Snapshot(latest.Viewport!, latest.Versions, known), latest.Control, includeSnapshot: true);
        if (!personalized)
          tailSnapshot = snapshot;
        if (run.Timing is not null) run.Timing.EncodeMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
      }
      if (watch.Timing is { } timing && run.Timing is { } shared && shared.Started >= timing.Started)
        timing.Run = shared.Copy();
      lock (gate)
        DeliverTail(watch, latest, snapshot, run.Heartbeat);
    }

    foreach (Watch watch in current.Where(watch => !watch.SharedTail)) {
      token.ThrowIfCancellationRequested();
      if (!await DeliverAnchorAsync(watch, latest, run, token)) {
        Retry(chat, run);
        return;
      }
    }
  }

  private void DeliverTail(Watch watch, Publication latest, TranscriptFrame[]? snapshot, bool heartbeat) {
    if (!watch.IsActive || watch.Chat.Invalidated)
      return;
    var cursor = latest.Cursor;
    if (snapshot is not null) {
      Enqueue(watch, cursor, snapshot);
      return;
    }
    var resume = watch.Applied < 0 ? watch.Request.Resume! : new(cursor.Epoch, cursor.HistoryRevision, watch.Applied);
    TranscriptFrame[]? replay = journal.Replay(cursor, resume);
    if (replay is null) {
      Reset(watch, cursor, "replayExpired");
      return;
    }
    if (watch.Applied < 0 || heartbeat)
      replay = [.. replay, TranscriptFrame.Notice("transcriptHeartbeat", cursor)];
    if (replay.Length != 0)
      Enqueue(watch, cursor, replay);
  }

  private async Task<bool> DeliverAnchorAsync(Watch watch, Publication latest, Run run, CancellationToken token) {
    var cursor = latest.Cursor;
    bool initial = watch.Applied < 0;
    if (!initial && watch.Applied == cursor.Sequence && !run.Reconcile) {
      if (run.Heartbeat) {
        lock (gate)
          Enqueue(watch, cursor, [TranscriptFrame.Notice("transcriptHeartbeat", cursor)]);
      }
      return true;
    }
    if (!initial && watch.Applied + 1 == cursor.Sequence && run.Last?.Source == latest.Source && !run.Reconcile) {
      TranscriptFrame[] controlOnly = TranscriptFrame.Batch("transcriptDelta", cursor, null,
          latest.Control, includeSnapshot: true);
      lock (gate)
        Enqueue(watch, cursor, controlOnly);
      return true;
    }
    try {
      TranscriptWatchTarget target = !watch.Request.Target.IsTail && watch.Anchor is { } anchor ? anchor : watch.Request.Target;
      long started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
      TranscriptViewport viewport = await viewports!.ReadFoldedAsync(cursor.Session, cursor.HistoryRevision, target,
          watch.Folds, TranscriptProjectionReader.WindowBlocks, run.Timing?.Read, token);
      if (run.Timing is not null) run.Timing.ViewportMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
      if (viewport.Window.State.PositionVersion != latest.Source.PositionVersion || !SourceMatches(cursor.Session, latest.Source))
        return false;
      string stamp = Stamp(viewport.Window.Rows);
      var versions = TranscriptViewportUpdate.Versions(viewport);
      if (!initial && watch.Applied == cursor.Sequence) {
        lock (gate) {
          if (watch.IsActive && (stamp != watch.AnchorStamp || !versions.SequenceEqual(watch.AnchorVersions))) {
            watch.Chat.AnchorFactsChanged = true;
            watch.Chat.Heartbeat |= run.Heartbeat;
            Mark(watch.Chat, reconcile: true);
          } else if (run.Heartbeat) {
            Enqueue(watch, cursor, [TranscriptFrame.Notice("transcriptHeartbeat", cursor)]);
          }
        }
        return true;
      }
      // Anchored windows are not retained in tail replay. Re-baselining at a fresh, exact snapshot
      // is safer than labelling the current window with a historical sequence.
      bool snapshot = initial || watch.Applied + 1 != cursor.Sequence;
      started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
      viewport = viewport with { Target = watch.Request.Target };
      var known = initial ? watch.Request.KnownBlocks : null;
      var update = snapshot
          ? TranscriptViewportUpdate.Snapshot(viewport, versions, known)
          : TranscriptViewportUpdate.Replace(viewport, versions, watch.AnchorVersions);
      var frames = TranscriptFrame.Batch(snapshot ? "transcriptSnapshot" : "transcriptDelta", cursor,
          update, latest.Control, includeSnapshot: true);
      // A personalized tail cannot replay the shared board. For a Jump confirmation,
      // re-read its board at the verified head and certify that snapshot in order.
      if (initial && watch.Request.Target.IsTail && watch.Request.Resume is not null)
        frames = [.. frames, TranscriptFrame.Notice("transcriptHeartbeat", cursor)];
      if (run.Timing is not null) run.Timing.EncodeMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
      if (watch.Timing is { } timing && run.Timing is { } shared && shared.Started >= timing.Started)
        timing.Run = shared.Copy();
      lock (gate) {
        if (Enqueue(watch, cursor, frames)) {
          watch.Anchor = viewport.Anchor;
          watch.AnchorStamp = stamp;
          watch.AnchorVersions = versions;
          watch.Children = ReadChildIds(viewport);
          SetChildren(watch.Chat);
        }
      }
    } catch (InvalidOperationException) when (!SourceMatches(cursor.Session, latest.Source)) {
      return false;
    } catch (Exception error) when (error is ArgumentException or KeyNotFoundException or HistoryRevisionConflictException) {
      if (!SourceMatches(cursor.Session, latest.Source))
        return false;
      lock (gate)
        Reset(watch, cursor, "targetUnavailable");
    }
    return true;
  }

  private static HashSet<Guid> ReadChildIds(TranscriptViewport? viewport) => viewport is null ? [] :
      viewport.Window.Rows.Where(row => row.Child is not null).Select(row => row.Child!.SessionId).ToHashSet();

  private static void SetChildren(Chat chat) {
    chat.Children = ReadChildIds(chat.Latest?.Viewport);
    foreach (Watch watch in chat.Watches)
      chat.Children.UnionWith(watch.Children);
  }

  private static bool Enqueue(Watch watch, TranscriptFrameCursor cursor, TranscriptFrame[] frames) {
    if (!watch.IsActive || watch.Chat.Invalidated)
      return false;
    TranscriptTiming? timing = frames.Any(frame => frame.HasViewport) ? watch.Timing : null;
    if (!watch.Queue.EnqueueTranscript(watch.Request.RequestId, frames, timing)) {
      Reset(watch, cursor, "slowSubscriber");
      return false;
    }
    if (timing is not null)
      watch.Timing = null;
    watch.Applied = cursor.Sequence;
    return true;
  }

  private static void Reset(Watch watch, TranscriptFrameCursor cursor, string reason) {
    if (!watch.IsActive)
      return;
    watch.Blocked = true;
    watch.Queue.RemoveTranscript(watch.Request.RequestId);
    watch.Queue.EnqueueTranscript(watch.Request.RequestId, [TranscriptFrame.Notice("transcriptReset", cursor, reason)]);
  }

  private void ResetChat(Chat chat, string reason) {
    chat.Epoch = Guid.NewGuid();
    var cursor = new TranscriptFrameCursor(chat.Session, chat.Epoch, chat.Latest?.Source.HistoryRevision ?? 0, 0);
    foreach (Watch watch in chat.Watches)
      Reset(watch, cursor, reason);
    chat.Latest = null;
    chat.Children.Clear();
    journal.Remove(chat.Session);
  }

  private void Remove(Watch watch) {
    lock (gate) {
      if (!watch.Chat.Watches.Remove(watch))
        return;
      watches--;
      watch.Queue.RemoveTranscript(watch.Request.RequestId);
      SetChildren(watch.Chat);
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
    chat.Primary = null;
    if (chat.Latest is { } latest)
      chat.Latest = latest with { Viewport = null };
    chat.Children.Clear();
  }

  private void TrimIdle(int maximum) {
    Guid[] idle = chats.Values.Where(chat => chat.Watches.Count == 0 && !chat.Running && !chat.Queued)
        .Select(chat => chat.Session).ToArray();
    foreach (Guid session in idle.Take(Math.Max(0, idle.Length - maximum))) {
      chats.Remove(session);
      journal.Remove(session);
    }
  }

  public async ValueTask DisposeAsync() {
    lock (gate) {
      if (disposed)
        return;
      disposed = true;
      store.TranscriptProjectionChanged -= Observe;
      store.Usage.Changed -= ObserveUsage;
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
    internal bool SharedTail => Request.Target.IsTail && Folds.OpenExecutions.Count == 0;
    internal TranscriptFoldOptions Folds { get; } = request.OpenWork is { Length: > 0 } openWork
        ? new(openWork.ToHashSet()) : ClosedFolds;
    internal long Applied { get; set; } = -1;
    internal TranscriptTiming? Timing { get; set; } = request.Timing ? new() : null;
    internal bool Blocked { get; set; }
    internal bool IsActive => !Blocked && Chat.Watches.Contains(this);
    internal TranscriptWatchTarget? Anchor { get; set; }
    internal string? AnchorStamp { get; set; }
    internal TranscriptBlockVersion[] AnchorVersions { get; set; } = [];
    internal HashSet<Guid> Children { get; set; } = [];
    public void Dispose() => owner.Remove(this);
  }

  internal sealed class Chat(Guid session) {
    internal Guid Session { get; } = session;
    internal Guid Epoch { get; set; } = Guid.NewGuid();
    internal List<Watch> Watches { get; } = [];
    internal bool HasListeners => Watches.Any(watch => !watch.Blocked);
    internal HashSet<Guid> Children { get; set; } = [];
    internal PrimarySession? Primary { get; set; }
    internal IDisposable? Subscription { get; set; }
    internal CancellationTokenSource? ActiveWork { get; set; }
    internal Task? CancellationDrain { get; set; }
    internal Publication? Latest { get; set; }
    internal bool Running { get; set; }
    internal bool Queued { get; set; }
    internal bool Dirty { get; set; }
    internal bool Invalidated { get; set; }
    internal bool Reconcile { get; set; }
    internal bool UsageDirty { get; set; }
    internal bool Heartbeat { get; set; }
    internal bool AnchorFactsChanged { get; set; }
  }

  internal sealed record Publication(TranscriptFrameCursor Cursor, TranscriptSyncSource Source,
      TranscriptViewport? Viewport, TranscriptBlockVersion[] Versions, string RowStamp,
      TranscriptControlFrame Control, long[] Ordinals);

  private sealed record Run(Publication? Last, bool Invalidated, bool Reconcile, bool UsageDirty,
      bool Heartbeat, bool AnchorFactsChanged, CancellationTokenSource Cancellation, TranscriptRunTiming? Timing);
}
