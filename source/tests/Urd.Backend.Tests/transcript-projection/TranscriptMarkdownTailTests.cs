using System.Globalization;
using System.Text;
using Urd.Core.MarkdownRendering;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests;

public sealed class TranscriptMarkdownTailTests {
  static readonly TranscriptMarkdownIdentity Identity = new(Guid.NewGuid(), Guid.NewGuid(), 17);

  [Theory]
  [InlineData("a title\r\n======\r\n\n| a | b |\n| :- | -: |\n| `x` | y |\n| partial | tail |\n")]
  [InlineData("1. one\n   > quote\n   lazy continuation\n\n   loose paragraph\n2. item\n\n   ~~~\n   code\n   ~~~\n")]
  [InlineData("<!-- comment\n~~~ disguised\n~~~\n-->\n\n<script>\nx\n</script>\n\n<p>raw</p>\n\nend\n")]
  [InlineData("[jump][a]\n\n```\nbody\n```\n\n[a]: https://example.org/first\n[a]: https://example.org/second\n\n![image][b]\n\n[b]: local.png\n")]
  [InlineData("[earlier]: https://example.org\n\n~~~\nbody\n~~~\n\n[later][EARLIER]\n")]
  [InlineData("leading é🌿\r\n\r\n````` lang arguments\r\n\r\n\t🌿\n  ````` not a closer\r  ````\r\n   `````` \t\r\n\nlast\n")]
  [InlineData("```\rbody\r```\r\n# tail\r\n\r\n~~~\nmore code\n~~~  \r\n")]
  public void EachRevisionMatchesWholeMessageAcrossScalarAppends(string markdown) {
    var tail = new TranscriptMarkdownTail(Identity);
    var settled = new List<TranscriptMarkdownBlock>();
    var source = new StringBuilder();
    long revision = 0;
    foreach (var scalar in markdown.EnumerateRunes()) {
      var text = scalar.ToString();
      source.Append(text);
      var update = tail.Apply(tail.SourceUtf8Bytes, text);
      Assert.Equal(++revision, update.Revision);
      Append(settled, update);
      AssertParity(source.ToString(), settled, update);
    }
    var final = tail.Apply(tail.SourceUtf8Bytes, "", complete: true);
    Assert.Equal(revision + 1, final.Revision);
    Assert.True(final.IsComplete);
    Assert.Empty(final.Frontier);
    Assert.Equal(0, final.Work.RetainedUtf8Bytes);
    Append(settled, final);
    AssertParity(markdown, settled, final);
  }

  [Theory]
  [InlineData(173, "``` language args\n", "```   \r\n")]
  [InlineData(1879, "~~~~~ lang\r\n", "  ~~~~~~\t\n")]
  [InlineData(581, "```\r", "```\r")]
  public void StreamedFenceSettlesThroughBoundedLineCheckpoints(int seed, string opener, string closer) {
    var random = new Random(seed);
    var body = string.Concat(Enumerable.Range(0, 5000).Select(i => (i % 11) switch {
      0 => "\r\n",
      1 => "~ ~ ~\n",
      2 => "``` not a closer\r",
      _ => $"{i:00} é界🌿 {new string('f', 92)}\r\n"
    }));
    const string prefix = "A leading paragraph\n\n";
    var markdown = $"{prefix}{opener}{body}{closer}\n# After\n\n[ref]: https://example.org\n\n[link][ref]\n";
    var tail = new TranscriptMarkdownTail(Identity);
    var settled = new List<TranscriptMarkdownBlock>();
    long formatted = 0;
    int consumed = 0, peakRetained = 0, beforeCloser = 0;
    int codeEnd = prefix.Length + opener.Length + body.Length;
    while (consumed < markdown.Length) {
      var end = Math.Min(markdown.Length, consumed + random.Next(800, 2100));
      if (end < markdown.Length && char.IsLowSurrogate(markdown[end])) end++;
      var update = tail.Apply(tail.SourceUtf8Bytes, markdown[consumed..end]);
      Assert.False(update.IsComplete);
      formatted += update.Work.FormattedUtf8Bytes;
      peakRetained = Math.Max(peakRetained, update.Work.RetainedUtf8Bytes);
      Append(settled, update);
      if (end <= codeEnd) beforeCloser = settled.Count;
      if (consumed == 0 || (consumed < codeEnd && end >= codeEnd))
        AssertParity(markdown[..end], settled, update);
      consumed = end;
    }
    var final = tail.Apply(tail.SourceUtf8Bytes, "", complete: true);
    Append(settled, final);
    AssertParity(markdown, settled, final);
    Assert.True(beforeCloser > 100);
    Assert.True(peakRetained < 12 * 1024, $"Retained {peakRetained:N0} bytes.");
    Assert.True(formatted < 7L * final.SourceUtf8Bytes, $"Formatted {formatted:N0} bytes for {final.SourceUtf8Bytes:N0} bytes.");
    Assert.True(final.Work.FormattedUtf8Bytes < 1024);
  }

