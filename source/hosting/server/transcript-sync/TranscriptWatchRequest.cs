using System.Globalization;
using System.Text.Json.Serialization;
using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TranscriptWatchRequest(int Version, Guid Session = default, Guid RequestId = default,
    TranscriptWatchTarget? Target = null, double? ViewportHeight = null, double? ViewportWidth = null,
    long? FoldGeneration = null, Guid[]? OpenWork = null, TranscriptRetainedBoard[]? RetainedBoards = null,
    long Command = 0, bool Retry = false,
    TranscriptRetainedBlocks? RetainedBlocks = null, Guid? Root = null, TranscriptWatchCoverage? Coverage = null,
    bool RowSplices = false) {
  internal const int CurrentVersion = 4;
  internal bool ClearsWatch => Target is null && Session == Guid.Empty && RequestId == Guid.Empty;

  internal bool IsValid() {
    if (Version != CurrentVersion || Command is not (> 0 and <= 9_007_199_254_740_991))
      return false;
    return ClearsWatch ? !RowSplices && RetainedBoards is null && OpenWork is null && FoldGeneration is null
        && ViewportHeight is null && ViewportWidth is null && !Retry && RetainedBlocks is null && Root is null && Coverage is null
        : ValidWatch() && (RetainedBlocks is null || RetainedBlocks.IsValid());
  }

  private bool ValidWatch() => Session != Guid.Empty && RequestId != Guid.Empty && Root != Guid.Empty
      && Target is not null && Target.IsValid()
      && (OpenWork is null || (OpenWork.Length <= TranscriptFoldOptions.MaximumOpenExecutions
          && !OpenWork.Contains(Guid.Empty) && OpenWork.Distinct().Count() == OpenWork.Length))
      && (RetainedBoards is null || (RetainedBoards.Length <= 2 && RetainedBoards.All(board => board is not null && board.IsValid())
          && RetainedBoards.Select(board => board.Session).Distinct().Count() == RetainedBoards.Length))
      && ValidViewport(ViewportHeight) && ValidViewport(ViewportWidth) && FoldGeneration is not < 0
      && (Coverage is null || Coverage.IsValid());

  private static bool ValidViewport(double? size) => size is null || (double.IsFinite(size.Value) && size is > 0 and <= 32768);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TranscriptWatchCoverage([property: JsonRequired] int MaximumBlocks, [property: JsonRequired] int BeforeBlocks) {
  internal bool IsValid() => MaximumBlocks is > 0 and <= TranscriptProjectionReader.MaximumWindowBlocks
      && BeforeBlocks >= 0 && BeforeBlocks < MaximumBlocks;
}

// Older v4 clients may still offer block versions. Validate the input but always send bodies.
internal sealed record TranscriptRetainedBlocks(long HistoryRevision, int FormatterVersion, TranscriptBlockVersion[] Blocks) {
  internal bool IsValid() => HistoryRevision >= 0 && FormatterVersion > 0
      && Blocks is { Length: > 0 } && ValidVersions(Blocks);

  private static bool ValidVersions(TranscriptBlockVersion[] blocks) =>
      blocks.Length <= 96 && blocks.All(block => block is not null
          && block.Id is { Length: > 0 and <= 160 } && block.ContentStamp is { Length: > 0 and <= 160 })
      && blocks.Select(block => block.Id).Distinct(StringComparer.Ordinal).Count() == blocks.Length;
}

// Authorize the boards already on screen while the replacement is being resolved.
internal sealed record TranscriptRetainedBoard(Guid Session, long HistoryRevision, long[] Ordinals, Guid? Root = null) {
  internal bool IsValid() => Session != Guid.Empty && Root != Guid.Empty && HistoryRevision >= 0
      && Ordinals is { Length: <= 192 } && Ordinals.All(ordinal => ordinal > 0)
      && Ordinals.Distinct().Count() == Ordinals.Length;
}

internal sealed record TranscriptWatchTarget(string Kind, TranscriptEntryRef? Entry = null,
    int? Utf8Offset = null, bool? Before = null, double? Fraction = null, string? Cursor = null) {
  private const string EntryNeighborPrefix = "n:";
  internal static TranscriptWatchTarget Tail { get; } = new("tail");
  internal bool IsTail => Kind == "tail";

  internal bool IsValid() => Kind switch {
    "tail" => Entry is null && Utf8Offset is null && Before is null && Fraction is null && Cursor is null,
    "anchor" => Entry is { HistoryRevision: >= 0 } && Entry.ExecutionId != Guid.Empty && Entry.EntryId != Guid.Empty
        && Enum.IsDefined(Entry.Kind) && Utf8Offset is >= 0 && Fraction is null && Cursor is null,
    "fraction" => Fraction is >= 0 and <= 1 && Entry is null && Utf8Offset is null && Before is null && Cursor is null,
    "before" or "after" => Cursor is { Length: > 0 and <= 160 } && Entry is null && Utf8Offset is null
        && Before is null && Fraction is null,
    _ => false
  };

  internal TranscriptProjectionTarget Read(long revision) {
    if (Kind == "anchor") {
      if (Entry!.HistoryRevision != revision)
        throw new HistoryRevisionConflictException(Entry.HistoryRevision, revision);
      return new(TranscriptProjectionTargetKind.Anchor, new(Entry, Utf8Offset!.Value, Before == true));
    }
    if (Kind == "fraction")
      return new(TranscriptProjectionTargetKind.Fraction, Fraction: Fraction!.Value);
    if (Kind is "before" or "after")
      return ReadCursor(Cursor!, revision, before: Kind == "before");
    return new(TranscriptProjectionTargetKind.Tail);
  }

  internal static TranscriptWatchTarget? FromAnchor(TranscriptSourceAnchor? anchor) => anchor is null ? null
      : new("anchor", anchor.Entry, anchor.Utf8Offset, anchor.Before);

  internal static string? FormatCursor(TranscriptWindowNeighbor? neighbor) {
    if (neighbor is null)
      return null;
    var anchor = neighbor.Source;
    string prefix = neighbor.AdjacentEntry ? EntryNeighborPrefix : "";
    return string.Create(CultureInfo.InvariantCulture,
        $"{prefix}{(anchor.Before ? 0 : 1)}:{anchor.Entry.HistoryRevision}:{anchor.Entry.ExecutionId:N}:{anchor.Entry.EntryId:N}:{(int)anchor.Entry.Kind}:{anchor.Utf8Offset}");
  }

  private static TranscriptProjectionTarget ReadCursor(string cursor, long revision, bool before) {
    bool adjacent = cursor.StartsWith(EntryNeighborPrefix, StringComparison.Ordinal);
    string[] fields = (adjacent ? cursor[EntryNeighborPrefix.Length..] : cursor).Split(':');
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
    var anchor = new TranscriptSourceAnchor(new(execution, entry, (TranscriptEntryKind)kind, revision), offset, Before: before);
    int direction = before ? -1 : 1;
    return adjacent ? new(TranscriptProjectionTargetKind.Neighbor, anchor, Direction: direction)
        : new(TranscriptProjectionTargetKind.Anchor, anchor);
  }
}
