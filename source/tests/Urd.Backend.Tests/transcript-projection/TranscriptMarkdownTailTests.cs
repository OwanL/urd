using System.Text;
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
