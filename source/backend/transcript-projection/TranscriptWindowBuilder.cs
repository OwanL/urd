using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.ToolCallDisplay;

namespace Urd.Core.TranscriptProjection;

// Adds only contiguous blocks; a truncated entry never looks like the edge of the transcript.
internal sealed class TranscriptWindowBuilder(int maximumBlocks, int maximumMarkdownBytes) {
  private readonly LinkedList<TranscriptBlock> blocks = new();
  private int markdownBytes;
  private LinkedList<TranscriptProjectionEntry> Rows { get; } = new();
  internal bool HasBefore { get; private set; }
  internal bool HasAfter { get; private set; }
  internal int MaximumBlocks { get; set; } = maximumBlocks;
  internal int MaximumMarkdownBytes { get; set; } = maximumMarkdownBytes;
  internal int BlockCount => blocks.Count;
  internal bool IsFull => blocks.Count >= MaximumBlocks || markdownBytes >= MaximumMarkdownBytes;

  internal void AddTarget(TranscriptWindowEntry entry, bool fromTail, bool preferMarker = false) {
    if (fromTail)
      AddPrevious(entry);
    else {
      bool omitMarker = !preferMarker && MaximumBlocks == 1 && entry.Page.Blocks.Count > 0 && !entry.Page.HasBefore
          && entry.Row.Fold?.FirstOrder == entry.Row.Ordinal;
      HasBefore = entry.Page.HasBefore || omitMarker;
      AddNext(entry, omitMarker);
    }
  }

  internal void AddPrevious(TranscriptWindowEntry entry) {
    int prior = blocks.Count;
    HasBefore = !AddEntry(entry, reverse: true) || entry.Page.HasBefore;
    if (blocks.Count != prior && Rows.First?.Value.Ordinal != entry.Row.Ordinal)
      Rows.AddFirst(entry.Row);
  }

  internal void AddNext(TranscriptWindowEntry entry) => AddNext(entry, omitMarker: false);

  private void AddNext(TranscriptWindowEntry entry, bool omitMarker) {
    int prior = blocks.Count;
    HasAfter = !AddEntry(entry, reverse: false, omitMarker) || entry.Page.HasAfter;
    if (blocks.Count != prior)
      Rows.AddLast(entry.Row);
  }

  private bool AddEntry(TranscriptWindowEntry entry, bool reverse, bool omitMarker = false) {
    if (entry.Row.Collapsed)
      return AddMarker(entry.Row, reverse);
    IReadOnlyList<TranscriptMessageBlock> pieces = entry.Page.Blocks;
    bool hasMarker = !omitMarker && entry.Row.Fold?.FirstOrder == entry.Row.Ordinal && !entry.Page.HasBefore;
    if (hasMarker && !reverse && !AddMarker(entry.Row, reverse))
      return false;
    if (pieces.Count == 0)
      return AddRow(entry.Row, reverse) && (!hasMarker || !reverse || AddMarker(entry.Row, reverse));
    for (int offset = 0; offset < pieces.Count; offset++) {
      TranscriptMessageBlock piece = pieces[reverse ? pieces.Count - offset - 1 : offset];
      var host = piece.Block;
      var block = new TranscriptBlock(host.Id, entry.Row.Ordinal, TranscriptBlockKind.Markdown, host);
      if (!Add(block, piece.Bytes, reverse))
        return false;
    }
    return !hasMarker || !reverse || AddMarker(entry.Row, reverse);
  }

  private bool AddRow(TranscriptProjectionEntry row, bool reverse) {
    var kind = row.Entry.Entry.Kind switch {
      TranscriptEntryKind.User => TranscriptBlockKind.User,
      TranscriptEntryKind.Text => TranscriptBlockKind.Text,
      TranscriptEntryKind.Tool => TranscriptBlockKind.Tool,
      TranscriptEntryKind.ToolCompletion => TranscriptBlockKind.ToolCompletion,
      _ => TranscriptBlockKind.Compaction
    };
    return Add(new($"{row.Entry.Entry.EntryId:N}:row", row.Ordinal, kind), 0, reverse);
  }

  private bool AddMarker(TranscriptProjectionEntry row, bool reverse) =>
      Add(new($"{row.Entry.Entry.EntryId:N}:work", row.Ordinal, TranscriptBlockKind.WorkedFor), 0, reverse);

  private bool Add(TranscriptBlock block, int bytes, bool reverse) {
    if (blocks.Count >= MaximumBlocks || markdownBytes + bytes > MaximumMarkdownBytes)
      return false;
    if (reverse)
      blocks.AddFirst(block);
    else
      blocks.AddLast(block);
    markdownBytes += bytes;
    return true;
  }

  internal TranscriptImageKey[] ImageKeys() => blocks
      .Where(block => block.Markdown is not null)
      .SelectMany(block => block.Markdown!.Values
          .Where(value => value.Kind == MarkdownValueKind.ImageKey)
          .Select(value => new TranscriptImageKey(block.EntryOrder, value.Text)))
      .Distinct().ToArray();

  internal TranscriptBlockWindow Finish(TranscriptProjectionPlan plan,
      IReadOnlyDictionary<long, TranscriptManagedImage[]> images, bool pending) {
    TranscriptRowFacts[] rows = Rows.Select(row => new TranscriptRowFacts(row.Ordinal, row.Entry,
        ToolLabel(row, plan.WorkingDirectory), row.Child, row.Fold, images.GetValueOrDefault(row.Ordinal) ?? [],
        row.PrefixWeight, row.ProjectedWeight)).ToArray();
    long count = plan.Projection.State.EntryCount;
    return new(plan.State, TranscriptMessages.RepresentationVersion, blocks.ToArray(), rows,
        HasBefore || Rows.First?.Value.Rank > 0, HasAfter || Rows.Last?.Value.Rank < count - 1, plan.Projection, pending);
  }

  private static ToolCallLabel? ToolLabel(TranscriptProjectionEntry row, string? directory) {
    if (row.Child is { } child) {
      string title = child.Title ?? string.Concat("Subagent ", child.SessionId.ToString("N").AsSpan(0, 8));
      return ToolCallLabels.CreateLabel(ToolCallIcon.Generic, title, child.ModelId, null);
    }
    return row.Entry.Tool is { } tool ? ToolCallLabels.Create(tool.Name, tool.ArgumentsExcerpt, directory) : null;
  }
}
