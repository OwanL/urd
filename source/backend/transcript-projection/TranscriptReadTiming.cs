namespace Urd.Core.TranscriptProjection;

// Cache time includes synchronous scheduler admission; formatter time is the subsequent await,
// including shared queue and service, not exclusive formatter CPU.
internal sealed class TranscriptReadTiming {
  internal double StorageMs { get; set; }
  internal double EntryMs { get; set; }
  internal double CacheMs { get; set; }
  internal double FormatterMs { get; set; }
  internal int EntryCount { get; set; }
}
