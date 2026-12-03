using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

internal sealed record TranscriptWatchRequest(int Version, Guid Session, Guid RequestId, TranscriptWatchTarget Target,
    TranscriptResumeCursor? Resume = null, TranscriptBlockVersion[]? KnownBlocks = null,
    double? ViewportHeight = null, double? ViewportWidth = null, long? FoldGeneration = null, Guid[]? OpenWork = null, bool Timing = false) {
  internal const int CurrentVersion = 2;

  internal bool IsValid() => Version == CurrentVersion && Session != Guid.Empty && RequestId != Guid.Empty
      && Target is not null && Target.IsValid()
      && (Resume is null || (Resume.Epoch != Guid.Empty && Resume.HistoryRevision >= 0 && Resume.Sequence >= 0))
      && (KnownBlocks is null || (KnownBlocks.Length <= 96 && KnownBlocks.All(block => block is not null
          && block.Id is { Length: > 0 and <= 160 } && block.ContentStamp is { Length: > 0 and <= 160 })
          && KnownBlocks.Select(block => block.Id).Distinct(StringComparer.Ordinal).Count() == KnownBlocks.Length))
      && (OpenWork is null || (OpenWork.Length <= TranscriptFoldOptions.MaximumOpenExecutions
          && !OpenWork.Contains(Guid.Empty) && OpenWork.Distinct().Count() == OpenWork.Length))
      && ValidViewport(ViewportHeight) && ValidViewport(ViewportWidth) && FoldGeneration is not < 0;

  private static bool ValidViewport(double? size) => size is null || (double.IsFinite(size.Value) && size is > 0 and <= 32768);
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
