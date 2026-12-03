using System.Text;
using System.Threading.Channels;
using Urd.Backend.Tests.Support;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptSettlementFallbackTests {
  [Fact]
  public void LateSetextFlipDefersBeforeRereadingAnOversizedParagraph() {
    var tail = new TranscriptMarkdownTail(new(Guid.NewGuid(), Guid.NewGuid(), 0), deferUnprovedSettlement: true);
    string chunk = string.Concat(Enumerable.Repeat("a giant paragraph with *literal* text ", 220));
    for (int i = 0; i < 12; i++) {
      var revision = tail.Apply(tail.SourceUtf8Bytes, chunk);
      Assert.InRange(revision.Work.RetainedUtf8Bytes, 1, TranscriptMarkdownTail.MaximumRetainedSourceBytes);
    }
    Assert.Throws<TranscriptSettlementRebuildException>(() => tail.Apply(tail.SourceUtf8Bytes, "\n===\n", complete: true,
        (_, _) => throw new InvalidOperationException("The foreground tried to reread the giant source.")));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task UnprovedOversizedListItemRebuildsInTheBackgroundWithoutChangingTheRender(bool open) {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    const string opener = "1. An oversized list item: ";
    string chunk = string.Concat(Enumerable.Repeat("some literal words ", 440));
    const int chunks = 12;
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, opener, false)));
    for (int i = 1; i <= chunks; i++)
      Assert.True(store.LlmResponses.Append(run, new(request, reply, i, chunk, !open && i == chunks)));
    string source = opener + string.Concat(Enumerable.Repeat(chunk, chunks));
    var worker = new KnownSourceRebuild(() => source);
    await using var projection = store.OpenTranscriptProjection(exactRebuild: worker);
    using var completions = new CompletionWaiter(projection, session);
    var snapshot = await ReadReadyAsync(projection, completions, session);
    Assert.True(worker.Calls > 0);
    AssertMatchesOracle(Blocks(snapshot, reply), source);
  }

  [Theory]
  [InlineData(16 * 1024)]
  [InlineData(32 * 1024)]
  public async Task RepeatedReferencesInOneLineDoNotBlockOtherReadsDuringExactRebuild(int size) {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    const string use = "[example][shared] ";
    string suffix = "\n\n[shared]: https://example.test/" + new string('x', 2048) + "\n";
    var builder = new StringBuilder(size + use.Length);
    while (builder.Length < size - suffix.Length) builder.Append(use);
    builder.Length = size - suffix.Length;
    string source = builder.Append(suffix).ToString();
    for (int offset = 0, index = 0; offset < source.Length; offset += 16 * 1024, index++) {
      int length = Math.Min(16 * 1024, source.Length - offset);
      Assert.True(store.LlmResponses.Append(run, new(request, reply, index, source.Substring(offset, length),
          offset + length == source.Length)));
    }
    var worker = new KnownSourceRebuild(() => source, parked: true);
    Guid otherReply = Guid.NewGuid();
    var otherWarmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var projection = store.OpenTranscriptProjection((id, _, _) => {
      if (id == otherReply) otherWarmed.TrySetResult();
    }, exactRebuild: worker);
    using var completions = new CompletionWaiter(projection, session);
    try {
      Assert.IsType<TranscriptWindowResult.Deferred>(await projection.ReadWindowAsync(session, 0).WaitAsync(Timeout));
      await worker.Started.Task.WaitAsync(Timeout);
      var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0);
      Assert.IsType<TranscriptWindowResult.Deferred>(await projection.ReadWindowAsync(session, 0).WaitAsync(Timeout));
      Assert.IsType<TranscriptWindowResult.Deferred>(await projection.ReadWindowAsync(session, 0, anchor).WaitAsync(Timeout));

      Guid otherSession = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      var otherRun = TranscriptWorkFixture.Begin(store, otherSession);
      Guid otherRequest = TranscriptWorkFixture.StartRequest(store, otherRun);
      Assert.True(store.LlmResponses.Append(otherRun, new(otherRequest, otherReply, 0, "ordinary text", true)));
      store.PublishTranscriptProjectionChange(otherSession, 0);
      await otherWarmed.Task.WaitAsync(Timeout);
      Assert.IsType<TranscriptWindowResult.Ready>(await projection.ReadWindowAsync(otherSession, 0).WaitAsync(Timeout));
      Assert.IsType<TranscriptWindowResult.Ready>(await projection.ReadWindowAsync(otherSession, 0).WaitAsync(Timeout));
      Assert.Equal(1, worker.Calls);
    } finally {
      worker.Release.TrySetResult();
    }
    var actual = Blocks(await ReadReadyAsync(projection, completions, session), reply);
    AssertMatchesOracle(actual, source);
    Assert.Contains(actual, block => block.Contexts.Any(context => context.Kind == MarkdownElementKind.Link));
  }

  [Fact]
  public async Task ExactRebuildStillEnforcesDepthLimitOnCompleteSource() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    string source = string.Concat(Enumerable.Repeat("[example][missing] ", 700));
    Assert.Throws<MarkdownAncestryLimitException>(() => MarkdownParser.ParseRebuild(source, true, CancellationToken.None));
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, source, true)));
    var worker = new KnownSourceRebuild(() => source);
    await using var projection = store.OpenTranscriptProjection(exactRebuild: worker);
    using var completions = new CompletionWaiter(projection, session);
    var unavailable = Assert.IsType<TranscriptWindowResult.Unavailable>(await ReadSettledAsync(projection, completions, session));
    Assert.Equal(TranscriptProjectionErrorReason.WorkerFailed, unavailable.Error.Reason);
    Assert.True(worker.Calls > 0);
  }

  [Fact]
  public async Task BudgetExceededIsSuppressedUntilExplicitRetry() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    string source = string.Concat(Enumerable.Repeat("[example][shared] ", 900)) + "\n\n[shared]: /target\n";
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, source[..8000], false)));
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 1, source[8000..], true)));
    var worker = new KnownSourceRebuild(() => source, failFirst: true);
    await using var projection = store.OpenTranscriptProjection(exactRebuild: worker);
    using var completions = new CompletionWaiter(projection, session);
    var failed = Assert.IsType<TranscriptWindowResult.Unavailable>(await ReadSettledAsync(projection, completions, session));
    Assert.Equal(TranscriptProjectionErrorReason.BudgetExceeded, failed.Error.Reason);
    Assert.True(failed.Error.Retryable);
    var repeated = Assert.IsType<TranscriptWindowResult.Unavailable>(await projection.ReadWindowAsync(session, 0).WaitAsync(Timeout));
    Assert.Equal(TranscriptProjectionErrorReason.BudgetExceeded, repeated.Error.Reason);
    Assert.Equal(1, worker.Calls);
    Assert.IsType<TranscriptWindowResult.Deferred>(await projection.ReadWindowAsync(session, 0, retryExact: true).WaitAsync(Timeout));
    var actual = Blocks(await ReadReadyAsync(projection, completions, session), reply);
    Assert.Equal(2, worker.Calls);
    AssertMatchesOracle(actual, source);
  }

  [Fact]
  public async Task AmplifiedLongReferenceRebuildPublishesExactBlocksAndSurvivesReopen() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    const int uses = 80;
    const string use = "Follow [jump][key] for details.\n\n";
    string destination = "https://example.test/" + new string('u', 16 * 1024);
    const string title = "Café 🌿";
    string definition = $"[KEY]: <{destination}> \"{title}\"\n";
    string source = string.Concat(Enumerable.Repeat(use, uses)) + definition;
    const int destinationChunkLength = 15 * 1024;
    string firstDefinitionChunk = $"[KEY]: <{destination[..destinationChunkLength]}";
    string finalDefinitionChunk = $"{destination[destinationChunkLength..]}> \"{title}\"\n";
    string currentSource = string.Concat(Enumerable.Repeat(use, uses));
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, currentSource, false)));
    var worker = new KnownSourceRebuild(() => currentSource, sourceForExtent: extent => extent.AvailableThrough.SegmentIndex switch {
      1 => string.Concat(Enumerable.Repeat(use, uses)),
      2 => string.Concat(Enumerable.Repeat(use, uses)) + firstDefinitionChunk,
      _ => source,
    });
    await using (var projection = store.OpenTranscriptProjection(exactRebuild: worker)) {
      using var completions = new CompletionWaiter(projection, session);
      Assert.NotEmpty((await ReadReadyAsync(projection, completions, session)).Blocks);
      Assert.True(store.LlmResponses.Append(run, new(request, reply, 1, firstDefinitionChunk, false)));
      currentSource = source;
      Assert.True(store.LlmResponses.Append(run, new(request, reply, 2, finalDefinitionChunk, true)));
      var finished = Blocks(await ReadReadyAsync(projection, completions, session), reply);
      Assert.True(worker.Calls > 0);
      AssertMatchesOracle(finished, source);
      Assert.Contains(finished, block => block.Contexts.Any(context => context.Kind == MarkdownElementKind.Link));
    }
    await using var reopened = store.OpenTranscriptProjection();
    using var reopenedCompletions = new CompletionWaiter(reopened, session);
    var restored = Blocks(await ReadReadyAsync(reopened, reopenedCompletions, session), reply);
    AssertMatchesOracle(restored, source);
    Assert.Contains(restored, block => block.Contexts.Any(context => context.Kind == MarkdownElementKind.Link));
  }

  [Fact]
  public async Task UnprovedReferenceSuffixRebuildsInTheBackgroundAndPreservesTheFinalQuote() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    const string use = "> [jump][late]\n\n";
    const string definition = "[LATE]: /winner\n";
    string chunk = string.Concat(Enumerable.Repeat($"A paragraph {new string('x', 450)}.\n\n", 17));
    const int chunks = 12;
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, use, false)));
    for (int i = 1; i <= chunks; i++)
      Assert.True(store.LlmResponses.Append(run, new(request, reply, i, chunk, false)));
    string initialSource = use + string.Concat(Enumerable.Repeat(chunk, chunks));
    string source = initialSource + definition;
    var worker = new KnownSourceRebuild(() => initialSource, parked: true, sourceForExtent: extent =>
        extent.AvailableThrough.SegmentIndex <= chunks + 1 ? initialSource : source);
    await using var projection = store.OpenTranscriptProjection(exactRebuild: worker);
    using var completions = new CompletionWaiter(projection, session);
    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0);
    try {
      var open = Assert.IsType<TranscriptWindowResult.Deferred>(await projection.ReadWindowAsync(session, 0).WaitAsync(Timeout));
      await worker.Started.Task.WaitAsync(Timeout);
      Assert.True(store.LlmResponses.Append(run, new(request, reply, chunks + 1, definition, true)));
      var closed = Assert.IsType<TranscriptWindowResult.Deferred>(await projection.ReadWindowAsync(session, 0, anchor).WaitAsync(Timeout));
      Assert.NotEqual(open.Key, closed.Key);
      Assert.Equal(1, worker.Calls);
    } finally {
      worker.Release.TrySetResult();
    }
    var actual = Blocks(await ReadReadyAsync(projection, completions, session, anchor), reply);
    Assert.Equal(2, worker.Calls);
    Assert.NotEmpty(actual);
    Assert.Contains(actual[0].Contexts, context => context.Kind == MarkdownElementKind.Quote);
    Assert.Contains(actual[0].Contexts, context => context.Kind == MarkdownElementKind.Link);
    AssertMatchesOracle(actual, source);
  }

  [Fact]
  public async Task ARebuiltGiantHeadingSurvivesReopeningTheProjectionCache() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    string segment = string.Concat(Enumerable.Repeat("A long paragraph with **emphasis** and Unicode é🌱. ", 140));
    const int segments = 12;
    const string suffix = "final word\r\n======\r\n";
    string source = string.Concat(Enumerable.Repeat(segment, segments)) + suffix;
    var worker = new KnownSourceRebuild(() => source);
    await using (var projection = store.OpenTranscriptProjection(exactRebuild: worker)) {
      using var completions = new CompletionWaiter(projection, session);
      for (int i = 0; i < segments; i++)
        Assert.True(store.LlmResponses.Append(run, new(request, reply, i, segment, false)));
      Assert.NotEmpty(Blocks(await projection.ReadAsync(session, 0), reply));
      Assert.True(store.LlmResponses.Append(run, new(request, reply, segments, suffix, true)));
      var rebuilt = Blocks(await ReadReadyAsync(projection, completions, session), reply);
      Assert.NotEmpty(rebuilt);
      Assert.All(rebuilt, block => Assert.Equal(MarkdownElementKind.Heading, block.Contexts[0].Kind));
      Assert.Equal(1, worker.Calls);
    }
    await using var reopened = store.OpenTranscriptProjection((id, _, _) => {
      if (id == reply) throw new InvalidOperationException("The revised message must be served by the completed cache.");
    });
    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0);
    AssertMatchesOracle(Blocks(await reopened.ReadAsync(session, 0, anchor), reply), source);
  }

  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

  private static TranscriptMarkdownBlock[] Blocks(TranscriptBlockWindow window, Guid reply) =>
      window.Blocks.Select(block => block.Markdown).OfType<TranscriptMarkdownBlock>()
          .Where(block => block.Identity.MessageId == reply).ToArray();

  private static async Task<TranscriptBlockWindow> ReadReadyAsync(TranscriptProjectionReader projection,
      CompletionWaiter completions, Guid session, TranscriptSourceAnchor? anchor = null) {
    var result = await ReadSettledAsync(projection, completions, session, anchor);
    return Assert.IsType<TranscriptWindowResult.Ready>(result).Window;
  }

  private static async Task<TranscriptWindowResult> ReadSettledAsync(TranscriptProjectionReader projection,
      CompletionWaiter completions, Guid session, TranscriptSourceAnchor? anchor = null) {
    using var timeout = new CancellationTokenSource(Timeout);
    while (true) {
      var result = await projection.ReadWindowAsync(session, 0, anchor, cancellation: timeout.Token).WaitAsync(timeout.Token);
      if (result is not TranscriptWindowResult.Deferred) return result;
      await completions.WaitAsync(timeout.Token);
    }
  }

  private sealed class CompletionWaiter : IDisposable {
    private readonly TranscriptProjectionReader projection;
    private readonly Guid session;
    private readonly Channel<bool> notices = Channel.CreateUnbounded<bool>();

    internal CompletionWaiter(TranscriptProjectionReader projection, Guid session) {
      this.projection = projection;
      this.session = session;
      projection.ExactCompleted += OnCompleted;
    }

    private void OnCompleted(TranscriptExactCompletion completion) {
      if (completion.SessionId == session) notices.Writer.TryWrite(true);
    }

    internal async Task WaitAsync(CancellationToken cancellation) {
      await notices.Reader.ReadAsync(cancellation);
    }

    public void Dispose() => projection.ExactCompleted -= OnCompleted;
  }

  private sealed class KnownSourceRebuild(Func<string> source, bool parked = false, bool failFirst = false,
      Func<MessageContentExtent, string>? sourceForExtent = null) : ITranscriptExactRebuild {
    private int calls;
    internal int Calls => Volatile.Read(ref calls);
    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<TranscriptExactRebuildResult> RunAsync(MessageContentExtent extent, TranscriptMarkdownIdentity identity,
        Action<TranscriptMarkdownBlock, byte[]> acceptUnpublished, CancellationToken cancellation) {
      int call = Interlocked.Increment(ref calls);
      if (failFirst && call == 1) return TranscriptExactRebuildResult.BudgetExceeded;
      string captured = sourceForExtent?.Invoke(extent) ?? source();
      Started.TrySetResult();
      if (parked) await Release.Task.WaitAsync(cancellation);
      foreach (var block in TranscriptMarkdownFormatter.FormatRebuild(captured, identity, true, cancellation))
        acceptUnpublished(block, TranscriptMarkdownFormatter.Encode(block));
      return TranscriptExactRebuildResult.Succeeded;
    }
  }

  private static void AssertMatchesOracle(TranscriptMarkdownBlock[] actual, string source) {
    Assert.NotEmpty(actual);
    var oracle = TranscriptMarkdownFormatter.Format(source, actual[0].Identity)
        .Where(block => block.Kind == TranscriptMarkdownBlockKind.Markdown)
        .Select((block, index) => block with { Order = index }).ToArray();
    Assert.All(actual, block => Assert.Equal(TranscriptMarkdownFormatter.Encode(oracle[block.Order]),
        TranscriptMarkdownFormatter.Encode(block)));
  }
}
