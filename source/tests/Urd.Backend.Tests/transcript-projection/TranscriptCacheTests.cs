using Microsoft.Data.Sqlite;
using Urd.Core.TranscriptProjection.Cache;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptCacheTests : IDisposable {
  private readonly string directory = Path.Combine(Path.GetTempPath(), "urd-cache-test-" + Guid.NewGuid());
  private string CachePath => Path.Combine(directory, "cache");

  public void Dispose() {
    if (Directory.Exists(directory))
      Directory.Delete(directory, recursive: true);
  }

  [Fact]
  public void CompleteMessagesSurviveRestartAndSeekByAnchor() {
    var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "revision-1");
    using (var cache = new TranscriptCache(CachePath, 1)) {
      TranscriptCacheToken token = cache.BeginMessage(cache.Open(source))!;
      Assert.True(cache.Publish(token, [Record(0), Record(1), Record(2)]));
      Assert.Null(cache.TotalLayoutBlocks(token));
      Assert.Empty(cache.ReadLayout(token, null, 10));
      Assert.True(cache.CompleteMessage(token, 3));
      Assert.Equal(3, cache.TotalLayoutBlocks(token));
      Assert.Equal([1, 2], cache.ReadLayout(token, null, 2).Select(block => block.Order));
      Assert.Equal([1, 2], cache.ReadLayout(token, 10, 2).Select(block => block.Order));
      Assert.Equal([0, 1], cache.ReadLayout(token, 10, 2, before: 1).Select(block => block.Order));
    }
    using var reopened = new TranscriptCache(CachePath, 1);
    TranscriptCacheToken current = reopened.Open(source);
    Assert.Equal(3, reopened.TotalLayoutBlocks(current));
    Assert.Equal([0, 1, 2], reopened.ReadLayout(current, null, 3).Select(block => block.Order));
  }

  [Fact]
  public void ReadingAnOldPackDoesNotWriteUntilTheNextPublication() {
    var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "revision");
    using var cache = new TranscriptCache(CachePath, 1);
    TranscriptCacheToken token = cache.BeginMessage(cache.Open(source))!;
    Assert.True(cache.Publish(token, [Record(0)]));
    Assert.True(cache.CompleteMessage(token, 1));
    using var metadata = new SqliteConnection($"Data Source={CachePath}.v1;Pooling=False");
    metadata.Open();
    using var access = metadata.CreateCommand();
    access.CommandText = "UPDATE packs SET accessed=0";
    Assert.Equal(1, access.ExecuteNonQuery());
    access.CommandText = "SELECT accessed FROM packs ORDER BY id LIMIT 1";

    Assert.Single(cache.ReadLayout(token, null, 1));
    Assert.Equal(0L, access.ExecuteScalar());

    TranscriptCacheToken next = cache.BeginMessage(cache.Open(source with { EntryId = Guid.NewGuid() }))!;
    Assert.True(cache.Publish(next, [Record(0)]));
    Assert.True(Assert.IsType<long>(access.ExecuteScalar()) > 0);
  }

  [Fact]
  public void UpgradeRequiresOwnershipAndPrunesOnlyObsoleteCacheFiles() {
    var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "revision");
    using (var cache = new TranscriptCache(CachePath, 1)) {
      TranscriptCacheToken token = cache.BeginMessage(cache.Open(source))!;
      Assert.True(cache.Publish(token, [Record(0)]));
      Assert.True(cache.CompleteMessage(token, 1));
      Assert.ThrowsAny<IOException>(() => TranscriptCache.OpenRecovering(CachePath, 2));
      Assert.Equal(1, cache.TotalLayoutBlocks(token));
    }
    File.WriteAllText(CachePath + ".v1-journal", "obsolete rollback journal");
    File.WriteAllText(CachePath + ".v1-wal", "obsolete WAL");
    File.WriteAllText(CachePath + ".v1-shm", "obsolete shared memory");
    File.WriteAllText(CachePath + ".v1-not-cache", "unrecognized name");
    File.WriteAllText(CachePath + ".version", "unrecognized version");
    using var upgraded = TranscriptCache.OpenRecovering(CachePath, 2);
    Assert.Null(upgraded.Find(source));
    Assert.Equal(["cache.lock", "cache.v1-not-cache", "cache.v2", "cache.version"],
        Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
  }

  [Fact]
  public void RetractionAndIdentityChangeFenceOldBuilders() {
    using var cache = new TranscriptCache(CachePath, 1);
    var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "old");
    TranscriptCacheToken old = cache.BeginMessage(cache.Open(source))!;
    Assert.True(cache.Publish(old, [Record(0)]));
    cache.RetractSession(source.SessionId);
    Assert.False(cache.Publish(old, [Record(1)]));
    Assert.False(cache.CompleteMessage(old, 1));
    TranscriptCacheToken current = cache.BeginMessage(cache.Open(source with { Identity = "new" }))!;
    Assert.True(cache.Publish(current, [Record(0)]));
    Assert.True(cache.CompleteMessage(current, 1));
    cache.RetractSession(source.SessionId);
    Assert.Empty(cache.ReadLayout(current, null, 1));
  }

  [Fact]
  public void CorruptPageIsAMissAndIncompleteManifestCannotComplete() {
    var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "source");
    using (var cache = new TranscriptCache(CachePath, 1)) {
      TranscriptCacheToken token = cache.BeginMessage(cache.Open(source))!;
      Assert.True(cache.Publish(token, [Record(0)]));
      Assert.False(cache.CompleteMessage(token, 2));
      Assert.True(cache.CompleteMessage(token, 1));
    }
    using (var connection = new SqliteConnection($"Data Source={CachePath}.v1;Pooling=False")) {
      connection.Open();
      using SqliteCommand command = connection.CreateCommand();
      command.CommandText = "UPDATE blocks SET hash=zeroblob(32); UPDATE sources SET total=0,layout_total=0";
      command.ExecuteNonQuery();
    }
    using var reopened = new TranscriptCache(CachePath, 1);
    var damaged = reopened.Open(source);
    Assert.Null(reopened.TotalLayoutBlocks(damaged));
    Assert.Empty(reopened.ReadLayout(damaged, null, 1));
  }

  [Fact]
  public void RejectedExactManifestPreservesPriorExtentAndCannotBeResurrected() {
    using var cache = new TranscriptCache(CachePath, 1);
    var prior = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "prior extent");
    var ready = cache.BeginMessage(cache.Open(prior))!;
    Assert.True(cache.Publish(ready, [Record(0)]));
    Assert.True(cache.CompleteMessage(ready, 1));

    var source = prior with { EntryId = Guid.NewGuid(), Identity = "new extent" };
    var token = cache.BeginMessage(cache.Open(source))!;
    var publication = new TranscriptCachePublication(cache, token);
    var block = Urd.Core.TranscriptProjection.TranscriptMarkdownFormatter.Format("text",
        new(Guid.NewGuid(), Guid.NewGuid(), 0), true, CancellationToken.None).Single();
    // A successful runner with a missing ordinal cannot certify the manifest.
    publication.Add(block with { Order = 1 }, Urd.Core.TranscriptProjection.TranscriptMarkdownFormatter.Encode(block));
    Assert.False(publication.Complete());
    Assert.True(publication.Failed);
    Assert.Null(cache.TotalLayoutBlocks(token));
    Assert.True(cache.AbandonMessage(token));
    var next = cache.BeginMessage(cache.Open(source))!;
    Assert.True(cache.Publish(next, [Record(0)]));
    Assert.False(cache.AbandonMessage(token));
    Assert.True(cache.CompleteMessage(next, 1));
    Assert.Single(cache.ReadLayout(ready, null, 1));
  }

  [Fact]
  public void InvalidDatabaseRestartsAsAnEmptyCache() {
    Directory.CreateDirectory(directory);
    File.WriteAllText(CachePath + ".v1", new string('x', 4096));
    var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "source");
    using var cache = TranscriptCache.OpenRecovering(CachePath, 1);
    TranscriptCacheToken token = cache.BeginMessage(cache.Open(source))!;
    Assert.Null(cache.TotalLayoutBlocks(token));
    Assert.True(cache.Publish(token, [Record(0)]));
    Assert.True(cache.CompleteMessage(token, 1));
  }

  [Fact]
  public void EvictionInvalidatesWholeMessageRatherThanExposingAPartialManifest() {
    using var cache = new TranscriptCache(CachePath, 1, 768 * 1024);
    var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "source");
    TranscriptCacheToken first = cache.BeginMessage(cache.Open(source))!;
    TranscriptCacheRecord[] pack = LargePack();
    Assert.True(cache.Publish(first, pack));
    Assert.True(cache.CompleteMessage(first, pack.Length));
    var other = source with { EntryId = Guid.NewGuid() };
    TranscriptCacheToken second = cache.BeginMessage(cache.Open(other))!;
    Assert.True(cache.Publish(second, pack));
    Assert.True(cache.CompleteMessage(second, pack.Length));
    Assert.Null(cache.TotalLayoutBlocks(first));
    Assert.Empty(cache.ReadLayout(first, null, 10));
    Assert.Equal(10, cache.TotalLayoutBlocks(second));
  }

  [Fact]
  public void FindDoesNotCreateOrChangeSourceGenerations() {
    using var cache = new TranscriptCache(CachePath, 1);
    var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "revision");
    Assert.Null(cache.Find(source));
    TranscriptCacheToken token = cache.Open(source);
    Assert.Equal(token, cache.Find(source));
    Assert.Null(cache.Find(source with { Identity = "other" }));
    cache.RetractSession(source.SessionId);
    Assert.Null(cache.Find(source));
  }

  [Fact]
  public void OversizedExistingDatabaseIsDiscardedBeforeOpening() {
    Directory.CreateDirectory(directory);
    File.WriteAllBytes(CachePath + ".v1", new byte[300 * 1024]);
    using var cache = new TranscriptCache(CachePath, 1, 768 * 1024);
    var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "revision");
    Assert.Null(cache.Find(source));
    Assert.True(new FileInfo(CachePath + ".v1").Length < 300 * 1024);
  }

  [Fact]
  public void RepeatedEvictionsKeepAllocatedDatabaseAndJournalWithinBudget() {
    const long budget = 768 * 1024;
    using var cache = new TranscriptCache(CachePath, 1, budget);
    TranscriptCacheRecord[] records = LargePack();
    // Each roughly 160 KB pack exceeds half the 174 KiB payload budget, forcing eviction.
    for (int i = 0; i < 8; i++) {
      var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "revision");
      TranscriptCacheToken token = cache.BeginMessage(cache.Open(source))!;
      Assert.True(cache.Publish(token, records));
      Assert.True(cache.CompleteMessage(token, records.Length));
      Assert.True(Directory.GetFiles(directory).Sum(file => new FileInfo(file).Length) <= budget);
    }
  }

  private static TranscriptCacheRecord[] LargePack() {
    var random = new Random(42);
    return Enumerable.Range(0, 10).Select(index => {
      byte[] body = new byte[16000];
      random.NextBytes(body);
      return new TranscriptCacheRecord($"block-{index}", index, index, index + 1, "stamp", body);
    }).ToArray();
  }

  private static TranscriptCacheRecord Record(int order) =>
      new($"block-{order}", order, order * 10, order * 10 + 10, "stamp", [1, 2, (byte)order]);
}
