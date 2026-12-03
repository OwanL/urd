using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection.Cache;

namespace Urd.Core.TranscriptProjection;

// One recent live message; keep only its mutable parser state and a viewport-sized settled suffix.
internal sealed class TranscriptOpenMessage(Guid sessionId, MessageContentExtent extent,
    TranscriptMarkdownIdentity identity, TranscriptCachePublication? publication) {
  private readonly TranscriptMarkdownTail tail = new(identity, stamp: false);
  private readonly MessageWindowBuilder settled = new(null, TranscriptProjectionReader.WindowBlocks);
  private IReadOnlyList<TranscriptMarkdownBlock> frontier = [];
  private bool completeSeen;

  internal Guid SessionId => sessionId;
  internal long NextSegment { get; private set; } = extent.From.SegmentIndex;
  internal bool Matches(Guid session, MessageContentExtent source) => session == sessionId
      && source.From == extent.From && source.RequestId == extent.RequestId;

  internal TranscriptMessagePage Advance(MessageContentReader content, MessageContentExtent source,
      int limit, CancellationToken cancellation) {
    using var repair = new TranscriptSourceRanges(TranscriptSourceAppend.Read(content, source, cancellation), cancellation);
    while (NextSegment < source.AvailableThrough.SegmentIndex) {
      cancellation.ThrowIfCancellationRequested();
      List<byte[]> batch = content.ReadOutputBatch(source, NextSegment);
      foreach (var chunk in batch) {
        var text = StorageText.StrictUtf8.GetString(chunk);
        bool complete = source.IsClosed && NextSegment + 1 == source.AvailableThrough.SegmentIndex;
        Apply(tail.Apply(tail.SourceUtf8Bytes, text, complete, repair.Read, cancellation));
        NextSegment++;
      }
    }
    if (source.IsClosed && !completeSeen)
      Apply(tail.Apply(tail.SourceUtf8Bytes, "", complete: true, repair.Read, cancellation));
    var window = new MessageWindowBuilder(null, limit);
    var prefix = settled.Finish();
    foreach (TranscriptMessageBlock block in prefix.Blocks)
      window.Add(block);
    foreach (var block in frontier)
      window.Add(TranscriptMessageBlock.Encode(block));
    var page = window.Finish();
    if (!settled.HasReferenceGap || page.Blocks.Count >= limit) return page;
    // A size-changing repair near the left edge of a full retained window
    // can require earlier blocks. Never reveal a shortened view as complete.
    var rebuilt = TranscriptMarkdownFormatter.ReadStored(TranscriptSourceAppend.ReadWhole(content, source, cancellation),
        identity, null, limit, cancellation: cancellation);
    return new(rebuilt.Blocks.Select(TranscriptMessageBlock.Encode).ToArray(), rebuilt.HasBefore, rebuilt.HasAfter);
  }

  internal void CompleteCache() => publication?.Complete();

  private void Apply(TranscriptMarkdownTailRevision revision) {
    completeSeen = revision.IsComplete;
    settled.BeginRevision(revision, TranscriptMessageBlock.Encode);
    if (revision.ReferenceRepairs is { } repairs)
      publication?.ApplyReferenceRepairs(repairs);
    if (revision.ReplacingSettledFrom is int firstOrder) publication?.ReplaceSuffix(firstOrder);
    if (revision.ListLayout is { } layout) {
      settled.Apply(layout);
      publication?.Apply(layout);
    }
    foreach (TranscriptMarkdownBlock raw in revision.Settled) {
      var block = TranscriptMarkdownFormatter.Stamp(raw);
      byte[] body = TranscriptMarkdownFormatter.Encode(block);
      settled.Add(new(block, body.Length));
      publication?.Add(block, body);
    }
    frontier = revision.Frontier.Count <= TranscriptProjectionReader.WindowBlocks ? revision.Frontier
        : revision.Frontier.TakeLast(TranscriptProjectionReader.WindowBlocks).ToArray();
  }

}
