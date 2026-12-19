using System.Text;

namespace Urd.Core.Providers;

// One exchange. Observe provider bytes and the SDK iterator independently: SSE comments
// never reach the iterator, while status events can reach it without advancing the model.
internal sealed class ResponsesStreamActivity(TimeProvider clock, Guid? usageId, Action<DateTimeOffset?>? onSlowStream,
    Action<string, ProviderStreamActivity>? report) {
  private static readonly TimeSpan warningAfter = TimeSpan.FromMinutes(2);
  private readonly long started = clock.GetTimestamp();
  private long? headers, firstUpdate, lastByte;
  private long bodyReads, bodyBytes, commentLines, sdkUpdates, modelUpdates;
  private Type? lastUpdate, lastModelUpdate;
  private bool lineStart = true;
  private long statusEvents, outputEvents, terminalEvents, otherEvents;
  private byte[]? splitEvent;
  private int splitLength;
  private DateTimeOffset? projectedPause;
  private readonly Lock socketWait = new();
  private ITimer? warning;
  private long? readingSince;
  private TimeSpan modelWait;

  internal void RecordHeaders() => headers = clock.GetTimestamp();

  internal void RecordBytes(ReadOnlySpan<byte> bytes) {
    if (bytes.IsEmpty) return;
    lastByte = clock.GetTimestamp();
    bodyReads++;
    bodyBytes += bytes.Length;
    // Count SSE fields, not messages. Never decode data lines or use these counts as progress.
    while (!bytes.IsEmpty) {
      if (lineStart && bytes[0] == ':') commentLines++;
      int end = bytes.IndexOfAny((byte)'\r', (byte)'\n');
      if (splitLength != 0 || lineStart && bytes[0] == 'e')
        ObserveEvent(end < 0 ? bytes : bytes[..end], end >= 0);
      lineStart = end >= 0;
      if (!lineStart) break;
      bytes = bytes[(end + 1)..];
    }
  }

  private void ObserveEvent(ReadOnlySpan<byte> line, bool complete) {
    if (!complete || splitLength != 0) {
      // Only split event fields need storage. Longer names cannot match the allowlist.
      splitEvent ??= new byte[64];
      int take = Math.Min(line.Length, splitEvent.Length - splitLength);
      line[..take].CopyTo(splitEvent.AsSpan(splitLength));
      splitLength += take;
      if (!complete && splitLength < splitEvent.Length) return;
      line = splitEvent.AsSpan(0, splitLength);
      splitLength = 0;
    }
    if (!line.StartsWith("event:"u8)) return;
    var name = line[6..];
    if (name.StartsWith(" "u8)) name = name[1..];
    CountEvent(name);
  }

  // WebSocket pongs are handled by the transport and don't wake an SDK read. A single
  // reusable timer keeps the slow-stream warning independent of provider updates.
  internal void BeginSocketRead(TimeSpan remaining) {
    lock (socketWait) {
      readingSince = clock.GetTimestamp();
      modelWait = remaining;
      TimeSpan delay = warningAfter - (ProviderHealth.OutageWindow - remaining);
      if (delay <= TimeSpan.Zero) {
        CheckWait(remaining);
        return;
      }
      warning ??= clock.CreateTimer(_ => CheckSocketWait(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
      warning.Change(delay, Timeout.InfiniteTimeSpan);
    }
  }

  private void CheckSocketWait() {
    lock (socketWait) {
      if (readingSince is not { } start) return;
      TimeSpan remaining = modelWait - clock.GetElapsedTime(start);
      // Timers can fire early, or be queued from an earlier read. Recheck the current read.
      TimeSpan delay = warningAfter - (ProviderHealth.OutageWindow - remaining);
      if (delay > TimeSpan.Zero) {
        warning?.Change(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
        return;
      }
      CheckWait(remaining);
    }
  }

  internal void EndSocketRead() {
    lock (socketWait) {
      readingSince = null;
      warning?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }
  }

  internal ValueTask DrainSocketAsync() => warning?.DisposeAsync() ?? ValueTask.CompletedTask;

  internal void RecordSocketBytes(int count) {
    lock (socketWait) {
      lastByte = clock.GetTimestamp();
      bodyReads++;
      bodyBytes += count;
    }
  }

  internal void RecordSocketEvent(string name) {
    Span<byte> bytes = stackalloc byte[64];
    lock (socketWait) {
      if (name.Length <= bytes.Length && Encoding.UTF8.TryGetBytes(name, bytes, out int written))
        CountEvent(bytes[..written]);
      else otherEvents++;
    }
  }

  private void CountEvent(ReadOnlySpan<byte> name) {
    if (name.SequenceEqual("response.created"u8) || name.SequenceEqual("response.in_progress"u8) ||
        name.SequenceEqual("response.queued"u8)) statusEvents++;
    else if (name.SequenceEqual("response.completed"u8) || name.SequenceEqual("response.failed"u8) ||
        name.SequenceEqual("response.incomplete"u8) || name.SequenceEqual("error"u8)) terminalEvents++;
    else if (name.SequenceEqual("response.output_item.added"u8) || name.SequenceEqual("response.output_item.done"u8) ||
        name.SequenceEqual("response.output_text.delta"u8) || name.SequenceEqual("response.function_call_arguments.delta"u8) ||
        name.SequenceEqual("response.reasoning_text.delta"u8) || name.SequenceEqual("response.reasoning_summary_text.delta"u8) ||
        name.SequenceEqual("response.refusal.delta"u8)) outputEvents++;
    else otherEvents++;
  }

  internal void RecordUpdate(Type type, bool progress, TimeSpan remaining) {
    firstUpdate ??= clock.GetTimestamp();
    sdkUpdates++;
    lastUpdate = type;
    if (!progress) return;
    modelUpdates++;
    lastModelUpdate = type;
    if (projectedPause is null) return;
    projectedPause = null;
    ReportSlowStream(null);
    report?.Invoke("stream-progress-resumed", Snapshot(remaining));
  }

  // HTTPS checks on body reads, already bounded by the shorter transport timeout.
  internal void CheckWait(TimeSpan remaining) {
    if (remaining <= TimeSpan.Zero || ProviderHealth.OutageWindow - remaining < warningAfter) return;
    DateTimeOffset pauseAt = clock.GetUtcNow() + remaining;
    // Local work between reads can push the deadline back. Ignore sub-second clock jitter.
    if (projectedPause is { } previous && (pauseAt - previous).Duration() < TimeSpan.FromSeconds(1)) return;
    bool firstWarning = projectedPause is null;
    projectedPause = pauseAt;
    ReportSlowStream(pauseAt);
    if (firstWarning) report?.Invoke("stream-slow", Snapshot(remaining));
  }

  private void ReportSlowStream(DateTimeOffset? pauseAt) {
    try {
      onSlowStream?.Invoke(pauseAt);
    } catch (Exception) {
      // A failing UI observer must not escape a timer callback or interrupt a read.
    }
  }

  internal ProviderStreamActivity Snapshot(TimeSpan remaining) {
    long now = clock.GetTimestamp();
    long Milliseconds(long start, long end) => (long)clock.GetElapsedTime(start, end).TotalMilliseconds;
    return new(usageId, Milliseconds(started, now), headers is { } h ? Milliseconds(started, h) : null,
        firstUpdate is { } first ? Milliseconds(started, first) : null, bodyReads, bodyBytes, commentLines,
        lastByte is { } last ? Milliseconds(last, now) : null, sdkUpdates, lastUpdate?.Name, modelUpdates,
        lastModelUpdate?.Name, (long)(ProviderHealth.OutageWindow - remaining).TotalMilliseconds) {
      StatusEvents = statusEvents, OutputEvents = outputEvents, TerminalEvents = terminalEvents, OtherEvents = otherEvents
    };
  }
}
