using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection.Cache;

namespace Urd.Core.TranscriptProjection;

// One recent live message; keep only its mutable parser state and a viewport-sized settled suffix.
internal sealed class TranscriptOpenMessage(Guid sessionId, MessageContentExtent extent,
    TranscriptMarkdownIdentity identity, TranscriptCachePublication? publication) {
  private readonly TranscriptMarkdownTail tail = new(identity);
  private readonly Queue<TranscriptMessageBlock> settled = new();
  private readonly List<TranscriptMessageBlock> frontier = new();
  private bool completeSeen;

  internal Guid SessionId => sessionId;
  internal long NextSegment { get; private set; } = extent.From.SegmentIndex;
  internal bool Matches(Guid session, MessageContentExtent source) => session == sessionId
      && source.From == extent.From && source.RequestId == extent.RequestId;

  internal TranscriptMessagePage Advance(MessageContentReader content, MessageContentExtent source,
      int limit, CancellationToken cancellation) {
    while (NextSegment < source.AvailableThrough.SegmentIndex) {
      cancellation.ThrowIfCancellationRequested();
      var (text, segments) = TranscriptSourceAppend.ReadBatch(content, source, NextSegment);
      bool complete = source.IsClosed && NextSegment + segments == source.AvailableThrough.SegmentIndex;
      Apply(tail.Apply(tail.SourceUtf8Bytes, text, complete));
      NextSegment += segments;
    }
    if (source.IsClosed && !completeSeen)
      Apply(tail.Apply(tail.SourceUtf8Bytes, "", complete: true));
    var window = new MessageWindowBuilder(null, limit);
    foreach (TranscriptMessageBlock block in settled)
      window.Add(block);
    foreach (TranscriptMessageBlock block in frontier)
      window.Add(block);
    return window.Finish();
  }

  internal void CompleteCache() => publication?.Complete();

  private void Apply(TranscriptMarkdownTailRevision revision) {
    completeSeen = revision.IsComplete;
    foreach (TranscriptMarkdownBlock block in revision.Settled) {
      if (settled.Count == TranscriptProjectionReader.WindowBlocks)
        settled.Dequeue();
      byte[] body = TranscriptMarkdownFormatter.Encode(block);
      settled.Enqueue(new(block, body.Length));
      publication?.Add(block, body);
    }
    frontier.Clear();
    foreach (TranscriptMarkdownBlock block in revision.Frontier.TakeLast(TranscriptProjectionReader.WindowBlocks))
      frontier.Add(Encode(block));
  }

  private static TranscriptMessageBlock Encode(TranscriptMarkdownBlock block) =>
      new(block, TranscriptMarkdownFormatter.Encode(block).Length);
}
