using Urd.Core.MarkdownRendering;
using static Urd.Core.TranscriptProjection.TranscriptMarkdownTailCheckpoint;

namespace Urd.Core.TranscriptProjection;

// Restart only at a whole preferred unit, not inside a paragraph or an item.
// The synthetic prefix restores the active quote stack and (optionally) one
// list. All real retained text, including lazy lines and indentation, goes to
// Markdig unchanged.
internal sealed class TranscriptMarkdownContainerCheckpoint {
  readonly MarkdownElementKind kind;
  readonly int start;
  readonly string prefix;
  readonly Group[] groups;

  TranscriptMarkdownContainerCheckpoint(MarkdownElementKind kind, int start, string prefix, Group[] groups) {
    this.kind = kind;
    this.start = start;
    this.prefix = prefix;
    this.groups = groups;
  }

  internal int SyntheticBytes => prefix.Length;
  internal int[]? QuoteOrigins() => groups.Length > 0 && groups[^1].Kind == MarkdownElementKind.Quote
      ? groups.Select(group => group.Start).ToArray() : null;
  internal int? ProvisionalListStart => groups.Length > 0 && groups[^1] is { Kind: MarkdownElementKind.List, Loose: false }
      ? groups[^1].Start : null;

  internal static TranscriptMarkdownContainerCheckpoint QuotedParagraph(int quoteStart) =>
      new(MarkdownElementKind.Quote, quoteStart, "", []);

  internal static TranscriptMarkdownContainerCheckpoint? Find(string source, int offset, MarkdownRenderData data) {
    // A preceding root has its ordinary root seam; prefer the rightmost root
    // which can otherwise keep the parser frontier open indefinitely.
    var root = data.Contexts[0].FirstChild;
    if (root < 0) return null;
    while (data.Contexts[root].NextSibling is var next and >= 0) root = next;
    var candidate = data.Contexts[root];
    if (candidate.Kind is not (MarkdownElementKind.Quote or MarkdownElementKind.List) || candidate.PieceCount == 0) return null;
    if (candidate.Source.Start < 0)
      return candidate.Kind == MarkdownElementKind.Quote ? QuotedParagraph(checked(offset + candidate.Source.Start)) : null;
    var rootStart = CharacterOffset(source, candidate.Source.Start);
    if (source.AsSpan(0, rootStart).Contains('[')) return null;
    return new(candidate.Kind, checked(offset + candidate.Source.Start), "", []);
  }

  internal bool IsBlock(TranscriptMarkdownBlock block) => block.Contexts.Count > 0
      && block.Contexts[0].Kind == kind && block.Contexts[0].SourceStart == start;

