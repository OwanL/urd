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
internal sealed partial class TranscriptSyncPublisher(UrdStore store, SessionManager sessions,
    Action<Guid, Exception> reportFailure, TimeSpan? reconciliationInterval = null,
    ITranscriptExactRebuild? exactRebuild = null, Action<Guid, bool, CancellationToken>? beforeFormatting = null) : IAsyncDisposable {
  private static readonly TranscriptFoldOptions ClosedFolds = new(new HashSet<Guid>());
  private const int MaxWatches = 32;
  private const int MaxIdleChats = 32;
  private readonly Lock gate = new();
  private readonly Dictionary<Guid, Chat> chats = new();
  private readonly Channel<Chat> ready = Channel.CreateBounded<Chat>(MaxWatches + MaxIdleChats);
  private readonly CancellationTokenSource stopping = new();
  private readonly TranscriptReplayJournal journal = new();
  private readonly TranscriptSupportVault support = new();
  private readonly Action<Guid, Exception> onFailure = reportFailure;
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
      if (!request.IsSimple)
        projection!.EnableLegacyWarming();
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

  internal TranscriptSupportRead OpenSupport(Watch watch, Guid id) {
    lock (gate) {
      Guid session = watch.Chat.Session;
      if (watch.SupportRetracted && watch.Chat.Watches.Contains(watch))
        return new(null, TranscriptSupportFailure.HistoryChanged, session);
      if (disposed || !watch.IsActive || watch.Queue.IsClosed)
        return new(null, TranscriptSupportFailure.Missing, session);
      long fence = watch.Chat.Fence;
      return support.Open(id, watch.Scope, session, entry => Authorized(watch, entry),
          entry => ValidateSupport(watch, entry, fence));
    }
  }

  private static bool Authorized(Watch watch, TranscriptSupportVault.Entry entry) =>
      entry.Cursor.Session == watch.Chat.Session && entry.Cursor.Sequence <= watch.Applied
      && entry.Cursor.Epoch == (watch.SharedTail ? watch.Chat.Epoch : watch.Epoch);

  private TranscriptSupportFailure? ValidateSupport(Watch watch, TranscriptSupportVault.Entry entry, long fence) {
    // Check authoritative storage outside both gates. On normal appends the immutable ordinal
    // witnesses can still authorize older replay batches, not just the latest window.
    var failure = ReadSupportAuthority(entry);
    lock (gate) {
      if (disposed || !watch.Chat.Watches.Contains(watch) || watch.Queue.IsClosed)
        return TranscriptSupportFailure.Missing;
      if (watch.SupportRetracted || watch.Chat.Fence != fence)
        return TranscriptSupportFailure.HistoryChanged;
      if (!watch.IsActive || !Authorized(watch, entry))
        return TranscriptSupportFailure.Missing;
      if (failure == TranscriptSupportFailure.HistoryChanged)
        Invalidate(watch.Chat);
      return failure;
    }
  }

  private TranscriptSupportFailure? ReadSupportAuthority(TranscriptSupportVault.Entry entry) {
    Guid session = entry.Cursor.Session;
    long revision = entry.Cursor.HistoryRevision;
    TranscriptSyncSource? current = store.ReadTranscriptSyncSource(session);
    for (int attempt = 0; attempt < 3; attempt++) {
      if (current?.HistoryRevision != revision)
        return TranscriptSupportFailure.HistoryChanged;
      if (current == entry.Source)
        return null;
      if (!store.HasTranscriptSyncEntries(session, revision, entry.Ordinals))
        return TranscriptSupportFailure.HistoryChanged;
      // If a durable change raced the ordinal read, validate against its new watermark.
      TranscriptSyncSource? after = store.ReadTranscriptSyncSource(session);
      if (after == current)
        return null;
      current = after;
    }
    return current?.HistoryRevision != revision ? TranscriptSupportFailure.HistoryChanged : TranscriptSupportFailure.Unavailable;
  }

  private void Start() {
    if (projection is not null)
      return;
    // A simple-only host must not speculatively start the old exact worker.
    projection = store.OpenTranscriptProjection(beforeFormatting: beforeFormatting, exactRebuild: exactRebuild, warmLegacy: false);
    projection.ExactReadChanged += ObserveExactReadChange;
    projection.SimplifiedReadChanged += ObserveSimpleReadChange;
    viewports = new(store, projection);
    store.TranscriptProjectionChanged += Observe;
    store.Usage.Changed += ObserveUsage;
    tasks = [Task.Run(WorkAsync, CancellationToken.None), Task.Run(WorkAsync, CancellationToken.None),
        Task.Run(HeartbeatsAsync, CancellationToken.None)];
  }

  private void Observe(TranscriptProjectionNotice notice) {
    lock (gate) {
      if (chats.TryGetValue(notice.SessionId, out Chat? direct)) {
        if (notice.Invalidate || notice.Closed)
          Invalidate(direct);
        Mark(direct);
      }
      foreach (Chat chat in chats.Values.Where(chat => chat.Children.Contains(notice.SessionId)
          || chat.Watches.Any(watch => watch.Retained.Any(board => board.Session == notice.SessionId))))
        Mark(chat, reconcile: true);
    }
  }

  // Called under the publisher gate. A generation is not consumed by Begin(), unlike the dirty flag.
  private void Invalidate(Chat chat) {
    chat.Fence++;
    chat.Invalidated = true;
    journal.Remove(chat.Session);
    RevokeSupport(chat);
    foreach (Watch watch in chat.Watches) {
      // A blocked simple watch has only notices queued, not stale bodies.
      if (!watch.Request.IsSimple || !watch.Blocked)
        watch.Queue.RemoveTranscript(watch.Request.RequestId, keepInvalidations: watch.Request.IsSimple);
      if (!watch.Request.IsSimple)
        watch.Retained = watch.Request.RetainedBoards ?? [];
      watch.ProjectionPending = false;
      watch.SupportBudgetSource = null;
    }
    Mark(chat, reconcile: true);
  }

  private void RevokeSupport(Chat chat) {
    support.RevokeChat(chat.Session);
    foreach (Watch watch in chat.Watches)
      watch.SupportRetracted = true;
  }

  private void ObserveExactReadChange(TranscriptExactCompletion completion) {
    lock (gate) {
      // Any completion can free admission; a cache turn can make published data readable.
      // Read level state; neither edge is coverage.
      foreach (Chat chat in chats.Values.Where(chat => chat.Watches.Any(watch => watch.IsActive && !watch.Request.IsSimple
          && (watch.WaitingForExact || (chat.Session == completion.SessionId && watch.ProjectionPending)))))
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
          CancellationTokenSource.CreateLinkedTokenSource(stopping.Token),
          chat.Watches.Any(watch => watch.Timing is not null) ? new TranscriptRunTiming() : null);
      chat.Running = true;
      chat.ActiveWork = run.Cancellation;
      chat.Dirty = chat.Invalidated = chat.Reconcile = chat.UsageDirty = chat.Heartbeat = false;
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
    long started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
    PrimarySession session = await SessionAsync(chat, token);
    if (run.Timing is not null) run.Timing.SessionMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
    TranscriptSyncSource source = store.ReadTranscriptSyncSource(chat.Session)
        ?? throw new KeyNotFoundException("The transcript no longer exists.");
    if (run.Timing is not null) run.Timing.SourceMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    Watch[] current;
    Watch[] simple;
    Publication? tail;
    lock (gate) {
      current = chat.Watches.Where(watch => watch.IsActive && !watch.Request.IsSimple).ToArray();
      simple = chat.Watches.Where(watch => watch.Request.IsSimple && watch.NeedsReconciliation).ToArray();
      tail = chat.Latest;
    }
    foreach (Watch watch in simple)
      await ProjectSimpleAsync(watch, session, run, source);
    if (run.Invalidated || (tail is not null && Retracted(chat.Session, tail, source))
        || current.Any(watch => watch.Latest is { } latest && Retracted(chat.Session, latest, source))) {
      lock (gate) {
        if (chat.Fence != run.Fence)
          return;
        journal.Remove(chat.Session);
        RevokeSupport(chat);
        chat.Epoch = Guid.NewGuid();
        var cursor = new TranscriptFrameCursor(chat.Session, chat.Epoch, source.HistoryRevision, 1);
        foreach (Watch watch in current.Where(watch => watch.Applied >= 0))
          Reset(watch, watch.Latest?.Cursor ?? cursor, "historyChanged");
        chat.Latest = tail = null;
      }
    }
    foreach (Watch watch in current)
      CheckRetained(watch, source);

    Watch[] shared = current.Where(watch => watch.SharedTail && !watch.Blocked).ToArray();
    if (shared.Length != 0)
      await ProjectWindowAsync(chat, session, run, source, tail, shared, sharedTail: true);
    foreach (Watch watch in current.Where(watch => !watch.SharedTail && !watch.Blocked)) {
      token.ThrowIfCancellationRequested();
      var previous = watch.Latest;
      try {
        await ProjectWindowAsync(chat, session, run, source, previous, [watch], sharedTail: false);
      } catch (Exception error) when (error is ArgumentException or KeyNotFoundException or HistoryRevisionConflictException) {
        if (!SourceMatches(chat.Session, source)) {
          Retry(chat, run);
          return;
        }
        lock (gate)
          Reset(watch, new(chat.Session, watch.Epoch, source.HistoryRevision, 0), "targetUnavailable");
      }
    }
  }

  private async Task ProjectWindowAsync(Chat chat, PrimarySession session, Run run, TranscriptSyncSource source,
      Publication? last, Watch[] interested, bool sharedTail) {
    CancellationToken token = run.Cancellation.Token;
    if (interested.All(watch => watch.SupportBudgetSource == source))
      return; // This target cannot be materialized until its durable source changes.
    Watch first = interested[0];
    Guid epoch = sharedTail ? chat.Epoch : first.Epoch;
    var cursor = new TranscriptFrameCursor(chat.Session, epoch, source.HistoryRevision, last?.Cursor.Sequence ?? 0);
    bool missingSupport = !support.Contains(last?.Support);
    bool readWindow = run.Reconcile || source != last?.Source || (sharedTail && last?.Viewport is null)
        || interested.Any(watch => watch.ProjectionPending || watch.RetryFormatting
            || (missingSupport && watch.Applied < 0 && watch.Request.Resume is null));
    TranscriptViewport? viewport = last?.Viewport;
    if (readWindow) {
      TranscriptWatchTarget target = !first.Target.IsTail && last?.Anchor is { } anchor ? anchor : first.Target;
      long started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
      long versionBeforeRead = projection!.ExactReadVersion;
      bool retryExact = TakeExactRetry(interested);
      TranscriptViewportResult result;
      try {
        result = await viewports!.ReadFoldedAsync(chat.Session, source.HistoryRevision, target,
            first.Folds, TranscriptProjectionReader.WindowBlocks, run.Timing?.Read, retryExact, token);
      } catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException
          && !SourceMatches(chat.Session, source)) {
        Retry(chat, run);
        return;
      }
      if (run.Timing is not null) run.Timing.ViewportMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
      viewport = result.Viewport;
      if (!SourceMatches(chat.Session, source) || (viewport is not null && viewport.Window.State.PositionVersion != source.PositionVersion)) {
        Retry(chat, run);
        return;
      }
      if (viewport is null) {
        ReportExactState(interested, cursor, result.Error, versionBeforeRead, source);
        return;
      }
      viewport = viewport with { Target = first.Target };
    }

    bool readSnapshot = run.Reconcile || (readWindow && last?.EntryCount != viewport!.Window.State.EntryCount);
    long controlStarted = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
    TranscriptControlFrame control = await ReadControlAsync(session, source, last, run, readSnapshot, token);
    if (run.Timing is not null) run.Timing.ControlMs = Stopwatch.GetElapsedTime(controlStarted).TotalMilliseconds;
    if (control.Snapshot.HistoryRevision != source.HistoryRevision || !SourceMatches(chat.Session, source)) {
      Retry(chat, run);
      return;
    }
    PublishWindow(chat, run, source, last, interested, sharedTail, cursor, viewport, control, readWindow);
  }

  private void PublishWindow(Chat chat, Run run, TranscriptSyncSource source, Publication? last, Watch[] interested,
      bool sharedTail, TranscriptFrameCursor cursor, TranscriptViewport? viewport, TranscriptControlFrame control, bool readWindow) {
    string stamp = readWindow ? Stamp(viewport!.Window.Rows) : last!.RowStamp;
    TranscriptBlockVersion[] versions = readWindow ? TranscriptViewportUpdate.Versions(viewport!) : last!.Versions;
    bool windowChanged = last is null || source != last.Source || stamp != last.RowStamp || !versions.SequenceEqual(last.Versions);
    // Certify recovery even when the ready window's visible bytes did not change.
    bool recovered = interested.Any(watch => watch.ProjectionPending);
    bool dirty = windowChanged || recovered || last is null || !SameControl(last.Control, control);
    TranscriptFrameCursor baseline = cursor;
    cursor = cursor with { Sequence = cursor.Sequence + (dirty ? 1 : 0) };
    long started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
    long[] ordinals = readWindow ? viewport!.Window.Rows.Select(row => row.EntryOrder).ToArray() : last!.Ordinals;
    bool replace = windowChanged || recovered;
    TranscriptSupportDescriptor? descriptor = last?.Support;
    TranscriptSupportVault.Entry? supportEntry = null;
    bool freshSnapshot = interested.Any(watch => watch.Applied < 0 && (watch.Request.Resume is null || !sharedTail));
    if (readWindow && (replace || (freshSnapshot && !support.Contains(descriptor)))) {
      descriptor = null;
      if (viewport!.Window.Support is { Count: > 0 } values) {
        var error = TranscriptSupportVault.Entry.Prepare(values, cursor, source, ordinals, out supportEntry);
        if (error is not null) {
          ReportExactState(interested, baseline, error, 0, source);
          return;
        }
        descriptor = supportEntry!.Descriptor;
      }
    }
    // Publication can retain the shared layout, never the support body or the closure dictionary.
    if (viewport?.Window.Support is not null)
      viewport = viewport with { Window = viewport.Window with { Support = null } };
    TranscriptFrame[] delta = dirty && last is not null
        ? EncodeDelta(cursor, viewport, versions, last, control, replace, descriptor) : [];
    var next = new Publication(cursor, source, sharedTail ? viewport : null, versions, stamp, control, ordinals,
        viewport?.Anchor ?? last?.Anchor, viewport?.Window.State.EntryCount ?? last!.EntryCount,
        viewport is not null ? ReadChildIds(viewport) : last!.Children, descriptor);
    if (run.Timing is not null) run.Timing.EncodeMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    if (!SourceMatches(chat.Session, source)) {
      Retry(chat, run);
      return;
    }
    if (!Commit(chat, run, next, delta, interested, sharedTail, supportEntry, baseline))
      return;
    if (sharedTail)
      DeliverSharedTail(next, interested, run);
    else
      DeliverPersonalized(next, interested[0], viewport, delta, run);
  }

  private bool TakeExactRetry(Watch[] interested) {
    lock (gate) {
      bool retry = interested.Any(watch => watch.IsActive && watch.RetryFormatting);
      foreach (Watch watch in interested)
        watch.RetryFormatting = false;
      return retry;
    }
  }

  private void ReportExactState(Watch[] interested, TranscriptFrameCursor cursor, TranscriptProjectionError? error,
      long versionBeforeRead, TranscriptSyncSource? source = null) {
    lock (gate) {
      foreach (Watch watch in interested.Where(watch => watch.IsActive && !watch.Chat.Invalidated)) {
        watch.WaitingForExact = error is null;
        watch.SupportBudgetSource = error?.Reason == TranscriptProjectionErrorReason.SupportBudgetExceeded ? source : null;
        if (!watch.ProjectionPending || watch.ProjectionError != error) {
          watch.ProjectionPending = true;
          watch.ProjectionError = error;
          SendNotice(watch, cursor, TranscriptFrame.Projection(cursor, error));
        }
        // Completion may have landed before this watch recorded its exact interest.
        if (watch.WaitingForExact && versionBeforeRead != projection!.ExactReadVersion)
          Mark(watch.Chat, reconcile: true);
      }
    }
  }

  private void CheckRetained(Watch watch, TranscriptSyncSource source) {
    Guid[] discarded = watch.Retained.Where(board => {
      TranscriptSyncSource? current = board.Session == watch.Chat.Session ? source : store.ReadTranscriptSyncSource(board.Session);
      return current?.HistoryRevision != board.HistoryRevision
          || !store.HasTranscriptSyncEntries(board.Session, board.HistoryRevision, board.Ordinals);
    }).Select(board => board.Session).ToArray();
    if (discarded.Length == 0)
      return;
    lock (gate) {
      if (!watch.IsRegistered || !watch.NeedsReconciliation || watch.Chat.Invalidated)
        return;
      watch.Retained = watch.Retained.Where(board => !discarded.Contains(board.Session)).ToArray();
      var cursor = new TranscriptFrameCursor(watch.Chat.Session,
          watch.Request.IsSimple ? watch.Epoch : watch.Chat.Epoch, source.HistoryRevision, 0);
      var notice = TranscriptFrame.Invalidate(cursor, discarded, watch.SimpleFormatter);
      if (!watch.Request.IsSimple)
        SendNotice(watch, cursor, notice);
      else if (!watch.Queue.EnqueueTranscript(watch.Request.RequestId, [notice]))
        watch.Queue.Close(); // Reconnect must revalidate the retained boards before reuse.
    }
  }

  private static TranscriptFrame[] EncodeDelta(TranscriptFrameCursor cursor, TranscriptViewport? viewport,
      TranscriptBlockVersion[] versions, Publication previous, TranscriptControlFrame control, bool windowChanged,
      TranscriptSupportDescriptor? support) {
    // Every tail snapshot at the previous sequence has this same board. Replay never depends
    // on a watch's advertised pins or individual encoded snapshot.
    var replacement = windowChanged ? TranscriptViewportUpdate.Replace(viewport!, versions, previous.Versions) : null;
    bool includeSnapshot = previous.Control.SnapshotStamp != control.SnapshotStamp
        || previous.Control.SnapshotVersion != control.SnapshotVersion;
    return TranscriptFrame.Batch("transcriptDelta", cursor, replacement, control, includeSnapshot, support);
  }

  private bool SourceMatches(Guid session, TranscriptSyncSource source) => store.ReadTranscriptSyncSource(session) == source;

  private bool Retracted(Guid session, Publication previous, TranscriptSyncSource source) =>
      source.HistoryRevision != previous.Source.HistoryRevision || (source != previous.Source
          && !store.HasTranscriptSyncEntries(session, source.HistoryRevision, previous.Ordinals));

  private void Retry(Chat chat, Run run) {
    lock (gate) {
      chat.Heartbeat |= run.Heartbeat;
      chat.UsageDirty |= run.UsageDirty;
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
      Publication? previous, Run run, bool readSnapshot, CancellationToken token, bool simple = false) {
    TranscriptControlFrame? last = previous?.Control;
    TranscriptSyncControl current = await session.ReadTranscriptSyncAsync(readSnapshot ? null : last?.SnapshotVersion, token);
    SessionSnapshot snapshot = current.Snapshot ?? last!.Snapshot;
    var status = new TranscriptStatusFrame(session.Id, sessions.BootId, current.SnapshotVersion, current.Status,
        snapshot.Title, current.HasPendingUserQuestion, snapshot.Pauses);
    TranscriptDraftFrame[] drafts = current.Drafts.Select(draft => new TranscriptDraftFrame(session.Id, sessions.BootId,
        current.SnapshotVersion, draft.ExecutionId, draft.RequestId, draft.EntryId, draft.CallId, draft.Name,
        draft.Order, draft.State, draft.ArgumentBytes, draft.Head, draft.Tail, draft.Field)).ToArray();
    SessionMetricsUpdate metrics = ReadMetrics(session.Id, snapshot, last?.Metrics, run);
    IReadOnlyList<Guid> placements = previous?.Source == source && last is not null ? last.PlacedInputIds
        : store.ReadTranscriptSyncPlacements(session.Id, source.HistoryRevision);
    string snapshotStamp;
    if (current.Snapshot is null)
      snapshotStamp = last!.SnapshotStamp;
    else
      snapshotStamp = simple ? SimpleTranscriptFrames.Stamp([snapshot]) : Stamp(snapshot);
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

  private static string Stamp<T>(T data) =>
      Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data, TranscriptFrame.Json)));

  private bool Commit(Chat chat, Run run, Publication next, TranscriptFrame[] delta, Watch[] interested,
      bool sharedTail, TranscriptSupportVault.Entry? supportEntry, TranscriptFrameCursor baseline) {
    lock (gate) {
      if (disposed || run.Cancellation.IsCancellationRequested || chat.Fence != run.Fence
          || !interested.Any(watch => watch.IsActive))
        return false;
      if (supportEntry is not null && !support.Add(supportEntry)) {
        ReportExactState(interested, baseline, new(TranscriptProjectionErrorReason.SupportUnavailable, true), 0);
        return false;
      }
      if (sharedTail) {
        chat.Latest = next;
        if (delta.Length != 0)
          journal.Add(next.Cursor, delta);
      } else {
        interested[0].Latest = next;
      }
      SetChildren(chat);
      return true;
    }
  }

  private void DeliverSharedTail(Publication latest, Watch[] current, Run run) {
    TranscriptFrame[]? tailSnapshot = null;
    foreach (Watch watch in current) {
      run.Cancellation.Token.ThrowIfCancellationRequested();
      bool fresh = watch.Applied < 0 && watch.Request.Resume is null;
      var known = watch.Request.KnownBlocks;
      bool personalized = known is { Length: > 0 };
      TranscriptFrame[]? snapshot = fresh && !personalized ? tailSnapshot : null;
      if (fresh && snapshot is null) {
        long started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
        snapshot = TranscriptFrame.Batch("transcriptSnapshot", latest.Cursor,
            TranscriptViewportUpdate.Snapshot(latest.Viewport!, latest.Versions, known), latest.Control,
            includeSnapshot: true, support: latest.Support);
        if (!personalized)
          tailSnapshot = snapshot;
        if (run.Timing is not null) run.Timing.EncodeMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
      }
      if (watch.Timing is { } timing && run.Timing is { } shared && shared.Started >= timing.Started)
        timing.Run = shared.Copy();
      lock (gate)
        DeliverTail(watch, latest, snapshot, run.Heartbeat);
    }
  }

  private void DeliverTail(Watch watch, Publication latest, TranscriptFrame[]? snapshot, bool heartbeat) {
    if (!watch.IsActive || watch.Chat.Invalidated)
      return;
    var cursor = latest.Cursor;
    if (snapshot is not null) {
      Enqueue(watch, cursor, snapshot, snapshot: true);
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

  private void DeliverPersonalized(Publication latest, Watch watch, TranscriptViewport? viewport, TranscriptFrame[] delta, Run run) {
    var cursor = latest.Cursor;
    TranscriptFrame[] frames = delta;
    bool initial = watch.Applied < 0;
    if (initial) {
      long started = run.Timing is null ? 0 : Stopwatch.GetTimestamp();
      var update = TranscriptViewportUpdate.Snapshot(viewport!, latest.Versions, watch.Request.KnownBlocks);
      frames = TranscriptFrame.Batch("transcriptSnapshot", cursor, update, latest.Control,
          includeSnapshot: true, support: latest.Support);
      if (run.Timing is not null) run.Timing.EncodeMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }
    // A folded tail confirms a Jump against its own newly read board, never shared replay.
    if (run.Heartbeat || (initial && watch.Target.IsTail && watch.Request.Resume is not null))
      frames = [.. frames, TranscriptFrame.Notice("transcriptHeartbeat", cursor)];
    if (watch.Timing is { } timing && run.Timing is { } measured && measured.Started >= timing.Started)
      timing.Run = measured.Copy();
    if (frames.Length != 0) {
      lock (gate)
        Enqueue(watch, cursor, frames, snapshot: initial);
    }
  }

  private static HashSet<Guid> ReadChildIds(TranscriptViewport viewport) =>
      viewport.Window.Rows.Where(row => row.Child is not null).Select(row => row.Child!.SessionId).ToHashSet();

  private static void SetChildren(Chat chat) {
    chat.Children = chat.Latest?.Children.ToHashSet() ?? [];
    foreach (Watch watch in chat.Watches)
      if (watch.Latest is { } latest)
        chat.Children.UnionWith(latest.Children);
  }

  private void SendNotice(Watch watch, TranscriptFrameCursor cursor, TranscriptFrame notice) {
    if (!watch.Queue.EnqueueTranscript(watch.Request.RequestId, [notice]))
      Reset(watch, cursor, "slowSubscriber");
  }

  private void Enqueue(Watch watch, TranscriptFrameCursor cursor, TranscriptFrame[] frames, bool snapshot = false) {
    if (!watch.IsActive || watch.Chat.Invalidated)
      return;
    if (!support.Grant(watch.Scope, frames)) {
      if (snapshot)
        ReportExactState([watch], cursor with { Sequence = Math.Max(0, watch.Applied) },
            new(TranscriptProjectionErrorReason.SupportUnavailable, true), 0);
      else
        Reset(watch, cursor, "replayExpired");
      return;
    }
    TranscriptTiming? timing = frames.Any(frame => frame.HasViewport) ? watch.Timing : null;
    if (!watch.Queue.EnqueueTranscript(watch.Request.RequestId, frames, timing)) {
      Reset(watch, cursor, "slowSubscriber");
      return;
    }
    if (timing is not null)
      watch.Timing = null;
    watch.Applied = cursor.Sequence;
    watch.SupportRetracted = false;
    watch.ProjectionPending = watch.WaitingForExact = false;
    watch.ProjectionError = null;
    watch.SupportBudgetSource = null;
  }

  private void Reset(Watch watch, TranscriptFrameCursor cursor, string reason) {
    bool retractSimple = watch.Request.IsSimple && reason == "historyChanged";
    if (!watch.IsRegistered || (watch.Blocked && !(retractSimple && watch.Latest is not null)))
      return;
    if (retractSimple)
      watch.Latest = null;
    watch.Blocked = true;
    watch.SupportRetracted = reason == "historyChanged";
    support.RevokeWatch(watch.Scope);
    watch.Queue.RemoveTranscript(watch.Request.RequestId, keepInvalidations: watch.Request.IsSimple);
    watch.Queue.EnqueueTranscript(watch.Request.RequestId,
        [TranscriptFrame.Notice("transcriptReset", cursor, reason, watch.SimpleFormatter)]);
  }

  private void ResetChat(Chat chat, string reason) {
    chat.Epoch = Guid.NewGuid();
    var cursor = new TranscriptFrameCursor(chat.Session, chat.Epoch, chat.Latest?.Source.HistoryRevision ?? 0, 0);
    foreach (Watch watch in chat.Watches)
      Reset(watch, watch.Request.IsSimple ? watch.Latest?.Cursor ?? cursor with { Epoch = watch.Epoch } : cursor, reason);
    chat.Latest = null;
    chat.Children.Clear();
    journal.Remove(chat.Session);
    support.RevokeChat(chat.Session);
  }

  private void Remove(Watch watch) {
    lock (gate) {
      if (!watch.Chat.Watches.Remove(watch))
        return;
      watches--;
      support.RevokeWatch(watch.Scope);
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
      support.RevokeChat(session);
    }
  }

  public async ValueTask DisposeAsync() {
    lock (gate) {
      if (disposed)
        return;
      disposed = true;
      store.TranscriptProjectionChanged -= Observe;
      store.Usage.Changed -= ObserveUsage;
      if (projection is not null) {
        projection.ExactReadChanged -= ObserveExactReadChange;
        projection.SimplifiedReadChanged -= ObserveSimpleReadChange;
      }
      foreach (Chat chat in chats.Values)
        ReleaseIdle(chat);
      support.Clear();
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
    internal bool SharedTail => !Request.IsSimple && Target.IsTail && Folds.OpenExecutions.Count == 0;
    internal TranscriptFoldOptions Folds { get; } = request.OpenWork is { Length: > 0 } openWork
        ? new(openWork.ToHashSet()) : ClosedFolds;
    internal long Applied { get; set; } = -1;
    internal TranscriptTiming? Timing { get; set; } = request.Timing ? new() : null;
    internal bool Blocked { get; set; }
    internal Guid Scope { get; } = Guid.NewGuid();
    internal bool SupportRetracted { get; set; }
    internal bool IsRegistered => Chat.Watches.Contains(this);
    internal bool IsActive => !Blocked && IsRegistered;
    internal Guid Epoch { get; } = Guid.NewGuid();
    internal Publication? Latest { get; set; }
    internal TranscriptRetainedBoard[] Retained { get; set; } = request.RetainedBoards ?? [];
    internal bool NeedsReconciliation => !Blocked || (Request.IsSimple && (Latest is not null || Retained.Length != 0));
    internal bool RetryFormatting { get; set; } = request.IsSimple ? request.Retry : request.RetryExact;
    internal int? SimpleFormatter { get; set; } = request.IsSimple ? 0 : null;
    internal bool ProjectionPending { get; set; }
    internal bool WaitingForExact { get; set; }
    internal TranscriptProjectionError? ProjectionError { get; set; }
    internal TranscriptSyncSource? SupportBudgetSource { get; set; }
    public void Dispose() => owner.Remove(this);
  }

  internal sealed class Chat(Guid session) {
    internal Guid Session { get; } = session;
    internal Guid Epoch { get; set; } = Guid.NewGuid();
    internal List<Watch> Watches { get; } = [];
    internal bool HasListeners => Watches.Any(watch => watch.NeedsReconciliation);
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
    internal long Fence { get; set; }
    internal bool Reconcile { get; set; }
    internal bool UsageDirty { get; set; }
    internal bool Heartbeat { get; set; }
  }

  internal sealed record Publication(TranscriptFrameCursor Cursor, TranscriptSyncSource Source,
      TranscriptViewport? Viewport, TranscriptBlockVersion[] Versions, string RowStamp,
      TranscriptControlFrame Control, long[] Ordinals, TranscriptWatchTarget? Anchor, long EntryCount,
      HashSet<Guid> Children, TranscriptSupportDescriptor? Support);

  private sealed record Run(long Fence, bool Invalidated, bool Reconcile, bool UsageDirty,
      bool Heartbeat, CancellationTokenSource Cancellation, TranscriptRunTiming? Timing) {
    internal SimpleRead? SharedSimpleTail { get; set; }
  }
}
