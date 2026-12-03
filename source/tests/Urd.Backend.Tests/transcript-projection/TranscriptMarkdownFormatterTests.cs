using System.Globalization;
using System.Text;
using System.Text.Json;
using Urd.Core.MarkdownRendering;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptMarkdownFormatterTests {
  static readonly TranscriptMarkdownIdentity Identity = new(Guid.NewGuid(), Guid.NewGuid(), 5);

  [Fact]
  public void WholeMessageResolvesReferencesAndRetainsExistingDisplayPolicy() {
    const string source = "# Hé 😀\r\n\r\n> **strong** [late][ref] and ![alt][local]\r\n\r\n<div>raw</div>\r\n\r\n![remote](https://example.test/x)\r\n\r\n[ref]: https://example.test/first \"title\"\r\n[ref]: https://example.test/second\r\n[local]: ./local.png";
    var blocks = Format(source, offset: 913, firstOrder: 18);
    Assert.Equal(18, blocks[0].Order);
    Assert.Equal(913, blocks[0].Source.Start);
    Assert.Equal(Oracle(source), Text(blocks));
    Assert.Contains(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Strong);
    Assert.Contains(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Html);
    var values = blocks.SelectMany(block => block.Values).ToArray();
    Assert.Equal("https://example.test/first", Assert.Single(values, value => value.Kind == MarkdownValueKind.Destination).Text);
    Assert.Equal("title", Assert.Single(values, value => value.Kind == MarkdownValueKind.Title).Text);
    Assert.Single(values, value => value.Kind == MarkdownValueKind.ImageKey);
    var image = Assert.Single(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Image);
    Assert.Equal(913 + Encoding.UTF8.GetByteCount(source.AsSpan(0, source.IndexOf("![alt]", StringComparison.Ordinal))), image.SourceStart);
    AssertSourceMaps(source, blocks, 913);
    Assert.DoesNotContain(Format(source, localImages: false).SelectMany(block => block.Values), value => value.Kind == MarkdownValueKind.ImageKey);
  }

  [Fact]
  public void DenseRecordsAndEscapedBytesEnforceIndependentCaps() {
    var dense = string.Concat(Enumerable.Repeat("#\n", 900));
    var escaping = string.Concat(Enumerable.Repeat("é😀<>&' ", 3400));
    var denseBlocks = Format(dense);
    var escapedBlocks = Format(escaping);
    Assert.True(denseBlocks.Length >= 4);
    Assert.True(escapedBlocks.Length > 5);
    Assert.Equal(TranscriptMarkdownFormatter.MaxRecords, denseBlocks.Max(block => block.RecordCount));
    Assert.All(denseBlocks.SelectMany(block => block.Contexts), context => Assert.Equal(MarkdownElementKind.Heading, context.Kind));
    Assert.True(escapedBlocks.Max(block => TranscriptMarkdownFormatter.Encode(block).Length) > 14 * 1024);
    Assert.Equal(Oracle(dense), Text(denseBlocks));
    Assert.Equal(Oracle(escaping), Text(escapedBlocks));
    AssertSourceMaps(escaping, escapedBlocks);
  }

  [Fact]
  public void CodeLineSlicesKeepLanguageLineIndexesAndLongLineContinuations() {
    var longLine = string.Concat(Enumerable.Repeat("😀é<&", 4200));
    var source = "```cs extra\r\nfirst\r\n" + longLine + "\r\nlast\r\n```\r\n";
    var blocks = Format(source);
    Assert.True(blocks.Length > 4);
    Assert.Equal("first\n" + longLine + "\nlast\n", Text(blocks));
    foreach (var block in blocks) {
      var code = Assert.Single(block.Contexts, context => context.Kind == MarkdownElementKind.Code);
      Assert.Equal(0, code.SourceStart);
      Assert.Equal("cs", Assert.Single(block.Values, value => value.Kind == MarkdownValueKind.Language).Text);
      Assert.Equal("extra", Assert.Single(block.Values, value => value.Kind == MarkdownValueKind.FenceInfo).Text);
    }
    var partial = blocks.SelectMany(block => block.Contexts.Where(context => context.Kind == MarkdownElementKind.CodeLine && context.Position == 1)).ToArray();
    Assert.True(partial.Length > 2);
    Assert.True(partial[0].Flags.HasFlag(TranscriptMarkdownContextState.ContinuesAfter));
    Assert.True(partial[^1].Flags.HasFlag(TranscriptMarkdownContextState.ContinuesBefore));
    Assert.False(partial[^1].Flags.HasFlag(TranscriptMarkdownContextState.ContinuesAfter));
    AssertSourceMaps(source, blocks);
  }

  [Fact]
  public void GiantInlineCodeCanSeekWithinItsExactSourceInsteadOfSharingOneAnchor() {
    var code = string.Concat(Enumerable.Repeat(" α😀<& ", 2500));
    var source = "`` " + code + " ``";
    var blocks = Format(source);
    Assert.True(blocks.Length > 4);
    Assert.Equal(Oracle(source), Text(blocks));
    Assert.Equal(blocks.Length, blocks.Select(block => block.Source.Start).Distinct().Count());
    Assert.All(blocks, block => {
      Assert.Contains(block.Contexts, context => context.Kind == MarkdownElementKind.InlineCode);
      Assert.All(block.Text, piece => Assert.Equal(MarkdownSourceMapping.Exact, piece.Mapping));
    });
    AssertSourceMaps(source, blocks);
  }

  [Fact]
  public void OversizedTableCellsAndWideRowsKeepSchemaAndInlineSemantics() {
    var giantCell = string.Concat(Enumerable.Repeat("α\\|😀 ", 2500));
    var source = "| A | B |\n| :-- | --: |\n| **" + giantCell.TrimEnd() + "** | tail |\n| last | end |";
    var blocks = Format(source);
    Assert.Equal(Oracle(source), Text(blocks));
    Assert.True(blocks.Length > 4);
    Assert.All(blocks, block => {
      var table = Assert.Single(block.Contexts, context => context.Kind == MarkdownElementKind.Table);
      Assert.Equal(2, table.Detail);
      Assert.Equal(0, table.SourceStart);
    });
    var longCellBlocks = blocks.Where(block => block.Text.Any(piece => piece.Text.Contains('α'))).ToArray();
    Assert.All(longCellBlocks, block => {
      Assert.Contains(block.Contexts, context => context.Kind == MarkdownElementKind.Row && context.Position == 1);
      Assert.Contains(block.Contexts, context => context.Kind == MarkdownElementKind.Cell && context.Detail == (int)MarkdownTableAlignment.Left);
      Assert.Contains(block.Contexts, context => context.Kind == MarkdownElementKind.Strong);
    });
    Assert.Contains(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Cell
        && context.Position == 1 && context.Detail == (int)MarkdownTableAlignment.Right);

    const int columns = 450;
    var wide = "|" + string.Concat(Enumerable.Repeat(" head |", columns)) + "\n|"
        + string.Concat(Enumerable.Repeat(" :-- |", columns)) + "\n|"
        + string.Concat(Enumerable.Repeat(" body |", columns));
    var wideBlocks = Format(wide);
    Assert.True(wideBlocks.Length > 4);
    Assert.Equal(Oracle(wide), Text(wideBlocks));
    Assert.All(wideBlocks, block => Assert.Contains(block.Contexts,
        context => context.Kind == MarkdownElementKind.Table && context.Detail == columns));
    Assert.Equal(columns - 1, wideBlocks.SelectMany(block => block.Contexts)
        .Where(context => context.Kind == MarkdownElementKind.Cell).Max(context => context.Position));
  }

  [Fact]
  public void OrderedListsRetainNumberingAndNestedAncestryAcrossSlices() {
    var source = "3. first\n\n   - nested\n   - " + new string('x', 13000) + "\n\n4. last\n";
    var blocks = Format(source);
    Assert.Equal(Oracle(source), Text(blocks));
    Assert.True(blocks.Length > 3);
    Assert.All(blocks, block => Assert.Contains(block.Contexts, context => context.Kind == MarkdownElementKind.List
        && context.Detail == 3 && context.Flags.HasFlag(TranscriptMarkdownContextState.Loose)));
    var index = MarkdownParser.Parse(source);
    var longItem = Enumerable.Range(0, index.PieceCount).Select(index.Piece).First(piece => piece.Text.Contains('x'));
    var expected = new List<MarkdownElementKind>();
    for (int id = longItem.Context; id > 0; id = index.Context(id).Parent)
      expected.Add(index.Context(id).Kind);
    Assert.True(expected.Count(kind => kind == MarkdownElementKind.List) >= 2);
    Assert.All(blocks.SelectMany(block => block.Text.Where(piece => piece.Text.Contains('x'))
        .Select(piece => Ancestors(block, piece.Context).Select(context => context.Kind))), kinds => Assert.Equal(expected, kinds));
    Assert.Contains(blocks[^1].Contexts, context => context.Kind == MarkdownElementKind.Item && context.Position == 1);
  }

  [Fact]
  public void OversizedValuesKeepCompleteTypedMetadataWithoutBlockingLayoutRecords() {
    var url = "https://example.test/" + new string('a', 42_000);
    var source = "[**visible**](" + url + ")";
    var blocks = Format(source);
    var layout = Assert.Single(blocks, block => block.Kind == TranscriptMarkdownBlockKind.Markdown);
    Assert.Equal("visible", Text(blocks));
    var reference = Assert.Single(layout.Values);
    Assert.Equal(MarkdownValueKind.Destination, reference.Kind);
    Assert.NotNull(reference.Key);
    Assert.Empty(reference.Text);
    var parts = blocks.Where(block => block.Kind == TranscriptMarkdownBlockKind.Value).SelectMany(block => block.Values).ToArray();
    Assert.True(parts.Length > 256);
    Assert.All(parts, part => {
      Assert.Equal(reference.Key, part.Key);
      Assert.Equal(reference.Source, part.Source);
      Assert.Equal(reference.Kind, part.Kind);
    });
    Assert.Equal(Enumerable.Range(0, parts.Length), parts.Select(part => part.Part));
    Assert.Equal(url, string.Concat(parts.Select(part => part.Text)));
  }

  [Fact]
  public void LiteralBlocksRetainEscapedContentUnderDeepStandaloneAncestry() {
    var prefix = string.Concat(Enumerable.Repeat("> ", 30));
    var literal = "<div>" + string.Concat(Enumerable.Repeat("😀<>&", 7500)) + "</div>";
    var source = prefix + literal;
    var blocks = Format(source);
    Assert.True(blocks.Length > 5);
    Assert.Equal(literal, Text(blocks));
    Assert.Equal(Oracle(source), Text(blocks));
    Assert.All(blocks, block => {
      Assert.Equal(30, block.Contexts.Count(context => context.Kind == MarkdownElementKind.Quote));
      Assert.Contains(block.Contexts, context => context.Kind == MarkdownElementKind.Html);
      Assert.All(block.Text, piece => Assert.Equal(MarkdownTextKind.Literal, piece.Kind));
    });
    AssertSourceMaps(source, blocks);
  }

  [Fact]
  public void IsolatedCompoundProjectionMatchesItsWholeMessageSlice() {
    const string prefix = "before é😀\n\n";
    const string fence = "```text\nline\n```";
    var whole = Format(prefix + fence + "\n\nafter");
    var actual = Assert.Single(Format(fence, Encoding.UTF8.GetByteCount(prefix), firstOrder: 1));
    Assert.Equal(TranscriptMarkdownFormatter.Encode(whole[1]), TranscriptMarkdownFormatter.Encode(actual));
    var movedOrder = Assert.Single(Format(fence, Encoding.UTF8.GetByteCount(prefix), firstOrder: 99));
    Assert.Equal(actual.Id, movedOrder.Id);
    Assert.Equal(actual.ContentStamp, movedOrder.ContentStamp);
    var edited = Assert.Single(Format(fence.Replace("line", "new!", StringComparison.Ordinal), Encoding.UTF8.GetByteCount(prefix)));
    Assert.Equal(actual.Id, edited.Id);
    Assert.NotEqual(actual.ContentStamp, edited.ContentStamp);
  }

  [Fact]
  public void StoredWindowsMatchOrderedWholeMessageBlocksAndFlags() {
    var source = "[late][ref] and ![local][img]\n\n" + new string('x', 14000) + "\n\n"
        + string.Concat(Enumerable.Repeat("| name | value |\n| --- | --- |\n| α😀 | **yes** |\n\n```txt\nline\n```\n\n", 12))
        + "[ref]: https://example.test/references\n[img]: ./local.png\n";
    var all = Format(source);
    const int limit = 4;
    var tail = TranscriptMarkdownFormatter.ReadStored(source, Identity, null, limit);
    AssertWindow(tail, all, all.Length - limit, limit);
    foreach (var offset in new[] { -1, 0, all[2].Source.Start - 1, all[2].Source.Start, all[^2].Source.End }) {
      var first = Math.Max(0, Array.FindLastIndex(all, block => block.Kind == TranscriptMarkdownBlockKind.Markdown
          && block.Source.Start <= offset));
      AssertWindow(TranscriptMarkdownFormatter.ReadStored(source, Identity, offset, limit), all, first, limit);
    }
  }

  [Theory]
  [InlineData(13)]
  [InlineData(491)]
  public void GeneratedNestedStoredWindowsMatchTheWholeMessage(int seed) {
    var random = new Random(seed);
    string[] endings = ["\r\n", "\n", "\r"];
    var source = new StringBuilder();
    for (var item = 0; item < 45; item++) {
      var eol = endings[random.Next(endings.Length)];
      source.Append(CultureInfo.InvariantCulture, $"> {item + 1}. outer é🌿{eol}>    - **nested** [link][ref]{eol}");
      source.Append(CultureInfo.InvariantCulture, $">      > quote `a|b`{eol}>{eol}");
      source.Append(CultureInfo.InvariantCulture, $">      | A | B |{eol}>      | :- | -: |{eol}>      | {item} | α🌿 |{eol}");
      source.Append(CultureInfo.InvariantCulture, $">{eol}>      ~~~text{eol}>      code{eol}>      ~~~{eol}{eol}");
    }
    source.Append("[ref]: https://example.test/first\r\n[ref]: https://example.test/second\r\n");
    var markdown = source.ToString();
    var all = Format(markdown);
    Assert.True(all.Length > 4);
    Assert.Equal(Oracle(markdown), Text(all));
    AssertSourceMaps(markdown, all);
    const int limit = 3;
    AssertWindow(TranscriptMarkdownFormatter.ReadStored(markdown, Identity, -1, limit), all, 0, limit);
    AssertWindow(TranscriptMarkdownFormatter.ReadStored(markdown, Identity, null, limit), all, all.Length - limit, limit);
    foreach (var block in all.Where(block => block.Kind == TranscriptMarkdownBlockKind.Markdown).Where((_, i) => i % 4 == 0)) {
      var offset = block.Source.Start;
      var first = Array.FindLastIndex(all, candidate => candidate.Kind == TranscriptMarkdownBlockKind.Markdown
          && candidate.Source.Start <= offset);
      AssertWindow(TranscriptMarkdownFormatter.ReadStored(markdown, Identity, offset, limit), all, first, limit);
    }
  }

  [Fact]
  public void StoredSeekStopsAfterSettledCoverageWithoutReadingTheRestOfTheTable() {
    const string header = "> > | Header | Value |\r\n> > | :--- | ---: |\r\n";
    var row = "> > | é🌿 | **value** and " + new string('x', 180) + " |\r\n";
    const int groups = 28;
    var group = string.Concat(Enumerable.Repeat(row, 30));
    var all = Format(header + string.Concat(Enumerable.Repeat(group, groups)));
    const int limit = 5;
    var target = all[8].Source.Start;
    var consumed = 0;
    var window = TranscriptMarkdownFormatter.TryReadStored(Chunks(), Identity, target, limit,
        localImages: true, CancellationToken.None);
    Assert.NotNull(window);
    AssertWindow(window, all, 8, limit);
    Assert.InRange(consumed, 1, groups - 1);

    IEnumerable<string> Chunks() {
      yield return header;
      for (var index = 0; index < groups; index++) {
        consumed++;
        yield return group;
      }
    }
  }

  [Theory]
  [InlineData(0)]
  [InlineData(2)]
  public void StoredSeekDoesNotPublishEarlierListItemsBeforeALateLayoutChange(int firstBlock) {
    var item = "- **an item** with " + new string('x', 230) + " and é🌿\r\n";
    var batch = string.Concat(Enumerable.Repeat(item, 25));
    const string looseCloser = "\r\n- late item\r\n\r\n# After the list\r\n";
    const int batches = 32, limit = 3;
    var all = Format(string.Concat(Enumerable.Repeat(batch, batches)) + looseCloser);
    var target = firstBlock == 0 ? -1 : all[firstBlock].Source.Start;
    var consumed = 0;
    var window = TranscriptMarkdownFormatter.TryReadStored(Chunks(), Identity, target, limit,
        localImages: true, CancellationToken.None);
    Assert.NotNull(window);
    AssertWindow(window, all, firstBlock, limit);
    Assert.Equal(batches, consumed);

    IEnumerable<string> Chunks() {
      for (var index = 0; index < batches; index++) {
        consumed++;
        yield return batch;
      }
      yield return looseCloser;
    }
  }

  [Fact]
  public void StoredStartAndAnchorAreDistinctWhenAValuePrecedesItsLayout() {
    var source = "[link](https://example.test/" + new string('a', 18000) + ")\n\n[unused]: /example\n";
    var all = Format(source);
    Assert.Equal(0, all[0].Source.Start);
    Assert.Equal(TranscriptMarkdownBlockKind.Value, all[0].Kind);
    Assert.Equal(0, all[^1].Source.Start);
    Assert.Equal(TranscriptMarkdownBlockKind.Markdown, all[^1].Kind);
    AssertWindow(TranscriptMarkdownFormatter.ReadStored(source, Identity, -1, 1), all, 0, 1);
    AssertWindow(TranscriptMarkdownFormatter.ReadStored(source, Identity, 0, 1), all, all.Length - 1, 1);
  }

  [Fact]
  public void ExactRebuildKeepsValueEncodingAtUnicodeFragmentBoundaries() {
    string inline = new string('x', 128) + "😀" + new string('y', 126);
    string external = new string('x', 127) + "😀" + new string('y', 127);
    string source = "3. [first][a] and [second][b] and [again][b]\r\n\r\n"
        + $"[a]: /a \"{inline}\"\r\n[b]: /b \"{external}\"\r\n[b]: /ignored\r\n";
    var expected = Format(source);
    Assert.Contains(expected.SelectMany(block => block.Values), value => value.Text == inline && value.Key is null);
    Assert.Contains(expected, block => block.Kind == TranscriptMarkdownBlockKind.Value);
    var actual = TranscriptMarkdownFormatter.FormatRebuild(source, Identity, true, CancellationToken.None).ToArray();
    Assert.Equal(expected.Select(TranscriptMarkdownFormatter.Encode), actual.Select(TranscriptMarkdownFormatter.Encode));
  }

  [Fact]
  public void StoredReadOfNonRenderingInputHasNoNeighborsAndObservesCancellation() {
    var empty = TranscriptMarkdownFormatter.ReadStored("[ref]: /example\n", Identity, null, 1);
    Assert.Empty(empty.Blocks);
    Assert.False(empty.HasBefore);
    Assert.False(empty.HasAfter);
    Assert.Throws<OperationCanceledException>(() => TranscriptMarkdownFormatter.ReadStored("test", Identity, null, 1,
        cancellation: new CancellationToken(canceled: true)));
  }

  [Fact]
  public void LaterNulDoesNotChangeSettledMapsAndReplacementIsNotAnExactMatch() {
    const string prefix = "```cs\r\nα😀 and x\r\n```\r\n\r\n<div>é😀</div>\r\n\r\n";
    var source = prefix + "```\na\0b\n```\n\n<div>a\0b</div>\n";
    var blocks = Format(source);
    var settled = Format(prefix);
    for (var index = 0; index < settled.Length; index++)
      Assert.Equal(TranscriptMarkdownFormatter.Encode(settled[index]), TranscriptMarkdownFormatter.Encode(blocks[index]));
    Assert.Contains("a\uFFFDb", Text(blocks), StringComparison.Ordinal);
    Assert.All(blocks.SelectMany(block => block.Text).Where(piece => piece.Text.Contains('\uFFFD')),
        piece => Assert.NotEqual(MarkdownSourceMapping.Exact, piece.Mapping));
    AssertSourceMaps(source, blocks);
  }

  [Fact]
  public void SparseSourceMapHandlesASurrogatePairAcrossACheckpoint() {
    var source = new string('x', 63) + "😀 [label](https://example.test) é";
    var blocks = Format(source);
    AssertSourceMaps(source, blocks);
    Assert.Contains(blocks.SelectMany(block => block.Contexts),
        context => context.Kind == MarkdownElementKind.Link && context.SourceStart == 68);
    Assert.Throws<ArgumentException>(() => Format("bad \uD800"));
  }

  static void AssertWindow(TranscriptStoredMarkdownWindow window, TranscriptMarkdownBlock[] all, int start, int limit) {
    var expected = all.Skip(start).Take(limit).ToArray();
    Assert.Equal(expected.Length, window.Blocks.Count);
    for (var index = 0; index < expected.Length; index++)
      Assert.Equal(TranscriptMarkdownFormatter.Encode(expected[index]), TranscriptMarkdownFormatter.Encode(window.Blocks[index]));
    Assert.Equal(start > 0, window.HasBefore);
    Assert.Equal(start + expected.Length < all.Length, window.HasAfter);
  }

  static TranscriptMarkdownBlock[] Format(string source, int offset = 0, int firstOrder = 0, bool localImages = true) {
    var blocks = TranscriptMarkdownFormatter.Format(source, Identity, localImages, offset, firstOrder).ToArray();
    Assert.Equal(blocks.Length, blocks.Select(block => block.Id).Distinct().Count());
    for (var index = 0; index < blocks.Length; index++) {
      var block = blocks[index];
      Assert.Equal(index + firstOrder, block.Order);
      Assert.Equal(Identity, block.Identity);
      Assert.InRange(block.RecordCount, 1, TranscriptMarkdownFormatter.MaxRecords);
      var bytes = TranscriptMarkdownFormatter.Encode(block);
      Assert.InRange(bytes.Length, 1, TranscriptMarkdownFormatter.MaxEncodedBytes);
      Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(block, MarkdownRenderJson.Options), bytes);
      Assert.Equal(bytes, TranscriptMarkdownFormatter.Encode(TranscriptMarkdownFormatter.Decode(bytes)));
    }
    return blocks;
  }

  static IEnumerable<TranscriptMarkdownContext> Ancestors(TranscriptMarkdownBlock block, int context) {
    while (context > 0) {
      var ancestor = block.Contexts[context - 1];
      yield return ancestor;
      context = ancestor.Parent;
    }
  }

  static string Text(TranscriptMarkdownBlock[] blocks) => string.Concat(blocks.SelectMany(block => block.Text).Select(piece => piece.Text));

  static string Oracle(string source) {
    var index = MarkdownParser.Parse(source);
    return string.Concat(Enumerable.Range(0, index.PieceCount).Select(piece => index.Piece(piece).Text));
  }

  static void AssertSourceMaps(string source, TranscriptMarkdownBlock[] blocks, int offset = 0) {
    var utf8 = Encoding.UTF8.GetBytes(source);
    var strict = new UTF8Encoding(false, true);
    foreach (var block in blocks) {
      Assert.InRange(block.Source.Start, offset, offset + utf8.Length);
      Assert.InRange(block.Source.End, block.Source.Start, offset + utf8.Length);
      foreach (var piece in block.Text) {
        Assert.InRange(piece.Source.Start, block.Source.Start, block.Source.End);
        Assert.InRange(piece.Source.End, piece.Source.Start, block.Source.End);
        var original = strict.GetString(utf8, piece.Source.Start - offset, piece.Source.End - piece.Source.Start);
        if (piece.Mapping == MarkdownSourceMapping.Exact) Assert.Equal(original, piece.Text);
      }
    }
  }
}
