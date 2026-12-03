using System.Text;
using Urd.Core.MarkdownRendering;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests;

public sealed class TranscriptMarkdownParagraphSettlementTests {
  static readonly TranscriptMarkdownIdentity Identity = new(Guid.NewGuid(), Guid.NewGuid(), 1);

  [Theory]
  [InlineData(119, " \t", "")]
  [InlineData(574, "\r\n", "")]
  [InlineData(631, "  \r\n", "")]
  [InlineData(871, "\\\n", "")]
  [InlineData(632, "\r\n", "> > ")]
  public void ByteAnchoredCutsKeepTextAndInlineStructureAcrossChunkSplits(int seed, string separator, string quote) {
    var random = new Random(seed);
    string[] words = ["café", "界", "plain", "🌱", "*a*", "**title**", "`code`", "&amp;"];
    var source = string.Concat(Enumerable.Range(0, 3600)
        .Select(_ => quote + words[random.Next(words.Length)] + " end" + separator)) + quote + "tail";
    var baseline = Replay(source, [source.Length]);
    var expected = TranscriptMarkdownFormatter.Format(source, Identity).ToArray();
    Assert.Equal(Atoms(expected), Atoms(baseline));
    Assert.All(baseline, block => Assert.InRange(TranscriptMarkdownFormatter.Encode(block).Length, 1,
        TranscriptMarkdownFormatter.MaxEncodedBytes));
    int budget = TranscriptMarkdownParagraphCheckpoint.SourceBudget;
    // Exercise the boundary before/exactly at/after the budget and hit scalar,
    // word, delimiter, CRLF and break offsets throughout the generated corpus.
    foreach (int step in new[] { 137, 509, 2049 }) {
      for (int delta = -2; delta <= 2; delta++) {
        var splits = Enumerable.Range(1, source.Length / step).Select(i => i * step)
            .Append(budget + delta).Append(source.Length).Distinct().Order().ToArray();
        var actual = Replay(source, splits);
        Assert.Equal(baseline.Select(block => block.ContentStamp), actual.Select(block => block.ContentStamp));
      }
    }
  }

  [Theory]
  [InlineData("*styled* `code` **strong** &amp; ", 850)]
  [InlineData("🌱", 8000)]
  [InlineData("a🙂🦊-", 3200)]
  [InlineData("!", 32000)]
  public void WordAndLiteralRunCutsDoNotDependOnAsciiLetters(string pattern, int count) {
    string source = "Opening: " + string.Concat(Enumerable.Repeat(pattern, count)) + " end";
    var together = Replay(source, [source.Length]);
    var streamed = Replay(source, Enumerable.Range(1, source.Length / 503).Select(i => i * 503).Append(source.Length).ToArray());
    Assert.Equal(Atoms(TranscriptMarkdownFormatter.Format(source, Identity).ToArray()), Atoms(together));
    Assert.Equal(together.Select(block => block.ContentStamp), streamed.Select(block => block.ContentStamp));
  }

  [Theory]
  [InlineData("\r\n")]
  [InlineData("  \r\n")]
  [InlineData("\\\n")]
  public void CutBeforeAQuotedContinuationDoesNotConsumeItsMappedBreak(string lineEnd) {
    int budget = TranscriptMarkdownParagraphCheckpoint.SourceBudget;
    string source = "> " + new string('a', budget - 19) + " end" + lineEnd + "> " + new string('b', 12000);
    var actual = Replay(source, [budget - 1, budget + 1, source.Length]);
    Assert.Equal(Atoms(TranscriptMarkdownFormatter.Format(source, Identity).ToArray()), Atoms(actual));
  }

