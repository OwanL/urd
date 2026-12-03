using System.Text;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptProjectionTests {
  [Fact]
  public async Task TailAndDistantAnchorReturnSameBlocksAfterReopenAndCacheLoss() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    var source = new StringBuilder();
    for (int i = 0; i < 100; i++) {
      string segment = $"## Segment {i}\n\n{new string('x', 2900)}🙂\n\n";
      source.Append(segment);
      Assert.True(store.LlmResponses.Append(run, new(request, reply, i, segment, i == 99)));
    }

    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 51_200);
    TranscriptBlockWindow tail, middle;
    await using (var projection = store.OpenTranscriptProjection()) {
      tail = await projection.ReadAsync(session, 0);
      middle = await projection.ReadAsync(session, 0, anchor);
    }
    Assert.True(tail.HasBefore);
    Assert.False(tail.HasAfter);
    Assert.True(middle.HasBefore);
    Assert.True(middle.HasAfter);
    Assert.InRange(tail.Blocks.Count, 1, TranscriptProjectionReader.WindowBlocks);
    Assert.All(middle.Blocks, block => Assert.Equal(reply, block.Markdown!.Identity.MessageId));
    Assert.Contains(middle.Blocks, block => block.Markdown!.Source.Start <= anchor.Utf8Offset
        && block.Markdown.Source.End >= anchor.Utf8Offset);
    int sourceBytes = Encoding.UTF8.GetByteCount(source.ToString());
    Assert.InRange(tail.Blocks[^1].Markdown!.Source.End, sourceBytes - 2, sourceBytes);

    await using (var reopened = store.OpenTranscriptProjection()) {
      Assert.Equal(Fingerprint(tail), Fingerprint(await reopened.ReadAsync(session, 0)));
      Assert.Equal(Fingerprint(middle), Fingerprint(await reopened.ReadAsync(session, 0, anchor)));
    }
    string[] cacheFiles = Directory.GetFiles(Path.GetDirectoryName(database.Path)!, "urd.sqlite.transcript-cache.sqlite*");
    Assert.NotEmpty(cacheFiles);
    foreach (string file in cacheFiles)
      await File.WriteAllTextAsync(file, "not a SQLite cache");
    await using (var damaged = store.OpenTranscriptProjection())
      Assert.Equal(Fingerprint(tail), Fingerprint(await damaged.ReadAsync(session, 0)));
    foreach (string file in Directory.EnumerateFiles(Path.GetDirectoryName(database.Path)!, "urd.sqlite.transcript-cache.sqlite*"))
      File.Delete(file);
    await using var rebuilt = store.OpenTranscriptProjection();
    Assert.Equal(Fingerprint(tail), Fingerprint(await rebuilt.ReadAsync(session, 0)));
  }

  [Fact]
  public async Task OpenTailReadsOnlyCommittedAppendsAndSettlesToTheStoredProjection() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    await using var projection = store.OpenTranscriptProjection();

    const string head = "heading\n";
    const string body = "======\n\n```txt\nrow 🙂\n";
    const string tail = "```\n\nLast line";
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, head, false)));
    var first = await projection.ReadAsync(session, 0);
    Assert.False(Assert.Single(first.Rows, row => row.Entry.Entry.EntryId == reply).Entry.Text!.IsClosed);
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 1, body, false)));
    var middle = await projection.ReadAsync(session, 0);
    Assert.NotEqual(Fingerprint(first), Fingerprint(middle));
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 2, tail, true)));
    var finished = await projection.ReadAsync(session, 0);
    Assert.True(Assert.Single(finished.Rows, row => row.Entry.Entry.EntryId == reply).Entry.Text!.IsClosed);
    var replyBlocks = finished.Blocks.Select(block => block.Markdown).OfType<TranscriptMarkdownBlock>()
        .Where(block => block.Identity.MessageId == reply).ToArray();
    Assert.NotEmpty(replyBlocks);
    var oracle = TranscriptMarkdownFormatter.Format(head + body + tail, replyBlocks[0].Identity);
    Assert.Equal(oracle.Select(block => block.ContentStamp), replyBlocks.Select(block => block.ContentStamp));
    Assert.Equal(Fingerprint(finished), Fingerprint(await projection.ReadAsync(session, 0)));
  }

  [Fact]
  public async Task ChecksSameRevisionRetractionAndRefusesOldRevisionEvenWithDerivedData() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid initial = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, initial, 0, "first attempt", true)));
    var removed = new TranscriptSourceAnchor(new(run.ExecutionId, initial, TranscriptEntryKind.Text, 0), 0);
    await using var projection = store.OpenTranscriptProjection();
    Assert.Contains((await projection.ReadAsync(session, 0)).Rows, row => row.Entry.Entry == removed.Entry);
    Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(run, request));
    Guid replacement = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, replacement, 0, "replacement", true)));
    await Assert.ThrowsAsync<KeyNotFoundException>(() => projection.ReadAsync(session, 0, removed));
    Assert.DoesNotContain((await projection.ReadAsync(session, 0)).Rows, row => row.Entry.Entry == removed.Entry);
    database.ForceHistoryRevision(1);
    await Assert.ThrowsAsync<HistoryRevisionConflictException>(() => projection.ReadAsync(session, 0));
  }

  [Fact]
  public async Task WorkMarkerAndToolLabelsShareOneFlatOrder() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TranscriptWorkFixture.Append(store, session, 2).Settle(store, workingMs: 123);
    await using var projection = store.OpenTranscriptProjection();
    TranscriptBlockWindow window = await projection.ReadAsync(session, 0);
    TranscriptProjectedBlock marker = Assert.Single(window.Blocks, block => block.Kind == TranscriptProjectedKind.WorkedFor);
    Assert.Equal(123, Assert.Single(window.Rows, row => row.EntryOrder == marker.EntryOrder).Fold!.WorkingMs);
    Assert.Equal(2, window.Blocks.Count(block => block.Kind == TranscriptProjectedKind.Tool));
    Assert.All(window.Rows.Where(row => row.Entry.Tool is not null), row => Assert.Equal("fake", row.ToolLabel!.Title));
    Assert.Equal(window.Blocks.Select(block => block.EntryOrder).Order(), window.Blocks.Select(block => block.EntryOrder));
  }

  [Fact]
  public async Task SubagentTitleAndModelAreResolvedWithTheOwningToolRow() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid parent = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, parent);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Assert.True(store.LlmResponses.RecordToolCall(run, request, "delegate", "subagent"));
    Guid child = store.Sessions.CreateSubagent(Guid.NewGuid(), parent, "delegate", owningRequestId: request).Id;
    var childRun = TranscriptWorkFixture.Begin(store, child);
    Assert.True(store.Prepass.TryClaimTitle(childRun));

    await using var projection = store.OpenTranscriptProjection();
    var unnamed = Assert.Single((await projection.ReadAsync(parent, 0)).Rows, row => row.Child is not null);
    Assert.Equal(child, unnamed.Child!.SessionId);
    Assert.Equal(TestLlmSelection.Default.ModelId, unnamed.Child.ModelId);
    Assert.Null(unnamed.Child.Title);
    Assert.StartsWith("Subagent ", unnamed.ToolLabel!.Title, StringComparison.Ordinal);

    Assert.Equal("Transcript audit", store.Prepass.PublishTitle(childRun, "Transcript audit"));
    var named = Assert.Single((await projection.ReadAsync(parent, 0)).Rows, row => row.Child is not null);
    Assert.Equal("Transcript audit", named.ToolLabel!.Title);
    Assert.Equal(unnamed.Entry.Entry, named.Entry.Entry);
  }

  private static string[] Fingerprint(TranscriptBlockWindow window) => window.Blocks.Select(block =>
      block.Id + ":" + block.Markdown?.ContentStamp).ToArray();
}
