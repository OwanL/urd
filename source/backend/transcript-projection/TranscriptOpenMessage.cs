using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection.Cache;

namespace Urd.Core.TranscriptProjection;

// One recent live message; keep only its mutable parser state and a viewport-sized settled suffix.
internal sealed class TranscriptOpenMessage(Guid sessionId, MessageContentExtent extent,
    TranscriptMarkdownIdentity identity, TranscriptCachePublication? publication) {
  private readonly TranscriptMarkdownTail tail = new(identity, stamp: false);
  private readonly Queue<TranscriptMessageBlock> settled = new();
  private IReadOnlyList<TranscriptMarkdownBlock> frontier = [];
  private bool completeSeen;

  internal Guid SessionId => sessionId;
  internal long NextSegment { get; private set; } = extent.From.SegmentIndex;
  internal bool Matches(Guid session, MessageContentExtent source) => session == sessionId
      && source.From == extent.From && source.RequestId == extent.RequestId;

  internal TranscriptMessagePage Advance(MessageContentReader content, MessageContentExtent source,
      int limit, CancellationToken cancellation) {
    while (NextSegment < source.AvailableThrough.SegmentIndex) {
      cancellation.ThrowIfCancellationRequested();
      List<byte[]> batch = content.ReadOutputBatch(source, NextSegment);
      foreach (var chunk in batch) {
        var text = StorageText.StrictUtf8.GetString(chunk);
        bool complete = source.IsClosed && NextSegment + 1 == source.AvailableThrough.SegmentIndex;
        Apply(tail.Apply(tail.SourceUtf8Bytes, text, complete, cancellation));
        NextSegment++;
      }
    }
    if (source.IsClosed && !completeSeen)
      Apply(tail.Apply(tail.SourceUtf8Bytes, "", complete: true, cancellation));
    var window = new MessageWindowBuilder(null, limit);
    foreach (TranscriptMessageBlock block in settled)
      window.Add(block);
    foreach (var block in frontier)
      window.Add(Encode(block));
    return window.Finish();
  }

  internal void CompleteCache() => publication?.Complete();

  private void Apply(TranscriptMarkdownTailRevision revision) {
    completeSeen = revision.IsComplete;
    if (revision.ListLayout is { } layout) {
      for (var remaining = settled.Count; remaining > 0; remaining--)
        settled.Enqueue(settled.Dequeue().Apply(layout));
      publication?.Apply(layout);
    }
    foreach (TranscriptMarkdownBlock raw in revision.Settled) {
      if (settled.Count == TranscriptProjectionReader.WindowBlocks)
        settled.Dequeue();
      var block = TranscriptMarkdownFormatter.Stamp(raw);
      byte[] body = TranscriptMarkdownFormatter.Encode(block);
      settled.Enqueue(new(block, body.Length));
      publication?.Add(block, body);
    }
    frontier = revision.Frontier.Count <= TranscriptProjectionReader.WindowBlocks ? revision.Frontier
        : revision.Frontier.TakeLast(TranscriptProjectionReader.WindowBlocks).ToArray();
  }

  private static TranscriptMessageBlock Encode(TranscriptMarkdownBlock raw) {
    var block = TranscriptMarkdownFormatter.Stamp(raw);
    return new(block, TranscriptMarkdownFormatter.Encode(block).Length);
  }
}