  [Fact]
  public void CompletedRootKindsSettleAheadOfTheMutableFrontier() {
    string[] constructs = [
      $"A paragraph containing {new string('a', 512)} and é🌿.\r\n",
      "Heading\r\n=======\r\n",
      "---\r\n",
      "| a | b |\r\n| :- | -: |\r\n| `x` | y |\r\n",
      "1. first\r\n   continuation\r\n\r\n   loose paragraph\r\n2. second\r\n",
      "> quote\r\n> - nested\r\n>   continuation\r\n",
      "<!-- comment\r\n\r\nwith blank lines -->\r\n",
      "    indented code\r\n",
      "~~~ lang\r\nbody\r\n~~~\r\n"
    ];
    var tail = new TranscriptMarkdownTail(Identity);
    var source = new StringBuilder();
    var settled = new List<TranscriptMarkdownBlock>();
    foreach (var chunk in Enumerable.Repeat(constructs, 4).SelectMany(chunks => chunks)) {
      var text = chunk + "\r\n";
      source.Append(text);
      var update = tail.Apply(tail.SourceUtf8Bytes, text);
      Append(settled, update);
      AssertParity(source.ToString(), settled, update);
      Assert.True(update.Work.RetainedUtf8Bytes < 1500);
    }
    var expectedKinds = new[] { MarkdownElementKind.Paragraph, MarkdownElementKind.Heading, MarkdownElementKind.ThematicBreak,
      MarkdownElementKind.Table, MarkdownElementKind.List, MarkdownElementKind.Quote, MarkdownElementKind.Html, MarkdownElementKind.Code };
    Assert.All(expectedKinds, kind => Assert.Contains(settled, block => block.Contexts.Any(context => context.Kind == kind)));
  }

  [Theory]
  [InlineData("paragraph", 80, 22000)]
  [InlineData("heading", 80, 22000)]
  public void ClosedRootsKeepParsingWorkBounded(string kind, int appends, int maximumRetained) {
    var unit = kind == "paragraph" ? $"A paragraph with *emphasis* and {new string('b', 400)}.\n\n" : "## Consecutive section\n";
    var batch = string.Concat(Enumerable.Repeat(unit, 20));
    var tail = new TranscriptMarkdownTail(Identity);
    var settled = new List<TranscriptMarkdownBlock>();
    long formatted = 0;
    for (var index = 0; index < appends; index++) {
      var update = tail.Apply(tail.SourceUtf8Bytes, batch);
      Append(settled, update);
      Assert.True(update.Work.RetainedUtf8Bytes < maximumRetained, $"Retained {update.Work.RetainedUtf8Bytes:N0} bytes.");
      formatted += update.Work.FormattedUtf8Bytes;
    }
    var final = tail.Apply(tail.SourceUtf8Bytes, "", complete: true);
    Append(settled, final);
    AssertParity(string.Concat(Enumerable.Repeat(batch, appends)), settled, final);
    Assert.True(formatted < 6L * final.SourceUtf8Bytes, $"Formatted {formatted:N0} bytes for {final.SourceUtf8Bytes:N0} bytes.");
  }

  [Theory]
  [InlineData("[late][label]\n\n", "[label]: https://example.org\n")]
  [InlineData("![late][label]\n\n", "[label]: local.png\n")]
  [InlineData("- one\n- two\n", "\n- three\n")]
  [InlineData("a | b\n- | -\nx | y\n", "no pipe\n")]
  [InlineData("two\nlines\n", "===\r\n")]
  [InlineData("| a | b |\n", "| - | - |\n")]
  [InlineData("> quoted paragraph\n", "lazy continuation\n")]
  [InlineData("<!-- raw\n\n# not a heading\n", "-->\n")]
  public void OpenGrammarRemainsMutableWhenLaterInputMayReinterpretIt(string first, string second) {
    var tail = new TranscriptMarkdownTail(Identity);
    var start = tail.Apply(0, first);
    Assert.Empty(start.Settled);
    AssertParity(first, [], start);
    var next = tail.Apply(tail.SourceUtf8Bytes, second);
    AssertParity(first + second, next.Settled, next);
  }

