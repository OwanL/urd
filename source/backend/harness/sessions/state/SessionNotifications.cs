using System.Collections.Concurrent;
using System.Text;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

// Subscription and committed change publication run under the session gate; progress is transient.
// Subscriptions may be disposed anywhere. Observers enqueue into bounded server queues, not block delivery.
internal sealed class SessionNotifications(Guid sessionId) {
  private readonly ConcurrentDictionary<long, SessionObserver> observers = new();
  private readonly Dictionary<string, (ToolDraftUpdate Published, Func<ToolDraftUpdate>? ReadLatest)> drafts =
      new(StringComparer.Ordinal);
  private (Guid Execution, Guid Request) draftRequest;
  // The buffer and replay share this gate so replay can read text that has not been broadcast yet.
  internal Lock ToolDraftGate { get; } = new();
  private long version;
  private long structureVersion;
  private long snapshotVersion;
  private long transcriptRemovalVersion;
  private long questionsVersion;
  private TranscriptTailExtent? latestTailExtent;
  private long nextObserverId;
  private string? currentStatus;
  private string? currentTitle;
  private bool hasPendingUserQuestion;
  private IReadOnlyList<SessionPause> currentPauses = [];

  internal IDisposable Subscribe(Action<SessionChange> observer, bool watched, string status, string? title,
      bool pendingUserQuestion, IReadOnlyList<SessionPause> pauses, bool snapshotHints = false) {
    currentStatus = status;
    currentTitle = title;
    currentPauses = pauses;
    hasPendingUserQuestion = pendingUserQuestion;
    long observerId = Interlocked.Increment(ref nextObserverId);
    var subscription = new SessionObserver(observer, watched, snapshotHints, () => observers.TryRemove(observerId, out _));
    lock (ToolDraftGate) {
      observers.TryAdd(observerId, subscription);
      subscription.Notify(new SessionChange(sessionId, version, status, title, HasPendingUserQuestion: pendingUserQuestion,
          QuestionsVersion: questionsVersion, Pauses: pauses.Count == 0 ? null : pauses));
      if (!watched)
        return subscription;

      subscription.Notify(ReadChange());
      foreach (var draft in drafts.Values.Select(value => value.ReadLatest?.Invoke() ?? value.Published)
          .OrderBy(draft => draft.Order))
        subscription.Notify(new SessionChange(sessionId, version, ToolDraft: draft));
    }
    return subscription;
  }

  internal IDisposable SubscribeClosed(Action<SessionChange> observer) {
    var subscription = new SessionObserver(observer, watched: false, snapshotHints: false, () => { });
    subscription.Notify(new SessionChange(sessionId, version, "unavailable"));
    subscription.Dispose();
    return subscription;
  }

  internal void PublishRowFactsDirty() {
    var change = new SessionChange(sessionId, Volatile.Read(ref version), RowFactsDirty: true);
    foreach (SessionObserver observer in observers.Values) {
      if (observer.Watched)
        observer.Notify(change);
    }
  }

  internal void PublishToolProgress(ToolProgressUpdate progress) {
    SessionChange? change = null;
    foreach (SessionObserver observer in observers.Values) {
      if (!observer.Watched)
        continue;
      change ??= new SessionChange(sessionId, Volatile.Read(ref version), ToolProgress:
          progress with { Text = BoundedProgressText(progress.Text) });
      observer.Notify(change);
    }
  }

  internal void PublishToolDraft(ToolDraftUpdate draft, Func<ToolDraftUpdate>? readLatest) {
    lock (ToolDraftGate) {
      // A retry can share the request ID, but its first live draft replaces the old tombstones.
      if (draftRequest != (draft.ExecutionId, draft.RequestId)
          || (draft.State is "drafting" or "drafted" && drafts.Values.All(value => value.Published.State == "discarded"))) {
        drafts.Clear();
        draftRequest = (draft.ExecutionId, draft.RequestId);
      }
      drafts[draft.CallId] = (draft, readLatest);
      if (observers.IsEmpty)
        return;
      SessionChange? change = null;
      foreach (SessionObserver observer in observers.Values) {
        if (!observer.Watched)
          continue;
        change ??= new SessionChange(sessionId, Volatile.Read(ref version), ToolDraft: readLatest?.Invoke() ?? draft);
        observer.Notify(change);
      }
    }
  }

