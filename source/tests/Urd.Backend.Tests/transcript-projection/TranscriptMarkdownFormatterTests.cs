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
    var blocks = Format(source);
    Assert.Equal(0, blocks[0].Order);
    Assert.Equal(0, blocks[0].Source.Start);
    Assert.Equal(Oracle(source), Text(blocks));
    Assert.Contains(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Strong);
    Assert.Contains(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Html);
    var values = blocks.SelectMany(block => block.Values).ToArray();
    Assert.Equal("https://example.test/first", Assert.Single(values, value => value.Kind == MarkdownValueKind.Destination).Text);
    Assert.Equal("title", Assert.Single(values, value => value.Kind == MarkdownValueKind.Title).Text);
    Assert.Single(values, value => value.Kind == MarkdownValueKind.ImageKey);
    var image = Assert.Single(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Image);
    Assert.Equal(Encoding.UTF8.GetByteCount(source.AsSpan(0, source.IndexOf("![alt]", StringComparison.Ordinal))), image.SourceStart);
    AssertSourceMaps(source, blocks);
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
  public void OversizedValuesAreOmittedWhileTextRemainsFormatted() {
    var url = "https://example.test/" + new string('a', 42_000);
    var blocks = Format("[**visible**](" + url + ")");
    Assert.Equal("visible", Text(blocks));
    Assert.Contains(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Strong);
    Assert.DoesNotContain(blocks.SelectMany(block => block.Values), value => value.Kind == MarkdownValueKind.Destination);
    Assert.All(blocks, block => Assert.Equal(TranscriptMarkdownBlockKind.Markdown, block.Kind));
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

  static TranscriptMarkdownBlock[] Format(string source, bool localImages = true) {
    var blocks = TranscriptMarkdownFormatter.Format(source, Identity, localImages, CancellationToken.None).ToArray();
    Assert.Equal(blocks.Length, blocks.Select(block => block.Id).Distinct().Count());
    for (var index = 0; index < blocks.Length; index++) {
      var block = blocks[index];
      Assert.Equal(index, block.Order);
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