  [Fact]
  public void AReferenceOnlyHoldsItsDependentSuffix() {
    var prefix = string.Concat(Enumerable.Repeat($"A paragraph with {new string('x', 430)}.\n\n", 44));
    const string use = "![alt][later]\n\n";
    const string definitions = "[later]: first.png\n[later]: second.png\n";
    var tail = new TranscriptMarkdownTail(Identity);
    var first = tail.Apply(0, prefix + use);
    Assert.NotEmpty(first.Settled);
    AssertParity(prefix + use, first.Settled, first);
    var final = tail.Apply(tail.SourceUtf8Bytes, definitions, complete: true);
    Assert.Contains(final.Settled, block => block.Contexts.Any(context => context.Kind == MarkdownElementKind.Image));
    AssertParity(prefix + use + definitions, first.Settled.Concat(final.Settled).ToArray(), final);
  }

  [Fact]
  public void AZeroAfterSettledCodeDoesNotChangeEarlierSourceMaps() {
    var markdown = "```text\n" + string.Concat(Enumerable.Repeat("A line of code with é and 🌿 in it.\r\n", 800));
    var tail = new TranscriptMarkdownTail(Identity);
    var start = tail.Apply(0, markdown);
    Assert.NotEmpty(start.Settled);
    var final = tail.Apply(tail.SourceUtf8Bytes, "nul\0\n```\n", complete: true);
    AssertParity(markdown + "nul\0\n```\n", start.Settled.Concat(final.Settled).ToArray(), final);
  }

  [Theory]
  [InlineData(89)]
  [InlineData(187)]
  [InlineData(3867)]
  public void RandomMarkdownAndAppendBoundariesMatchTheWholeMessage(int seed) {
    string[] independent = ["", "", "", "é🌿", "one", "# heading", "===", "---", " | a | b |", "| - | :-: |",
      "| `inner|pipe` | x |", "   ", "\\\ttext", "    indented", "1. item", "2. item", "- item", "> quote",
      ">   > nested", ">", "  ~~~", "```", "``` not a closer", "<!-- comment", "-->", "<a>", "</a>",
      "*em* &amp; `code`", "    lazy"];
    string[] withReferences = [.. independent, "[link][a]", "![image][b]", "[a]: https://example.org", "[b]: example.png"];
    string[] endings = ["\n", "\r", "\r\n"];
    var random = new Random(seed);
    var earlySettlements = 0;
    for (var sample = 0; sample < 40; sample++) {
      var lines = sample % 2 == 0 ? independent : withReferences;
      var source = string.Concat(Enumerable.Range(0, 50).Select(_ => lines[random.Next(lines.Length)] + endings[random.Next(endings.Length)]));
      var tail = new TranscriptMarkdownTail(Identity);
      var settled = new List<TranscriptMarkdownBlock>();
      for (var offset = 0; offset < source.Length;) {
        var end = Math.Min(source.Length, offset + random.Next(1, 45));
        if (end < source.Length && char.IsLowSurrogate(source[end])) end++;
        var update = tail.Apply(tail.SourceUtf8Bytes, source[offset..end]);
        Append(settled, update);
        AssertParity(source[..end], settled, update);
        offset = end;
      }
      earlySettlements += settled.Count;
      var final = tail.Apply(tail.SourceUtf8Bytes, "", complete: true);
      Append(settled, final);
      AssertParity(source, settled, final);
    }
    Assert.True(earlySettlements > 0);
  }