  // The session gate orders committed state; the draft gate additionally fences tool callbacks.
  internal (long SnapshotVersion, long QuestionsVersion, ToolDraftUpdate[] Drafts) ReadTranscriptSync() {
    lock (ToolDraftGate)
      // The viewport suppresses a promoted draft when its durable row arrives, not when formatting starts.
      return (snapshotVersion, questionsVersion, drafts.Values.Where(value => value.Published.State != "discarded")
          .Select(value => value.ReadLatest?.Invoke() ?? value.Published).OrderBy(draft => draft.Order).ToArray());
  }

  internal void ClearToolDrafts() {
    lock (ToolDraftGate)
      drafts.Clear();
  }

  internal void Close() {
    ClearToolDrafts();
    version = checked(version + 1);
    var unavailable = new SessionChange(sessionId, version, "unavailable");
    foreach (SessionObserver observer in observers.Values) {
      observer.Notify(unavailable);
      observer.Dispose();
    }
  }

  private static string? BoundedProgressText(string? text) {
    if (text is null)
      return null;

    const string omitted = "[Earlier output omitted. Latest output follows.]\n";
    int remainingBytes = ToolOutputLimits.MaxBytes - Encoding.UTF8.GetByteCount(omitted);
    int start = text.Length;
    int suffixBytes = 0;
    while (start > 0) {
      int characterCount = char.IsLowSurrogate(text[start - 1]) && start > 1
          && char.IsHighSurrogate(text[start - 2]) ? 2 : 1;
      int characterBytes = Encoding.UTF8.GetByteCount(text.AsSpan(start - characterCount, characterCount));
      if (suffixBytes + characterBytes > remainingBytes)
        break;
      start -= characterCount;
      suffixBytes += characterBytes;
    }
    return start == 0 ? text : omitted + text[start..];
  }

  internal void Publish(string status, string? publishedTitle, bool pendingUserQuestion, bool questionsChanged,
      TranscriptTailExtent? tailExtent, bool transcriptRemoved, IReadOnlyList<SessionPause> pauses) {
    version = checked(version + 1);
    bool metadataChanged = currentStatus != status || publishedTitle is not null
        || hasPendingUserQuestion != pendingUserQuestion || !currentPauses.SequenceEqual(pauses);
    if (questionsChanged)
      questionsVersion = version;
    if (transcriptRemoved)
      transcriptRemovalVersion = version;
    bool snapshotChanged = tailExtent is null || metadataChanged || questionsChanged;
    if (snapshotChanged) {
      structureVersion = version;
      snapshotVersion = version;
    }
    latestTailExtent = tailExtent;
    if (observers.IsEmpty)
      return;
    currentStatus = status;
    currentPauses = pauses;
    currentTitle = publishedTitle ?? currentTitle;
    hasPendingUserQuestion = pendingUserQuestion;
    SessionChange? change = null;
    foreach (SessionObserver observer in observers.Values) {
      // An open primary tab still owns the question tray when its child is watched.
      if (metadataChanged || (questionsChanged && !observer.Watched))
        observer.Notify(new SessionChange(sessionId, version, status, currentTitle, HasPendingUserQuestion: pendingUserQuestion,
            QuestionsVersion: questionsVersion, Pauses: pauses.Count == 0 ? null : pauses));
      if (observer.Watched || (observer.SnapshotHints && snapshotChanged))
        observer.Notify(change ??= ReadChange(tailExtent));
    }
  }

  // Caller holds the session gate. Phase changes refresh the snapshot, not the transcript.
  // Keep the last absolute extent in case this hint coalesces over an unread append.
  internal void PublishSnapshotHint() {
    version = checked(version + 1);
    snapshotVersion = version;
    SessionChange? change = null;
    foreach (SessionObserver observer in observers.Values) {
      if (observer.Watched || observer.SnapshotHints)
        observer.Notify(change ??= ReadChange(latestTailExtent));
    }
  }

  // Every notice carries the watermarks: coalescing across a snapshot, structural, removal or question change
  // must not erase the need to reconcile that state before consuming a later text extent.
  private SessionChange ReadChange(TranscriptTailExtent? tailExtent = null) => new(sessionId, version,
      StructureVersion: structureVersion, QuestionsVersion: questionsVersion, TailExtent: tailExtent,
      TranscriptRemovalVersion: transcriptRemovalVersion, SnapshotVersion: snapshotVersion);
}
