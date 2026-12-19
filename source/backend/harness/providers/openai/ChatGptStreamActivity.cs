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
  private long statusEvents, outputEvents, terminalEvents, otherEvents;
  private byte[]? splitEvent;
  private int splitLength;
  private DateTimeOffset? projectedPause;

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
        lastModelUpdate?.Name, (long)(ProviderHealth.OutageWindow - remaining).TotalMilliseconds) {
      StatusEvents = statusEvents, OutputEvents = outputEvents, TerminalEvents = terminalEvents, OtherEvents = otherEvents
    };
  }
}