  [Theory]
  [InlineData(572, "")]
  [InlineData(850, "> > ")]
  public void ConsecutiveGiantParagraphsHaveIndependentSourceAnchors(int count, string quote) {
    string first = quote + string.Concat(Enumerable.Repeat("A long first paragraph with *emphasis*. ", count)) + "tail\r\n\r\n";
    string source = first + quote + string.Concat(Enumerable.Repeat("A long second paragraph with `code`. ", 1100)) + "end";
    var together = Replay(source, [source.Length]);
    var separate = Replay(source, [first.Length, first.Length + 20, source.Length]);
    Assert.Equal(together.Select(block => block.ContentStamp), separate.Select(block => block.ContentStamp));
    Assert.Equal(Atoms(TranscriptMarkdownFormatter.Format(source, Identity).ToArray()), Atoms(together));
  }

  [Theory]
  [InlineData("> ", "", false)]
  [InlineData(">\t> ", "", true)]
  [InlineData("> ", "> ", false)]
  public void GiantQuotedSiblingKeepsTheSameAncestorsAcrossChunkSplits(string quote, string nextDepth, bool firstGiant) {
    string intro = firstGiant ? string.Concat(Enumerable.Repeat("The first giant paragraph. ", 1100)) + "first end" : "Short introduction.";
    string source = quote + intro + "\r\n" + quote.TrimEnd() + "\r\n" + quote + nextDepth
        + string.Concat(Enumerable.Repeat("The second paragraph has `code`. ", 900)) + "second end";
    int budget = TranscriptMarkdownParagraphCheckpoint.SourceBudget;
    var together = Replay(source, [source.Length], 2 * budget + 1024);
    var streamed = Replay(source, Enumerable.Range(1, source.Length / 503).Select(i => i * 503).Append(source.Length).ToArray(),
        2 * budget + 1024);
    Assert.Equal(Atoms(TranscriptMarkdownFormatter.Format(source, Identity).ToArray()), Atoms(together));
    Assert.Equal(together.Select(block => block.ContentStamp), streamed.Select(block => block.ContentStamp));
  }

  [Fact]
  public void AnAlreadySettledQuoteCanContinueIntoAGiantParagraph() {
    string intro = string.Concat(Enumerable.Repeat("> > A closed short paragraph.\n> >\n", 400));
    string giant = "> > " + string.Concat(Enumerable.Repeat("A giant paragraph following ordinary quote settlement. ", 900)) + "end";
    var tail = new TranscriptMarkdownTail(Identity);
    var before = tail.Apply(0, intro);
    Assert.NotEmpty(before.Settled);
    var during = tail.Apply(tail.SourceUtf8Bytes, giant);
    Assert.NotNull(during.ProvisionalParagraphFirstOrder);
    Assert.InRange(during.Work.RetainedUtf8Bytes, 0, 2 * TranscriptMarkdownParagraphCheckpoint.SourceBudget);
    var after = tail.Apply(tail.SourceUtf8Bytes, "", complete: true);
    var actual = before.Settled.Concat(during.Settled).Concat(after.Settled).ToArray();
    Assert.Equal(Atoms(TranscriptMarkdownFormatter.Format(intro + giant, Identity).ToArray()), Atoms(actual));
  }

  [Fact]
  public void SetextRepairInASecondQuotedParagraphPreservesThePriorQuoteOrigin() {
    const string intro = "> > A short first paragraph.\r\n> >\r\n";
    string giant = "> > " + string.Concat(Enumerable.Repeat("A long second paragraph. ", 1000)) + "end";
    string source = intro + giant + "\r\n> > ===\r\n";
    var tail = new TranscriptMarkdownTail(Identity);
    var before = tail.Apply(0, intro + giant);
    Assert.NotEmpty(before.Settled);
    var after = tail.Apply(tail.SourceUtf8Bytes, source[(intro.Length + giant.Length)..], complete: true, (from, through) => {
      Assert.Equal(intro.Length, from);
      return source[from..through];
    });
    Assert.Equal(1, after.ReplacingSettledFrom);
    var actual = before.Settled.Take(1).Concat(after.Settled).ToArray();
    Assert.Equal(Atoms(TranscriptMarkdownFormatter.Format(source, Identity).ToArray()), Atoms(actual));
  }

