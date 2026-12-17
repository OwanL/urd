namespace Urd.Core.Providers;

// One exchange. Observe the HTTP body and the SDK iterator independently: SSE comments
// never reach the iterator, while status events can reach it without advancing the model.
internal sealed class ChatGptStreamActivity(TimeProvider clock, Guid? usageId, Action<DateTimeOffset?>? onSlowStream,
    Action<string, ProviderStreamActivity>? report) {
  private static readonly TimeSpan warningAfter = TimeSpan.FromMinutes(2);
  private readonly long started = clock.GetTimestamp();
  private long? headers, firstUpdate, lastByte;
  private long bodyReads, bodyBytes, commentLines, sdkUpdates, modelUpdates;
  private Type? lastUpdate, lastModelUpdate;
  private bool lineStart = true;
  private DateTimeOffset? projectedPause;

  internal void RecordHeaders() => headers = clock.GetTimestamp();

  internal void RecordBytes(ReadOnlySpan<byte> bytes) {
    if (bytes.IsEmpty) return;
    lastByte = clock.GetTimestamp();
    bodyReads++;
    bodyBytes += bytes.Length;
    // Count only the SSE comment prefix, across arbitrary read boundaries. No decoding or buffering.
    while (!bytes.IsEmpty) {
      if (lineStart && bytes[0] == ':') commentLines++;
      int end = bytes.IndexOfAny((byte)'\r', (byte)'\n');
      lineStart = end >= 0;
      if (!lineStart) break;
      bytes = bytes[(end + 1)..];
    }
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
    onSlowStream?.Invoke(null);
    report?.Invoke("stream-progress-resumed", Snapshot(remaining));
  }

  // Check when the SDK asks for more data. A pending read already has a shorter 45s
  // deadline, so an active stream needs no extra timer or concurrent callbacks.
  internal void CheckWait(TimeSpan remaining) {
    if (remaining <= TimeSpan.Zero || ProviderHealth.OutageWindow - remaining < warningAfter) return;
    DateTimeOffset pauseAt = clock.GetUtcNow() + remaining;
    // Local work between reads can push the deadline back. Ignore sub-second clock jitter.
    if (projectedPause is { } previous && (pauseAt - previous).Duration() < TimeSpan.FromSeconds(1)) return;
    bool firstWarning = projectedPause is null;
    projectedPause = pauseAt;
    onSlowStream?.Invoke(pauseAt);
    if (firstWarning) report?.Invoke("stream-slow", Snapshot(remaining));
  }

  internal ProviderStreamActivity Snapshot(TimeSpan remaining) {
    long now = clock.GetTimestamp();
    long Milliseconds(long start, long end) => (long)clock.GetElapsedTime(start, end).TotalMilliseconds;
    return new(usageId, Milliseconds(started, now), headers is { } h ? Milliseconds(started, h) : null,
        firstUpdate is { } first ? Milliseconds(started, first) : null, bodyReads, bodyBytes, commentLines,
        lastByte is { } last ? Milliseconds(last, now) : null, sdkUpdates, lastUpdate?.Name, modelUpdates,
        lastModelUpdate?.Name, (long)(ProviderHealth.OutageWindow - remaining).TotalMilliseconds);
  }
}
