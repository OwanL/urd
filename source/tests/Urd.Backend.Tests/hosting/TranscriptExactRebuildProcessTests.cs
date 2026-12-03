using System.Runtime.InteropServices;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptExactRebuildProcessTests {
  [Fact]
  public async Task BoundedChildStreamsExactBlocksAndRejectsARetractedExtent() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    string title = "Café 🌿";
    string destination = "https://example.test/" + new string('u', 20 * 1024);
    string[] chunks = ["> [jump][TARGET]\n\n![alt](/asset.png)\n\n", "[target]: <" + destination[..8192],
      destination[8192..] + $"> \"{title}\"\n"];
    var (extent, identity) = Capture(store, chunks);
    var worker = CreateWorker(database);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    using var expected = TranscriptMarkdownFormatter.Format(string.Concat(chunks), identity).GetEnumerator();
    int count = 0;
    var result = await worker.RunAsync(extent, identity, (block, body) => {
      Assert.True(expected.MoveNext());
      Assert.Equal(expected.Current.Order, block.Order);
      Assert.Equal(TranscriptMarkdownFormatter.Encode(expected.Current), body);
      count++;
    }, timeout.Token);
    if (!OperatingSystem.IsWindows()) {
      Assert.Equal(TranscriptExactRebuildResult.Unavailable, result);
      Assert.Equal(0, count);
      return;
    }
    Assert.Equal(TranscriptExactRebuildResult.Succeeded, result);
    Assert.True(count > 1);
    Assert.False(expected.MoveNext());

    using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
        worker.RunAsync(extent, identity, (_, _) => cancelled.Cancel(), cancelled.Token));

    database.ForceHistoryRevision(1);
    Assert.Equal(TranscriptExactRebuildResult.Stale, await worker.RunAsync(extent, identity,
        (_, _) => throw new InvalidOperationException("A retracted extent streamed a block."), timeout.Token));
  }

  [Fact]
  public async Task ActualChildReportsMemoryPressureAndNextRebuildSucceeds() {
    if (!OperatingSystem.IsWindows()) return;
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    // Short and densely structured roots force a large complete Markdig document;
    // the input itself is far below the process memory budget.
    const string roots = "- alpha\n\n* beta\n\n> gamma\n\n";
    string chunk = string.Concat(Enumerable.Repeat(roots, StorageText.MaximumBytes / roots.Length));
    var (heavy, heavyIdentity) = Capture(store, [.. Enumerable.Repeat(chunk, 768)]);
    var (small, smallIdentity) = Capture(store, ["[bounded](/destination)\n"]);
    var worker = CreateWorker(database);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    Assert.Equal(TranscriptExactRebuildResult.BudgetExceeded, await worker.RunAsync(heavy, heavyIdentity,
        static (_, _) => { }, timeout.Token));
    int count = 0;
    Assert.Equal(TranscriptExactRebuildResult.Succeeded, await worker.RunAsync(small, smallIdentity,
        (_, _) => count++, timeout.Token));
    Assert.Equal(1, count);
  }

  private static TranscriptExactRebuildProcess CreateWorker(TemporaryDatabase database) => new(database.Path,
      Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe")));

  private static (MessageContentExtent Extent, TranscriptMarkdownIdentity Identity) Capture(UrdStore store, string[] chunks) {
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    for (int index = 0; index < chunks.Length; index++)
      Assert.True(store.LlmResponses.Append(run, new(request, reply, index, chunks[index], index == chunks.Length - 1)));
    var message = new MessageRef(run.ExecutionId, reply, MessageRole.Assistant, 0);
    var facts = new TranscriptTextFacts(new(message, 0, 0), new(message, chunks.Length, 0), IsClosed: true, FinalOutputCommitted: true);
    return (store.Content.CaptureSourceExtent(session, message, facts), new(reply, reply, 1));
  }
}
