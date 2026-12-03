using System.Text;
using Urd.Core.MarkdownRendering;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests;

public sealed class TranscriptMarkdownReferenceSettlementTests {
  static readonly TranscriptMarkdownIdentity Identity = new(Guid.NewGuid(), Guid.NewGuid(), 4);
  const string Filler = "A paragraph with some independent text and **emphasis**.\n\n";

  [Theory]
  [InlineData("[Café   au lait]", "[cafe au lait]: https://example.test/first", false)]
  [InlineData("[CAFÉ au lait][]", "[cafe au lait]: https://example.test/first", false)]
  [InlineData("[caption][café\tau lait]", "[CAFE au lait]: https://example.test/first", false)]
  [InlineData("![alt *em*][café   au lait]", "[CAFE au lait]: ./first.png", true)]
  [InlineData("# [Café au lait]", "[CAFE au lait]: /heading", false)]
  [InlineData("[Café au lait]\r\n===============", "[CAFE au lait]: /heading", false)]
  public void LateNormalizedReferenceRepairsOnlyItsPreviouslyRenderedSource(string use, string definition, bool image) {
    var source = new Session();
    source.Append(use + "\r\n\r\n");
    for (int index = 0; index < 48; index++)
      Assert.InRange(source.Append(string.Concat(Enumerable.Repeat(Filler, 115))).Work.RetainedUtf8Bytes, 0, 16 * 1024);
    var first = source.Settled[0];
    Assert.DoesNotContain(first.Contexts, c => c.Kind is MarkdownElementKind.Link or MarkdownElementKind.Image);
    string[] stable = source.Settled.Skip(1).Select(block => block.ContentStamp).ToArray();
    var update = source.Append($"[cafe au lait]: <invalid destination\r\n\r\n{definition}\r\n\r\n");
    var repair = Assert.Single(update.ReferenceRepairs!);
    Assert.Equal(0, repair.FirstOrder);
    Assert.Equal([new MarkdownSourceRange(0, Encoding.UTF8.GetByteCount(use))], source.Rereads);
    Assert.Contains(source.Settled[0].Contexts, c => c.Kind == (image ? MarkdownElementKind.Image : MarkdownElementKind.Link));
    Assert.Equal(stable, source.Settled.Skip(1).Take(stable.Length).Select(block => block.ContentStamp));
    Assert.True(update.Work.FormattedUtf8Bytes < 16 * 1024);
    source.AssertOracle(update);

    // A later equivalent label must not change a definition that has become stable.
    source.Append(string.Concat(Enumerable.Repeat(Filler, 100)));
    source.Rereads.Clear();
    var final = source.Append($"[CAFE AU LAIT]: /ignored.png\r\n\r\n{use}\r\n", complete: true);
    Assert.Null(final.ReferenceRepairs);
    Assert.Empty(source.Rereads);
    source.AssertOracle(final);
  }

  [Fact]
  public void AProvisionalDefinitionCanGrowAndDisappearBeforeAnotherOneWins() {
    var source = new Session();
    source.Append("[link][ref]\n\n" + string.Concat(Enumerable.Repeat(Filler, 120)));
    foreach (string text in new[] { "[ref]: <https://example.test/a>", " trailing junk", "\n\n[REF]: /winner\n\n",
        string.Concat(Enumerable.Repeat(Filler, 120)), "[ref]: /ignored\n\n[ref]" }) {
      var update = source.Append(text);
      source.AssertOracle(update);
    }
    source.AssertOracle(source.Append("", complete: true));
  }

  [Fact]
  public void DetachedReferenceValuesCanGrowTheRangeWithoutRepackingItsNeighbors() {
    var source = new Session();
    source.Append("[jump][ref]\n\n" + string.Concat(Enumerable.Repeat(Filler, 500)));
    var suffix = source.Settled.Skip(1).Select(block => (block.Id, block.ContentStamp)).ToArray();
    var final = source.Append($"[ref]: https://example.test/{new string('x', 25 * 1024)}\n", complete: true);
    var repair = Assert.Single(final.ReferenceRepairs!);
    Assert.Equal(1, repair.OldCount);
    Assert.Contains(repair.Blocks, block => block.Kind == TranscriptMarkdownBlockKind.Value);
    Assert.Equal(suffix, source.Settled.Skip(repair.Blocks.Count).Take(suffix.Length).Select(block => (block.Id, block.ContentStamp)));
    source.AssertOracle(final);
  }

