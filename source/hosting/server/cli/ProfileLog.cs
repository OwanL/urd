using System.Buffers;
using System.Text.Json;

namespace Urd.Server;

internal sealed class ProfileLog(LogWindow? window, bool summary) {
  private const int StatusTailBytes = 64 * 1024;
  private const int MaximumEvents = 50;
  private readonly PriorityQueue<LogEvent, (DateTimeOffset Timestamp, int Order)> latest = new();
  private readonly Dictionary<string, int> counts = new(StringComparer.Ordinal);

  public bool Available { get; private set; }
  public DateTimeOffset? OldestAvailable { get; private set; }
  public bool Incomplete { get; private set; }
  public bool Omitted => Incomplete || (!summary && Total > MaximumEvents);
  public int Total { get; private set; }
  public IReadOnlyDictionary<string, int> Counts => counts;
  public IReadOnlyList<LogEvent> Events { get; private set; } = [];

  internal static ProfileLog Read(string root, LogWindow? window = null, bool summary = false) {
    var log = new ProfileLog(window, summary);
    log.ReadFile(Path.Combine(root, "errors.previous.jsonl"));
    log.ReadFile(Path.Combine(root, "errors.jsonl"));
    log.Events = log.latest.UnorderedItems.OrderBy(item => item.Priority).Select(item => item.Element).ToArray();
    return log;
  }

  private void ReadFile(string path) {
    try {
      using var stream = OperatingSystem.IsWindows() ? WindowsProfileLease.OpenRegularFile(path) : UnixCommandFiles.OpenRegularFile(path);
      // Status only needs a tail probe. Time filtering must see both rotations before limiting the result.
      long length = stream.Length;
      int size = (int)Math.Min(length, window is null ? StatusTailBytes : ServerErrorLog.MaximumFileBytes);
      stream.Position = length - size;
      using var buffer = MemoryPool<byte>.Shared.Rent(size);
      Memory<byte> tail = buffer.Memory[..size];
      stream.ReadExactly(tail.Span);
      Available = true;
      if (length > size) {
        Incomplete = true;
        int first = tail.Span.IndexOf((byte)'\n');
        if (first < 0)
          return;
        tail = tail[(first + 1)..];
      }
      while (tail.Span.IndexOf((byte)'\n') is >= 0 and var end) {
        if (Parse(tail[..end]) is { } item)
          Record(item);
        else
          Incomplete = true;
        tail = tail[(end + 1)..];
      }
      Incomplete |= !tail.IsEmpty;
    } catch (FileNotFoundException) {
      // Neither file exists until an error is logged.
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) {
      Incomplete = true;
    }
  }

  private void Record(LogEvent item) {
    if (OldestAvailable is null || item.Timestamp < OldestAvailable)
      OldestAvailable = item.Timestamp;
    if (window is { } range && (item.Timestamp < range.Since || item.Timestamp >= range.Until))
      return;
    Total++;
    counts[item.Event] = counts.GetValueOrDefault(item.Event) + 1;
    if (summary)
      return;
    // Queued diagnostics can be written after newer events. Keep file order for equal timestamps.
    if (latest.Count == MaximumEvents)
      latest.EnqueueDequeue(item, (item.Timestamp, Total));
    else
      latest.Enqueue(item, (item.Timestamp, Total));
  }

  private static LogEvent? Parse(ReadOnlyMemory<byte> line) {
    if (line.IsEmpty)
      return null;
    try {
      using var document = JsonDocument.Parse(line);
      JsonElement record = document.RootElement;
      if (record.ValueKind != JsonValueKind.Object || !record.TryGetProperty("timestamp", out var time) ||
          time.ValueKind != JsonValueKind.String || !time.TryGetDateTimeOffset(out var timestamp) ||
          !record.TryGetProperty("event", out var name) || name.ValueKind != JsonValueKind.String)
        return null;
      string? value = name.GetString();
      return value is "http-exception" or "http-response-error" or "provider-failure" or "provider-recovery" or "provider-warning"
          or "output-retraction" or "replacement-outcome" or "tool-rejected" or "prompt-dispatch-uncertain"
          or "session-metrics-read" or "transcript-sync-read" or "profile-secrets-prompt-queues" or "browser-software-rendering"
          ? new LogEvent(timestamp, value) : null;
    } catch (JsonException) {
      return null;
    }
  }
}

internal sealed record LogEvent(DateTimeOffset Timestamp, string Event);
