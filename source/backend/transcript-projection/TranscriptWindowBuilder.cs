using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.ToolCallDisplay;

namespace Urd.Core.TranscriptProjection;

// Adds only contiguous blocks; a truncated entry never looks like the edge of the transcript.
internal sealed class TranscriptWindowBuilder(int maximumBlocks, int maximumMarkdownBytes) {
  private readonly LinkedList<TranscriptProjectedBlock> blocks = new();
  private int markdownBytes;
  internal IEnumerable<TranscriptMarkdownBlock> Layout => blocks.Select(block => block.Markdown).OfType<TranscriptMarkdownBlock>();
  internal LinkedList<TranscriptProjectionEntry> Rows { get; } = new();
  internal bool HasBefore { get; private set; }
  internal bool HasAfter { get; private set; }
  internal bool IsFull => blocks.Count >= maximumBlocks || markdownBytes >= maximumMarkdownBytes;

  internal void AddTarget(TranscriptProjectedEntry entry, bool fromTail) {
    if (fromTail)
      AddPrevious(entry);
    else {
      HasBefore = entry.Page.HasBefore;
      AddNext(entry);
    }
  }

  internal void AddPrevious(TranscriptProjectedEntry entry) {
    int prior = blocks.Count;
    HasBefore = !AddEntry(entry, reverse: true) || entry.Page.HasBefore;
    if (blocks.Count != prior)
      Rows.AddFirst(entry.Row);
  }

  internal void AddNext(TranscriptProjectedEntry entry) {
    int prior = blocks.Count;
    HasAfter = !AddEntry(entry, reverse: false) || entry.Page.HasAfter;
    if (blocks.Count != prior)
      Rows.AddLast(entry.Row);
  }

  private bool AddEntry(TranscriptProjectedEntry entry, bool reverse) {
    if (entry.Row.Collapsed)
      return AddMarker(entry.Row, reverse);
    IReadOnlyList<TranscriptMessageBlock> pieces = entry.Page.Blocks;
    bool hasMarker = entry.Row.Fold?.FirstOrder == entry.Row.Ordinal && !entry.Page.HasBefore;
    if (hasMarker && !reverse && !AddMarker(entry.Row, reverse))
      return false;
    if (pieces.Count == 0)
      return AddRow(entry.Row, reverse) && (!hasMarker || !reverse || AddMarker(entry.Row, reverse));
    for (int offset = 0; offset < pieces.Count; offset++) {
      TranscriptMessageBlock piece = pieces[reverse ? pieces.Count - offset - 1 : offset];
      var host = piece.Block with { Order = piece.LayoutOrder!.Value };
      var block = new TranscriptProjectedBlock(host.Id, entry.Row.Ordinal, TranscriptProjectedKind.Markdown, host);
      if (!Add(block, piece.Bytes, reverse))
        return false;
    }
    return !hasMarker || !reverse || AddMarker(entry.Row, reverse);
  }

  private bool AddRow(TranscriptProjectionEntry row, bool reverse) {
    var kind = row.Entry.Entry.Kind switch {
      TranscriptEntryKind.User => TranscriptProjectedKind.User,
      TranscriptEntryKind.Text => TranscriptProjectedKind.Text,
      TranscriptEntryKind.Tool => TranscriptProjectedKind.Tool,
      TranscriptEntryKind.ToolCompletion => TranscriptProjectedKind.ToolCompletion,
      _ => TranscriptProjectedKind.Compaction
    };
    return Add(new($"{row.Entry.Entry.EntryId:N}:row", row.Ordinal, kind), 0, reverse);
  }

  private bool AddMarker(TranscriptProjectionEntry row, bool reverse) =>
      Add(new($"{row.Entry.Entry.EntryId:N}:work", row.Ordinal, TranscriptProjectedKind.WorkedFor), 0, reverse);

  private bool Add(TranscriptProjectedBlock block, int bytes, bool reverse) {
    if (blocks.Count == maximumBlocks || markdownBytes + bytes > maximumMarkdownBytes)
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
      IReadOnlyDictionary<long, TranscriptManagedImage[]> images, IReadOnlyDictionary<string, byte[]>? support) {
    TranscriptRowFacts[] rows = Rows.Select(row => new TranscriptRowFacts(row.Ordinal, row.Entry,
        ToolLabel(row, plan.WorkingDirectory), row.Child, row.Fold, images.GetValueOrDefault(row.Ordinal) ?? [])).ToArray();
    long count = plan.Projection?.State.EntryCount ?? plan.State.EntryCount;
    var layout = blocks.Select(block => block.Markdown is { LocalSupport: not null } host
        ? block with { Markdown = host with { LocalSupport = null } } : block).ToArray();
    return new(plan.State, TranscriptMarkdownFormatter.RepresentationVersion, layout, rows,
        HasBefore || Rows.First?.Value.Rank > 0, HasAfter || Rows.Last?.Value.Rank < count - 1, plan.Projection, support);
  }

  private static ToolCallLabel? ToolLabel(TranscriptProjectionEntry row, string? directory) {
    if (row.Child is { } child) {
      string title = child.Title ?? string.Concat("Subagent ", child.SessionId.ToString("N").AsSpan(0, 8));
      return ToolCallLabels.CreateLabel(ToolCallIcon.Generic, title, child.ModelId, null);
    }
    return row.Entry.Tool is { } tool ? ToolCallLabels.Create(tool.Name, tool.ArgumentsExcerpt, directory) : null;
  }
}