  [Theory]
  [InlineData(241)]
  [InlineData(901)]
  [InlineData(1709)]
  public void GeneratedNestedStructuresMatchTheOracleAtEveryChunk(int seed) {
    var random = new Random(seed);
    string[] endings = ["\r\n", "\n", "\r"];
    var source = new StringBuilder();
    for (var item = 0; item < 12; item++) {
      var eol = endings[random.Next(endings.Length)];
      source.Append(CultureInfo.InvariantCulture, $"> {item + 1}. outer é🌿{eol}>    - **nested {item}**{eol}");
      source.Append(CultureInfo.InvariantCulture, $">      > quote `a|b`{eol}>      > lazy continuation{eol}>{eol}");
      source.Append(CultureInfo.InvariantCulture, $">      | A | B |{eol}>      | :- | -: |{eol}>      | {item} | α🌿 |{eol}");
      source.Append(CultureInfo.InvariantCulture, $">{eol}>      ~~~text{eol}>      code {item}{eol}>      ~~~{eol}{eol}");
      source.Append(CultureInfo.InvariantCulture, $"[use {item}][label]{eol}{eol}");
    }
    source.Append("[label]: https://example.test/first\r\n[label]: https://example.test/ignored\r\n");
    var markdown = source.ToString();
    var tail = new TranscriptMarkdownTail(Identity);
    var settled = new List<TranscriptMarkdownBlock>();
    for (var offset = 0; offset < markdown.Length;) {
      // Single-scalar chunks repeatedly split CRLF and Markdown markers; larger
      // chunks also exercise transitions with several constructs in one append.
      var end = Math.Min(markdown.Length, offset + random.Next(1, 9));
      if (end < markdown.Length && char.IsLowSurrogate(markdown[end])) end++;
      var update = tail.Apply(tail.SourceUtf8Bytes, markdown[offset..end]);
      Append(settled, update);
      AssertParity(markdown[..end], settled, update);
      offset = end;
    }
    var final = tail.Apply(tail.SourceUtf8Bytes, "", complete: true);
    Append(settled, final);
    AssertParity(markdown, settled, final);
  }

