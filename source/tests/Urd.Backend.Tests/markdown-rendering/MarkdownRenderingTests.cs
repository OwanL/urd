using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Urd.Core.MarkdownRendering;
using Xunit;

namespace Urd.Backend.Tests.MarkdownRendering;

public sealed class MarkdownRenderingTests {
  [Fact]
  public void ResolvesWholeDocumentSemanticsAndDetachedAncestry() {
    const string source = "# café 😀\n\n> **strong** and *em* `a  b` &amp; [late][ref]  \n> hard\n> soft\n\n---\n\n3. parent\n\n   - child\n     - deep\n\n4. last\n\n[ref]: https://example.test/é \"title\"\n";
    var index = MarkdownParser.Parse(source);
    var contexts = index.Contexts;
    var pieces = index.Pieces;
    Assert.Contains(contexts, c => c.Kind == MarkdownElementKind.Heading && c.Level == 1);
    Assert.Contains(contexts, c => c.Kind == MarkdownElementKind.Strong);
    Assert.Contains(contexts, c => c.Kind == MarkdownElementKind.Emphasis);
    Assert.Contains(contexts, c => c.Kind == MarkdownElementKind.InlineCode);
    Assert.Contains(pieces, p => p.Kind == MarkdownTextKind.HardBreak);
    Assert.Contains(pieces, p => p.Kind == MarkdownTextKind.SoftBreak);
    Assert.Contains(pieces, p => p.Kind == MarkdownTextKind.ThematicBreak);
    Assert.Contains(pieces, p => p.Text == "&" && p.Mapping == MarkdownSourceMapping.Containing);
    var link = Assert.Single(contexts, c => c.Kind == MarkdownElementKind.Link);
    Assert.Equal("https://example.test/é", Metadata(index, link.Id, MarkdownValueKind.Destination));
    Assert.Equal("title", Metadata(index, link.Id, MarkdownValueKind.Title));
    Assert.Contains(Ancestors(index, link.Id), c => c.Kind == MarkdownElementKind.Quote);
    var ordered = Assert.Single(contexts, c => c.Kind == MarkdownElementKind.List && c.Ordered);
    Assert.True(ordered.Loose);
    Assert.Equal("3", Metadata(index, ordered.Id, MarkdownValueKind.OrderedStart));
    var deep = Assert.Single(pieces, p => p.Text == "deep");
    Assert.Equal(3, Ancestors(index, deep.Context).Count(c => c.Kind == MarkdownElementKind.List));
    Assert.All(contexts.Where(c => c.Parent >= 0), c => Assert.True(c.Parent < c.Id));
    Assert.DoesNotContain(pieces, p => p.Text.Contains("[ref]:", StringComparison.Ordinal));
  }

  [Fact]
  public void ChildCountsMatchTheDetachedTree() {
    var index = MarkdownParser.Parse("# heading\n\n> quote\n\n| a | b |\n| --- | --- |\n| c | d |\n");
    foreach (var context in index.Contexts) {
      var childId = context.FirstChild;
      var count = 0;
      while (childId >= 0) {
        var child = index.Contexts[childId];
        Assert.Equal(context.Id, child.Parent);
        childId = child.NextSibling;
        count++;
      }
      Assert.Equal(context.ChildCount, count);
    }
  }

  [Theory]
  [InlineData("javascript:alert(1)")]
  [InlineData("JaVaScRiPt&#58;alert(1)")]
  [InlineData("data:text/html,evil")]
  [InlineData("vbscript:evil")]
  [InlineData("//example.test/x")]
  [InlineData("https://example.test/x")]
  [InlineData("https&#58;//example.test/é")]
  [InlineData("mailto:a@example.test")]
  [InlineData("/local?q=é#β")]
  [InlineData("../local")]
  [InlineData("#anchor")]
  [InlineData("")]
  public void LinkDestinationsDoNotHideFormattedLabels(string destination) {
    var index = MarkdownParser.Parse($"[visible **label**]({destination})");
    var link = Assert.Single(index.Contexts, c => c.Kind == MarkdownElementKind.Link);
    Assert.Equal("visible label", string.Concat(index.Pieces.Select(p => p.Text)));
    Assert.Contains(index.Contexts, c => c.Kind == MarkdownElementKind.Strong);
    var values = ReadValues(index, link.Id);
    Assert.Contains(values, v => v.Kind == MarkdownValueKind.Destination);
  }

