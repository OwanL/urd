using Microsoft.Extensions.AI;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Support;

// One primary session over a temporary database, with execution cleanup on dispose.
internal sealed class ExecutionFixture : IAsyncDisposable {
  private readonly UrdStore store;
  private readonly ScriptedChatClient client;
  private readonly ProviderManager? providers;
  private readonly TemporaryDatabase? ownedDatabase;

  // Tool-free sessions don't need a project tree, watcher or instruction index.
  internal ExecutionFixture(ScriptedChatClient client, bool withWorkspace = false)
      : this(client, new ToolCatalog([]), providers: null, withWorkspace: withWorkspace) { }

  internal ExecutionFixture(ScriptedChatClient client, IReadOnlyList<AIFunction> tools)
      : this(client, TestAgentTool.CreateToolCatalog(tools), providers: null, withWorkspace: true) { }

  // The optional provider factory supplies auxiliary model resolution over saved providers;
  // the fixture owns the manager's shutdown and disposal. Caller-owned storage survives fixture
  // disposal for reopen and recovery tests.
  internal ExecutionFixture(ScriptedChatClient client, IReadOnlyList<AgentTool> tools,
      Func<UrdStore, ProviderManager?>? providers = null, TemporaryDatabase? database = null, bool withWorkspace = true)
      : this(client, new ToolCatalog(tools), providers, withWorkspace, database) { }

  private ExecutionFixture(ScriptedChatClient client, ToolCatalog tools,
      Func<UrdStore, ProviderManager?>? providers, bool withWorkspace, TemporaryDatabase? database = null) {
    this.client = client;
    Database = database ?? new TemporaryDatabase();
    if (database is null)
      ownedDatabase = Database;
    store = TestStore.Open(Database);
    this.providers = providers?.Invoke(store);
    IChatClient executionClient = PrepassTolerantChatClient.WrapIfNeeded(client, disposeInner: false);
    string? directory = withWorkspace ? Path.GetDirectoryName(Database.Path) : null;
    Session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid(), directory), store, _ => executionClient, tools,
        modelSelector: this.providers is null ? null : new ModelSelector(this.providers));
  }

  internal TemporaryDatabase Database { get; }
  internal PrimarySession Session { get; }
  internal UrdStore Store => store;
  internal bool ExpectFencedExecution { get; init; }

  internal async Task<ProviderConnection> AddResponsesProviderAsync(string name, bool refreshCatalog = true) {
    Assert.NotNull(providers);
    ProviderConnection connection = await providers.AddCustomAsync(new(name, LlmApi.OpenAIResponses,
        new Uri("https://fixture.invalid/v1"), AuthenticationMethod.None)).WaitAsync(TestTimeout);
    if (refreshCatalog)
      await providers.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
    return connection;
  }

  internal async Task<Guid> StartExecutionAsync(string text) {
    long revision = (await Session.ReadSnapshotAsync()).HistoryRevision;
    UserMessageReceipt receipt = await Session.SubmitUserMessageAsync(new UserMessageSubmission(Guid.NewGuid(), revision, text, TestLlmSelection.Default));
    Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
    Guid executionId = Assert.IsType<Guid>(receipt.ExecutionId);
    return executionId;
  }

  public async ValueTask DisposeAsync() {
    // Even a failed assertion must not dispose the database or client underneath owned work.
    await Session.StopAcceptingUserMessagesAsync();
    if (ExpectFencedExecution) {
      await Assert.ThrowsAsync<AggregateException>(() => Session.StopExecutionAsync().WaitAsync(TestTimeout));
      Assert.True((await Session.ReadSnapshotAsync()).AdmissionFenced);
    } else {
      await Session.StopExecutionAsync().WaitAsync(TestTimeout);
    }
    if (providers is { } manager) {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
      manager.Dispose();
    }

    store.Dispose();
    client.Dispose();
    ownedDatabase?.Dispose();
  }
}