  internal TranscriptMarkdownContainerCheckpoint? TryCut(TranscriptMarkdownBlock block, string source, int offset,
      MarkdownRenderData data, int dataOffset, out int cut) {
    cut = -1;
    if (!IsBlock(block) || block.Source.Start <= offset || block.Values.Any(value => value.Key is not null)) return null;
    var first = FindChild(data, 0, block.Contexts[0], dataOffset);
    if (first < 0) return null;
    var path = new List<Group>();
    var local = 0;
    var current = first;
    while (block.Contexts[local].Flags.HasFlag(TranscriptMarkdownContextState.ContinuesBefore)) {
      var branch = data.Contexts[current];
      if (branch.Kind is not (MarkdownElementKind.Quote or MarkdownElementKind.List) || local + 1 >= block.Contexts.Count)
        return null;
      var child = block.Contexts[++local];
      if (child.Parent != local || (branch.Kind == MarkdownElementKind.List && child.Kind != MarkdownElementKind.Item))
        return null;
      path.Add(new(branch.Kind, checked(branch.Source.Start + dataOffset), child.Position, Loose: false));
      current = FindChild(data, current, child, dataOffset);
      if (current < 0) return null;
    }
    if (path.Count == 0 || block.Contexts[local].SourceStart != block.Source.Start) return null;
    // The first retained unit must already be stable, not simply complete so
    // far. A later sibling with a completed, explicit opener supplies proof.
    var unit = data.Contexts[current];
    if (unit.NextSibling < 0) return null;
    var witness = data.Contexts[unit.NextSibling];
    var quoteCount = path[^1].Kind == MarkdownElementKind.List ? path.Count - 1 : path.Count;
    var quotePrefix = string.Create(quoteCount * 2, 0, static (chars, _) => {
      for (var i = 0; i < chars.Length; i += 2) {
        chars[i] = '>';
        chars[i + 1] = ' ';
      }
    });
    var body = CharacterOffset(source, block.Source.Start - offset);
    var opening = PhysicalStart(source, body, quotePrefix);
    if (opening <= 0 || source.AsSpan(0, opening).Contains('[')) return null;
    var witnessByte = checked(witness.Source.Start + dataOffset - offset);
    if (witnessByte < 0) return null;
    var witnessBody = CharacterOffset(source, witnessByte);
    var witnessStart = PhysicalStart(source, witnessBody, quotePrefix);
    if (witnessStart <= opening || CompleteLineEnd(source, witnessStart) < 0) return null;

    string synthetic;
    if (path[^1].Kind == MarkdownElementKind.List) {
      var list = data.Contexts[unit.Parent];
      if (path[^1].ItemPosition < 1) return null;
      var marker = Marker(source, body, list.Ordered);
      if (marker == '\0' || Marker(source, witnessBody, list.Ordered) != marker) return null;
      // Only carry looseness if a confirmed sibling proves it independently
      // of the retained tail. A tight synthetic item leaves Markdig free to
      // discover a loose item in the suffix and revise earlier slices.
      var loose = groups.Length > 0 && groups[^1].Loose;
      if (!loose && list.Loose)
        loose = HasLooseWitness(source, offset, quotePrefix, data, dataOffset, list.FirstChild, current)
            || LooseBeforeCut(source, opening, quoteCount, list.Source.Start);
      path[^1] = path[^1] with { Loose = loose };
      var number = list.Ordered ? data.Values[list.FirstValue].Text : "";
      var separator = loose ? $"{quotePrefix}\n" : "";
      synthetic = $"{quotePrefix}{number}{marker} # x\n{separator}";
    } else {
      // A quote can contain another paragraph or a pipe table. A sibling
      // produced by inline processing alone is not proof of a stable block.
      if (!FollowsBlank(source, opening, quotePrefix) && !IsStandalone(source, body, unit.Kind)) return null;
      if (!FollowsBlank(source, witnessStart, quotePrefix) && !IsStandalone(source, witnessBody, witness.Kind)) return null;
      synthetic = $"{quotePrefix}# x\n";
    }
    cut = opening;
    return new(kind, start, synthetic, path.ToArray());
  }

  internal MarkdownRenderData Parse(string source, bool localImages, int offset, int extent) =>
      TryParse(source, localImages, offset, extent)
        ?? throw new InvalidOperationException("The Markdown container checkpoint no longer matches its retained unit.");