  [Theory]
  [InlineData("é [**label**", "[", 4)]
  [InlineData("é ![**label**", "![", 5)]
  public void UnclosedLinkAndImageDelimitersRenderAsText(string source, string delimiter, int end) {
    var index = MarkdownParser.Parse(source);
    var pieces = index.Pieces;
    Assert.Equal("é " + delimiter + "label", string.Concat(pieces.Select(p => p.Text)));
    Assert.Contains(pieces, p => p.Text == delimiter && p.Kind == MarkdownTextKind.Text
      && p.Mapping == MarkdownSourceMapping.Exact && p.Source == new MarkdownSourceRange(3, end));
    Assert.Contains(index.Contexts, c => c.Kind == MarkdownElementKind.Strong);
    Assert.DoesNotContain(index.Contexts, c => c.Kind is MarkdownElementKind.Link or MarkdownElementKind.Image);
  }

  [Fact]
  public void LiteralHtmlCommentsAndDeferredImagesNeverBecomeResourceMetadata() {
    const string source = "<div>\n<script>bad()</script>\n<img src=x onerror=bad()>\n</div>\n\né😀<!-- comment --><b>x</b> ![**alt**](https://example.test/image)\n";
    var index = MarkdownParser.Parse(source);
    var pieces = index.Pieces;
    Assert.Contains(pieces, p => p.Kind == MarkdownTextKind.Literal && p.Text.Contains("<script>", StringComparison.Ordinal));
    Assert.Contains(pieces, p => p.Kind == MarkdownTextKind.Literal && p.Text == "<!-- comment -->");
    Assert.Contains(pieces, p => p.Kind == MarkdownTextKind.Literal && p.Text == "![**alt**](https://example.test/image)");
    Assert.DoesNotContain(index.Contexts, c => c.Kind == MarkdownElementKind.Link || c.Kind == MarkdownElementKind.Strong);
    Assert.All(pieces.Where(p => p.Kind == MarkdownTextKind.Literal), p => Assert.Equal(MarkdownSourceMapping.Exact, p.Mapping));
    Assert.Contains("</div>\n", string.Concat(pieces.Select(p => p.Text)), StringComparison.Ordinal);
  }