  [Theory]
  [InlineData("table")]
  [InlineData("quoted-table")]
  [InlineData("loose-list")]
  [InlineData("tight-list")]
  [InlineData("quoted-tight-list")]
  [InlineData("quote")]
  [InlineData("direct-link")]
  [InlineData("html")]
  public void BenignLargeOpenConstructsSettleAtBoundedCadence(string kind) {
    var (opener, line, closer) = kind switch {
      "table" => ("| Name | Value |\r\n| :--- | ---: |\r\n", "| alpha é🌿 | **value** |\r\n", "\r\n"),
      "quoted-table" => ("> | Name | Value |\r\n> | :--- | ---: |\r\n", "> | alpha é🌿 | **value** |\r\n", "\r\n"),
      "loose-list" => ("", "- item with é🌿 and **value**\r\n\r\n", "\r\n"),
      "tight-list" => ("", "- item with é🌿 and **value**\r\n", "\r\n- late loose item\r\n"),
      "quoted-tight-list" => ("> 7) first\r\n", "> 8) item with é🌿 and **value**\r\n", ">\r\n> 9) late loose item\r\n"),
      "quote" => ("", "> quoted block with é🌿 and **value**\r\n>\r\n", "\r\n"),
      "direct-link" => ("", "A **paragraph** with [an explicit link](https://example.test/) and é🌿.\r\n\r\n", "\r\n"),
      "html" => ("<!-- open\r\n", "literal line with é🌿 and value\r\n", "-->\r\n"),
      _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
    var batch = string.Concat(Enumerable.Repeat(line, 40));
    var tail = new TranscriptMarkdownTail(Identity);
    var settled = new List<TranscriptMarkdownBlock>();
    var source = new StringBuilder(opener);
    var start = tail.Apply(0, opener);
    Append(settled, start);
    long formatted = start.Work.FormattedUtf8Bytes;
    var previousCount = 0;
    for (var index = 0; index < 48; index++) {
      source.Append(batch);
      var update = tail.Apply(tail.SourceUtf8Bytes, batch);
      Append(settled, update);
      formatted += update.Work.FormattedUtf8Bytes;
      Assert.True(update.Work.RetainedUtf8Bytes < 24 * 1024,
        $"{kind} retained {update.Work.RetainedUtf8Bytes:N0} bytes after batch {index}.");
      if ((index + 1) % 12 == 0) {
        Assert.True(settled.Count > previousCount, $"{kind} did not settle in batches {index - 10}–{index + 1}.");
        previousCount = settled.Count;
        AssertParity(source.ToString(), settled, update);
      }
    }
    source.Append(closer);
    var final = tail.Apply(tail.SourceUtf8Bytes, closer, complete: true);
    if (kind is "tight-list" or "quoted-tight-list") {
      Assert.True(final.ListLayout is { Loose: true, FirstOrder: 0 } layout && layout.EndOrder == settled.Count);
    }
    Append(settled, final);
    AssertParity(source.ToString(), settled, final);
    Assert.Equal(0, final.Work.RetainedUtf8Bytes);
    Assert.True(formatted < 12L * final.SourceUtf8Bytes,
      $"{kind} formatted {formatted:N0} bytes for {final.SourceUtf8Bytes:N0} bytes.");
  }

  [Theory]
  [InlineData(192)]
  [InlineData(581)]
  public void ProvisionalListLayoutIsReversibleAtPartialMarkers(int seed) {
    var random = new Random(seed);
    string[] eols = ["\n", "\r\n", "\r"];
    var markdown = string.Concat(Enumerable.Range(0, 200).Select(i => {
      var eol = eols[random.Next(eols.Length)];
      return $"- **item {i}** with α🌿{eol}  - nested `code`{eol}  - sibling *emphasis*{eol}";
    })) + "- still tight\r\n";
    var tail = new TranscriptMarkdownTail(Identity);
    var settled = new List<TranscriptMarkdownBlock>();
    for (var offset = 0; offset < markdown.Length;) {
      var end = Math.Min(markdown.Length, offset + random.Next(40, 1500));
      if (end < markdown.Length && char.IsLowSurrogate(markdown[end])) end++;
      Append(settled, tail.Apply(tail.SourceUtf8Bytes, markdown[offset..end]));
      offset = end;
    }
    Assert.NotEmpty(settled);
    foreach (var text in new[] { "\r", "\n", "-", "x", "\r", "\n", "\r\n- a different list\r\n" }) {
      markdown += text;
      var update = tail.Apply(tail.SourceUtf8Bytes, text);
      if (text == "-") Assert.True(update.ListLayout is { Loose: true });
      if (text == "x") Assert.True(update.ListLayout is { Loose: false });
      Append(settled, update);
      AssertParity(markdown, settled, update);
    }
    var final = tail.Apply(tail.SourceUtf8Bytes, "", complete: true);
    Append(settled, final);
    AssertParity(markdown, settled, final);
  }

  [Fact]
  public void InvalidOffsetsAndUnicodeDoNotAdvanceTheSource() {
    var tail = new TranscriptMarkdownTail(Identity);
    var start = tail.Apply(0, "🌿");
    Assert.Equal(4, start.SourceUtf8Bytes);
    Assert.Throws<ArgumentOutOfRangeException>(() => tail.Apply(2, "bad replay"));
    Assert.Throws<ArgumentOutOfRangeException>(() => tail.Apply(6, "gap"));
    Assert.Throws<EncoderFallbackException>(() => tail.Apply(4, "\uD83C"));
    var final = tail.Apply(4, "é", complete: true);
    Assert.Equal(2, final.Revision);
    Assert.Equal(6, final.SourceUtf8Bytes);
    AssertParity("🌿é", final.Settled, final);
    Assert.Throws<InvalidOperationException>(() => tail.Apply(6, "too late"));
  }

  static void Append(List<TranscriptMarkdownBlock> settled, TranscriptMarkdownTailRevision update) {
    if (update.ListLayout is { } layout) {
      for (var i = layout.FirstOrder; i < layout.EndOrder; i++) {
        var changed = layout.Apply(settled[i]);
        if (!ReferenceEquals(changed, settled[i])) settled[i] = TranscriptMarkdownFormatter.Stamp(changed);
      }
    }
    foreach (var block in update.Settled) {
      Assert.Equal(settled.Count, block.Order);
      settled.Add(block);
    }
  }

  static void AssertParity(string source, IReadOnlyList<TranscriptMarkdownBlock> settled, TranscriptMarkdownTailRevision update) {
    Assert.Equal(Encoding.UTF8.GetByteCount(source), update.SourceUtf8Bytes);
    var actual = settled.Concat(update.Frontier).ToArray();
    var expected = TranscriptMarkdownFormatter.Format(source, Identity).ToArray();
    Assert.True(expected.Length == actual.Length,
      $"Expected {expected.Length} blocks, got {actual.Length} at source tail {System.Text.Json.JsonSerializer.Serialize(source[Math.Max(0, source.Length - 120)..])}.");
    Assert.Equal(actual.Length, actual.Select(block => block.Id).Distinct().Count());
    for (var index = 0; index < actual.Length; index++) {
      Assert.Equal(index, actual[index].Order);
      Assert.Equal(expected[index].Id, actual[index].Id);
      Assert.Equal(expected[index].Source, actual[index].Source);
      Assert.Equal(expected[index].ContentStamp, actual[index].ContentStamp);
      Assert.Equal(TranscriptMarkdownFormatter.Encode(expected[index]), TranscriptMarkdownFormatter.Encode(actual[index]));
    }
  }
}
