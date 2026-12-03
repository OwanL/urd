using System.Text;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests;

public sealed class TranscriptMarkdownQuoteSettlementTests {
  static readonly TranscriptMarkdownIdentity Identity = new(Guid.NewGuid(), Guid.NewGuid(), 27);

  [Theory]
  [InlineData(">>", "> >", "> >")]
  [InlineData("   >  > ", ">> ", " > >")]
  [InlineData(">", "> ", ">")]
  public void ClosedQuotedBlocksSettleWithDifferentPhysicalMarkers(string first, string next, string blank) {
    var tail = new TranscriptMarkdownTail(Identity);
    var source = new StringBuilder();
    var settled = new List<TranscriptMarkdownBlock>();
    long formatted = 0;
    for (var batch = 0; batch < 20; batch++) {
      var text = string.Concat(Enumerable.Range(0, 50).Select(index =>
          $"{(index % 2 == 0 ? first : next)} paragraph {batch}-{index} é🌿 with *emphasis*\r\n{blank}\r\n"));
      var update = Apply(text);
      formatted += update.Work.FormattedUtf8Bytes;
      Assert.True(update.Work.RetainedUtf8Bytes < 24 * 1024, $"Retained {update.Work.RetainedUtf8Bytes:N0} bytes.");
      if (batch % 4 == 0) AssertParity(source.ToString(), settled, update);
    }
    Assert.True(settled.Count > 5);
    Assert.True(formatted < 12L * tail.SourceUtf8Bytes);

    // A lazy continuation, a change of quote depth, and consecutive quotes
    // must all retain the source origins of the previously settled ancestry.
    foreach (var text in new[] { $"{next} last paragraph\r\n", "lazy continuation\r\n", "\r\n", "> outer\r\n", "> > nested\r\n", "\r\n", "> separate quote\r\n", "\r\n# Outside\r\n" }) {
      var update = Apply(text);
      AssertParity(source.ToString(), settled, update);
    }
    AssertParity(source.ToString(), settled, Apply("", complete: true));

    TranscriptMarkdownTailRevision Apply(string text, bool complete = false) {
      source.Append(text);
      var update = tail.Apply(tail.SourceUtf8Bytes, text, complete);
      settled.AddRange(update.Settled);
      return update;
    }
  }

  static void AssertParity(string source, IReadOnlyList<TranscriptMarkdownBlock> settled, TranscriptMarkdownTailRevision update) {
    Assert.Equal(Encoding.UTF8.GetByteCount(source), update.SourceUtf8Bytes);
    var expected = TranscriptMarkdownFormatter.Format(source, Identity).ToArray();
    var actual = settled.Concat(update.Frontier).ToArray();
    Assert.Equal(expected.Length, actual.Length);
    Assert.Equal(actual.Length, actual.Select(block => block.Id).Distinct().Count());
    for (var index = 0; index < expected.Length; index++)
      Assert.Equal(TranscriptMarkdownFormatter.Encode(expected[index]), TranscriptMarkdownFormatter.Encode(actual[index]));
  }
}