  internal MarkdownRenderData? TryParse(string source, bool localImages, int offset, int extent) {
    if (groups.Length == 0) return null;
    var data = MarkdownParser.ParseProjection(string.Concat(prefix, source), localImages);
    var contexts = data.Contexts;
    var groupIds = new int[groups.Length];
    var id = contexts[0].FirstChild;
    for (var i = 0; i < groups.Length; i++) {
      if (id < 0 || contexts[id].Kind != groups[i].Kind || contexts[id].Source.Start >= SyntheticBytes) return null;
      groupIds[i] = id;
      id = contexts[id].FirstChild;
    }
    var lastGroup = groupIds[^1];
    var branch = contexts[lastGroup];
    var list = branch.Kind == MarkdownElementKind.List;
    if (id < 0 || contexts[id].Kind != (list ? MarkdownElementKind.Item : MarkdownElementKind.Heading)
        || contexts[id].Source.End > SyntheticBytes || (list && groups[^1].Loose && !branch.Loose)) return null;
    var real = contexts[id].NextSibling;
    if (real < 0 || contexts[real].Source.Start < SyntheticBytes) return null;
    if (list) {
      for (var item = real; item >= 0; item = contexts[item].NextSibling)
        contexts[item] = contexts[item] with { Position = checked(contexts[item].Position + groups[^1].ItemPosition - 1) };
    }
    // Ignore the dummy unit in preferred-unit traversal while preserving its
    // atom in the enclosing groups so the slicer emits ContinuesBefore.
    contexts[lastGroup] = branch with { FirstChild = real, ChildCount = branch.ChildCount - 1 };
    for (var index = 0; index < contexts.Length; index++)
      contexts[index] = contexts[index] with { Source = Absolute(contexts[index].Source) };
    for (var index = 0; index < groups.Length; index++) {
      var groupId = groupIds[index];
      var group = contexts[groupId];
      group = group with { Source = new(groups[index].Start, group.Source.End) };
      // Quote preferred traversal visits gaps between its child piece spans.
      // Remove the dummy piece from quote-only groups and instead retain the
      // fact that an earlier atom existed in their detached layout metadata.
      if (!list) {
        var dummyPieces = contexts[id].PieceCount;
        group = group with {
          FirstPiece = group.FirstPiece + dummyPieces,
          PieceCount = group.PieceCount - dummyPieces
        };
      }
      contexts[groupId] = group;
    }
    for (var index = 0; index < data.Pieces.Length; index++)
      data.Pieces[index] = data.Pieces[index] with { Source = Absolute(data.Pieces[index].Source) };
    return data with { SourceUtf8Bytes = extent, PriorContentContexts = list ? [] : groupIds };

    MarkdownSourceRange Absolute(MarkdownSourceRange range) => new(Shift(range.Start), Shift(range.End));
    int Shift(int position) => checked(offset + Math.Max(0, position - SyntheticBytes));
  }

  internal int ClosingCut(string source, int offset, MarkdownRenderData data, int dataOffset) {
    for (var id = data.Contexts[0].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
      var root = data.Contexts[id];
      if (root.Kind != kind || root.Source.Start + dataOffset != start || root.NextSibling < 0) continue;
      var next = data.Contexts[root.NextSibling];
      var bytes = checked(next.Source.Start + dataOffset - offset);
      if (bytes <= 0) return -1;
      var body = CharacterOffset(source, bytes);
      var at = IndentedLineStart(source, body);
      if (at < 0 || body >= source.Length || CompleteLineEnd(source, body) < 0
          || source.AsSpan(0, at).Contains('[')) return -1;
      return FollowsBlank(source, at, "") || IsStandalone(source, body, next.Kind) ? at : -1;
    }
    return -1;
  }

  // Markdig also propagates blanks from nested lists. For a loose list
  // without a simple physical witness, query the parser through the complete
  // first retained opener, not through any later item in the mutable suffix.
  bool LooseBeforeCut(string source, int opening, int quoteCount, int listStart) {
    var throughOpener = CompleteLineEnd(source, opening);
    if (throughOpener < 0) return false;
    var data = MarkdownParser.ParseProjection(string.Concat(prefix, source.AsSpan(0, throughOpener)), localImages: false);
    if (SyntheticBytes == 0)
      return data.Contexts.Any(context => context.Kind == MarkdownElementKind.List && context.Source.Start == listStart && context.Loose);
    var id = data.Contexts[0].FirstChild;
    for (var i = 0; i < quoteCount && id >= 0; i++)
      id = data.Contexts[id].FirstChild;
    return id >= 0 && data.Contexts[id] is { Kind: MarkdownElementKind.List, Loose: true };
  }

  static int FindChild(MarkdownRenderData data, int parent, TranscriptMarkdownContext target, int dataOffset) {
    for (var id = data.Contexts[parent].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
      var context = data.Contexts[id];
      if (context.Kind == target.Kind && context.Source.Start + dataOffset == target.SourceStart
          && context.Position == target.Position) return id;
    }
    return -1;
  }

