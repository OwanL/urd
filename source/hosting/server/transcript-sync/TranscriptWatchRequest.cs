using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

internal sealed record TranscriptWatchRequest(int Version, Guid Session = default, Guid RequestId = default,
    TranscriptWatchTarget? Target = null, TranscriptResumeCursor? Resume = null, TranscriptBlockVersion[]? KnownBlocks = null,
    double? ViewportHeight = null, double? ViewportWidth = null, long? FoldGeneration = null, Guid[]? OpenWork = null, bool Timing = false,
    bool RetryExact = false, TranscriptRetainedBoard[]? RetainedBoards = null, long? Command = null, bool Retry = false,
    TranscriptRetainedBlocks? RetainedBlocks = null) {
  internal const int CurrentVersion = 3;

  internal const int SimpleVersion = 4;
  internal bool IsSimple => Version == SimpleVersion;
  internal bool ClearsSimple => IsSimple && Target is null && Session == Guid.Empty && RequestId == Guid.Empty;

  internal bool IsValid() {
    if (!IsSimple)
      return Version == CurrentVersion && RetainedBlocks is null && ValidWatch();
    if (Command is not (> 0 and <= 9_007_199_254_740_991) || Resume is not null || KnownBlocks is not null || Timing || RetryExact)
      return false;
    return ClearsSimple ? RetainedBoards is null && OpenWork is null && FoldGeneration is null
        && ViewportHeight is null && ViewportWidth is null && !Retry && RetainedBlocks is null
        : ValidWatch() && (RetainedBlocks is null || RetainedBlocks.IsValid());
  }

  private bool ValidWatch() => Session != Guid.Empty && RequestId != Guid.Empty && Target is not null && Target.IsValid()
      && (Resume is null || (Resume.Epoch != Guid.Empty && Resume.HistoryRevision >= 0 && Resume.Sequence >= 0))
      && (KnownBlocks is null || TranscriptRetainedBlocks.ValidVersions(KnownBlocks))
      && (OpenWork is null || (OpenWork.Length <= TranscriptFoldOptions.MaximumOpenExecutions
          && !OpenWork.Contains(Guid.Empty) && OpenWork.Distinct().Count() == OpenWork.Length))
      && (RetainedBoards is null || (RetainedBoards.Length <= 2 && RetainedBoards.All(board => board is not null && board.IsValid())
          && RetainedBoards.Select(board => board.Session).Distinct().Count() == RetainedBoards.Length))
      && ValidViewport(ViewportHeight) && ValidViewport(ViewportWidth) && FoldGeneration is not < 0;

  private static bool ValidViewport(double? size) => size is null || (double.IsFinite(size.Value) && size is > 0 and <= 32768);
}

// A bandwidth hint for the freshly projected board, never a grant or a cursor.
internal sealed record TranscriptRetainedBlocks(long HistoryRevision, int FormatterVersion, TranscriptBlockVersion[] Blocks) {
  internal bool IsValid() => HistoryRevision >= 0 && FormatterVersion > 0
      && Blocks is { Length: > 0 } && ValidVersions(Blocks);

  internal static bool ValidVersions(TranscriptBlockVersion[] blocks) =>
      blocks.Length <= 96 && blocks.All(block => block is not null
          && block.Id is { Length: > 0 and <= 160 } && block.ContentStamp is { Length: > 0 and <= 160 })
      && blocks.Select(block => block.Id).Distinct(StringComparer.Ordinal).Count() == blocks.Length;
}

// Authorize the boards already on screen while the replacement is being resolved.
internal sealed record TranscriptRetainedBoard(Guid Session, long HistoryRevision, long[] Ordinals) {
  internal bool IsValid() => Session != Guid.Empty && HistoryRevision >= 0
      && Ordinals is { Length: <= 96 } && Ordinals.All(ordinal => ordinal > 0)
      && Ordinals.Distinct().Count() == Ordinals.Length;
}

internal sealed record TranscriptResumeCursor(Guid Epoch, long HistoryRevision, long Sequence);

internal sealed record TranscriptWatchTarget(string Kind, TranscriptEntryRef? Entry = null,
    int? Utf8Offset = null, bool? Before = null, double? Fraction = null, string? Cursor = null) {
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

  internal TranscriptSourceAnchor? SourceAnchor => Kind == "anchor" ? new(Entry!, Utf8Offset!.Value, Before == true) : null;
}
