using System.Globalization;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

internal sealed class TranscriptViewportReader(UrdStore store, TranscriptProjectionReader projection) {
  private const string EntryNeighborPrefix = "n:";

  internal async Task<TranscriptViewportResult> ReadFoldedAsync(Guid session, long revision, TranscriptWatchTarget target,
      TranscriptFoldOptions folds, int maximumBlocks, bool retry, CancellationToken cancellation, int beforeBlocks = 0) {
    TranscriptProjectionTarget requested = ResolveFolded(target, revision);
    TranscriptWindowResult result = await projection.ReadWindowAsync(session, revision, requested, folds, maximumBlocks, cancellation, retry, beforeBlocks);
    if (result is TranscriptWindowResult.Deferred)
      return new(null, null);
    if (result is TranscriptWindowResult.Unavailable unavailable)
      return new(null, unavailable.Error);
    var window = ((TranscriptWindowResult.Ready)result).Window;
    TranscriptWatchTarget? canonical = null;
    if (target.IsTail)
      canonical = TailAnchor(window);
    else if (window.Projection.Anchor is { } anchor)
      canonical = CanonicalAnchor(window, anchor);
    return new(new(target, canonical, window, Neighbor(window, before: true), Neighbor(window, before: false)), null);
  }

  private static TranscriptProjectionTarget ResolveFolded(TranscriptWatchTarget target, long revision) {
    if (target.Kind == "anchor") {
      if (target.Entry!.HistoryRevision != revision)
        throw new HistoryRevisionConflictException(target.Entry.HistoryRevision, revision);
      return new(TranscriptProjectionTargetKind.Anchor, target.SourceAnchor);
    }
    if (target.Kind == "fraction")
      return new(TranscriptProjectionTargetKind.Fraction, Fraction: target.Fraction!.Value);
    if (target.Kind is "before" or "after") {
      bool before = target.Kind == "before";
      string cursor = target.Cursor!;
      if (cursor.StartsWith(EntryNeighborPrefix, StringComparison.Ordinal))
        return new(TranscriptProjectionTargetKind.Neighbor, ReadCursor(cursor[EntryNeighborPrefix.Length..], revision, before),
            Direction: before ? -1 : 1);
      return new(TranscriptProjectionTargetKind.Anchor, ReadCursor(cursor, revision, before));
    }
    return new(TranscriptProjectionTargetKind.Tail);
  }

  private static TranscriptWatchTarget CanonicalAnchor(TranscriptBlockWindow window, TranscriptSourceAnchor anchor) {
    TranscriptRowFacts row = window.Rows.FirstOrDefault(row => row.Entry.Entry == anchor.Entry)
        ?? throw new KeyNotFoundException("The sought entry is not covered by the viewport.");
    int offset = anchor.Utf8Offset;
    if (anchor.Before && offset == 0 && window.Blocks.Any(block => block.EntryOrder == row.EntryOrder
        && block.Kind == TranscriptBlockKind.WorkedFor))
      return ToTarget(anchor);
    // Separators not represented by a layout block take the nearest visible point in this entry.
    int? visible = window.Blocks.Where(block => block.EntryOrder == row.EntryOrder && block.Kind == TranscriptBlockKind.Markdown)
        .Select(block => (int?)Math.Clamp(offset, block.Markdown!.Source.Start, block.Markdown.Source.End))
        .MinBy(point => Math.Abs((long)point!.Value - offset));
    return ToTarget(anchor with { Utf8Offset = visible ?? offset });
  }

  private static TranscriptWatchTarget? TailAnchor(TranscriptBlockWindow window) {
    if (window.Rows.Count == 0)
      return null;
    TranscriptRowFacts row = window.Rows[^1];
    int offset = window.Blocks.LastOrDefault(block => block.EntryOrder == row.EntryOrder
        && block.Kind == TranscriptBlockKind.Markdown)?.Markdown?.Source.End ?? 0;
    return ToTarget(new(row.Entry.Entry, offset, Before: true));
  }

  private string? Neighbor(TranscriptBlockWindow window, bool before) {
    if (!(before ? window.HasBefore : window.HasAfter))
      return null;
    if (window.Rows.Count == 0)
      return null;
    TranscriptRowFacts row = before ? window.Rows[0] : window.Rows[^1];
    var blocks = window.Blocks.Where(block => block.EntryOrder == row.EntryOrder && block.Kind == TranscriptBlockKind.Markdown);
    var edge = (before ? blocks.FirstOrDefault() : blocks.LastOrDefault())?.Markdown;
    if (before && edge?.Source.Start > 0)
      return FormatCursor(new(row.Entry.Entry, edge.Source.Start, Before: true), before);
    if (before && edge is not null && row.Fold?.FirstOrder == row.EntryOrder
        && !window.Blocks.Any(block => block.EntryOrder == row.EntryOrder && block.Kind == TranscriptBlockKind.WorkedFor))
      return FormatCursor(new(row.Entry.Entry, 0, Before: true), before);

    if (!before && edge is not null && edge.Source.End < store.ReadTranscriptSyncSourceExtent(window.State.SessionId, row.Entry.Entry))
      return FormatCursor(new(row.Entry.Entry, edge.Source.End), before);
    // A projected entry neighbor is selected by projected rank, never raw rank: the
    // immediately adjacent raw entry may be hidden inside this very fold.
    return EntryNeighborPrefix + FormatCursor(new(row.Entry.Entry, 0, Before: before), before);
  }

  private static TranscriptWatchTarget ToTarget(TranscriptSourceAnchor anchor) =>
      new("anchor", anchor.Entry, anchor.Utf8Offset, anchor.Before);

  private static string FormatCursor(TranscriptSourceAnchor anchor, bool before) => string.Create(CultureInfo.InvariantCulture,
      $"{(before ? 0 : 1)}:{anchor.Entry.HistoryRevision}:{anchor.Entry.ExecutionId:N}:{anchor.Entry.EntryId:N}:{(int)anchor.Entry.Kind}:{anchor.Utf8Offset}");

  private static TranscriptSourceAnchor ReadCursor(string cursor, long revision, bool before) {
    string[] fields = cursor.Split(':');
    if (fields.Length != 6 || fields[0] != (before ? "0" : "1")
        || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long savedRevision)
        || !Guid.TryParseExact(fields[2], "N", out Guid execution) || execution == Guid.Empty
        || !Guid.TryParseExact(fields[3], "N", out Guid entry) || entry == Guid.Empty
        || !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out int kind)
        || !Enum.IsDefined((TranscriptEntryKind)kind)
        || !int.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out int offset))
      throw new ArgumentException("The transcript neighbor cursor is invalid.", nameof(cursor));
    if (savedRevision != revision)
      throw new HistoryRevisionConflictException(savedRevision, revision);
    return new(new(execution, entry, (TranscriptEntryKind)kind, revision), offset, Before: before);
  }
}

// Only a ready result has a viewport; a deferred result has no failure or coverage.
internal sealed record TranscriptViewportResult(TranscriptViewport? Viewport, TranscriptProjectionError? Error);