  [Fact]
  public void HighFanoutOnlyReplaysBoundedGroupsOfDependentRoots() {
    var source = new Session();
    const string use = "Resolve it when [destination] is defined.\n\n";
    const string unrelated = "This independently unresolved [other] stays unchanged.\n\n";
    var stableStarts = new List<int>();
    for (int batch = 0; batch < 25; batch++) {
      stableStarts.Add(source.SourceBytes);
      var update = source.Append(unrelated + string.Concat(Enumerable.Repeat(use, 160)));
      Assert.InRange(update.Work.RetainedUtf8Bytes, 0, 512);
    }
    var stable = source.Settled.Where(block => stableStarts.Contains(block.Source.Start)).ToArray();
    Assert.Equal(stableStarts.Count, stable.Length);
    Assert.True(source.Settled.Count >= 4000);

    var final = source.Append("[destination]: https://example.test/\n", complete: true);
    Assert.InRange(final.ReferenceRepairs!.Count, 3998, 4000);
    Assert.InRange(source.Rereads.Count, 25, 50);
    Assert.All(source.Rereads, range => {
      Assert.InRange(range.End - range.Start, 1, 8 * 1024);
      Assert.DoesNotContain(stableStarts, start => start >= range.Start && start < range.End);
    });
    Assert.Equal(stable, source.Settled.Where(block => stableStarts.Contains(block.Source.Start)));
    source.AssertOracle(final);
  }

  [Fact]
  public void BoundedReferenceRepairPreservesOracle() {
    var source = new Session(deferUnprovedSettlement: true);
    source.Append("See [destination].\n\n" + string.Concat(Enumerable.Repeat(Filler, 120)));
    var final = source.Append("[destination]: https://example.test/ \"title\"\n", complete: true);
    Assert.NotEmpty(final.ReferenceRepairs!);
    source.AssertOracle(final);
  }

  [Fact]
  public void ExcessiveReferenceRepairFallsBackBeforeRereadingAllDependentRoots() {
    var source = new Session(deferUnprovedSettlement: true);
    const string use = "Resolve it when [destination] is defined.\n\n";
    for (int batch = 0; batch < 25; batch++)
      source.Append(string.Concat(Enumerable.Repeat(use, 160)));
    source.Rereads.Clear();

    Assert.Throws<TranscriptSettlementRebuildException>(() => source.Append("[destination]: https://example.test/\n", complete: true));
    Assert.True(source.Rereads.Sum(range => range.End - range.Start) <= 64 * 1024);
  }

  [Fact]
  public void ExpandedReferenceRepairFallsBackBeforeReplay() {
    var source = new Session(deferUnprovedSettlement: true);
    const string use = "Follow [destination] for details.\n\n";
    string prefix = string.Concat(Enumerable.Repeat(use, 256)) + "Unrelated recent paragraph.\n\n";
    for (int start = 0; start < prefix.Length; start += 4096)
      source.Append(prefix.Substring(start, Math.Min(4096, prefix.Length - start)));
    string suffix = "[destination]: /" + new string('q', 48 * 1024) + "\n";
    bool deferred = false;
    for (int start = 0; start < suffix.Length; start += 4096) {
      source.Rereads.Clear();
      try {
        source.Append(suffix.Substring(start, Math.Min(4096, suffix.Length - start)), start + 4096 >= suffix.Length);
      } catch (TranscriptSettlementRebuildException) {
        Assert.Empty(source.Rereads);
        deferred = true;
        break;
      }
    }
    Assert.True(deferred);
  }

  [Fact]
  public void ExcessiveCommittedDefinitionMetadataFallsBack() {
    var source = new Session(deferUnprovedSettlement: true);
    string destination = "https://example.test/" + new string('x', 2500);
    bool rebuilt = false;
    for (int batch = 0; batch < 250 && !rebuilt; batch++) {
      string definitions = string.Concat(Enumerable.Range(batch * 4, 4).Select(index => $"[label{index}]: {destination}\n\n"));
      try {
        source.Append(definitions + Filler);
      } catch (TranscriptSettlementRebuildException) {
        rebuilt = true;
      }
    }
    Assert.True(rebuilt, "Retained definition payloads exceeding 1 MiB must request an exceptional rebuild.");
  }

