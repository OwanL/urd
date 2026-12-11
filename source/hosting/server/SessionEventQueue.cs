namespace Urd.Server;

internal sealed record SessionSseEvent(string Name, Guid? Session, object Data, string? CoalesceKey = null);

internal readonly record struct SessionSseRead(SessionSseEvent? Event, bool Closed, bool Heartbeat,
    TranscriptPageFrame? Transcript = null);

// Coalesces live session updates and caps session-creation hints per page.
internal sealed class SessionEventQueue {
  internal const int MaxOpenSessions = 128;
  internal const int MaxCreations = 128;
  private const int MaxDraftEvents = MaxOpenSessions * Urd.Core.Execution.ToolDraftBuffer.CallLimit;
  // Status, browser, and either change or metrics coalesce per session, plus one slot of headroom.
  private const int MaxPendingEvents = MaxOpenSessions * 4 + MaxCreations + MaxDraftEvents;
  private readonly object gate = new();
  private readonly LinkedList<SessionSseEvent> pending = new();
  private readonly Queue<TranscriptPageFrame> transcript = new();
  private int transcriptBytes;
  private bool preferTranscript;
  private const int MaxTranscriptFrames = 32;
  internal const int MaxTranscriptBytes = 384 * 1024;
  private readonly Dictionary<EventKey, LinkedListNode<SessionSseEvent>> byKey = new();
  private TaskCompletionSource changed = NewSignal();
  private int pendingCreations;
  private int pendingDraftEvents;
  private bool closed;

  internal bool IsClosed {
    get {
      lock (gate)
        return closed;
    }
  }

  internal bool Enqueue(SessionSseEvent message) {
    lock (gate) {
      if (closed)
        return false;

      var key = new EventKey(message.Name, message.Session, message.CoalesceKey);
      if (byKey.TryGetValue(key, out LinkedListNode<SessionSseEvent>? existing)) {
        existing.Value = message;
        return true;
      }

      bool creation = message.Name == "session-created";
      bool draft = message.Name == "tool-draft";
      // Drafts include terminal updates: losing one can leave a stale row on the client.
      // Reconnect instead of evicting a draft when its separate quota is exhausted.
      if ((creation && pendingCreations == MaxCreations) || (draft && pendingDraftEvents == MaxDraftEvents)
          || pending.Count == MaxPendingEvents) {
        CloseLocked();
        return false;
      }

      byKey.Add(key, pending.AddLast(message));
      // The idle status can replace an older queued status, but must not overtake the tab placement.
      if (message.Name == "workspace-tab-returned" && message.Session is { } session
          && byKey.TryGetValue(new EventKey("status", session, null), out LinkedListNode<SessionSseEvent>? status)) {
        pending.Remove(status);
        pending.AddLast(status);
      }
      if (creation)
        pendingCreations++;
      if (draft)
        pendingDraftEvents++;
      changed.TrySetResult();
      changed = NewSignal();
      return true;
    }
  }

  internal bool EnqueueTranscript(Guid request, IReadOnlyList<TranscriptFrame> frames) {
    lock (gate) {
      int bytes = frames.Sum(frame => frame.Bytes);
      if (closed || transcript.Count + frames.Count > MaxTranscriptFrames || transcriptBytes + bytes > MaxTranscriptBytes)
        return false;
      foreach (TranscriptFrame frame in frames)
        transcript.Enqueue(new(request, frame));
      transcriptBytes += bytes;
      changed.TrySetResult();
      changed = NewSignal();
      return true;
    }
  }

  // There is one transcript watch per page. Discard only that request's pending frames.
  internal void RemoveTranscript(Guid request, bool keepInvalidations = false) {
    lock (gate) {
      if (!transcript.TryPeek(out TranscriptPageFrame? first) || first.RequestId != request)
        return;
      // A reset replaces bodies, not the independent fences for held boards.
      var invalidations = keepInvalidations ? transcript.Where(item => item.Frame.Name == "transcriptInvalidate").ToArray() : [];
      transcript.Clear();
      foreach (var item in invalidations)
        transcript.Enqueue(item);
      transcriptBytes = invalidations.Sum(item => item.Frame.Bytes);
    }
  }

  internal void RemoveSessionUpdates(Guid sessionId) {
    lock (gate) {
      bool removed = false;
      LinkedListNode<SessionSseEvent>? node = pending.First;
      while (node is not null) {
        LinkedListNode<SessionSseEvent>? next = node.Next;
        if (node.Value.Session == sessionId && node.Value.Name is "status" or "change" or "browser" or "tool-draft" or "session-metrics") {
          byKey.Remove(new EventKey(node.Value.Name, sessionId, node.Value.CoalesceKey));
          if (node.Value.Name == "tool-draft")
            pendingDraftEvents--;
          pending.Remove(node);
          removed = true;
        }
        node = next;
      }
      if (removed) {
        changed.TrySetResult();
        changed = NewSignal();
      }
    }
  }

  internal void RemoveMetrics(Guid sessionId) {
    lock (gate) {
      if (byKey.Remove(new EventKey("session-metrics", sessionId, null), out var node))
        pending.Remove(node);
    }
  }

  internal async Task<SessionSseRead> ReadNextAsync(TimeSpan heartbeat, CancellationToken cancellation) {
    while (true) {
      Task signal;
      lock (gate) {
        if (closed)
          return new(null, true, false);
        if ((preferTranscript || pending.Count == 0) && transcript.TryDequeue(out TranscriptPageFrame? frame)) {
          transcriptBytes -= frame.Frame.Bytes;
          preferTranscript = false;
          return new(null, false, false, frame);
        }
        if (pending.First is { } first) {
          preferTranscript = true;
          SessionSseEvent message = first.Value;
          byKey.Remove(new EventKey(message.Name, message.Session, message.CoalesceKey));
          pending.RemoveFirst();
          if (message.Name == "session-created")
            pendingCreations--;
          if (message.Name == "tool-draft")
            pendingDraftEvents--;
          return new(message, false, false);
        }
        signal = changed.Task;
      }

      try {
        await signal.WaitAsync(heartbeat, cancellation);
      } catch (TimeoutException) {
        return new(null, false, true);
      }
    }
  }

  internal void Close() {
    lock (gate)
      CloseLocked();
  }

  private void CloseLocked() {
    if (closed)
      return;
    closed = true;
    pending.Clear();
    transcript.Clear();
    transcriptBytes = 0;
    byKey.Clear();
    pendingCreations = 0;
    pendingDraftEvents = 0;
    changed.TrySetResult();
  }

  private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

  private readonly record struct EventKey(string Name, Guid? Session, string? CoalesceKey);
}
