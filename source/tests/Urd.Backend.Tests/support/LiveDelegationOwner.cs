using Microsoft.Extensions.AI;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Urd.Core.Usage;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Support;

// Lower-level child lifecycle tests call the runner directly, but it still needs a live owner.
// Keep that owner on a separate client so it does not consume the child fixture's scripted turns.
internal sealed class LiveDelegationOwner : IDisposable {
  private readonly LlmSelection selection = TestLlmSelection.Default with {
    Connection = TestLlmSelection.Default.Connection with { Id = Guid.NewGuid() }
  };
  private readonly ScriptedChatClient client = new((request, token) => request.Purpose switch {
    "title" => TextUpdates(["delegation fixture owner"], token),
    "conversation" => Paused(Signal(), Signal(), token),
    _ => TextUpdates([PrepassTolerantChatClient.KeepAll(request.Messages)], token)
  });

  private Guid ownerId;

  internal IChatClient SelectClient(ProviderConnection connection, IChatClient fallback) =>
      connection.Id == selection.Connection.Id ? client : new RouteAuxiliaryCalls(this, fallback);

  internal async Task<HarnessToolContext> StartAsync(UrdStore store, SessionManager manager, PrimarySession session,
      string callId) {
    ownerId = session.Id;
    UserMessageReceipt accepted = await session.SubmitUserMessageAsync(
        new(Guid.NewGuid(), 0, "own a test delegation", selection)).WaitAsync(TestTimeout);
    return new(session.Id, Assert.IsType<Guid>(accepted.ExecutionId), callId,
        new ToolSessionServices(store.Sessions, manager, manager)) { RequestId = Guid.NewGuid() };
  }

  public void Dispose() => client.Dispose();

  // Title and pruning can use a bucket model on the child's provider, even for this parent.
  private sealed class RouteAuxiliaryCalls(LiveDelegationOwner owner, IChatClient fallback) : DelegatingChatClient(fallback) {
    private IChatClient Route(ChatOptions? options) => options is not null && UsageContext.Read(options)?.SessionId == owner.ownerId
        ? owner.client : InnerClient;

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Route(options).GetStreamingResponseAsync(messages, options, cancellationToken);

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => Route(options).GetResponseAsync(messages, options, cancellationToken);
  }
}
