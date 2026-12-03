using System.Text;
using Urd.Core.MarkdownRendering;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests;

public sealed class TranscriptMarkdownQuotedFenceTests {
  static readonly TranscriptMarkdownIdentity Identity = new(Guid.NewGuid(), Guid.NewGuid(), 19);

  [Theory]
  [InlineData("> ", "```text opts", "> ``` \t\r\n")]
  [InlineData(">>", "~~~~~text opts", "> >   ~~~~~~\r\n")]
  [InlineData("   >  >  > ", "  ```text opts", ">>>  ```\r\n")]
  public void ExplicitQuoteFencesSettleBeforeClosing(string prefix, string opener, string closer) {
    var leading = $"Unquoted lead é🌿.\r\n\r\n{prefix}# Before\r\n{prefix}\r\n";
    var source = new StringBuilder(leading + prefix + opener + "\r\n");
    var tail = new TranscriptMarkdownTail(Identity);
    var settled = new List<TranscriptMarkdownBlock>();
    Apply(source.ToString());
    var random = new Random(173);
    var batch = string.Concat(Enumerable.Range(0, 70).Select(i => (i % 13) switch {
      0 => prefix.TrimEnd() + "\r\n",
      1 => prefix + "```` no closing here\r\n",
      2 => prefix + "~~~~~~ no closing here\n",
      _ => $"{prefix}{i:000} é界🌿 {new string('f', 106)}\r\n"
    }));
    long formatted = 0;
    for (var repeat = 0; repeat < 12; repeat++) {
      for (int start = 0, end; start < batch.Length; start = end) {
        end = Math.Min(batch.Length, start + random.Next(600, 2300));
        if (end < batch.Length && char.IsLowSurrogate(batch[end])) end++;
        var chunk = batch[start..end];
        source.Append(chunk);
        var update = Apply(chunk);
        formatted += update.Work.FormattedUtf8Bytes;
        Assert.True(update.Work.RetainedUtf8Bytes < 12 * 1024, $"Retained {update.Work.RetainedUtf8Bytes:N0} bytes.");
      }
    }
    Assert.True(settled.Count > 12, $"Settled only {settled.Count} blocks before the closer.");
    Assert.True(formatted < 9L * tail.SourceUtf8Bytes);
    Assert.Contains(settled, block => block.Contexts.Any(context => context.Kind == MarkdownElementKind.Code
      && context.Flags.HasFlag(TranscriptMarkdownContextState.ContinuesBefore)));

    // Keep the partial closer and a following paragraph revisable. The
    // unmarked line is a lazy continuation of that paragraph, not a new root.
    foreach (var chunk in new[] { closer[..^1], "\n", prefix + "quoted paragraph\r\n", "lazy continuation\r\n", "\r\n# Outside\r\n" }) {
      source.Append(chunk);
      var update = Apply(chunk);
      AssertParity(source.ToString(), settled, update);
    }
    var final = Apply("", complete: true);
    AssertParity(source.ToString(), settled, final);
    Assert.Equal(0, final.Work.RetainedUtf8Bytes);

    TranscriptMarkdownTailRevision Apply(string text, bool complete = false) {
      var update = tail.Apply(tail.SourceUtf8Bytes, text, complete);
      settled.AddRange(update.Settled);
      return update;
    }
  }

  [Theory]
  [InlineData("")]
  [InlineData("no quote marker\r\n")]
  [InlineData("> outer paragraph\r\nlazy continuation\r\n\r\n# Outside\r\n")]
  [InlineData("> > ```\r\n> outer paragraph\r\nlazy continuation\r\n\r\n# Outside\r\n")]
  public void ExhaustingTheQuoteStackOrTheSourcePreservesTheOracle(string ending) {
    const string opener = "> earlier content\r\n> > ```\r\n";
    var body = string.Concat(Enumerable.Range(0, 170).Select(i => $"> > {i} cafés 🌿 {new string('x', 84)}\r\n"));
    var tail = new TranscriptMarkdownTail(Identity);
    var start = tail.Apply(0, opener + body);
    Assert.NotEmpty(start.Settled);
    var next = tail.Apply(tail.SourceUtf8Bytes, ending);
    var settled = start.Settled.Concat(next.Settled).ToArray();
    AssertParity(opener + body + ending, settled, next);
    var final = tail.Apply(tail.SourceUtf8Bytes, "", complete: true);
    AssertParity(opener + body + ending, settled.Concat(final.Settled).ToArray(), final);
  }

  [Fact]
  public void FutureTabExpansionCanReuseTheOriginalFenceAnchor() {
    var (initial, opener, tabbed, suffix) = TabAnchorSource();
    var tail = new TranscriptMarkdownTail(Identity);
    var first = tail.Apply(0, initial);
    Assert.Contains(first.Settled, block => block.Source.Start == opener);
    var next = tail.Apply(tail.SourceUtf8Bytes, tabbed);
    AssertParity(initial + tabbed, first.Settled.Concat(next.Settled).ToArray(), next);
    var final = tail.Apply(tail.SourceUtf8Bytes, suffix, complete: true);
    AssertParity(initial + tabbed + suffix, first.Settled.Concat(next.Settled).Concat(final.Settled).ToArray(), final);
  }

  [Fact]
  public void StoredSeekWaitsForLaterBlocksAtTheFenceAnchor() {
    var (initial, opener, tabbed, suffix) = TabAnchorSource();
    var markdown = initial + tabbed + suffix;
    var expected = TranscriptMarkdownFormatter.ReadWholeWindow(markdown, Identity, opener, limit: 1,
        localImages: true, cancellation: default);
    var actual = TranscriptMarkdownFormatter.ReadStored(markdown, Identity, opener, limit: 1);
    var expectedBlock = Assert.Single(expected.Blocks);
    Assert.Equal(opener, expectedBlock.Source.Start);
    Assert.Contains(expectedBlock.Text, piece => piece.Text.Contains('y'));
    Assert.Equal(TranscriptMarkdownFormatter.Encode(expectedBlock), TranscriptMarkdownFormatter.Encode(Assert.Single(actual.Blocks)));
    Assert.Equal(expected.HasBefore, actual.HasBefore);
    Assert.Equal(expected.HasAfter, actual.HasAfter);
  }

  static (string Initial, int Opener, string Tabbed, string Suffix) TabAnchorSource() {
    var prefix = $"> # {new string('h', 3750)}\n> ```text\n";
    var opener = prefix.IndexOf("```", StringComparison.Ordinal);
    var body = string.Concat(Enumerable.Repeat("> " + new string('x', 420) + "\n", 58));
    var tabbed = string.Concat(Enumerable.Repeat("> \t" + new string('y', 420) + "\n", 24));
    return (prefix + body, opener, tabbed, "> ```\n> paragraph\n\nlater\n");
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
