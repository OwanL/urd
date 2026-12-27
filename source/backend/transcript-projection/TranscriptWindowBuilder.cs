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
      IReadOnlyDictionary<long, TranscriptManagedImage[]> images, bool pending, bool tail) {
    TranscriptRowFacts[] rows = Rows.Select(row => new TranscriptRowFacts(row.Ordinal, row.Entry,
        ToolLabel(row, plan.WorkingDirectory), row.Child, row.Fold, images.GetValueOrDefault(row.Ordinal) ?? [],
        row.PrefixWeight, row.ProjectedWeight, row.PreparationInWork)).ToArray();
    long count = plan.Projection.State.EntryCount;
    bool before = HasBefore || Rows.First?.Value.Rank > 0;
    bool after = HasAfter || Rows.Last?.Value.Rank < count - 1;
    return new(plan.State, TranscriptProjectionReader.FormatterVersion, blocks.ToArray(), rows, before, after,
        plan.Projection, pending, tail ? TailAnchor() : VisibleAnchor(plan.SourceAnchor),
        before ? Neighbor(Rows.First?.Value, before: true) : null, after ? Neighbor(Rows.Last?.Value, before: false) : null);
  }

  private TranscriptSourceAnchor? TailAnchor() => Rows.Last?.Value is { } row
      ? new(row.Entry.Entry, Markdown(row.Ordinal).LastOrDefault()?.Source.End ?? 0, Before: true) : null;

  private TranscriptSourceAnchor? VisibleAnchor(TranscriptSourceAnchor? anchor) {
    if (anchor is null)
      return null;
    var row = Rows.FirstOrDefault(row => row.Entry.Entry == anchor.Entry)
        ?? throw new KeyNotFoundException("The sought entry is not covered by the viewport.");
    int offset = anchor.Utf8Offset;
    if (anchor.Before && offset == 0 && HasMarker(row.Ordinal))
      return anchor;
    // Separators not represented by a layout block take the nearest visible point in this entry.
    int? visible = Markdown(row.Ordinal).Select(block => (int?)Math.Clamp(offset, block.Source.Start, block.Source.End))
        .MinBy(point => Math.Abs((long)point!.Value - offset));
    return anchor with { Utf8Offset = visible ?? offset };
  }

  private TranscriptWindowNeighbor? Neighbor(TranscriptProjectionEntry? row, bool before) {
    if (row is null)
      return null;
    var markdown = Markdown(row.Ordinal);
    var edge = before ? markdown.FirstOrDefault() : markdown.LastOrDefault();
    if (before && edge is not null && (edge.Source.Start > 0
        || (row.Fold?.FirstOrder == row.Ordinal && !HasMarker(row.Ordinal))))
      return new(new(row.Entry.Entry, edge.Source.Start, Before: true));
    if (!before && edge is not null && edge.Source.End < row.SourceBytes)
      return new(new(row.Entry.Entry, edge.Source.End));
    // The adjacent raw entry may be hidden inside this fold. Resolve by projected rank.
    return new(new(row.Entry.Entry, 0, Before: before), AdjacentEntry: true);
  }

  private IEnumerable<TranscriptMarkdownBlock> Markdown(long ordinal) => blocks
      .Where(block => block.EntryOrder == ordinal && block.Kind == TranscriptBlockKind.Markdown)
      .Select(block => block.Markdown!);

  private bool HasMarker(long ordinal) => blocks.Any(block => block.EntryOrder == ordinal && block.Kind == TranscriptBlockKind.WorkedFor);

  private static ToolCallLabel? ToolLabel(TranscriptProjectionEntry row, string? directory) {
    if (row.Child is { } child) {
      string title = child.Title ?? string.Concat("Subagent ", child.SessionId.ToString("N").AsSpan(0, 8));
      return ToolCallLabels.CreateLabel(ToolCallIcon.Generic, title, child.ModelId, null);
    }
    if (row.Entry.Tool?.Name == "ask_user")
      return row.QuestionChoice is { } choice
          ? new(ToolCallIcon.AskUser, "You chose", ToolCallLabelText.OneLine(choice, 240), null)
          : new(ToolCallIcon.AskUser, "Question", null, null);
    return row.Entry.Tool is { } tool ? ToolCallLabels.Create(tool.Name, tool.ArgumentsExcerpt, directory) : null;
  }
}
