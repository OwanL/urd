using System.Text;
using Urd.Core.MarkdownRendering;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests;

public sealed class TranscriptMarkdownStructuralSettlementTests {
  static readonly TranscriptMarkdownIdentity Identity = new(Guid.NewGuid(), Guid.NewGuid(), 19);

  [Theory]
  [InlineData("<!--", "", "-->")]
  [InlineData("<?", "", "?>")]
  [InlineData("<![CDATA[", "", "]]>")]
  [InlineData("<!DOCTYPE ", "", ">")]
  [InlineData("<SCRIPT>", "", "</style>")]
  [InlineData("<div data-v='", "'>", " ")]
  [InlineData("<custom data-v='", "'>", " ")]
  public void OversizedHtmlOpenerSettlesBodyWithExactStreamingParity(string opening, string suffix, string closing) {
    var opener = opening + string.Concat(Enumerable.Repeat("é🌿", 1500)) + suffix + "\r\n";
    var body = string.Concat(Enumerable.Repeat("literal é🌿 " + new string('x', 90) + "\r\n", 30));
    var source = new StringBuilder(opener);
    var tail = new TranscriptMarkdownTail(Identity);
    var settled = new List<TranscriptMarkdownBlock>();
    Apply(opener);
    for (var index = 0; index < 24; index++) {
      source.Append(body);
      var update = Apply(body);
      Assert.True(update.Work.RetainedUtf8Bytes < 24 * 1024, $"Retained {update.Work.RetainedUtf8Bytes:N0} bytes.");
      if (index % 6 == 5) AssertParity(update);
    }
    Assert.NotEmpty(settled);
    foreach (var chunk in new[] { closing[..^1], closing[^1..] + "\r", "\n\r\n# after\r\n" }) {
      source.Append(chunk);
      AssertParity(Apply(chunk));
    }
    var final = Apply("", complete: true);
    AssertParity(final);
    Assert.Equal(0, final.Work.RetainedUtf8Bytes);

    TranscriptMarkdownTailRevision Apply(string text, bool complete = false) {
      var update = tail.Apply(tail.SourceUtf8Bytes, text, complete);
      settled.AddRange(update.Settled);
      return update;
    }

    void AssertParity(TranscriptMarkdownTailRevision update) {
      AssertProjection(source.ToString(), settled, update);
    }
  }

  [Fact]
  public void StoredTypeSevenHtmlDoesNotSealProseFromATruncatedOpener() {
    var opener = "<custom data-v='" + string.Concat(Enumerable.Repeat("é🌿", 1500)) + "'>\r\n";
    var body = string.Concat(Enumerable.Repeat("literal é🌿 " + new string('x', 90) + "\r\n", 30));
    string[] chunks = [opener, body, body, body, "\r\n# after\r\n"];
    var settled = new List<TranscriptMarkdownBlock>();
    Assert.True(TranscriptMarkdownFormatter.TrySettle(chunks, Identity, true, settled.Add, _ => { }, default,
        deferUnprovedSettlement: true));
    var expected = TranscriptMarkdownFormatter.Format(string.Concat(chunks), Identity).ToArray();
    Assert.Equal(MarkdownElementKind.Html, settled[0].Contexts[0].Kind);
    Assert.Equal(expected.Select(TranscriptMarkdownFormatter.Encode),
        settled.Select(TranscriptMarkdownFormatter.Stamp).Select(TranscriptMarkdownFormatter.Encode));
  }

  [Fact]
  public void ATypeSevenHtmlTagDoesNotInterruptAnOrdinaryParagraph() {
    var source = "ordinary paragraph\r\n<custom data-v='" + string.Concat(Enumerable.Repeat("é🌿", 1500)) + "'>\r\n";
    var tail = new TranscriptMarkdownTail(Identity, deferUnprovedSettlement: true);
    var update = tail.Apply(0, source);
    Assert.NotEmpty(update.Settled);
    Assert.All(update.Settled.Concat(update.Frontier), block =>
      Assert.Equal(MarkdownElementKind.Paragraph, block.Contexts[0].Kind));
  }

  [Theory]
  [InlineData("", "```", MarkdownValueKind.Language)]
  [InlineData("> ", "~~~~~", MarkdownValueKind.FenceInfo)]
  public void OversizedFenceMetadataIsPublishedOnceAndRetainedOnContinuedSlices(string quote, string marker, MarkdownValueKind kind) {
    var large = string.Concat(Enumerable.Repeat("é🌿&amp;", 700));
    string info = kind == MarkdownValueKind.Language ? large + " [extra]" : "text " + large + " [extra]";
    var source = new StringBuilder(quote + marker + info + "\r");
    var tail = new TranscriptMarkdownTail(Identity, deferUnprovedSettlement: true);
    var settled = new List<TranscriptMarkdownBlock>();
    tail.Apply(0, source.ToString());
    Append("\n");
    var batch = string.Concat(Enumerable.Repeat(quote + "code[index] " + new string('x', 129) + "é🌿\r\n", 38));
    for (int index = 0; index < 12; index++) {
      var update = Append(batch);
      Assert.InRange(update.Work.RetainedUtf8Bytes, 1, 16 * 1024);
      if (index % 4 == 3) AssertProjection(source.ToString(), settled, update);
    }
    Assert.True(settled.Count > 12);
    Assert.True(settled.Count(block => block.Kind == TranscriptMarkdownBlockKind.Value) > 1);
    Assert.Contains(settled, block => block.Kind == TranscriptMarkdownBlockKind.Markdown && block.Values.Any(value =>
      value.Kind == kind && value.Key is not null));
    foreach (var chunk in new[] { quote + marker + " \r", "\n\r\n# After\r\n" })
      AssertProjectionAfter(chunk);
    AssertProjectionAfter("", complete: true);

    TranscriptMarkdownTailRevision Append(string chunk, bool complete = false) {
      source.Append(chunk);
      var update = tail.Apply(tail.SourceUtf8Bytes, chunk, complete);
      settled.AddRange(update.Settled);
      return update;
    }

    void AssertProjectionAfter(string chunk, bool complete = false) {
      var update = Append(chunk, complete);
      AssertProjection(source.ToString(), settled, update);
    }
  }

