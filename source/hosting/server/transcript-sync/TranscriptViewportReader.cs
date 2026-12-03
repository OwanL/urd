using System.Globalization;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

internal sealed class TranscriptViewportReader(UrdStore store, TranscriptProjectionReader projection) {
  internal async Task<TranscriptViewport> ReadAsync(Guid session, long revision, TranscriptWatchTarget target,
      TranscriptReadTiming? timing, CancellationToken cancellation) {
    TranscriptSourceAnchor? anchor = Resolve(session, revision, target);
    TranscriptBlockWindow window = await projection.ReadAsync(session, revision, anchor, timing, cancellation);
    var canonical = anchor is null ? TailAnchor(window) : CanonicalAnchor(window, anchor);
    return new(target, canonical, window, Neighbor(window, before: true), Neighbor(window, before: false));
  }

  private TranscriptSourceAnchor? Resolve(Guid session, long revision, TranscriptWatchTarget target) {
    if (target.Kind == "anchor") {
      if (target.Entry!.HistoryRevision != revision)
        throw new HistoryRevisionConflictException(target.Entry.HistoryRevision, revision);
      return target.SourceAnchor;
    }
    if (target.Kind is "before" or "after")
      return ReadCursor(target.Cursor!, revision, target.Kind == "before");
    if (target.Kind != "fraction")
      return null;

    return store.ReadTranscriptSyncFraction(session, revision, target.Fraction!.Value);
  }

  private static TranscriptWatchTarget CanonicalAnchor(TranscriptBlockWindow window, TranscriptSourceAnchor anchor) {
    TranscriptRowFacts row = window.Rows.FirstOrDefault(row => row.Entry.Entry == anchor.Entry)
        ?? throw new KeyNotFoundException("The sought entry is not covered by the viewport.");
    int offset = anchor.Utf8Offset;
    // Separators not represented by a layout block take the nearest visible point in this entry.
    int? visible = window.Blocks.Where(block => block.EntryOrder == row.EntryOrder && block.Kind == TranscriptProjectedKind.Markdown)
        .Select(block => (int?)Math.Clamp(offset, block.Markdown!.Source.Start, block.Markdown.Source.End))
        .MinBy(point => Math.Abs((long)point!.Value - offset));
    return ToTarget(anchor with { Utf8Offset = visible ?? offset });
  }

  private static TranscriptWatchTarget? TailAnchor(TranscriptBlockWindow window) {
    if (window.Rows.Count == 0)
      return null;
    TranscriptRowFacts row = window.Rows[^1];
    int offset = window.Blocks.LastOrDefault(block => block.EntryOrder == row.EntryOrder
        && block.Kind == TranscriptProjectedKind.Markdown)?.Markdown?.Source.End ?? 0;
    return ToTarget(new(row.Entry.Entry, offset, Before: true));
  }

  private string? Neighbor(TranscriptBlockWindow window, bool before) {
    if (!(before ? window.HasBefore : window.HasAfter))
      return null;
    if (window.Rows.Count == 0)
      return null;
    TranscriptRowFacts row = before ? window.Rows[0] : window.Rows[^1];
    var blocks = window.Blocks.Where(block => block.EntryOrder == row.EntryOrder && block.Kind == TranscriptProjectedKind.Markdown);
    var edge = (before ? blocks.FirstOrDefault() : blocks.LastOrDefault())?.Markdown;
    if (before && edge?.Source.Start > 0)
      return FormatCursor(new(row.Entry.Entry, edge.Source.Start, Before: true), before);

    // The indexed neighbor lookup also supplies a durable text extent for an after cursor.
    var nearby = store.ReadTranscriptSyncNeighbor(window.State.SessionId, row.Entry.Entry, before);
    if (!before && edge is not null && nearby is { Weight: var weight } && edge.Source.End < weight - 256)
      return FormatCursor(new(row.Entry.Entry, edge.Source.End), before);
    if (nearby?.Entry is not { } next)
      return null;
    int offset = before && next.Kind is TranscriptEntryKind.Text or TranscriptEntryKind.User
        ? (int)Math.Clamp(nearby.NeighborWeight - 256, 0, int.MaxValue) : 0;
    return FormatCursor(new(next, offset, Before: before), before);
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
