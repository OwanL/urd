using System.Text.Json;

namespace Urd.Server;

internal sealed record ProfileLog(bool Available, bool Omitted, IReadOnlyList<LogEvent> Events) {
  private const int MaximumBytes = 64 * 1024;
  private const int MaximumEvents = 50;

  internal static ProfileLog Read(string root) {
    var events = new Queue<LogEvent>();
    bool omitted = false;
    bool available = false;
    foreach (string name in new[] { "errors.previous.jsonl", "errors.jsonl" }) {
      string path = Path.Combine(root, name);
      try {
        using var stream = OperatingSystem.IsWindows() ? WindowsProfileLease.OpenRegularFile(path) : UnixCommandFiles.OpenRegularFile(path);
        long length = stream.Length;
        int size = (int)Math.Min(length, MaximumBytes);
        stream.Position = length - size;
        byte[] buffer = new byte[size];
        stream.ReadExactly(buffer);
        available = true;
        ReadOnlyMemory<byte> tail = buffer;
        if (length > size) {
          omitted = true;
          int first = tail.Span.IndexOf((byte)'\n');
          if (first < 0)
            continue;
          tail = tail[(first + 1)..];
        }
        while (tail.Span.IndexOf((byte)'\n') is >= 0 and var end) {
          if (Parse(tail[..end]) is { } item) {
            if (events.Count == MaximumEvents) {
              events.Dequeue();
              omitted = true;
            }
            events.Enqueue(item);
          } else {
            omitted = true;
          }
          tail = tail[(end + 1)..];
        }
        omitted |= !tail.IsEmpty;
      } catch (FileNotFoundException) {
        // Neither file exists until an error is logged.
      } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) {
        omitted = true;
      }
    }
    return new(available, omitted, events.ToArray());
  }

  private static LogEvent? Parse(ReadOnlyMemory<byte> line) {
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
          or "session-metrics-read" or "transcript-sync-read" or "profile-secrets-prompt-queues"
          ? new LogEvent(timestamp, value) : null;
    } catch (Exception failure) when (failure is JsonException or InvalidOperationException) {
      return null;
    }
  }
}

internal sealed record LogEvent(DateTimeOffset Timestamp, string Event);
