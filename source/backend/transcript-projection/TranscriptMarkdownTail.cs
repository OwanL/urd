using System.Text;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// One instance consumes a single committed append-only source identity. The
// caller serializes Apply and keeps any settled blocks it needs for publication.
internal sealed class TranscriptMarkdownTail(TranscriptMarkdownIdentity identity, bool localImages = true,
    bool stamp = true, bool deferUnprovedSettlement = false, TranscriptSupportCapture? capture = null) {
  internal const int MaximumRetainedSourceBytes = 64 * 1024;
  static readonly Encoding Utf8 = new UTF8Encoding(false, true);
  readonly TranscriptMarkdownReferences references = new(identity, localImages, stamp, deferUnprovedSettlement, capture);
  string source = "";
  int sourceOffset;
  int firstOrder;
  TranscriptMarkdownFenceCheckpoint? fence;
  TranscriptMarkdownTableCheckpoint? table;
  TranscriptMarkdownContainerCheckpoint? container;
  TranscriptMarkdownHtmlCheckpoint? html;
  TranscriptMarkdownParagraphCheckpoint? paragraph;
  OpenList? openList;
  long revision;
  bool complete;

  internal int SourceUtf8Bytes { get; private set; }
  internal int SettledSeekThrough => complete ? SourceUtf8Bytes : Math.Min(sourceOffset, fence?.SeekBarrier ?? int.MaxValue);

  // A committed append may split line endings but must start/end on Unicode
  // scalar boundaries. An edited or replaced message needs a new instance.
  internal TranscriptMarkdownTailRevision Apply(int expectedUtf8Offset, string text, bool complete = false,
      CancellationToken cancellation = default) => Apply(expectedUtf8Offset, text, complete, null, cancellation);

  internal TranscriptMarkdownTailRevision Apply(int expectedUtf8Offset, string text, bool complete,
      Func<int, int, string>? readRange, CancellationToken cancellation = default) {
    if (this.complete)
      throw new InvalidOperationException("The Markdown tail is complete.");
    if (expectedUtf8Offset != SourceUtf8Bytes)
      throw new ArgumentOutOfRangeException(nameof(expectedUtf8Offset), "Expected the next committed UTF-8 byte offset.");
    ArgumentNullException.ThrowIfNull(text);
    cancellation.ThrowIfCancellationRequested();
    var addedBytes = Utf8.GetByteCount(text);
    var extent = checked(SourceUtf8Bytes + addedBytes);
    var original = string.Concat(source, text);
    int originalOffset = sourceOffset;
    int originalOrder = firstOrder;
    long formattedBytes = 0;
    using var definitions = references.BeginParse();
    using var referenceWork = deferUnprovedSettlement ? new TranscriptMarkdownReferenceParseBudget().Enter() : (MarkdownReferenceWorkScope?)null;
    var forced = new List<TranscriptMarkdownBlock>();
    var input = paragraph is { Replaying: true } ? original : CutParagraph(original, forced, ref formattedBytes, cancellation);
    var (resumed, replacing, repair) = PrepareParagraph(ref input, original, originalOffset, originalOrder,
        extent, forced, readRange, ref formattedBytes, cancellation);
    var syntheticBytes = fence?.SyntheticBytes ?? table?.SyntheticBytes ?? container?.SyntheticBytes ?? html?.SyntheticBytes ?? 0;
    var data = resumed ?? fence?.Parse(input, localImages, sourceOffset, extent)
        ?? table?.Parse(input, localImages, sourceOffset, extent)
        ?? container?.Parse(input, localImages, sourceOffset, extent)
        ?? html?.Parse(input, sourceOffset, extent, localImages, cancellation)
        ?? MarkdownParser.ParseProjection(input, localImages, cancellation);
    var dataOffset = syntheticBytes == 0 ? sourceOffset : 0;
    bool tracksReferences = readRange is not null && syntheticBytes == 0 && paragraph is null && repair is null;
    int barrier = input.Length;
    int barrierOffset = syntheticBytes == 0 ? 0 : sourceOffset;
    if (!complete || deferUnprovedSettlement)
      barrier = tracksReferences ? TranscriptMarkdownReferences.FindBarrier(input, data)
          : TranscriptMarkdownReferenceGate.FindBarrier(input, data, barrierOffset);
    // Storage reads ≤16 KiB chunks. Yield before slicing or repairing old
    // dependents if this unproved suffix has outgrown the retained-source budget.
    if (deferUnprovedSettlement && barrier < input.Length
        && Utf8.GetByteCount(input.AsSpan(barrier)) > MaximumRetainedSourceBytes)
      throw new TranscriptSettlementRebuildException();
    var referenceRepairs = readRange is null ? null : references.Observe(data.References, readRange, ref formattedBytes, cancellation);
    int reflow = referenceRepairs?.Sum(item => item.Delta) ?? 0;
    if (reflow != 0) {
      ShiftSettledOrders(forced, reflow);
      replacing += reflow;
      if (repair is { } held)
        repair = held with { Checkpoint = held.Checkpoint with { FirstOrder = checked(held.Checkpoint.FirstOrder + reflow) } };
    }
    var layout = ObserveListLayout(data, dataOffset);
    var blocks = Slice(data, dataOffset, firstOrder, cancellation).ToArray();
    formattedBytes += extent - sourceOffset + (long)syntheticBytes;
    var count = complete ? blocks.Length : 0;
    var retained = complete ? "" : input;
    if (!complete) {
      var cut = FindCut(input, data, dataOffset, blocks, barrier);
      int throughBytes = Utf8.GetByteCount(input.AsSpan(0, cut.Chars));
      if (cut.Count > 0 && (!tracksReferences || TranscriptMarkdownReferences.CanCommit(data, throughBytes))) {
        count = cut.Count;
        if (tracksReferences) references.Commit(data, sourceOffset, throughBytes, blocks.AsSpan(0, count));
        retained = input[cut.Chars..];
        (fence, table, container, html) = (cut.Fence, cut.Table, cut.Container, cut.Html);
        paragraph = null;
        TrackList(data, dataOffset);
      } else if (repair is { } provisional) {
        // A partial underline or delimiter can still reverse the flip. Keep
        // just the existing suffix; reread the affected range if it changes.
        retained = provisional.Tail;
        paragraph = provisional.Checkpoint with { Replaying = true };
      }
    }
    var retainedBytes = ReferenceEquals(retained, input) ? extent - sourceOffset : Utf8.GetByteCount(retained);
    // A syntactically valid open construct can still lack a restart seam.
    if (deferUnprovedSettlement && retainedBytes > MaximumRetainedSourceBytes)
      throw new TranscriptSettlementRebuildException();
    source = retained;
    sourceOffset = extent - retainedBytes;
    firstOrder = checked(firstOrder + count);
    SourceUtf8Bytes = extent;
    this.complete = complete;
    var settled = forced.Count == 0 ? blocks[..count] : [.. forced, .. blocks.AsSpan(0, count)];
    return new(++revision, extent, complete, settled, blocks[count..],
      new(addedBytes, formattedBytes, retainedBytes), layout,
      complete ? null : Earlier(paragraph?.FirstOrder ?? openList?.FirstOrder, references.FirstProvisionalOrder), replacing,
      complete ? null : paragraph?.FirstOrder, referenceRepairs);
  }

  void ShiftSettledOrders(List<TranscriptMarkdownBlock> forced, int delta) {
    firstOrder = checked(firstOrder + delta);
    if (paragraph is { } prose) paragraph = prose with { FirstOrder = checked(prose.FirstOrder + delta) };
    if (openList is { } list) openList = list with { FirstOrder = checked(list.FirstOrder + delta) };
    for (int i = 0; i < forced.Count; i++) forced[i] = forced[i] with { Order = checked(forced[i].Order + delta) };
  }

  static int? Earlier(int? first, int? second) => first is int a && second is int b ? Math.Min(a, b) : first ?? second;

  (MarkdownRenderData? Data, int? Replacing, ParagraphRepair? Repair) PrepareParagraph(ref string input, string original,
      int originalOffset, int originalOrder, int extent, List<TranscriptMarkdownBlock> forced, Func<int, int, string>? readRange,
      ref long formattedBytes, CancellationToken cancellation) {
    if (paragraph is not { } checkpoint) return default;
    var resumed = checkpoint.ParseResumed(input, localImages, cancellation);
    formattedBytes += extent - sourceOffset + (long)checkpoint.Prefix.Length;
    bool needsRepair = checkpoint.NeedsRepair(input, resumed);
    if (!needsRepair && !checkpoint.Replaying) {
      // Apply counts the real suffix when slicing this parse.
      formattedBytes -= extent - sourceOffset;
      return (checkpoint.RemovePrefix(resumed, sourceOffset), null, null);
    }
    // A late structural flip can make a small suffix depend on megabytes of settled source.
    if (deferUnprovedSettlement && extent - checkpoint.Start > MaximumRetainedSourceBytes)
      throw new TranscriptSettlementRebuildException();

    var repair = new ParagraphRepair(checkpoint, input);
    int? replacing = checkpoint.FirstOrder < originalOrder ? checkpoint.FirstOrder : null;
    var replay = checkpoint.Start >= originalOffset ? "" : (readRange ?? throw new InvalidOperationException(
        "Reinterpreting a settled paragraph requires access to the committed source."))(checkpoint.Start, originalOffset);
    int skip = checkpoint.Start > originalOffset
        ? TranscriptMarkdownTailCheckpoint.CharacterOffset(original, checkpoint.Start - originalOffset) : 0;
    input = string.Concat(replay, original.AsSpan(skip));
    sourceOffset = checkpoint.Start;
    firstOrder = checkpoint.FirstOrder;
    int preserve = Math.Max(0, checkpoint.FirstOrder - originalOrder);
    forced.RemoveRange(preserve, forced.Count - preserve);
    paragraph = null;
    if (needsRepair) return (ReparseQuotes(input, checkpoint, sourceOffset, cancellation), replacing, repair);

    // The previously published shape was provisional, e.g. `=` became `=x`.
    // Recreate the same cuts from their original source anchor.
    string restoredSource = input;
    input = CutParagraph(input, forced, ref formattedBytes, cancellation, checkpoint.InheritedQuotes);
    if (paragraph is not { } restored)
      return (ReparseQuotes(input, checkpoint, sourceOffset, cancellation), replacing, null);
    var restoredData = restored.ParseResumed(input, localImages, cancellation);
    formattedBytes += restored.Prefix.Length;
    if (!restored.NeedsRepair(input, restoredData))
      return (restored.RemovePrefix(restoredData, sourceOffset), replacing, null);
    // A single append can undo one flip and introduce another. The parser
    // checks the full affected source before publishing either shape.
    input = restoredSource;
    sourceOffset = checkpoint.Start;
    firstOrder = checkpoint.FirstOrder;
    forced.RemoveRange(preserve, forced.Count - preserve);
    paragraph = null;
    return (ReparseQuotes(input, checkpoint, sourceOffset, cancellation), replacing, repair);
  }

  MarkdownRenderData? ReparseQuotes(string input, TranscriptMarkdownParagraphCheckpoint checkpoint,
      int offset, CancellationToken cancellation) => checkpoint.InheritedQuotes is not { } origins ? null
      : TranscriptMarkdownParagraphCheckpoint.RestoreQuotes(MarkdownParser.ParseProjection(input, localImages, cancellation), origins, offset);

  string CutParagraph(string input, List<TranscriptMarkdownBlock> forced, ref long formattedBytes,
      CancellationToken cancellation, int[]? inheritedQuotes = null) {
    inheritedQuotes ??= container?.QuoteOrigins();
    if (fence is not null || table is not null || (container is not null && inheritedQuotes is null) || html is not null)
      return input;
    int consumed = 0, at = 0;
    var candidate = paragraph;
    var candidateQuotes = inheritedQuotes;
    for (var boundary = TranscriptMarkdownParagraphCheckpoint.FindBoundary(input, at); boundary.Chars > 0;
        boundary = TranscriptMarkdownParagraphCheckpoint.FindBoundary(input, at)) {
      var (chars, bytes, probe) = boundary;
      if (candidate is null && TranscriptMarkdownHtmlCheckpoint.CouldBeUnprovedOpener(input.AsSpan(at, probe))) break;
      var prefixBytes = Utf8.GetByteCount(input.AsSpan(consumed, at - consumed));
      formattedBytes += Utf8.GetByteCount(input.AsSpan(at, probe)) + (long)(candidate?.Prefix.Length ?? 0);
      (MarkdownRenderData? Data, TranscriptMarkdownParagraphCheckpoint? Checkpoint,
          TranscriptMarkdownParagraphCheckpoint.FollowingParagraph Following) fragment;
      try {
        fragment = TranscriptMarkdownParagraphCheckpoint.ParseFragment(input, at, chars, probe,
            candidate, candidateQuotes, sourceOffset + prefixBytes, firstOrder, localImages, cancellation);
      } catch (MarkdownAncestryLimitException) when (deferUnprovedSettlement) {
        // This artificial EOF can produce deeper inline ancestry than the complete
        // document. It proves no checkpoint; the exact rebuild keeps its own guard.
        throw new TranscriptSettlementRebuildException();
      }
      if (fragment.Following.Start > 0 && at == consumed) {
        at += fragment.Following.Start;
        candidate = null;
        candidateQuotes = fragment.Following.Quotes;
        continue;
      }
      if (fragment.Data is not { } data || fragment.Checkpoint is not { } checkpoint) break;
      if (at > consumed) {
        var before = input[consumed..at];
        var preceding = paragraph is { } previous
            ? previous.RemovePrefix(previous.ParseResumed(before, localImages, cancellation), sourceOffset)
            : TranscriptMarkdownParagraphCheckpoint.RestoreQuotes(
                MarkdownParser.ParseProjection(before, localImages, cancellation), inheritedQuotes, sourceOffset);
        preceding = TranscriptMarkdownParagraphCheckpoint.KeepQuotesOpen(preceding, candidateQuotes, sourceOffset);
        AddForced(forced, preceding, cancellation);
        sourceOffset += prefixBytes;
        formattedBytes += prefixBytes + (long)(paragraph?.Prefix.Length ?? 0);
        checkpoint = checkpoint with { FirstOrder = firstOrder };
      }
      formattedBytes += bytes + (long)(candidate?.Prefix.Length ?? 0);
      AddForced(forced, data, cancellation);
      paragraph = candidate = checkpoint.Advance(input.AsSpan(at, chars));
      container = null;
      sourceOffset += bytes;
      consumed = at += chars;
    }
    return input[consumed..];
  }

  void AddForced(List<TranscriptMarkdownBlock> forced, MarkdownRenderData data, CancellationToken cancellation) {
    foreach (var block in Slice(data, sourceOffset, firstOrder, cancellation)) {
      forced.Add(block);
      firstOrder++;
    }
  }

  IEnumerable<TranscriptMarkdownBlock> Slice(MarkdownRenderData data, int offset, int order, CancellationToken cancellation) =>
      TranscriptMarkdownFormatter.SliceData(data, identity, offset, order, capture, cancellation)
        .Select(block => stamp ? TranscriptMarkdownFormatter.Stamp(block) : block);

  TranscriptMarkdownListLayout? ObserveListLayout(MarkdownRenderData data, int dataOffset) {
    if (openList is not { } list) return null;
    var loose = IsLoose(data, dataOffset, list.Start);
    if (loose == list.Loose) return null;
    openList = list with { Loose = loose };
    return new(list.Start, list.FirstOrder, firstOrder, loose);
  }

  void TrackList(MarkdownRenderData data, int dataOffset) {
    if (container?.ProvisionalListStart is not int start) {
      openList = null;
    } else if (openList is not { } list || list.Start != start) {
      openList = new(start, firstOrder, IsLoose(data, dataOffset, start));
    }
  }

  static bool IsLoose(MarkdownRenderData data, int dataOffset, int start) {
    foreach (var context in data.Contexts)
      if (context.Kind == MarkdownElementKind.List && context.Source.Start + dataOffset == start) return context.Loose;
    throw new InvalidOperationException("A resumed Markdown list must preserve its origin.");
  }

  Cut FindCut(string input, MarkdownRenderData data, int dataOffset, TranscriptMarkdownBlock[] blocks, int barrier) {
    if (html is not null) return HtmlCut(html, input, data, dataOffset, blocks, barrier);
    if (paragraph is { } prose) return CloseParagraph(prose, input, data, blocks, barrier);
    Cut result = default;
    if (fence is null && table is null && container is null) {
      var root = TranscriptMarkdownTailCheckpoint.Find(input, sourceOffset, data, blocks, barrier);
      result = new(root.Count, root.Cut);
      if (TranscriptMarkdownHtmlCheckpoint.Find(input, sourceOffset, data) is { } literal)
        result = Later(result, HtmlCut(literal, input, data, dataOffset, blocks, barrier));
    }
    if (table is null && container is null && (fence ?? TranscriptMarkdownFenceCheckpoint.Find(input, sourceOffset, data)) is { } code)
      result = Later(result, FenceCut(code, input, data, dataOffset, blocks, barrier));
    if (fence is null && container is null && (table ?? TranscriptMarkdownTableCheckpoint.Find(input, sourceOffset, data)) is { } rows)
      result = Later(result, TableCut(rows, input, data, dataOffset, blocks, barrier));
    if (fence is null && table is null && (container ?? TranscriptMarkdownContainerCheckpoint.Find(input, sourceOffset, data)) is { } group)
      result = Later(result, ContainerCut(group, input, data, dataOffset, blocks, barrier));
    return result;
  }

  Cut CloseParagraph(TranscriptMarkdownParagraphCheckpoint prose, string input, MarkdownRenderData data,
      TranscriptMarkdownBlock[] blocks, int barrier) {
    var root = TranscriptMarkdownTailCheckpoint.Find(input, sourceOffset, data, blocks, barrier);
    var later = new Cut(root.Count, root.Cut);
    if (prose.Origins.Length > 1) {
      var quote = TranscriptMarkdownContainerCheckpoint.QuotedParagraph(prose.Origins[0]);
      later = Later(later, ContainerCut(quote, input, data, sourceOffset, blocks, barrier));
    }
    int next = data.Contexts[data.Contexts[0].FirstChild].NextSibling;
    if (next < 0) return later;
    var sibling = data.Contexts[next];
    int body = TranscriptMarkdownTailCheckpoint.CharacterOffset(input, sibling.Source.Start);
    int start = TranscriptMarkdownTailCheckpoint.IndentedLineStart(input, body);
    if (start <= later.Chars || body >= input.Length || start > barrier
        || !(TranscriptMarkdownTailCheckpoint.FollowsBlankLine(input, start) || TranscriptMarkdownTailCheckpoint.Standalone(sibling.Kind, input[body]))
        || TranscriptMarkdownTailCheckpoint.CompleteLineEnd(input, body) < 0) return later;
    int absolute = sourceOffset + sibling.Source.Start;
    int count = Array.FindIndex(blocks, block => block.Source.Start >= absolute);
    return count > 0 ? new(count, start) : later;
  }

  Cut FenceCut(TranscriptMarkdownFenceCheckpoint candidate, string input, MarkdownRenderData data, int dataOffset,
      TranscriptMarkdownBlock[] blocks, int barrier) {
    var closing = candidate.ClosingCut(input, sourceOffset, data, dataOffset);
    if (closing > 0 && closing <= barrier)
      return new(Array.FindLastIndex(blocks, candidate.IsBlock) + 1, closing);
    if (!candidate.CanCutBody(data, dataOffset)) return default;
    for (var index = blocks.Length - 1; index > 0; index--) {
      if (candidate.IsBlock(blocks[index]) && candidate.TryBodyCut(
          blocks[index - 1], blocks[index], input, sourceOffset, out var cut, out var line, out var fragment) && cut <= barrier)
        return new(index, cut, Fence: candidate.Resume(line, fragment, blocks.AsSpan(0, index)));
    }
    return default;
  }

  Cut TableCut(TranscriptMarkdownTableCheckpoint candidate, string input, MarkdownRenderData data, int dataOffset,
      TranscriptMarkdownBlock[] blocks, int barrier) {
    var closing = candidate.ClosingCut(input, sourceOffset, data, dataOffset);
    if (closing > 0 && closing <= barrier)
      return new(Array.FindLastIndex(blocks, candidate.IsBlock) + 1, closing);
    var (count, cut, next) = candidate.FindBodyCut(input, sourceOffset, data, dataOffset, blocks);
    return cut <= barrier ? new(count, cut, Table: next) : default;
  }

  Cut ContainerCut(TranscriptMarkdownContainerCheckpoint candidate, string input, MarkdownRenderData data, int dataOffset,
      TranscriptMarkdownBlock[] blocks, int barrier) {
    var closing = candidate.ClosingCut(input, sourceOffset, data, dataOffset);
    if (closing > 0 && closing <= barrier)
      return new(Array.FindLastIndex(blocks, candidate.IsBlock) + 1, closing);
    for (var index = blocks.Length - 1; index > 0; index--) {
      var next = candidate.TryCut(blocks[index], input, sourceOffset, data, dataOffset, out var cut);
      if (next is not null && cut <= barrier)
        return new(index, cut, Container: next);
    }
    return default;
  }

  Cut HtmlCut(TranscriptMarkdownHtmlCheckpoint candidate, string input, MarkdownRenderData data, int dataOffset,
      TranscriptMarkdownBlock[] blocks, int barrier) {
    var closing = candidate.ClosingCut(input, sourceOffset, data, dataOffset);
    if (closing > 0 && closing <= barrier)
      return new(Array.FindLastIndex(blocks, candidate.IsBlock) + 1, closing);
    for (var index = blocks.Length - 1; index > 0; index--) {
      var cut = candidate.BodyCut(blocks[index], input, sourceOffset);
      if (cut > 0 && cut <= barrier) return new(index, cut, Html: candidate);
    }
    return default;
  }

  static Cut Later(Cut current, Cut candidate) => candidate.Count > 0 && candidate.Chars > current.Chars ? candidate : current;

  readonly record struct ParagraphRepair(TranscriptMarkdownParagraphCheckpoint Checkpoint, string Tail);

  readonly record struct OpenList(int Start, int FirstOrder, bool Loose);

  readonly record struct Cut(int Count, int Chars, TranscriptMarkdownFenceCheckpoint? Fence = null,
      TranscriptMarkdownTableCheckpoint? Table = null, TranscriptMarkdownContainerCheckpoint? Container = null,
      TranscriptMarkdownHtmlCheckpoint? Html = null);
}
