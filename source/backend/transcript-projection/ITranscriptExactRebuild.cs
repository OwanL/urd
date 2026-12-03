using Urd.Core.Storage;

namespace Urd.Core.TranscriptProjection;

// The background consumer owns the captured source and an unpublished sink. A
// successful child exit does not authorize a cache publication; recheck the
// source fence and complete the sink before exposing any of the streamed blocks.
internal interface ITranscriptExactRebuild {
  Task<TranscriptExactRebuildResult> RunAsync(MessageContentExtent extent, TranscriptMarkdownIdentity identity,
      Action<TranscriptMarkdownBlock, byte[]> acceptUnpublished, CancellationToken cancellation);
}

internal enum TranscriptExactRebuildResult { Succeeded, Stale, BudgetExceeded, Unavailable, Failed }
