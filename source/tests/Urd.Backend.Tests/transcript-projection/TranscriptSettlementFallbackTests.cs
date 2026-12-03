using System.Collections.Concurrent;
using System.Text;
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
    var jobs = new ConcurrentQueue<bool>();
    await using var projection = store.OpenTranscriptProjection((id, background, _) => {
      if (id == reply) jobs.Enqueue(background);
    });

    var snapshot = await projection.ReadAsync(session, 0);
    Assert.Contains(true, jobs);
    TranscriptMarkdownBlock[] actual = snapshot.Blocks.Select(block => block.Markdown).OfType<TranscriptMarkdownBlock>()
        .Where(block => block.Identity.MessageId == reply).ToArray();
    Assert.NotEmpty(actual);
    var oracle = TranscriptMarkdownFormatter.Format(opener + string.Concat(Enumerable.Repeat(chunk, chunks)),
        actual[0].Identity).ToArray();
    Assert.All(actual, block => Assert.Equal(TranscriptMarkdownFormatter.Encode(oracle[block.Order]),
        TranscriptMarkdownFormatter.Encode(block)));
  }

  [Theory]
  [InlineData(16 * 1024)]
  [InlineData(32 * 1024)]
  public async Task RepeatedReferencesInOneLineRebuildExactly(int size) {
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
    var jobs = new ConcurrentQueue<bool>();
    using var release = new ManualResetEventSlim();
    var rebuildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var projection = store.OpenTranscriptProjection((id, background, cancellation) => {
      if (id != reply) return;
      jobs.Enqueue(background);
      if (background) {
        rebuildStarted.TrySetResult();
        release.Wait(cancellation);
      }
    });
    var read = projection.ReadAsync(session, 0);
    TranscriptBlockWindow window;
    try {
      var first = await Task.WhenAny(read, rebuildStarted.Task).WaitAsync(TimeSpan.FromSeconds(15));
      if (first == read) await read; // Preserve a foreground failure instead of masking it as a timeout.
      Assert.False(read.IsCompleted);
    } finally {
      release.Set();
    }
    window = await read.WaitAsync(TimeSpan.FromSeconds(15));
    var actual = window.Blocks.Select(block => block.Markdown).OfType<TranscriptMarkdownBlock>()
        .Where(block => block.Identity.MessageId == reply).ToArray();
    Assert.Contains(false, jobs);
    Assert.Contains(true, jobs);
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
    var jobs = new ConcurrentQueue<bool>();
    await using var projection = store.OpenTranscriptProjection((id, background, _) => {
      if (id == reply) jobs.Enqueue(background);
    });
    await Assert.ThrowsAsync<MarkdownAncestryLimitException>(() => projection.ReadAsync(session, 0));
    Assert.Contains(true, jobs);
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
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, string.Concat(Enumerable.Repeat(use, uses)), false)));
    var jobs = new ConcurrentQueue<bool>();
    await using (var projection = store.OpenTranscriptProjection((id, background, _) => {
      if (id == reply) jobs.Enqueue(background);
    })) {
      Assert.NotEmpty((await projection.ReadAsync(session, 0)).Blocks);
      jobs.Clear();
      Assert.True(store.LlmResponses.Append(run, new(request, reply, 1, firstDefinitionChunk, false)));
      Assert.True(store.LlmResponses.Append(run, new(request, reply, 2, finalDefinitionChunk, true)));
      var finished = (await projection.ReadAsync(session, 0)).Blocks.Select(block => block.Markdown)
          .OfType<TranscriptMarkdownBlock>().Where(block => block.Identity.MessageId == reply).ToArray();
      Assert.Contains(true, jobs);
      AssertMatchesOracle(finished, source);
      Assert.Contains(finished, block => block.Contexts.Any(context => context.Kind == MarkdownElementKind.Link));
    }

    await using var reopened = store.OpenTranscriptProjection((id, _, _) => {
      if (id == reply) throw new InvalidOperationException("Expected the published rebuilt projection cache.");
    });
    var restored = (await reopened.ReadAsync(session, 0)).Blocks.Select(block => block.Markdown)
        .OfType<TranscriptMarkdownBlock>().Where(block => block.Identity.MessageId == reply).ToArray();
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
    var jobs = new ConcurrentQueue<bool>();
    await using var projection = store.OpenTranscriptProjection((id, background, _) => {
      if (id == reply) jobs.Enqueue(background);
    });
    Assert.Contains((await projection.ReadAsync(session, 0)).Blocks, block => block.Markdown?.Identity.MessageId == reply);
    Assert.Contains(true, jobs);

    Assert.True(store.LlmResponses.Append(run, new(request, reply, chunks + 1, definition, true)));
    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0);
    var reopened = await projection.ReadAsync(session, 0, anchor);
    TranscriptMarkdownBlock[] actual = reopened.Blocks.Select(block => block.Markdown).OfType<TranscriptMarkdownBlock>()
        .Where(block => block.Identity.MessageId == reply).ToArray();
    var head = actual[0];
    Assert.Contains(head.Contexts, context => context.Kind == MarkdownElementKind.Quote);
    Assert.Contains(head.Contexts, context => context.Kind == MarkdownElementKind.Link);
    string source = use + string.Concat(Enumerable.Repeat(chunk, chunks)) + definition;
    var oracle = TranscriptMarkdownFormatter.Format(source, head.Identity).ToArray();
    Assert.All(actual, block => Assert.Equal(TranscriptMarkdownFormatter.Encode(oracle[block.Order]),
        TranscriptMarkdownFormatter.Encode(block)));
  }

  private static void AssertMatchesOracle(TranscriptMarkdownBlock[] actual, string source) {
    Assert.NotEmpty(actual);
    var oracle = TranscriptMarkdownFormatter.Format(source, actual[0].Identity).ToArray();
    Assert.All(actual, block => Assert.Equal(TranscriptMarkdownFormatter.Encode(oracle[block.Order]),
        TranscriptMarkdownFormatter.Encode(block)));
  }
}