  static int PhysicalStart(string source, int body, string quotePrefix) => PhysicalStart(source, body, quotePrefix.Length / 2);

  internal static int PhysicalStart(string source, int body, int quoteDepth) {
    if (body < 0 || body > source.Length) return -1;
    var at = body;
    while (at > 0 && !StartsLine(source, at)) at--;
    return QuoteMarkers(source.AsSpan(at, body - at), quoteDepth) ? at : -1;
  }

  // The AST already established the body and quote depth. Allow the original
  // marker spacing: the real line (including tab columns) is retained intact.
  static bool QuoteMarkers(ReadOnlySpan<char> prefix, int depth) {
    foreach (var character in prefix) {
      if (character == '>') depth--;
      else if (character is not (' ' or '\t')) return false;
      if (depth < 0) return false;
    }
    return depth == 0;
  }

  static bool HasLooseWitness(string source, int offset, string quotePrefix, MarkdownRenderData data, int dataOffset,
      int first, int cutItem) {
    var bytes = 0;
    var chars = 0;
    for (var previous = first; previous >= 0 && previous != cutItem;) {
      var next = data.Contexts[previous].NextSibling;
      if (next < 0) return false;
      var end = checked(data.Contexts[next].Source.Start + dataOffset - offset);
      while (bytes < end) {
        var value = source[chars++];
        if (char.IsHighSurrogate(value)) {
          chars++;
          bytes += 4;
        } else {
          bytes += value switch { < '\x80' => 1, < '\x800' => 2, _ => 3 };
        }
      }
      // A blank inside a fence wouldn't be a list separator. Only ordinary
      // terminal blocks, followed by an explicit real sibling, qualify.
      var child = data.Contexts[previous].FirstChild;
      if (child >= 0) {
        while (data.Contexts[child].NextSibling is var sibling and >= 0) child = sibling;
        var opening = PhysicalStart(source, chars, quotePrefix);
        if (opening >= 0 && FollowsBlank(source, opening, quotePrefix)
            && data.Contexts[child].Kind is MarkdownElementKind.Paragraph or MarkdownElementKind.Heading) return true;
      }
      previous = next;
    }
    return false;
  }

  static bool FollowsBlank(string source, int at, string quotePrefix) => FollowsBlank(source, at, quotePrefix.Length / 2);

  internal static bool FollowsBlank(string source, int at, int quoteDepth) {
    if (at == 0) return false;
    var end = at - 1;
    if (end > 0 && source[end] == '\n' && source[end - 1] == '\r') end--;
    var start = end;
    while (start > 0 && source[start - 1] is not ('\n' or '\r')) start--;
    var line = source.AsSpan(start, end - start).TrimEnd(" \t");
    return QuoteMarkers(line, quoteDepth);
  }

  static bool IsStandalone(string source, int at, MarkdownElementKind kind) {
    if (kind == MarkdownElementKind.ThematicBreak) return true;
    if (kind != MarkdownElementKind.Heading) return false;
    var length = 0;
    while (at + length < source.Length && source[at + length] == '#') length++;
    return length is >= 1 and <= 6 && at + length < source.Length && source[at + length] is ' ' or '\t' or '\r' or '\n';
  }

  static char Marker(string source, int at, bool ordered) {
    var marker = at;
    if (ordered) {
      while (marker < source.Length && char.IsAsciiDigit(source[marker])) marker++;
      if (marker - at is < 1 or > 9 || marker >= source.Length || source[marker] is not ('.' or ')')) return '\0';
    } else if (at >= source.Length || source[at] is not ('-' or '+' or '*')) {
      return '\0';
    }
    return marker + 1 < source.Length && source[marker + 1] == ' ' ? source[marker] : '\0';
  }

  readonly record struct Group(MarkdownElementKind Kind, int Start, int ItemPosition, bool Loose);
}