  [Theory]
  [InlineData("\n")]
  [InlineData("\r\n")]
  public void CompletedLargeCodeLineResumesAtAnExactAtomWithoutWaitingForNextLine(string newline) {
    var source = new StringBuilder("```text\r\n");
    var tail = new TranscriptMarkdownTail(Identity, deferUnprovedSettlement: true);
    var settled = new List<TranscriptMarkdownBlock>();
    tail.Apply(0, source.ToString());
    // Force UTF-16 fragment boundaries to sometimes fall between surrogates.
    var batch = "array[index]" + string.Concat(Enumerable.Repeat("é🌿x🌿", 650));
    for (int index = 0; index < 7; index++)
      Assert.Empty(Append(batch).Settled);
    if (newline.StartsWith('\r')) Assert.Empty(Append("\r").Settled);
    var completedLine = Append("\n");
    Assert.True(completedLine.Settled.Count > 10);
    Assert.InRange(completedLine.Work.RetainedUtf8Bytes, 1, 8 * 1024);
    AssertProjection(source.ToString(), settled, completedLine);
    foreach (var chunk in new[] { "partial", "\r", "\n```", "\r", "\n\r\n[label][target]\r\n" }) {
      var update = Append(chunk);
      AssertProjection(source.ToString(), settled, update);
    }
    var laterRoots = string.Concat(Enumerable.Range(0, 16).Select(index => $"\r\n# Later {index} {new string('v', 300)}\r\n"));
    var unresolved = Append(laterRoots);
    Assert.Contains(unresolved.Frontier, block => block.Text.Any(piece => piece.Text.Contains("label", StringComparison.Ordinal)));
    Assert.DoesNotContain(settled, block => block.Text.Any(piece => piece.Text.Contains("label", StringComparison.Ordinal)));
    AssertProjection(source.ToString(), settled, unresolved);
    var definition = Append("\r\n[target]: https://example.test/destination\r\n");
    Assert.Contains(definition.Frontier, block => block.Contexts.Any(context => context.Kind == MarkdownElementKind.Link));
    AssertProjection(source.ToString(), settled, definition);
    var final = Append("", complete: true);
    AssertProjection(source.ToString(), settled, final);

    TranscriptMarkdownTailRevision Append(string chunk, bool complete = false) {
      source.Append(chunk);
      var update = tail.Apply(tail.SourceUtf8Bytes, chunk, complete);
      settled.AddRange(update.Settled);
      return update;
    }
  }

  [Fact]
  public void AnUnfinishedCodeLineCanStillChangeAllItsMappingsAndDefersWhenOversized() {
    const string opener = "```text\n";
    var tail = new TranscriptMarkdownTail(Identity, deferUnprovedSettlement: true);
    var source = new StringBuilder(opener);
    tail.Apply(0, opener);
    var batch = new string('x', 4090);
    for (int index = 0; index < 16; index++) {
      source.Append(batch);
      Assert.Empty(tail.Apply(tail.SourceUtf8Bytes, batch).Settled);
    }
    Assert.Throws<TranscriptSettlementRebuildException>(() => tail.Apply(tail.SourceUtf8Bytes, batch));
    // One late NUL changes the mapping of every fragment in the logical line.
    source.Append(batch).Append("\0\n```\n");
    var blocks = TranscriptMarkdownFormatter.Format(source.ToString(), Identity).ToArray();
    Assert.All(blocks, block => {
      Assert.InRange(TranscriptMarkdownFormatter.Encode(block).Length, 1, 16 * 1024);
      Assert.InRange(block.RecordCount, 1, 256);
    });
    var pieces = blocks.SelectMany(block => block.Text).Where(piece => piece.Text.StartsWith('x')).ToArray();
    Assert.NotEmpty(pieces);
    Assert.All(pieces, piece => Assert.Equal(MarkdownSourceMapping.Containing, piece.Mapping));
  }

  static void AssertProjection(string source, List<TranscriptMarkdownBlock> settled, TranscriptMarkdownTailRevision update) {
    var expected = TranscriptMarkdownFormatter.Format(source, Identity).ToArray();
    var actual = settled.Concat(update.Frontier).ToArray();
    Assert.Equal(expected.Length, actual.Length);
    Assert.Equal(actual.Length, actual.Select(block => block.Id).Distinct().Count());
    for (var index = 0; index < expected.Length; index++) {
      Assert.InRange(actual[index].RecordCount, 1, 256);
      var encoded = TranscriptMarkdownFormatter.Encode(actual[index]);
      Assert.InRange(encoded.Length, 1, 16 * 1024);
      Assert.Equal(TranscriptMarkdownFormatter.Encode(expected[index]), encoded);
    }
  }
}
