using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests;

public sealed class TranscriptMarkdownReferenceParseBudgetTests {
  static readonly TranscriptMarkdownIdentity Identity = new(Guid.Empty, Guid.Empty, 1);
  const string Filler = "Independent ordinary paragraph.\n\n";

  [Fact]
  public void RepeatedSettledDefinitionDefersBeforeRereading() {
    string prefix = "[destination]: /" + new string('q', 48 * 1024) + "\n\n" + string.Concat(Enumerable.Repeat(Filler, 400));
    string suffix = string.Concat(Enumerable.Repeat("Follow [destination] for details.\n\n", 400));
    string source = prefix + suffix;
    var tail = new TranscriptMarkdownTail(Identity, deferUnprovedSettlement: true);
    int reads = 0;
    string Read(int start, int end) { reads++; return source[start..end]; }
    for (int start = 0; start < prefix.Length; start += 4096)
      tail.Apply(start, prefix.Substring(start, Math.Min(4096, prefix.Length - start)), false, Read);
    Assert.Throws<TranscriptSettlementRebuildException>(() => tail.Apply(prefix.Length, suffix, false, Read));
    Assert.Equal(0, reads);
  }

  [Fact]
  public void RepeatedLocalDefinitionDefersButExactPathRemainsAvailable() {
    string source = string.Concat(Enumerable.Repeat("[item][key]\n\n", 80)) + "[key]: /" + new string('x', 16 * 1024) + "\n";
    var bounded = new TranscriptMarkdownTail(Identity, deferUnprovedSettlement: true);
    Assert.Throws<TranscriptSettlementRebuildException>(() => bounded.Apply(0, source, true));
    var exact = new TranscriptMarkdownTail(Identity);
    var actual = exact.Apply(0, source, true).Settled;
    var oracle = TranscriptMarkdownFormatter.Format(source, Identity).ToArray();
    Assert.NotEmpty(actual);
    Assert.Equal(oracle.Select(block => block.ContentStamp), actual.Select(block => block.ContentStamp));
  }

  [Theory]
  [InlineData("![alt][KEY]", "[key]: /small \"")]
  [InlineData("[key][]", "[key]: /")]
  public void LargeLocalValuesAreChargedForEveryReference(string use, string definition) {
    string closing = definition.EndsWith('"') ? "\"" : "";
    string source = string.Concat(Enumerable.Repeat(use + "\n\n", 80)) + definition + new string('x', 16 * 1024) + closing + "\n";
    var tail = new TranscriptMarkdownTail(Identity, deferUnprovedSettlement: true);
    Assert.Throws<TranscriptSettlementRebuildException>(() => tail.Apply(0, source, true));
  }

  [Fact]
  public void OrdinaryRepeatedReferencesRemainForeground() {
    string source = "[key]: /small \"title\"\n\n" + string.Concat(Enumerable.Repeat("[item][key]\n\n", 100));
    var bounded = new TranscriptMarkdownTail(Identity, deferUnprovedSettlement: true);
    var exact = new TranscriptMarkdownTail(Identity);
    var actual = bounded.Apply(0, source, true).Settled;
    var expected = exact.Apply(0, source, true).Settled;
    Assert.Equal(expected.Select(block => block.ContentStamp), actual.Select(block => block.ContentStamp));
  }
}
