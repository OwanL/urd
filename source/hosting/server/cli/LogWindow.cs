using System.Globalization;

namespace Urd.Server;

internal readonly record struct LogWindow(DateTimeOffset? Since, DateTimeOffset Until) {
  private static readonly string[] timestampFormats = ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

  internal static LogWindow Parse(string? since, string? until, DateTimeOffset now, DateTimeOffset? buildReadyAt,
      DateTimeOffset lifetimeStart) {
    DateTimeOffset end = until is null ? now.ToUniversalTime() : Timestamp(until, "--until");
    DateTimeOffset? start = since switch {
      null => null,
      "build" => buildReadyAt ?? throw new CliException("No supervised build readiness time. Use --since lifetime for server startup."),
      "lifetime" => lifetimeStart,
      _ => Start(since, end)
    };
    if (start >= end)
      throw new CliException("--since must be earlier than --until.");
    return new(start?.ToUniversalTime(), end);
  }

  private static DateTimeOffset Start(string value, DateTimeOffset end) {
    long ticks = value.LastOrDefault() switch {
      's' => TimeSpan.TicksPerSecond,
      'm' => TimeSpan.TicksPerMinute,
      'h' => TimeSpan.TicksPerHour,
      'd' => TimeSpan.TicksPerDay,
      'w' => 7 * TimeSpan.TicksPerDay,
      _ => 0
    };
    if (ticks == 0)
      return Timestamp(value, "--since");
    if (!long.TryParse(value.AsSpan()[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out long amount) ||
        amount <= 0 || amount > end.UtcTicks / ticks)
      throw new CliException("Use a positive --since duration within the supported date range, e.g. 30m, 24h or 7d.");
    return end.AddTicks(-amount * ticks);
  }

  private static DateTimeOffset Timestamp(string value, string option) {
    // K also accepts an absent zone, which would silently use the server's local time.
    bool zoned = value.EndsWith('Z') || value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':';
    if (zoned && DateTimeOffset.TryParseExact(value, timestampFormats, CultureInfo.InvariantCulture,
        DateTimeStyles.AdjustToUniversal, out var timestamp))
      return timestamp;
    throw new CliException($"Invalid {option} timestamp. Use ISO 8601 with Z or a ±HH:mm offset.");
  }
}