  [Fact]
  public void CompleteLocalImageEmbedsAreProjectedWithoutTreatingCodeOrLinksAsImages() {
    const string source = "é ![Before](<C:/temp/my screenshot.png>)\n\n`![code](ignored.png)`\n\n[link](ignored.png)\n\n![web](https://example.test/image.png)\n\n![incomplete](unfinished.png";
    var index = MarkdownParser.Parse(source);
    var image = Assert.Single(index.Contexts, context => context.Kind == MarkdownElementKind.Image);
    var target = Assert.Single(MarkdownParser.ReadImageTargets(source));
    Assert.Equal("C:/temp/my screenshot.png", target.Destination);
    Assert.Equal(target.Key, Metadata(index, image.Id, MarkdownValueKind.ImageKey));
    Assert.DoesNotContain(MarkdownParser.Parse(source, localImages: false).Contexts,
      context => context.Kind == MarkdownElementKind.Image);
    Assert.Equal("![Before](<C:/temp/my screenshot.png>)",
      Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(source)[image.Source.Start..image.Source.End]));
    Assert.Equal("Before", ContextText(index, image));
    Assert.Single(index.Contexts, context => context.Kind == MarkdownElementKind.Link);
    Assert.Contains(index.Pieces, piece => piece.Text == "![web](https://example.test/image.png)" && piece.Kind == MarkdownTextKind.Literal);
  }

  [Fact]
  public void ImageTargetsResolveMarkdownReferencesButRejectNonLocalDestinations() {
    const string source = "![][shot]\n\n[shot]: ./my%20shot.webp\n\n![share](<//server/path.png>)\n\n![encoded](%2F%2Fserver/path.png)\n\n![data](data:image/png;base64,AA)";
    var target = Assert.Single(MarkdownParser.ReadImageTargets(source));
    Assert.Equal("./my shot.webp", target.Destination);
    var index = MarkdownParser.Parse(source);
    var image = Assert.Single(index.Contexts, context => context.Kind == MarkdownElementKind.Image);
    Assert.Equal(target.Key, Metadata(index, image.Id, MarkdownValueKind.ImageKey));
    Assert.Empty(index.Pieces[image.FirstPiece].Text);
  }

  [Fact]
  public void NestedRawHtmlAndReferenceImagesRemainLiteralInTheirContainer() {
    var index = MarkdownParser.Parse("> <div>\r\n> literal 😀\r\n> </div>\r\n\n![alt][image]\n\n[image]: https://example.test/image\n");
    Assert.Equal("<div>\r\nliteral 😀\r\n</div>\r\n![alt][image]", string.Concat(index.Pieces.Select(p => p.Text)));
    Assert.DoesNotContain(index.Contexts, c => c.Kind == MarkdownElementKind.Link);
    Assert.Contains(index.Pieces, p => p.Text == "literal 😀" && Ancestors(index, p.Context).Any(c => c.Kind == MarkdownElementKind.Quote));
  }

  [Theory]
  [InlineData("`é😀|β` | tail", "`é😀", "β`")]
  [InlineData("`é😀\\|β` | tail", "é😀|β", "tail")]
  [InlineData("é😀\\|β | tail", "é😀|β", "tail")]
  public void GfmCellsCarryHeaderAndAlignmentContext(string row, string first, string second) {
    var index = MarkdownParser.Parse($"| A | B |\n| :--- | ---: |\n| {row} | discarded |\n| padded |\n");
    var cells = index.Contexts.Where(c => c.Kind == MarkdownElementKind.Cell).ToArray();
    Assert.Equal(6, cells.Length);
    Assert.Equal(first, ContextText(index, cells[2]));
    Assert.Equal(second, ContextText(index, cells[3]));
    Assert.Equal("", ContextText(index, cells[5]));
    Assert.All(cells.Where(c => !c.Header), c => {
      var header = Assert.Single(cells, cell => cell.Header && cell.Position == c.Position);
      Assert.Equal(c.Position, header.Position);
      Assert.True(index.Contexts[header.Parent].Header);
      Assert.False(index.Contexts[c.Parent].Header);
      Assert.Equal(c.Position == 0 ? MarkdownTableAlignment.Left : MarkdownTableAlignment.Right, c.Alignment);
      Assert.Contains(Ancestors(index, c.Id), ancestor => ancestor.Kind == MarkdownElementKind.Table);
    });
  }

  [Theory]
  [InlineData("| A | B |\n| --- |\n| x | y |")]
  [InlineData("| A | B |\n| --- | |\n| x | y |")]
  public void InvalidTableDelimitersRemainParagraphs(string source) =>
    Assert.DoesNotContain(MarkdownParser.Parse(source).Contexts, c => c.Kind == MarkdownElementKind.Table);

  [Fact]
  public void SourceRangesAreGlobalScalarSafeUtf8AndTransformsAreHonest() {
    const string source = "# é😀\r\n\r\né😀 &amp; \\* ` a\r\nb `\r\nnext\r\n\r\n```cs extra\r\nα😀\r\n\r\n```\r\n\r\n    indented 😀\r\n";
    var index = MarkdownParser.Parse(source);
    var utf8 = Encoding.UTF8.GetBytes(source);
    var strict = new UTF8Encoding(false, true);
    Assert.Equal(utf8.Length, index.SourceUtf8Bytes);
    foreach (var piece in index.Pieces) {
      Assert.InRange(piece.Source.Start, 0, utf8.Length);
      Assert.InRange(piece.Source.End, piece.Source.Start, utf8.Length);
      var original = strict.GetString(utf8, piece.Source.Start, piece.Source.End - piece.Source.Start);
      if (piece.Mapping == MarkdownSourceMapping.Exact) Assert.Equal(original, piece.Text);
    }
    var entity = Assert.Single(index.Pieces, p => p.Text == "&");
    Assert.Equal("&amp;", strict.GetString(utf8, entity.Source.Start, entity.Source.End - entity.Source.Start));
    var normalizedCode = Assert.Single(index.Pieces, p => p.Text == "a b");
    Assert.Equal(MarkdownSourceMapping.Containing, normalizedCode.Mapping);
    var codes = index.Contexts.Where(c => c.Kind == MarkdownElementKind.Code).ToArray();
    Assert.Equal(2, codes.Length);
    Assert.Equal("cs", Metadata(index, codes[0].Id, MarkdownValueKind.Language));
    Assert.Equal("extra", Metadata(index, codes[0].Id, MarkdownValueKind.FenceInfo));
    Assert.Equal("α😀\n\n", ContextText(index, codes[0]));
    Assert.Equal("indented 😀\n", ContextText(index, codes[1]));
    var unclosed = MarkdownParser.Parse("```\nlast");
    Assert.Equal("last\n", string.Concat(unclosed.Pieces.Select(p => p.Text)));
    Assert.Equal(MarkdownSourceMapping.Container, unclosed.Pieces[^1].Mapping);
    Assert.Throws<ArgumentException>(() => MarkdownParser.Parse("invalid \ud800"));
    Assert.Throws<InvalidOperationException>(() => new MarkdownSourceMap("😀").Convert(new(1, 2)));
  }

  [Fact]
  public void HeaderFragmentsKeepAnEmojiThatStraddlesTheSplit() {
    var text = new string('x', MarkdownParser.FragmentChars - 1) + "😀" + new string('y', MarkdownParser.FragmentChars);
    var index = MarkdownParser.Parse($"| {text} |\n| --- |\n| body |");
    var header = Assert.Single(index.Contexts, c => c.Kind == MarkdownElementKind.Cell && c.Header);
    Assert.Equal(text, ContextText(index, header));
    Assert.Contains(index.Pieces, p => p.Continued && p.Part > 0);
    Assert.All(index.Pieces, p => {
      Assert.True(p.Text.Length <= MarkdownParser.FragmentChars);
      Assert.False(p.Text.Length > 0 && char.IsLowSurrogate(p.Text[0]));
      Assert.False(p.Text.Length > 0 && char.IsHighSurrogate(p.Text[^1]));
    });
  }

  [Fact]
  public void OversizedFenceInfoIsOmittedWithoutLosingTheLanguage() {
    var index = MarkdownParser.Parse("```cs " + new string('a', 769) + "\nx\n```");
    var code = Assert.Single(index.Contexts, c => c.Kind == MarkdownElementKind.Code);
    Assert.Equal("cs", Metadata(index, code.Id, MarkdownValueKind.Language));
    Assert.DoesNotContain(ReadValues(index, code.Id), value => value.Kind == MarkdownValueKind.FenceInfo);
  }

  [Fact]
  public void UnknownNodesFailAndParserSourceAndTreesAreCollectible() {
    // A nested document is not a supported semantic container.
    var unknown = new MarkdownDocument { new MarkdownDocument() };
    Assert.Throws<NotSupportedException>(() => MarkdownParser.Extract("x", "x", unknown));
    var (index, references) = Detached();
    for (var attempt = 0; attempt < 3 && references.Any(r => r.IsAlive); attempt++) {
#pragma warning disable S1215 // This test explicitly verifies release of parser/source references.
      GC.Collect();
      GC.WaitForPendingFinalizers();
      GC.Collect();
#pragma warning restore S1215
    }
    Assert.All(references, reference => Assert.False(reference.IsAlive));
    Assert.Contains("retained", string.Concat(index.Pieces.Select(p => p.Text)), StringComparison.Ordinal);
    GC.KeepAlive(index);
  }

  [Fact]
  public async Task ConcurrentSharedParserMatchesSerialContextsPiecesMetadataAndSourceRanges() {
    string[] corpus = [
      "# café 😀\n\n> **bold** &amp; [late][ref]\n\n[ref]: https://example.test/é \"title\"\n",
      "| A | B |\n| :--- | ---: |\n| `é\\|β` | **tail** |\n",
      "3. parent\n\n   - child\n\n```csharp\nvar x = 1;\n```\n",
      "<div>literal</div>\n\n![alt](https://example.test/image)\n",
      "paragraph *é🙂* [link](../local)\n\n" + new string('x', MarkdownParser.FragmentChars + 1)
    ];
    string Snapshot(MarkdownRenderData index) => JsonSerializer.Serialize(new {
      index.SourceUtf8Bytes, index.Contexts, index.Pieces, index.Values, index.ReferencePackingRoots
    });
    var expected = corpus.Select(source => Snapshot(MarkdownParser.Parse(source))).ToArray();
    using var start = new Barrier(2);
    var workers = Enumerable.Range(0, 2).Select(lane => Task.Factory.StartNew(() => {
      for (int iteration = 0; iteration < corpus.Length; iteration++) {
        int sample = (iteration + lane) % corpus.Length;
        Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
        var actual = MarkdownParser.Parse(corpus[sample]);
        Assert.Equal(expected[sample], Snapshot(actual));
      }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
    await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  static (MarkdownRenderData Index, WeakReference[] References) Detached() {
    var source = "retained é😀 " + new string('a', 4000);
    var pipeline = new MarkdownPipelineBuilder().UsePipeTables(new PipeTableOptions { UseGfmRules = true }).UsePreciseSourceLocation().Build();
    var document = Markdown.Parse(source, pipeline);
    var paragraph = (ParagraphBlock)document[0];
    return (MarkdownParser.Extract(source, source, document),
      [new(source), new(document), new(paragraph), new(paragraph.Inline!)]);
  }

  static IEnumerable<MarkdownRenderContext> Ancestors(MarkdownRenderData index, int id) {
    for (var context = index.Contexts[id]; context.Parent >= 0; context = index.Contexts[context.Parent])
      yield return index.Contexts[context.Parent];
  }

  static string ContextText(MarkdownRenderData index, MarkdownRenderContext context) =>
    string.Concat(index.Pieces.Skip(context.FirstPiece).Take(context.PieceCount).Select(piece => piece.Text));

  static MarkdownValue[] ReadValues(MarkdownRenderData index, int id) {
    var context = index.Contexts[id];
    return index.Values.Skip(context.FirstValue).Take(context.ValueCount).ToArray();
  }

  static string Metadata(MarkdownRenderData index, int id, MarkdownValueKind kind) =>
    string.Concat(ReadValues(index, id).Where(value => value.Kind == kind).Select(value => value.Text));
}
