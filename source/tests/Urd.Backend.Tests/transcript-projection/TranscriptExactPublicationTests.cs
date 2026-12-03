using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptExactPublicationTests {
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task WrittenPacksStayUnpublishedThroughCancellationOrRetraction(bool retract) {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    var reply = AppendOversizedList(store, segments: 52, closed: false);
    var worker = new ParkedStream(reply.Source);
    await using var reader = store.OpenTranscriptProjection(exactRebuild: worker);
    var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    reader.ExactCompleted += _ => complete.TrySetResult();
    using var caller = new CancellationTokenSource(Timeout);
    try {
      Assert.IsType<TranscriptWindowResult.Deferred>(await reader.ReadWindowAsync(reply.Session, 0, reply.Anchor,
          cancellation: caller.Token).WaitAsync(Timeout));
      await worker.Parked.Task.WaitAsync(Timeout);
      Assert.True(Count(database, "SELECT count(*) FROM packs") > 0);
      Assert.Equal(0, Count(database, "SELECT count(*) FROM sources WHERE complete=1"));
      await caller.CancelAsync();
      Assert.IsType<TranscriptWindowResult.Deferred>(await reader.ReadWindowAsync(reply.Session, 0, reply.Anchor).WaitAsync(Timeout));
      Assert.False(worker.Cancelled.Task.IsCompleted);

      if (retract) {
        Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(reply.Run, reply.Request));
        worker.Release.TrySetResult();
        await complete.Task.WaitAsync(Timeout);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => reader.ReadWindowAsync(reply.Session, 0, reply.Anchor));
      } else {
        await reader.DisposeAsync().AsTask().WaitAsync(Timeout);
        Assert.True(worker.Cancelled.Task.IsCompleted);
      }
      Assert.Equal(0, Count(database, "SELECT count(*) FROM sources WHERE complete=1"));
      Assert.Equal(0, Count(database, "SELECT count(*) FROM packs"));
    } finally {
      worker.Release.TrySetResult();
    }
  }

  [Fact]
  public async Task BoundedChildPublishesItsExactOutputThroughTheReader() {
    if (!OperatingSystem.IsWindows())
      return;
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    var reply = AppendOversizedList(store, segments: 12, closed: true);
    var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
    await using var reader = store.OpenTranscriptProjection(exactRebuild: new TranscriptExactRebuildProcess(database.Path, dotnet));
    var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    reader.ExactCompleted += _ => complete.TrySetResult();
    Assert.IsType<TranscriptWindowResult.Deferred>(await reader.ReadWindowAsync(reply.Session, 0, reply.Anchor).WaitAsync(Timeout));
    await complete.Task.WaitAsync(Timeout);
    var ready = Assert.IsType<TranscriptWindowResult.Ready>(await reader.ReadWindowAsync(reply.Session, 0, reply.Anchor).WaitAsync(Timeout));
    var blocks = ready.Window.Blocks.Select(block => block.Markdown).OfType<TranscriptMarkdownBlock>()
        .Where(block => block.Identity.MessageId == reply.Anchor.Entry.EntryId).ToArray();
    Assert.NotEmpty(blocks);
    var oracle = TranscriptMarkdownFormatter.Format(reply.Source, blocks[0].Identity)
        .Where(block => block.Kind == TranscriptMarkdownBlockKind.Markdown)
        .Select((block, index) => block with { Order = index }).ToArray();
    Assert.All(blocks, block => Assert.Equal(TranscriptMarkdownFormatter.Encode(oracle[block.Order]),
        TranscriptMarkdownFormatter.Encode(block)));
  }

  private static StoredReply AppendOversizedList(UrdStore store, int segments, bool closed) {
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid message = Guid.NewGuid();
    const string opener = "1. An oversized list item: ";
    string chunk = string.Concat(Enumerable.Repeat("some literal words ", 440));
    Assert.True(store.LlmResponses.Append(run, new(request, message, 0, opener, false)));
    for (int segment = 1; segment <= segments; segment++)
      Assert.True(store.LlmResponses.Append(run, new(request, message, segment, chunk, closed && segment == segments)));
    return new(session, run, request, new(new(run.ExecutionId, message, TranscriptEntryKind.Text, 0), 0),
        opener + string.Concat(Enumerable.Repeat(chunk, segments)));
  }

  private static long Count(TemporaryDatabase database, string sql) {
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = database.Path + $".transcript-cache.sqlite.exact.v{TranscriptMarkdownFormatter.RepresentationVersion}",
      Mode = SqliteOpenMode.ReadOnly, Pooling = false,
    }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return (long)command.ExecuteScalar()!;
  }

  private sealed record StoredReply(Guid Session, ExecutionIdentity Run, Guid Request, TranscriptSourceAnchor Anchor, string Source);

  private sealed class ParkedStream(string source) : ITranscriptExactRebuild {
    internal TaskCompletionSource Parked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<TranscriptExactRebuildResult> RunAsync(MessageContentExtent extent, TranscriptMarkdownIdentity identity,
        Action<TranscriptMarkdownBlock, byte[]> acceptUnpublished, CancellationToken cancellation) {
      try {
        int streamed = 0;
        foreach (var block in TranscriptMarkdownFormatter.FormatRebuild(source, identity, true, cancellation)) {
          byte[] body = TranscriptMarkdownFormatter.Encode(block);
          acceptUnpublished(block, body);
          streamed += body.Length;
          if (streamed >= 256 * 1024 && Parked.TrySetResult())
            await Release.Task.WaitAsync(cancellation);
        }
        return TranscriptExactRebuildResult.Succeeded;
      } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
        Cancelled.TrySetResult();
        throw;
      }
    }
  }
}
