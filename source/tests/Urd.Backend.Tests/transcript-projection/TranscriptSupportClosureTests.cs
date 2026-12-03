using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Urd.Core.TranscriptProjection.Cache;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptSupportClosureTests {
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

  [Fact]
  public async Task ClosedMissAndReopenedDiskSeekResolveLongLinkAtFirstHost() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    string destination = "https://example.test/" + new string('x', 3100);
    string title = new string('é', 1500) + "🌱";
    var (session, anchor) = AppendClosed(store, $"[link]({destination} \"{title}\")\n");
    TranscriptMarkdownBlock expected;
    await using (var reader = store.OpenTranscriptProjection()) {
      var ready = Assert.IsType<TranscriptWindowResult.Ready>(await ReadOne(reader, session, anchor));
      expected = FirstHost(ready.Window);
      Assert.Equal(0, expected.Order);
      Assert.False(ready.Window.HasAfter);
      AssertValue(ready.Window, expected, MarkdownValueKind.Destination, destination);
      AssertValue(ready.Window, expected, MarkdownValueKind.Title, title);
      await WaitForPackAsync(database.Path, anchor.Entry.EntryId);
    }
    await using var reopened = store.OpenTranscriptProjection((id, _, _) => {
      if (id == anchor.Entry.EntryId) throw new InvalidOperationException("Expected a completed disk hit.");
    });
    var hit = Assert.IsType<TranscriptWindowResult.Ready>(await ReadOne(reopened, session, anchor));
    var host = FirstHost(hit.Window);
    Assert.Equal(TranscriptMarkdownFormatter.Encode(expected), TranscriptMarkdownFormatter.Encode(host));
    AssertValue(hit.Window, host, MarkdownValueKind.Destination, destination);
    AssertValue(hit.Window, host, MarkdownValueKind.Title, title);
  }

  [Fact]
  public async Task ResumedLiveFenceResolvesMetadataFarBeyondItsInitialValuePages() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    string language = new('a', 7000); // Too large for per-host local support retention; replay the committed owner.
    string lines = string.Concat(Enumerable.Repeat(new string('x', 190) + "\n", 42));
    await using var reader = store.OpenTranscriptProjection();
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, $"```{language}\n{lines}", false)));
    var initial = Assert.IsType<TranscriptWindowResult.Ready>(await reader.ReadWindowAsync(session, 0));
    AssertValue(initial.Window, initial.Window.Blocks[^1].Markdown!, MarkdownValueKind.Language, language);
    for (int i = 1; i <= 12; i++)
      Assert.True(store.LlmResponses.Append(run, new(request, reply, i, lines, false)));
    var tail = Assert.IsType<TranscriptWindowResult.Ready>(await reader.ReadWindowAsync(session, 0));
    var hosts = tail.Window.Blocks.Select(block => block.Markdown!).ToArray();
    Assert.True(tail.Window.HasBefore);
    Assert.False(tail.Window.HasAfter);
    Assert.True(hosts[0].Order > 0);
    Assert.Equal(Enumerable.Range(hosts[0].Order, hosts.Length), hosts.Select(host => host.Order));
    Assert.Single(tail.Window.Support!);
    AssertValue(tail.Window, hosts[^1], MarkdownValueKind.Language, language);
  }

  [Theory]
  [InlineData(1024 * 1024, false)]
  [InlineData(TranscriptSupportClosure.MaximumUtf16Units + 1, true)]
  public async Task ExactSupportIsResolvedOnlyForFinalTrimmedHosts(int length, bool overBudget) {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    const string heading = "# Keep\n\n";
    string language = new('s', length);
    string markdown = $"{heading}```{language}\ntext\n```\n";
    var (session, anchor) = AppendClosed(store, markdown);
    await using var reader = store.OpenTranscriptProjection(exactRebuild: new SourceRebuild(markdown));
    var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    reader.ExactCompleted += completion => {
      if (completion.SessionId == session) completed.TrySetResult();
    };
    Assert.IsType<TranscriptWindowResult.Deferred>(await ReadOne(reader, session, anchor));
    await completed.Task.WaitAsync(Timeout);

    var trimmed = Assert.IsType<TranscriptWindowResult.Ready>(await ReadOne(reader, session, anchor));
    Assert.Null(trimmed.Window.Support);
    Assert.True(trimmed.Window.HasAfter);
    Assert.Equal(0, FirstHost(trimmed.Window).Order);

    var result = await ReadOne(reader, session, anchor with { Utf8Offset = heading.Length });
    if (overBudget) {
      var unavailable = Assert.IsType<TranscriptWindowResult.Unavailable>(result);
      Assert.Equal(new(TranscriptProjectionErrorReason.SupportBudgetExceeded, false), unavailable.Error);
    } else {
      var exact = Assert.IsType<TranscriptWindowResult.Ready>(result);
      var host = FirstHost(exact.Window);
      Assert.Equal(1, host.Order);
      Assert.False(exact.Window.HasAfter);
      AssertValue(exact.Window, host, MarkdownValueKind.Language, language);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void IndexedClosureRejectsMissingOrCorruptPartsAndFencesReplacement(bool corrupt) {
    using var database = new TemporaryDatabase();
    string path = database.Path + ".support";
    int version = TranscriptMarkdownFormatter.RepresentationVersion;
    var identity = new TranscriptMarkdownIdentity(Guid.NewGuid(), Guid.NewGuid(), 4);
    var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "fixed");
    string destination = "https://example.test/" + new string('a', 25_000);
    var raw = TranscriptMarkdownFormatter.Format($"[link]({destination})\n", identity).ToArray();
    var host = Assert.Single(raw, block => block.Kind == TranscriptMarkdownBlockKind.Markdown);
    var key = TranscriptSupportKey.From(identity, Assert.Single(host.Values));
    TranscriptCacheToken token;
    using (var cache = new TranscriptCache(path, version)) {
      token = Publish(cache);
      Assert.Equal(1, cache.TotalLayoutBlocks(token));
      var first = Assert.Single(cache.ReadLayout(token, 0, 2));
      var tail = Assert.Single(cache.ReadLayout(token, null, 2));
      Assert.Equal(0, first.LayoutOrder);
      Assert.Equal(first.BlockId, tail.BlockId);
      Assert.True(first.Order > 0);
      Assert.Empty(cache.ReadSupport(token, key with { Identity = identity with { EntryOrder = 7 } }, -1, 8)!);
      var closure = new TranscriptSupportClosure();
      closure.Require(host);
      closure.Prove(key, new TranscriptSupportDisk(cache, token).Read(key, default), default);
      Assert.Equal(Encoding.UTF8.GetBytes(destination), closure.Finish()![key.Digest]);
    }
    using (var sql = new SqliteConnection($"Data Source={path}.v{version};Pooling=False")) {
      sql.Open();
      using var command = sql.CreateCommand();
      command.CommandText = corrupt ? "UPDATE blocks SET hash=zeroblob(32) WHERE ordinal=0"
          : "DELETE FROM support_index WHERE ordinal=0";
      Assert.Equal(1, command.ExecuteNonQuery());
    }
    using (var cache = new TranscriptCache(path, version)) {
      var closure = new TranscriptSupportClosure();
      closure.Require(host);
      var disk = new TranscriptSupportDisk(cache, token);
      var unavailable = Assert.Throws<TranscriptSupportException>(() => closure.Prove(key, disk.Read(key, default), default));
      Assert.Equal(new(TranscriptProjectionErrorReason.SupportUnavailable, true), unavailable.Error);
      Assert.Throws<InvalidOperationException>(() => closure.Finish());
      disk.Forget();
      var replacement = Publish(cache);
      Assert.Null(cache.ReadSupport(token, key, -1, 8));
      Assert.False(cache.Invalidate(token));
      Assert.NotEmpty(cache.ReadSupport(replacement, key, -1, 8)!);
    }

    TranscriptCacheToken Publish(TranscriptCache cache) {
      var generation = cache.BeginMessage(cache.Open(source))!;
      var publication = new TranscriptCachePublication(cache, generation);
      foreach (var block in raw) publication.Add(block, TranscriptMarkdownFormatter.Encode(block));
      Assert.True(publication.Complete());
      return generation;
    }
  }

  [Fact]
  public void SameDigestRequiresEachTypedOwnerAndCountsEveryCandidateUse() {
    string value = new('x', 500_000);
    string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    var owner = new TranscriptMarkdownIdentity(Guid.NewGuid(), Guid.NewGuid(), 1);
    var source = new MarkdownSourceRange(1, 2);
    var reference = new TranscriptMarkdownValue(1, MarkdownValueKind.Title, "", source, digest);
    var host = new TranscriptMarkdownBlock("host", TranscriptMarkdownFormatter.RepresentationVersion, owner, 0,
        TranscriptMarkdownBlockKind.Markdown, source, new string('F', 64), default, [], [], [reference]);
    var closure = new TranscriptSupportClosure();
    closure.Require(host);
    var other = host with { Identity = owner with { MessageId = Guid.NewGuid() } };
    closure.Require(other);
    closure.Require(other);
    var key = TranscriptSupportKey.From(owner, reference);
    var parts = value.Chunk(2000).Select((chunk, index) => reference with { Context = 0, Text = new string(chunk),
        Part = index, Continued = index < 249 }).ToArray();
    closure.Prove(key, parts, default);
    var otherKey = key with { Identity = other.Identity };
    Assert.Equal(new(TranscriptProjectionErrorReason.SupportUnavailable, true), Assert.Throws<TranscriptSupportException>(() =>
        closure.Prove(otherKey, [], default)).Error);
    Assert.Equal(new(TranscriptProjectionErrorReason.SupportBudgetExceeded, false), Assert.Throws<TranscriptSupportException>(() =>
        closure.Prove(otherKey, parts, default)).Error);
  }

  private static Task<TranscriptWindowResult> ReadOne(TranscriptProjectionReader reader, Guid session, TranscriptSourceAnchor anchor) =>
      reader.ReadWindowAsync(session, 0, new(TranscriptProjectionTargetKind.Anchor, anchor),
          new(new HashSet<Guid> { anchor.Entry.ExecutionId }), null, 1, default).WaitAsync(Timeout);

  private static TranscriptMarkdownBlock FirstHost(TranscriptBlockWindow window) {
    var block = Assert.Single(window.Blocks);
    Assert.Equal(TranscriptProjectedKind.Markdown, block.Kind);
    return Assert.IsType<TranscriptMarkdownBlock>(block.Markdown);
  }

  private static void AssertValue(TranscriptBlockWindow window, TranscriptMarkdownBlock host, MarkdownValueKind kind, string text) {
    var field = Assert.Single(host.Values, value => value.Kind == kind);
    Assert.NotNull(field.Key);
    Assert.NotNull(window.Support);
    Assert.Equal(Encoding.UTF8.GetBytes(text), window.Support[field.Key]);
  }

  private static (Guid Session, TranscriptSourceAnchor Anchor) AppendClosed(UrdStore store, string markdown) {
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    const int chunkChars = 8 * 1024;
    int offset = 0;
    int segment = 0;
    while (offset < markdown.Length) {
      int end = Math.Min(offset + chunkChars, markdown.Length);
      if (end < markdown.Length && char.IsLowSurrogate(markdown[end])) end--;
      Assert.True(store.LlmResponses.Append(run, new(request, reply, segment, markdown[offset..end], end == markdown.Length)));
      offset = end;
      segment++;
    }
    return (session, new(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0));
  }

  private sealed class SourceRebuild(string markdown) : ITranscriptExactRebuild {
    public Task<TranscriptExactRebuildResult> RunAsync(MessageContentExtent extent, TranscriptMarkdownIdentity identity,
        Action<TranscriptMarkdownBlock, byte[]> acceptUnpublished, CancellationToken cancellation) {
      foreach (var block in TranscriptMarkdownFormatter.FormatRebuild(markdown, identity, true, cancellation))
        acceptUnpublished(block, TranscriptMarkdownFormatter.Encode(block));
      return Task.FromResult(TranscriptExactRebuildResult.Succeeded);
    }
  }

  private static async Task WaitForPackAsync(string databasePath, Guid reply) {
    string path = $"{databasePath}.transcript-cache.sqlite.v{TranscriptMarkdownFormatter.RepresentationVersion}";
    using var deadline = new CancellationTokenSource(Timeout);
    await using var sql = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False;Default Timeout=1");
    await sql.OpenAsync(deadline.Token);
    await using var command = sql.CreateCommand();
    command.CommandText = "SELECT 1 FROM sources WHERE entry=$reply AND complete=1";
    command.Parameters.AddWithValue("$reply", reply.ToString("D"));
    while (await command.ExecuteScalarAsync(deadline.Token) is null)
      await Task.Delay(15, deadline.Token);
  }
}
