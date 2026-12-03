using System.Collections.Concurrent;
using Urd.Backend.Tests.Support;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptReferenceFallbackTests {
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
}