  [Fact]
  public void ExcessiveUnresolvedReferenceMetadataFallsBack() {
    var source = new Session(deferUnprovedSettlement: true);
    bool rebuilt = false;
    for (int batch = 0; batch < 100 && !rebuilt; batch++) {
      string uses = string.Concat(Enumerable.Range(batch * 400, 400).Select(index => $"Unresolved [label{index}].\n\n"));
      try {
        source.Append(uses);
      } catch (TranscriptSettlementRebuildException) {
        rebuilt = true;
      }
    }
    Assert.True(rebuilt, "Unresolved roots and distinct labels exceeding 1 MiB must request an exceptional rebuild.");
  }

  [Fact]
  public void LongIndependentMessageDoesNotExhaustReferenceBudget() {
    var source = new Session(deferUnprovedSettlement: true);
    for (int batch = 0; batch < 200; batch++)
      source.Append(string.Concat(Enumerable.Repeat(Filler, 120)));
    Assert.True(source.SourceBytes > 1024 * 1024);
    source.AssertOracle(source.Append("", complete: true));
  }

  [Fact]
  public void ColdSeekAcrossAReferenceWaitsForTheFinalDefinition() {
    string[] chunks = ["![alt][fig]\n\n", .. Enumerable.Repeat(string.Concat(Enumerable.Repeat(Filler, 120)), 20),
      "[FIG]: ./figure.png\n"];
    var window = TranscriptMarkdownFormatter.TryReadStored(chunks, Identity, 0, 3, true, default);
    Assert.NotNull(window);
    Assert.Contains(window.Blocks[0].Contexts, ctx => ctx.Kind == MarkdownElementKind.Image);
    var oracle = TranscriptMarkdownFormatter.Format(string.Concat(chunks), Identity).Take(3);
    Assert.Equal(oracle.Select(block => block.ContentStamp), window.Blocks.Select(block => block.ContentStamp));
  }

  sealed class Session(bool deferUnprovedSettlement = false) {
    readonly StringBuilder source = new();
    readonly TranscriptMarkdownTail tail = new(Identity, deferUnprovedSettlement: deferUnprovedSettlement);
    internal List<TranscriptMarkdownBlock> Settled { get; } = [];
    internal List<MarkdownSourceRange> Rereads { get; } = [];
    internal int SourceBytes => tail.SourceUtf8Bytes;
    byte[]? snapshot;

    internal TranscriptMarkdownTailRevision Append(string text, bool complete = false) {
      snapshot = null;
      source.Append(text);
      var update = tail.Apply(tail.SourceUtf8Bytes, text, complete, Read);
      foreach (var repair in update.ReferenceRepairs ?? []) {
        var end = repair.FirstOrder + repair.OldCount;
        if (repair.Delta == 0) {
          for (int i = repair.FirstOrder; i < end; i++) Settled[i] = repair.Blocks[i - repair.FirstOrder];
        } else {
          for (int i = end; i < Settled.Count; i++) Settled[i] = Settled[i] with { Order = Settled[i].Order + repair.Delta };
          Settled.RemoveRange(repair.FirstOrder, repair.OldCount);
          Settled.InsertRange(repair.FirstOrder, repair.Blocks);
        }
      }
      if (update.ReplacingSettledFrom is int start) Settled.RemoveRange(start, Settled.Count - start);
      if (update.ListLayout is { } layout)
        for (int i = layout.FirstOrder; i < layout.EndOrder; i++) Settled[i] = TranscriptMarkdownFormatter.Stamp(layout.Apply(Settled[i]));
      Settled.AddRange(update.Settled);
      return update;
    }

    string Read(int from, int through) {
      Rereads.Add(new(from, through));
      snapshot ??= Encoding.UTF8.GetBytes(source.ToString());
      return Encoding.UTF8.GetString(snapshot.AsSpan(from, through - from));
    }

    internal void AssertOracle(TranscriptMarkdownTailRevision update) {
      var expected = TranscriptMarkdownFormatter.Format(source.ToString(), Identity).Select(TranscriptMarkdownFormatter.Encode);
      Assert.Equal(expected, Settled.Concat(update.Frontier).Select(TranscriptMarkdownFormatter.Encode));
    }
  }
}
