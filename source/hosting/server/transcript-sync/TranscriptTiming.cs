using System.Diagnostics;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

// A run can serve several watches. Its stage durations describe shared work, not exclusive work.
internal sealed class TranscriptRunTiming {
  internal long Started { get; } = Stopwatch.GetTimestamp();
  internal double SessionMs { get; set; }
  internal double SourceMs { get; set; }
  internal double ViewportMs { get; set; }
  internal double ControlMs { get; set; }
  internal double EncodeMs { get; set; }
  internal TranscriptReadTiming Read { get; } = new();

  internal TranscriptRunTiming Copy() {
    var copy = new TranscriptRunTiming(Started) {
      SessionMs = SessionMs, SourceMs = SourceMs, ViewportMs = ViewportMs,
      ControlMs = ControlMs, EncodeMs = EncodeMs
    };
    copy.Read.StorageMs = Read.StorageMs;
    copy.Read.EntryMs = Read.EntryMs;
    copy.Read.CacheMs = Read.CacheMs;
    copy.Read.FormatterMs = Read.FormatterMs;
    copy.Read.EntryCount = Read.EntryCount;
    return copy;
  }

  internal TranscriptRunTiming() { }
  private TranscriptRunTiming(long started) => Started = started;
}

internal sealed class TranscriptTiming {
  internal long Started { get; } = Stopwatch.GetTimestamp();
  internal TranscriptRunTiming? Run { get; set; }

  internal object AtWrite() {
    long now = Stopwatch.GetTimestamp();
    return new {
      wallUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
      totalMs = Stopwatch.GetElapsedTime(Started, now).TotalMilliseconds,
      queueMs = Run is null ? (double?)null : Math.Max(0, Stopwatch.GetElapsedTime(Started, Run.Started).TotalMilliseconds),
      sessionMs = Run?.SessionMs,
      sourceMs = Run?.SourceMs,
      viewportMs = Run?.ViewportMs,
      storageMs = Run?.Read.StorageMs,
      entryMs = Run?.Read.EntryMs,
      cacheMs = Run?.Read.CacheMs,
      formatterMs = Run?.Read.FormatterMs,
      entryCount = Run?.Read.EntryCount,
      controlMs = Run?.ControlMs,
      encodeMs = Run?.EncodeMs,
      writeStartMs = Stopwatch.GetElapsedTime(Started, now).TotalMilliseconds
    };
  }
}
