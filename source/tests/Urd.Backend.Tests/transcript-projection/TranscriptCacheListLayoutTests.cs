using Urd.Core.TranscriptProjection;
using Urd.Core.TranscriptProjection.Cache;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptCacheListLayoutTests {
  [Fact]
  public void LayoutsSurviveRestartAndAreFencedByMessageGeneration() {
    string directory = Path.Combine(Path.GetTempPath(), "urd-cache-layout-" + Guid.NewGuid());
    string path = Path.Combine(directory, "cache");
    var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "revision");
    try {
      using (var cache = new TranscriptCache(path, 1)) {
        var token = cache.BeginMessage(cache.Open(source))!;
        Assert.True(cache.Publish(token, Enumerable.Range(0, 4).Select(Record).ToArray()));
        Assert.True(cache.Apply(token, new(12, 0, 2, true)));
        Assert.True(cache.Apply(token, new(12, 0, 2, false)));
        Assert.True(cache.Apply(token, new(25, 2, 4, true)));
        Assert.Null(cache.ReadLayouts(token, 0, 4));
        Assert.True(cache.CompleteMessage(token, 4));
        Assert.Equal(new[] { new TranscriptMarkdownListLayout(12, 0, 2, false) }, cache.ReadLayouts(token, 0, 2));
        Assert.Equal(2, cache.ReadLayouts(token, 1, 3)!.Count);
        Assert.Empty(cache.ReadLayouts(token, 3, 3)!);
        Assert.Equal(new[] { new TranscriptMarkdownListLayout(25, 2, 4, true) }, cache.ReadLayouts(token, 3, 4));
        Assert.False(cache.Apply(token, new(12, 0, 4, true)));
      }
      using var reopened = new TranscriptCache(path, 1);
      var old = reopened.Find(source)!;
      Assert.Equal(2, reopened.ReadLayouts(old, 0, 4)!.Count);
      var next = reopened.BeginMessage(old)!;
      Assert.Null(reopened.ReadLayouts(old, 0, 4));
      Assert.False(reopened.Apply(old, new(12, 0, 1, true)));
      Assert.True(reopened.Publish(next, [Record(0)]));
      Assert.True(reopened.CompleteMessage(next, 1));
      Assert.Empty(reopened.ReadLayouts(next, 0, 1)!);
      reopened.Retract(source.SessionId, source.EntryId);
      Assert.Null(reopened.ReadLayouts(next, 0, 1));
    } finally {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public void ExcessiveOrOutOfRangeLayoutsCannotAuthorizePartialResults() {
    string directory = Path.Combine(Path.GetTempPath(), "urd-cache-layout-" + Guid.NewGuid());
    try {
      using var cache = new TranscriptCache(Path.Combine(directory, "cache"), 1);
      var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "revision");
      var token = cache.BeginMessage(cache.Open(source))!;
      Assert.True(cache.Publish(token, [Record(0)]));
      Assert.True(cache.Apply(token, new(0, 0, 2, true)));
      Assert.False(cache.CompleteMessage(token, 1));
      token = cache.BeginMessage(token)!;
      Assert.True(cache.Publish(token, Enumerable.Range(0, 1025).Select(Record).ToArray()));
      for (int i = 0; i < 1025; i++)
        Assert.True(cache.Apply(token, new(i, i, i + 1, true)));
      Assert.True(cache.CompleteMessage(token, 1025));
      Assert.Null(cache.ReadLayouts(token, 0, 1025));
      Assert.Single(cache.ReadLayouts(token, 1024, 1025)!);
    } finally {
      Directory.Delete(directory, recursive: true);
    }
  }

  private static TranscriptCacheRecord Record(int order) =>
      new($"block-{order}", order, order, order + 1, "stamp", [1, 2, (byte)order]);
}