  [Theory]
  [InlineData("\r\n===\r\n", MarkdownElementKind.Heading)]
  [InlineData("\n---\n", MarkdownElementKind.Heading)]
  [InlineData(" | Column |\r\n--- | ---\r\n", MarkdownElementKind.Table)]
  public void LateBlockGrammarReplacesTheAffectedRangeAtomically(string flip, MarkdownElementKind kind) {
    string prefix = string.Concat(Enumerable.Repeat("Café 🌱 names and prose with **local styling**. ", 620)) + "last";
    var tail = new TranscriptMarkdownTail(Identity);
    var first = tail.Apply(0, prefix);
    Assert.NotEmpty(first.Settled);
    Assert.InRange(first.Work.RetainedUtf8Bytes, 1, TranscriptMarkdownParagraphCheckpoint.SourceBudget);
    int reads = 0;
    var final = tail.Apply(tail.SourceUtf8Bytes, flip, complete: true, readRange: (start, end) => {
      ++reads;
      Assert.Equal(0, start);
      Assert.InRange(end, TranscriptMarkdownParagraphCheckpoint.SourceBudget, Encoding.UTF8.GetByteCount(prefix));
      return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(prefix), start, end - start);
    });
    Assert.Equal(1, reads);
    Assert.Equal(0, final.ReplacingSettledFrom);
    Assert.Contains(final.Settled.SelectMany(block => block.Contexts), context => context.Kind == kind);
    Assert.Equal(TranscriptMarkdownFormatter.Format(prefix + flip, Identity).Select(block => block.ContentStamp),
        final.Settled.Select(block => block.ContentStamp));
  }

  [Fact]
  public void LateSetextKeepsTheIndependentPrefixAndRevisesStoredSeeks() {
    const string intro = "An independent opening paragraph.\r\n\r\n";
    string body = string.Concat(Enumerable.Repeat("a long paragraph with words and *inline* prose ", 900)) + "last";
    const string flip = "\r\n==\r\n";
    var tail = new TranscriptMarkdownTail(Identity);
    var initial = tail.Apply(0, intro + body);
    var opening = initial.Settled[0];
    Assert.Equal(intro.TrimEnd().Length, opening.Source.End);
    var final = tail.Apply(tail.SourceUtf8Bytes, flip, complete: true, readRange: (from, through) => {
      Assert.Equal(intro.Length, from);
      return body[..(through - from)];
    });
    Assert.Equal(opening.Order + 1, final.ReplacingSettledFrom);
    var expected = TranscriptMarkdownFormatter.Format(intro + body + flip, Identity).ToArray();
    Assert.Equal(expected.Select(block => block.ContentStamp), new[] { opening }.Concat(final.Settled).Select(block => block.ContentStamp));
    var sought = TranscriptMarkdownFormatter.TryReadStored([intro + body[..(16 * 1024)], body[(16 * 1024)..], flip],
        Identity, -1, 4, localImages: true, CancellationToken.None);
    Assert.NotNull(sought);
    Assert.Equal(expected.Take(4).Select(block => block.ContentStamp), sought.Blocks.Select(block => block.ContentStamp));
  }

  [Fact]
  public void APartialSetextFlipCanBeUndoneWithoutMovingTheOriginalCuts() {
    string giant = string.Concat(Enumerable.Repeat("A paragraph with a great many words. ", 950)) + "last";
    var tail = new TranscriptMarkdownTail(Identity);
    var original = tail.Apply(0, giant);
    var source = giant + "\r\n=";
    var provisional = tail.Apply(tail.SourceUtf8Bytes, "\r\n=", complete: false, ReadRange);
    Assert.Equal(0, provisional.ReplacingSettledFrom);
    Assert.Contains(provisional.Frontier.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Heading);
    Assert.InRange(provisional.Work.RetainedUtf8Bytes, 1, TranscriptMarkdownParagraphCheckpoint.SourceBudget);
    source += "x";
    var restored = tail.Apply(tail.SourceUtf8Bytes, "x", complete: false, ReadRange);
    Assert.Equal(original.Settled.Select(block => block.ContentStamp), restored.Settled.Select(block => block.ContentStamp));
    Assert.Equal(Atoms(TranscriptMarkdownFormatter.Format(source, Identity).ToArray()),
        Atoms(restored.Settled.Concat(restored.Frontier).ToArray()));

    string ReadRange(int from, int to) => source[from..to];
  }

  [Fact]
  public void LosingAnInlineSpanAcrossACutDoesNotAffectAdjacentTextOrMarkup() {
    string before = string.Concat(Enumerable.Repeat("words before *local* formatting ", 210));
    string spanning = "**" + string.Concat(Enumerable.Repeat("extended strong text ", 140)) + "strong end**";
    const string after = " and *another separate span* to close.";
    string source = before + spanning + after;
    var actual = Atoms(Replay(source, [source.Length])).ToArray();
    var expected = Atoms(TranscriptMarkdownFormatter.Format(source, Identity).ToArray()).ToArray();
    Assert.NotEqual(expected.Where(atom => atom.Source.Start >= before.Length && atom.Source.Start < before.Length + spanning.Length),
        actual.Where(atom => atom.Source.Start >= before.Length && atom.Source.Start < before.Length + spanning.Length));
    Assert.Equal(expected.Where(atom => atom.Source.End <= before.Length || atom.Source.Start >= before.Length + spanning.Length),
        actual.Where(atom => atom.Source.End <= before.Length || atom.Source.Start >= before.Length + spanning.Length));
  }

  static TranscriptMarkdownBlock[] Replay(string source, int[] splits, int maximumRetention =
      TranscriptMarkdownParagraphCheckpoint.SourceBudget + 4 * TranscriptMarkdownParagraphCheckpoint.LookaheadChars) {
    var tail = new TranscriptMarkdownTail(Identity);
    var blocks = new List<TranscriptMarkdownBlock>();
    int start = 0;
    foreach (int split in splits) {
      int end = split;
      if (end < source.Length && char.IsLowSurrogate(source[end])) end++;
      if (end <= start) continue;
      var update = tail.Apply(tail.SourceUtf8Bytes, source[start..end]);
      Assert.Null(update.ReplacingSettledFrom);
      Assert.InRange(update.Work.RetainedUtf8Bytes, 0, maximumRetention);
      blocks.AddRange(update.Settled);
      start = end;
    }
    blocks.AddRange(tail.Apply(tail.SourceUtf8Bytes, "", complete: true).Settled);
    Assert.Equal(blocks.Count, blocks.Select(block => block.Id).Distinct().Count());
    return blocks.ToArray();
  }

  static IEnumerable<(string Text, MarkdownTextKind Kind, MarkdownSourceRange Source, string Contexts)> Atoms(
      TranscriptMarkdownBlock[] blocks) {
    foreach (var block in blocks) {
      foreach (var piece in block.Text) {
        var ancestry = new StringBuilder();
        for (int id = piece.Context; id > 0; id = block.Contexts[id - 1].Parent) {
          var context = block.Contexts[id - 1];
          ancestry.Append(context.Kind).Append(':').Append(context.SourceStart).Append('/');
        }
        var scope = ancestry.ToString();
        int start = piece.Source.Start;
        foreach (var rune in piece.Text.EnumerateRunes()) {
          int end = start + rune.Utf8SequenceLength;
          yield return (rune.ToString(), piece.Kind,
            piece.Mapping == MarkdownSourceMapping.Exact ? new(start, end) : piece.Source, scope);
          start = end;
        }
      }
    }
  }
}
