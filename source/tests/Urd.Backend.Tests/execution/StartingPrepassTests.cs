using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Compaction;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Execution;

// End-to-end prepass lifecycle over one real session: the pruning conversations and the title
// conversation start together and stay isolated, and their provider-failure fallback, held-title
// Stop contract and compaction-boundary task inputs hold against durable per-execution evidence.
public sealed class StartingPrepassTests {
  private const string AuxiliaryModel = "aux-model";
  private const string ToolsKeepLookup = "{\"keptIds\":[\"lookup\"]}";
  private const string KeepNothing = "{\"keptIds\":[]}";
  private const string PublishedTitle = "Prepass orbit check";
  private const string CompactedSummary = "Goal: retain the compacted decision.";
  private const string FailingPruningMessage = "scripted skills pruning failure";

  [Fact]
  public async Task MainAndAuxiliaryRequestsKeepNativeEffortsWhenAddingUsageMetadata() {
    var main = new TaskCompletionSource<ChatOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var title = new TaskCompletionSource<ChatOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var client = new ScriptedChatClient((request, token) => {
      if (request.Purpose == "conversation") main.TrySetResult(request.Options);
      if (request.Purpose == "title") title.TrySetResult(request.Options);
      return TextUpdates([PublishedTitle], token);
    });
    await using var fixture = new ExecutionFixture(client, [], CreateProviders);
    ProviderConnection connection = await fixture.AddResponsesProviderAsync("prepass-auxiliary", refreshCatalog: false);
    Assert.True(fixture.Store.Providers.SaveCatalog(connection.Id, 0, new(connection.Id, DateTimeOffset.UtcNow, [
      new(AuxiliaryModel, AuxiliaryModel, ReasoningEfforts: ["max"])
    ])));
    new PreferenceManager(fixture.Store).SetBucketModels(ModelBucket.Small, [new(connection.Id, AuxiliaryModel, "max")]);

    var selection = TestLlmSelection.Default with { ReasoningEffort = "minimal" };
    UserMessageReceipt receipt = await fixture.Session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "Write a sentence", selection));
    Assert.Equal(ExecutionOutcome.Completed, (await fixture.Session.WaitForExecutionFinishAsync(
        Assert.IsType<Guid>(receipt.ExecutionId)).WaitAsync(TestTimeout)).Outcome);

    Assert.Equal("minimal", ModelReasoning.ReadExplicit(Assert.IsType<ChatOptions>(await main.Task.WaitAsync(TestTimeout))));
    Assert.Equal("max", ModelReasoning.ReadExplicit(Assert.IsType<ChatOptions>(await title.Task.WaitAsync(TestTimeout))));
    Assert.Equal(selection, fixture.Store.SessionExecutions.ReadLatestSelection(fixture.Session.Id));
  }

  [Fact]
  public async Task CategoriesPruneConcurrentlyWhileProviderFailureRetainsOnlyProtectedSkillsAndProtectedToolsStayOutOfModelInput() {
    var skillsStarted = Signal();
    var mainWaiting = Signal();
    var mainRelease = Signal();
    var titlePublished = Signal();
    string? titlePrompt = null;
    ScriptedRequest? skillsPruning = null;
    ScriptedRequest? toolsPruning = null;
    ScriptedRequest? main = null;
    var client = new ScriptedChatClient(Route);
    AgentTool[] tools = [Tool("read"), Tool("bash"), Tool("lookup"), Tool("grep"), Tool("vault")];
    await using var fixture = new ExecutionFixture(client, tools, CreateProviders);
    await ConfigureAuxiliaryModelAsync(fixture);
    new PreferenceManager(fixture.Store).SetProtectedItems(ProtectedResourceCategory.Tools, ["read", "bash", "vault"]);
    using IDisposable subscription = await fixture.Session.SubscribeAsync(_ => {
      if (fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Title is not null)
        titlePublished.TrySetResult();
    }, watched: true);

    Guid execution = await fixture.StartExecutionAsync("orbit compass mission");
    await mainWaiting.Task.WaitAsync(TestTimeout);
    await skillsStarted.Task.WaitAsync(TestTimeout);
    await titlePublished.Task.WaitAsync(TestTimeout);

    // Isolation: three separate conversations, each carrying only its own candidates,
    // with the protected tools withheld from the tools pruning input.
    Assert.Equal(["pruning.skills", "pruning.tools", "title"], fixture.Database.ReadRows(
        "SELECT DISTINCT purpose FROM auxiliary_conversations ORDER BY purpose;", row => row.GetString(0)));
    Assert.Equal("orbit compass mission", titlePrompt);
    Assert.NotNull(titlePrompt);
    Assert.DoesNotContain("Test tool", titlePrompt, StringComparison.Ordinal);
    Assert.NotNull(skillsPruning);
    Assert.Contains("fixture-skill", skillsPruning.LastUserText, StringComparison.Ordinal);
    Assert.DoesNotContain("lookup", skillsPruning.LastUserText, StringComparison.Ordinal);
    Assert.NotNull(toolsPruning);
    Assert.Contains("orbit compass mission", toolsPruning.LastUserText, StringComparison.Ordinal);
    Assert.Contains("lookup", toolsPruning.LastUserText, StringComparison.Ordinal);
    Assert.Contains("grep", toolsPruning.LastUserText, StringComparison.Ordinal);
    Assert.DoesNotContain("vault", toolsPruning.LastUserText, StringComparison.Ordinal);
    Assert.DoesNotContain("bash", toolsPruning.LastUserText, StringComparison.Ordinal);

    // The main model request carries only pruned and protected tools, never the dropped ones.
    Assert.NotNull(main);
    Assert.Equal(new[] { "read", "bash", "lookup", "vault" },
        main.Options!.Tools!.Select(tool => tool.Name).ToArray());

    mainRelease.TrySetResult();
    await AssertExecutionOutcomeAsync(fixture.Session, execution, ExecutionOutcome.Completed);

    // The failed skills category retains only protected resources; the successful category pruned,
    // and both outcomes were persisted for the execution's boundary.
    SessionSnapshot snapshot = fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id);
    Assert.Equal(PublishedTitle, snapshot.Title);
    Assert.Equal(new[] {
      new StartingResourcePruningStatus("tools", "completed", 5, 4, null),
      new StartingResourcePruningStatus("skills", "fallback", 1, 0,
          $"{FailingPruningMessage}. Retained only protected resources."),
      new StartingResourcePruningStatus("instructions", "completed", 0, 0, null)
    }, snapshot.Pruning);
    var details = fixture.Database.ReadRows($"""
        SELECT category, state, candidates_json, results_json, used_session_model
        FROM session_prepass_details WHERE run_id = '{execution:D}';
        """, row => (Category: row.String("category"), State: row.String("state"),
            Candidates: row.NullableString("candidates_json"), Results: row.NullableString("results_json"),
            UsedSessionModel: row.Long("used_session_model"))).ToDictionary(detail => detail.Category);
    Assert.All(details.Values, detail => Assert.Equal(0L, detail.UsedSessionModel));
    Assert.Equal("completed", details["title"].State);
    CheckPruning("tools", "completed", ["lookup", "grep"], ["lookup"]);
    string skill = Path.Combine(Path.GetDirectoryName(fixture.Database.Path)!, "fixture-skill", "SKILL.md");
    CheckPruning("skills", "fallback", [skill], []);
    CheckPruning("instructions", "completed", [], []);
    StartingContext context = Assert.IsType<StartingContext>(fixture.Store.StartingContexts.Read(fixture.Session.Id));
    Assert.Equal(new[] { "read", "bash", "lookup", "vault" }, context.Tools.Select(tool => tool.Name));
    Assert.DoesNotContain("fixture-skill", string.Join('\n', context.Instructions.Select(message => message.Text)), StringComparison.Ordinal);

    void CheckPruning(string category, string state, string[] candidates, string[] results) {
      var detail = details[category];
      Assert.Equal(state, detail.State);
      Assert.Equal(candidates, ReadIds(detail.Candidates));
      Assert.Equal(results, ReadIds(detail.Results));
    }

    static string[] ReadIds(string? json) {
      Assert.NotNull(json);
      using JsonDocument document = JsonDocument.Parse(json);
      return document.RootElement.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String
          ? value.GetString()! : value.GetProperty("Id").GetString()!).ToArray();
    }

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) {
      switch (request.Purpose) {
        case "conversation":
          main = request;
          return Paused(mainWaiting, mainRelease, token);
        case "title":
          titlePrompt = request.Messages[^1].Text;
          return TextUpdates([PublishedTitle], token);
        case "pruning.skills":
          skillsPruning = request;
          skillsStarted.TrySetResult();
          throw new InvalidOperationException(FailingPruningMessage);
        case "pruning.tools":
          toolsPruning = request;
          return AfterSkills(token);
        default:
          throw new InvalidOperationException($"Unexpected purpose '{request.Purpose}'.");
      }
    }

    // The tools answer is held back until the skills conversation has started, so both
    // categories are provably pruned concurrently rather than sequentially.
    async IAsyncEnumerable<ChatResponseUpdate> AfterSkills([EnumeratorCancellation] CancellationToken token) {
      await skillsStarted.Task.WaitAsync(TestTimeout, token);
      await foreach (ChatResponseUpdate update in TextUpdates([ToolsKeepLookup], token)) yield return update;
    }
  }

  [Fact]
  public async Task UnavailableSmallBucketFallsBackWithoutContactingAuxiliaryModels() {
    const string unavailabilityReason = "No model is configured for the small bucket.";
    const string launch = "orbit compass first";
    var requests = new ConcurrentQueue<ScriptedRequest>();
    var client = new ScriptedChatClient((request, token) => {
      requests.Enqueue(request);
      return request.Purpose switch {
        "conversation" => TextUpdates(["done"], token),
        "title" => TextUpdates([PublishedTitle], token),
        "pruning.skills" => TextUpdates([KeepNothing], token),
        "pruning.tools" => TextUpdates([ToolsKeepLookup], token),
        _ => throw new InvalidOperationException($"Unexpected purpose '{request.Purpose}'.")
      };
    });
    await using var fixture = new ExecutionFixture(client, [Tool("read"), Tool("lookup")], CreateProviders);
    await ConfigureSkillAsync(fixture);
    await fixture.AddResponsesProviderAsync("prepass-catalog");
    new PreferenceManager(fixture.Store).SetProtectedItems(ProtectedResourceCategory.Tools, ["read"]);

    Guid execution = await SubmitAndSettleAsync(fixture, launch);

    Assert.Equal(1, client.Calls);
    ScriptedRequest main = Assert.Single(requests);
    Assert.Equal("conversation", main.Purpose);
    Assert.Equal(new[] { "read", "lookup" }, main.Options!.Tools!.Select(tool => tool.Name).ToArray());
    Assert.Equal(0L, fixture.Database.Scalar("SELECT COUNT(*) FROM auxiliary_conversations;")); // raw-sql: unavailable auxiliary models must not start conversations.

    SessionSnapshot snapshot = fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id);
    Assert.Equal(launch, snapshot.Title);
    foreach (string category in new[] { "skills", "tools" }) {
      StartingResourcePruningStatus status = Assert.Single(snapshot.Pruning!, item => item.Category == category);
      Assert.Equal("fallback", status.State);
      Assert.Contains(unavailabilityReason, status.Error!, StringComparison.Ordinal);
    }
    Assert.Equal(unavailabilityReason, TitleDetails(fixture, execution).Error);
    Assert.All(fixture.Database.ReadRows(
        $"SELECT used_session_model FROM session_prepass_details WHERE run_id = '{execution:D}';",
        row => row.GetInt64(0)), usedSessionModel => Assert.Equal(0L, usedSessionModel));

    StartingContext context = Assert.IsType<StartingContext>(fixture.Store.StartingContexts.Read(fixture.Session.Id));
    Assert.Equal(new[] { "read", "lookup" }, context.Tools.Select(tool => tool.Name));
    TranscriptHistoryPage history = fixture.Store.History.Read(fixture.Session.Id,
        new(TranscriptHistoryMode.Latest, snapshot.HistoryRevision));
    IReadOnlyList<PrepassSummary> preparation = Assert.Single(history.Entries,
        entry => entry.Entry.Kind == TranscriptEntryKind.User).Preparation!;
    Assert.All(preparation, summary => Assert.False(summary.UsedSessionModel));
    Assert.Contains(preparation, summary => summary.Category == "title" && summary.State == "fallback"
        && summary.Error == unavailabilityReason);
    foreach (string category in new[] { "skills", "tools" }) {
      PrepassSummary summary = Assert.Single(preparation, item => item.Category == category);
      Assert.Equal("fallback", summary.State);
      Assert.Contains(unavailabilityReason, summary.Error!, StringComparison.Ordinal);
    }
  }

  [Fact]
  public async Task FailedTitleFallsBackToTheTruncatedPromptWithoutChangingTheExecutionOrRetrying() {
    const string titleFailure = "Title model unavailable.";
    var client = new ScriptedChatClient((request, token) => request.Purpose switch {
      "conversation" => TextUpdates(["done"], token),
      "pruning.skills" => TextUpdates([KeepNothing], token),
      "title" => throw new InvalidOperationException(titleFailure),
      _ => throw new InvalidOperationException($"Unexpected purpose '{request.Purpose}'.")
    });
    await using var fixture = new ExecutionFixture(client, [], CreateProviders);
    await ConfigureAuxiliaryModelAsync(fixture);

    Guid execution = await SubmitAndSettleAsync(fixture, "orbit compass title");
    Assert.Equal("orbit compass title", fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Title);
    PrepassDetails title = TitleDetails(fixture, execution);
    Assert.Equal("fallback", title.State);
    Assert.NotNull(title.Error);
    Assert.Equal(1L, fixture.Database.Scalar("SELECT COUNT(*) FROM session_prepass_title;")); // raw-sql: the one-shot title claim survives failure
    Assert.Equal(1L, fixture.Database.Scalar("SELECT COUNT(*) FROM auxiliary_conversations WHERE purpose = 'title';")); // raw-sql: failed title work is not retried
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task TitleSaveFailureCancelsHeldMainRequest(bool generated) {
    const string launch = "title save failure";
    var mainWaiting = Signal();
    var release = Signal();
    var client = new ScriptedChatClient((request, token) => request.Purpose switch {
      "conversation" => Paused(mainWaiting, release, token),
      "title" => TitleAfterMainStarts(token),
      "pruning.skills" => TextUpdates([KeepNothing], token),
      _ => throw new InvalidOperationException(request.Purpose)
    });
    await using var fixture = new ExecutionFixture(client, [], CreateProviders) { ExpectFencedExecution = true };
    await ConfigureAuxiliaryModelAsync(fixture);
    string rejectedTitle = generated ? PublishedTitle : launch;
    fixture.Database.Execute($"""
        CREATE TRIGGER reject_title BEFORE UPDATE OF title ON session_prepass_title
        WHEN NEW.title = '{rejectedTitle}'
        BEGIN SELECT RAISE(ABORT, 'Rejected title publication'); END;
        """);
    Guid run = await fixture.StartExecutionAsync(launch);
    try {
      var failure = await Assert.ThrowsAsync<AggregateException>(() =>
          fixture.Session.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout));
      Assert.Contains(failure.Flatten().InnerExceptions, error =>
          (generated ? error.InnerException : error) is SqliteException cause
          && cause.Message.Contains("Rejected title publication", StringComparison.Ordinal));
      Assert.Equal(ExecutionOutcome.Cancelled, Assert.Single(StoredExecutions.ReadRequests(fixture.Database)).Outcome);
      SessionSnapshot snapshot = await fixture.Session.ReadSnapshotAsync();
      Assert.True(snapshot.RequiresRecovery);
      Assert.Null(snapshot.Title);
    } finally {
      release.TrySetResult();
    }

    async IAsyncEnumerable<ChatResponseUpdate> TitleAfterMainStarts([EnumeratorCancellation] CancellationToken token) {
      await mainWaiting.Task.WaitAsync(token);
      if (!generated)
        throw new InvalidOperationException("Title model unavailable.");
      yield return Text(PublishedTitle);
      yield return new() { FinishReason = ChatFinishReason.Stop };
    }
  }

  [Theory]
  [InlineData("conversation")]
  [InlineData("title")]
  public async Task RejectedResponseSaveCancelsOtherRequestBeforeAnyToolRuns(string purpose) {
    var waiting = Signal();
    var release = Signal();
    int invocations = 0;
    var tool = new TestAgentTool("bash", (_, _, _) => {
      Interlocked.Increment(ref invocations);
      return Task.FromResult(new ToolOutput("unexpected", []));
    });
    var requests = new ConcurrentQueue<ScriptedRequest>();
    var client = new ScriptedChatClient((request, token) => {
      requests.Enqueue(request);
      return request.Purpose switch {
        "pruning.skills" => TextUpdates([KeepNothing], token),
        "conversation" or "title" when request.Purpose == purpose => RequestTool(token),
        "conversation" or "title" => Paused(waiting, release, token),
        _ => throw new InvalidOperationException(request.Purpose)
      };
    });
    await using var fixture = new ExecutionFixture(client, [tool], CreateProviders) { ExpectFencedExecution = true };
    await ConfigureAuxiliaryModelAsync(fixture);
    new PreferenceManager(fixture.Store).SetProtectedItems(ProtectedResourceCategory.Tools, ["bash"]);
    bool title = purpose == "title";
    string table = title ? "auxiliary_tools" : "execution_tools";
    fixture.Database.Execute($"""
        CREATE TRIGGER reject_completion BEFORE INSERT ON {table}
        WHEN NEW.call_id = 'blocked'
        BEGIN SELECT RAISE(ABORT, 'Rejected response completion'); END;
        """);
    Guid run = await fixture.StartExecutionAsync("request a tool");
    try {
      Task settlement = fixture.Session.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout);
      if (title) {
        var failure = await Assert.ThrowsAsync<AggregateException>(() => settlement);
        Assert.Contains(failure.Flatten().InnerExceptions, error => error.InnerException is SqliteException cause
            && cause.Message.Contains("Rejected response completion", StringComparison.Ordinal));
      } else {
        var cause = await Assert.ThrowsAsync<SqliteException>(() => settlement);
        Assert.Contains("Rejected response completion", cause.Message, StringComparison.Ordinal);
      }
      string observations = title ? "auxiliary_observed_calls" : "execution_messages";
      Assert.Equal(1L, fixture.Database.Scalar($"SELECT COUNT(*) FROM {observations} WHERE call_id = 'blocked';")); // raw-sql: observed, not authorized
      Assert.True((await fixture.Session.ReadSnapshotAsync()).RequiresRecovery);
      Assert.Equal(0, invocations);
      Assert.Empty(StoredTools.Read(fixture.Database));
      Assert.Equal(0L, fixture.Database.Scalar("SELECT COUNT(*) FROM auxiliary_tools;")); // raw-sql: no durable auxiliary claim
      Assert.Equal(title ? ExecutionOutcome.Cancelled : null, Assert.Single(StoredExecutions.ReadRequests(fixture.Database)).Outcome);
      Assert.Equal(title ? null : ExecutionOutcome.Cancelled, ReadTitleRequestOutcome(fixture));
      foreach (string kind in new[] { "conversation", "title" }) {
        var request = Assert.Single(requests, request => request.Purpose == kind);
        Assert.Equal("bash", Assert.Single(request.Options!.Tools!).Name);
        Assert.Contains("request a tool", request.LastUserText, StringComparison.Ordinal);
      }
    } finally {
      release.TrySetResult();
    }

    async IAsyncEnumerable<ChatResponseUpdate> RequestTool([EnumeratorCancellation] CancellationToken token) {
      await waiting.Task.WaitAsync(token);
      await foreach (var update in ToolBatch(token, new FunctionCallContent("blocked", "bash", null)))
        yield return update;
    }
  }

  [Fact]
  public async Task ManualTitleBeforeFirstPromptSkipsTheModelClaim() {
    var client = new ScriptedChatClient((request, token) => TextUpdates([KeepNothing], token));
    await using var fixture = new ExecutionFixture(client, [], CreateProviders);
    await ConfigureAuxiliaryModelAsync(fixture);
    await fixture.Session.RenameAsync("Manual name");
    Guid run = await fixture.StartExecutionAsync("first prompt");
    await AssertExecutionOutcomeAsync(fixture.Session, run, ExecutionOutcome.Completed);
    Assert.Equal("Manual name", (await fixture.Session.ReadSnapshotAsync()).Title);
    Assert.Null(await fixture.Session.Transcript.ReadPrepassDetailsAsync(Guid.Empty, "title", 0));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task RenameWaitsOnlyForClaimedTitleAndCancellingTheWaitDoesNotStopTheTurn(bool fallback) {
    var titleStarted = Signal();
    var mainStarted = Signal();
    var releaseTitle = Signal();
    var releaseMain = Signal();
    var client = new ScriptedChatClient((request, token) => request.Purpose switch {
      "title" => HeldTitle(token),
      "conversation" => Paused(mainStarted, releaseMain, token),
      _ => TextUpdates([KeepNothing], token)
    });
    await using var fixture = new ExecutionFixture(client, [], CreateProviders);
    await ConfigureAuxiliaryModelAsync(fixture);
    var renamed = Signal();
    using IDisposable subscription = await fixture.Session.SubscribeAsync(change => {
      if (change.Title == "Manual name")
        renamed.TrySetResult();
    }, watched: false);
    Guid run = await fixture.StartExecutionAsync("first prompt");
    try {
      await Task.WhenAll(titleStarted.Task, mainStarted.Task).WaitAsync(TestTimeout);
      using var cancel = new CancellationTokenSource();
      Task<string> abandoned = fixture.Session.RenameAsync("Cancelled", cancel.Token);
      await cancel.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
      Task<string> rename = fixture.Session.RenameAsync("Manual name");
      Assert.False(rename.IsCompleted);
      releaseTitle.TrySetResult();
      Assert.Equal("Manual name", await rename.WaitAsync(TestTimeout));
      await renamed.Task.WaitAsync(TestTimeout);
      Assert.Equal(run, (await fixture.Session.ReadSnapshotAsync()).UnsettledExecutionId);
    } finally {
      releaseTitle.TrySetResult();
      releaseMain.TrySetResult();
    }
    await AssertExecutionOutcomeAsync(fixture.Session, run, ExecutionOutcome.Completed);
    Assert.Equal("Manual name", (await fixture.Session.ReadSnapshotAsync()).Title);
    var attempt = TitleDetails(fixture, run);
    Assert.Equal(fallback ? "fallback" : "completed", attempt.State);
    Assert.Null(attempt.Title); // The model didn't generate the manual name.

    async IAsyncEnumerable<ChatResponseUpdate> HeldTitle([EnumeratorCancellation] CancellationToken token) {
      titleStarted.TrySetResult();
      await releaseTitle.Task.WaitAsync(token);
      if (fallback)
        throw new InvalidOperationException("Title model unavailable.");
      yield return Text(PublishedTitle);
      yield return new() { FinishReason = ChatFinishReason.Stop };
    }
  }

  [Fact]
  public async Task HeldTitleAllowsLateToolResultButDoesNotStartAnotherRequest() {
    var waiting = Signal();
    var releaseTool = Signal();
    var releaseTitle = Signal();
    var resultReceived = Signal();
    var tool = new TestAgentTool("lookup", async (_, _, token) => {
      await releaseTool.Task.WaitAsync(token);
      return new ToolOutput("late result", []);
    });
    IReadOnlyList<ChatMessage> lastConversation = [];
    int calls = 0;
    var client = new ScriptedChatClient((request, token) => request.Purpose switch {
      "conversation" when Interlocked.Increment(ref calls) == 1 => ToolBatch(token,
          new FunctionCallContent("late", "lookup", new Dictionary<string, object?> { ["background"] = true })),
      "conversation" => FinishConversation(request.Messages, token),
      "title" => HeldTitle(token),
      "pruning.skills" => TextUpdates([KeepNothing], token),
      "pruning.tools" => TextUpdates([ToolsKeepLookup], token),
      _ => throw new InvalidOperationException(request.Purpose)
    });
    await using var fixture = new ExecutionFixture(client, [tool], CreateProviders);
    await ConfigureAuxiliaryModelAsync(fixture);
    using IDisposable subscription = await fixture.Session.SubscribeAsync(change => {
      if (change.Status == "waiting")
        waiting.TrySetResult();
      if (Volatile.Read(ref calls) == 3 && StoredExecutions.ReadRequests(fixture.Database) is [_, _, { Outcome: ExecutionOutcome.Completed }])
        resultReceived.TrySetResult();
    }, watched: true);
    Guid run = await fixture.StartExecutionAsync("late tool");
    try {
      await waiting.Task.WaitAsync(TestTimeout);
      releaseTool.TrySetResult();
      await resultReceived.Task.WaitAsync(TestTimeout);
      Assert.Contains(lastConversation, message => message.Text.Contains("late result", StringComparison.Ordinal));
      Assert.False(fixture.Session.WaitForExecutionFinishAsync(run).IsCompleted);
    } finally {
      releaseTool.TrySetResult();
      releaseTitle.TrySetResult();
    }
    await AssertExecutionOutcomeAsync(fixture.Session, run, ExecutionOutcome.Completed);
    Assert.Equal(3, calls);
    Assert.Equal(PublishedTitle, fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Title);

    IAsyncEnumerable<ChatResponseUpdate> FinishConversation(IReadOnlyList<ChatMessage> messages, CancellationToken token) {
      lastConversation = messages;
      return Complete(token);
    }

    async IAsyncEnumerable<ChatResponseUpdate> HeldTitle([EnumeratorCancellation] CancellationToken token) {
      await releaseTitle.Task.WaitAsync(token);
      yield return Text(PublishedTitle);
      yield return new() { FinishReason = ChatFinishReason.Stop };
    }
  }

  [Fact]
  public async Task HeldTitlePublishesFirstMessageOnlyWithoutBlockingMainOutputSteeringOrLaterExecutions() {
    var titleHeld = Signal();
    var titleRelease = Signal();
    var mainWaiting = Signal();
    var mainRelease = Signal();
    var steeringStarted = Signal();
    var mainOutput = Signal();
    var titlePublished = Signal();
    const string launch = "orbit compass launch";
    const string steering = "steering follow-up course";
    const string later = "later message notes";
    string? titlePrompt = null;
    var client = new ScriptedChatClient(Route);
    await using var fixture = new ExecutionFixture(client, [], CreateProviders);
    await ConfigureAuxiliaryModelAsync(fixture);
    using IDisposable subscription = await fixture.Session.SubscribeAsync(_ => {
      if (fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Title is not null)
        titlePublished.TrySetResult();
      if (StoredLlmResponses.ReadText(fixture.Database) == "visible")
        mainOutput.TrySetResult();

    }, watched: true);

    try {
      Guid execution = await fixture.StartExecutionAsync(launch);
      await Task.WhenAll(titleHeld.Task, mainWaiting.Task, mainOutput.Task).WaitAsync(TestTimeout);

      // Main output is durable while the title conversation is still held.
      Assert.Equal("visible", StoredLlmResponses.ReadText(fixture.Database));
      Assert.Equal(execution, fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).UnsettledExecutionId);

      // Steering joins the owned execution without waiting for it or for the held title.
      long revision = (await fixture.Session.ReadSnapshotAsync()).HistoryRevision;
      UserMessageReceipt steer = await fixture.Session.SubmitUserMessageAsync(
          new UserMessageSubmission(Guid.NewGuid(), revision, steering, TestLlmSelection.Default));
      Assert.Equal(MessageAcceptance.Accepted, steer.Acceptance);
      Assert.Equal(execution, steer.ExecutionId);

      // Steering starts and the main request completes before the title is released.
      mainRelease.TrySetResult();
      await steeringStarted.Task.WaitAsync(TestTimeout);
      // The title holds settlement after both requests finish, without advancing working time.
      await WaitUntilAsync(async () => (await fixture.Session.ReadSnapshotAsync()).AuxiliaryWait is not null);
      SessionSnapshot parked = await fixture.Session.ReadSnapshotAsync();
      Assert.Equal("Finishing title", parked.AuxiliaryWait?.Label);
      Assert.Null(parked.WorkingTime?.StartedAt);
      var requests = StoredExecutions.ReadRequests(fixture.Database);
      Assert.Equal(2, requests.Count);
      Assert.All(requests, request => Assert.Equal(ExecutionOutcome.Completed, request.Outcome));
      Assert.Null(fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Title);

      titleRelease.TrySetResult();
      await titlePublished.Task.WaitAsync(TestTimeout);
      Assert.Equal(PublishedTitle, fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Title);

      await AssertExecutionOutcomeAsync(fixture.Session, execution, ExecutionOutcome.Completed);
      _ = await SubmitAndSettleAsync(fixture, later);

      // Exactly one title conversation, generated from the first message only, and pruning
      // stays a one-per-execution-start effort across steering and later executions.
      Assert.Equal(launch, titlePrompt);
      Assert.Equal(2L, fixture.Database.Scalar("SELECT COUNT(*) FROM auxiliary_conversations;")); // raw-sql: later requests reuse the saved selection instead of starting new auxiliary scopes.
      Assert.Equal(1L, fixture.Database.Scalar("SELECT COUNT(*) FROM auxiliary_conversations WHERE purpose = 'title';")); // raw-sql: the first-message title scope is never regenerated.
      Assert.Equal(execution, fixture.Database.ReadRows(
          "SELECT run_id FROM session_prepass_title;", row => Guid.Parse(row.GetString(0))).Single());
    } finally {
      mainRelease.TrySetResult();
      titleRelease.TrySetResult();
    }

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) {
      switch (request.Purpose) {
        case "conversation":
          if (request.Messages.Any(message => message.Text?.Contains(later, StringComparison.Ordinal) == true))
            return TextUpdates(["after later"], token);
          if (request.Messages.Any(message => message.Text?.Contains(steering, StringComparison.Ordinal) == true)) {
            steeringStarted.TrySetResult();
            return TextUpdates(["after steering"], token);
          }
          return Paused(mainWaiting, mainRelease, token);
        case "title":
          titlePrompt = request.Messages[^1].Text;
          return HeldTitle(token);
        case "pruning.skills":
          return TextUpdates([KeepNothing], token);
        default:
          throw new InvalidOperationException($"Unexpected purpose '{request.Purpose}'.");
      }
    }

    async IAsyncEnumerable<ChatResponseUpdate> HeldTitle([EnumeratorCancellation] CancellationToken token) {
      titleHeld.TrySetResult();
      await titleRelease.Task.WaitAsync(token);
      await foreach (ChatResponseUpdate update in TextUpdates([PublishedTitle + "\n"], token)) yield return update;
    }
  }

  [Fact]
  public async Task InterruptDuringPruningJoinsSelectorBeforePausingWithoutStartingMain() {
    var selectorStarted = Signal();
    var selectorCancelled = Signal();
    var cleanupRelease = Signal();
    var selectorRetired = Signal();
    int mainContacts = 0;
    var client = new ScriptedChatClient(Route);
    await using var fixture = new ExecutionFixture(client, [], CreateProviders);
    await ConfigureAuxiliaryModelAsync(fixture);

    try {
      Guid execution = await fixture.StartExecutionAsync("orbit compass stop during pruning");
      await selectorStarted.Task.WaitAsync(TestTimeout);
      Task<SessionExecutionResult> settlement = fixture.Session.WaitForExecutionFinishAsync(execution);
      await fixture.Session.RequestStopAsync(execution).WaitAsync(TestTimeout);
      await selectorCancelled.Task.WaitAsync(TestTimeout);
      Assert.False(settlement.IsCompleted);

      cleanupRelease.TrySetResult();
      await WaitForPauseAsync(fixture.Session, execution, settlement);
      Assert.True(selectorRetired.Task.IsCompletedSuccessfully);
      Assert.Equal(0, Volatile.Read(ref mainContacts));
      Assert.Single(StoredExecutions.ReadRequests(fixture.Database));
      Assert.Equal(1L, fixture.Database.Scalar("SELECT attempt FROM execution_requests;")); // raw-sql: 1 is known not-attempted; only main request start changes it to 2.
      Assert.Empty((await fixture.Session.ReadNotSentInputsAsync()).Inputs);
      Assert.Equal(0L, fixture.Database.Scalar("SELECT COUNT(*) FROM execution_messages WHERE role = 0;")); // raw-sql: auxiliary work must not place the unattempted main input.
      Assert.Contains(fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Pruning!,
          status => status.Category == "skills" && status.State is "cancelled" or "failed");
    } finally {
      cleanupRelease.TrySetResult();
    }

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) {
      switch (request.Purpose) {
        case "conversation":
          Interlocked.Increment(ref mainContacts);
          return TextUpdates(["unexpected"], token);
        case "title":
          return TextUpdates([PublishedTitle], token);
        case "pruning.skills":
          return HeldSelector(token);
        default:
          throw new InvalidOperationException($"Unexpected purpose '{request.Purpose}'.");
      }
    }

    async IAsyncEnumerable<ChatResponseUpdate> HeldSelector([EnumeratorCancellation] CancellationToken token) {
      selectorStarted.TrySetResult();
      try {
        await Task.Delay(Timeout.Infinite, token);
      } catch (OperationCanceledException) when (token.IsCancellationRequested) {
        selectorCancelled.TrySetResult();
        throw;
      } finally {
        await cleanupRelease.Task;
        selectorRetired.TrySetResult();
      }
      yield return Text(KeepNothing);
    }
  }

  [Fact]
  public async Task InterruptJoinsHeldTitleCleanupWithoutPublishingLateOutput() {
    var titleHeld = Signal();
    var titleRelease = Signal();
    var mainCompleted = Signal();
    var client = new ScriptedChatClient(Route);
    await using var fixture = new ExecutionFixture(client, [], CreateProviders);
    await ConfigureAuxiliaryModelAsync(fixture);
    using IDisposable subscription = await fixture.Session.SubscribeAsync(_ => {
      if (StoredExecutions.ReadRequests(fixture.Database).FirstOrDefault()?.Outcome == ExecutionOutcome.Completed)
        mainCompleted.TrySetResult();
    }, watched: true);

    try {
      Guid execution = await fixture.StartExecutionAsync("orbit compass stop");
      await titleHeld.Task.WaitAsync(TestTimeout);
      await mainCompleted.Task.WaitAsync(TestTimeout);

      // The completed request settles only after the held title conversation joins Stop.
      Task<SessionExecutionResult> settlement = fixture.Session.WaitForExecutionFinishAsync(execution);
      await fixture.Session.RequestStopAsync(execution).WaitAsync(TestTimeout);
      Assert.False(settlement.IsCompleted);
      Assert.Null(fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Title);

      titleRelease.TrySetResult();
      await WaitForPauseAsync(fixture.Session, execution, settlement);
      SessionSnapshot snapshot = fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id);
      Assert.Equal("orbit compass stop", snapshot.Title);
      PrepassDetails title = TitleDetails(fixture, execution);
      Assert.Equal("fallback", title.State);
      Assert.Equal("Title generation was cancelled.", title.Error);
      Assert.Equal(ExecutionOutcome.Failed, ReadTitleRequestOutcome(fixture));
      const string titleOutput = """
          SELECT COUNT(*) FROM auxiliary_output o JOIN auxiliary_conversations c ON c.conversation_id = o.conversation_id
          WHERE c.purpose = 'title';
          """;
      Assert.Equal(0L, fixture.Database.Scalar(titleOutput)); // raw-sql: interruption retracts provisional title chunks.
    } finally {
      titleRelease.TrySetResult();
    }

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) => request.Purpose switch {
      "conversation" => TextUpdates(["done"], token),
      "pruning.skills" => TextUpdates([KeepNothing], token),
      "title" => HeldTitle(),
      _ => throw new InvalidOperationException($"Unexpected purpose '{request.Purpose}'.")
    };

    async IAsyncEnumerable<ChatResponseUpdate> HeldTitle() {
      yield return Text("pending title work");
      titleHeld.TrySetResult();
      // Deliberately token-blind: Stop cannot interrupt the parked stream, so its late
      // answer still has to be rejected by the closing session.
      await titleRelease.Task;
      yield return Text(PublishedTitle);
      yield return new() { FinishReason = ChatFinishReason.Stop };
    }
  }

  [Fact]
  public async Task ManualCompactionAlonePrunesNothingUntilTheNextMessageThenPrunesSummaryAndNewMessage() {
    const string latestTurn = "latest-turn keep decision";
    const string nextTurn = "next message orbit";
    var pruningTasks = new ConcurrentQueue<string>();
    ScriptedRequest? main = null;
    var client = new ScriptedChatClient(Route, RouteResponse);
    await using var fixture = new ExecutionFixture(client, [], CreateProviders);
    await ConfigureAuxiliaryModelAsync(fixture);

    await SubmitAndSettleAsync(fixture, "ancient-turn: " + new string('x', 40_000));
    _ = await SubmitAndSettleAsync(fixture, latestTurn);
    long revision = (await fixture.Session.ReadSnapshotAsync()).HistoryRevision;
    CompactionReceipt manual = Assert.IsType<CompactionReceipt>(await fixture.Session.CompactAsync(
        new ManualCompactionRequest(Guid.NewGuid(), revision, TestLlmSelection.Default with { ContextWindow = 8_192 })));
    await AssertExecutionOutcomeAsync(fixture.Session, manual.ExecutionId, ExecutionOutcome.Completed);

    // Compaction alone performs no pruning: no new conversations and no boundary statuses.
    Assert.Single(pruningTasks);
    Assert.Null(fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Pruning);
    Assert.Equal(1L, fixture.Database.Scalar("SELECT COUNT(*) FROM auxiliary_conversations WHERE purpose = 'title';")); // raw-sql: compaction must not start another title conversation.

    await SubmitAndSettleAsync(fixture, nextTurn);

    // The next message prunes from the saved summary plus its own new message.
    Assert.Equal(2, pruningTasks.Count);
    string prunedTask = pruningTasks.ToArray()[^1];
    Assert.Contains(CompactedSummary, prunedTask, StringComparison.Ordinal);
    Assert.Contains(nextTurn, prunedTask, StringComparison.Ordinal);
    Assert.Contains("[HISTORY SUMMARY:", string.Join('\n', main!.Messages.Select(message => message.Text)), StringComparison.Ordinal);
    Assert.Contains(fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Pruning!,
        status => status.Category == "skills" && status.State == "completed" && status.Total == 1 && status.Retained == 0);
    Assert.Equal(1L, fixture.Database.Scalar("SELECT COUNT(*) FROM auxiliary_conversations WHERE purpose = 'title';")); // raw-sql: post-compaction preparation prunes without repeating the title attempt.

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) {
      switch (request.Purpose) {
        case "conversation":
          main = request;
          return TextUpdates(["done"], token);
        case "title":
          return TextUpdates([PublishedTitle], token);
        case "pruning.skills":
          pruningTasks.Enqueue(request.LastUserText);
          return TextUpdates([KeepNothing], token);
        default:
          throw new InvalidOperationException($"Unexpected purpose '{request.Purpose}'.");
      }
    }

    Task<ChatResponse> RouteResponse(ScriptedRequest request, CancellationToken token) {
      Assert.Equal("compaction", request.Purpose);
      return Task.FromResult(CompactedSummaryResponse());
    }
  }

  [Fact]
  public async Task AutomaticCompactionPrunesFromTheSummaryAloneOmittingRetainedAndNewContext() {
    const string oldestMark = "ancient-turn:";
    const string currentTurn = "compass turn";
    var pruningStarted = Signal();
    var pruningRelease = Signal();
    var pruningTasks = new ConcurrentQueue<string>();
    var client = new ScriptedChatClient(Route, RouteResponse);
    await using var fixture = new ExecutionFixture(client, [], CreateProviders);
    await ConfigureAuxiliaryModelAsync(fixture);

    await SubmitAndSettleAsync(fixture, oldestMark + " " + new string('x', 40_000));
    long revision = (await fixture.Session.ReadSnapshotAsync()).HistoryRevision;
    var context = fixture.Store.Compactions.ReadContext(fixture.Session.Id, revision);
    Assert.Null(context.PreviousCompaction);
    var selection = TestLlmSelection.Default with { ContextWindow = 8_192 };
    var current = new UserMessageSubmission(Guid.NewGuid(), revision, currentTurn, selection);
    UserMessageReceipt receipt = await fixture.Session.SubmitUserMessageAsync(current);
    Guid execution = Assert.IsType<Guid>(receipt.ExecutionId);
    var followUp = new UserMessageSubmission(Guid.NewGuid(), revision, "follow-up during pruning", selection);
    try {
      await pruningStarted.Task.WaitAsync(TestTimeout);
      Assert.Equal(execution, (await fixture.Session.SubmitUserMessageAsync(followUp)).ExecutionId);
      SessionSnapshot snapshot = await fixture.Session.ReadSnapshotAsync();
      Assert.False(snapshot.IsCompacting);
      Assert.Collection(snapshot.PendingInputs,
          input => {
            Assert.Equal(current.SubmissionId, input.SubmissionId);
            Assert.True(input.IsClaimed);
            Assert.False(input.CanRemove);
          }, input => {
            Assert.Equal(followUp.SubmissionId, input.SubmissionId);
            Assert.False(input.IsClaimed);
            Assert.True(input.CanRemove);
          });
      TranscriptHistoryPage history = fixture.Store.History.Read(fixture.Session.Id,
          new(TranscriptHistoryMode.Latest, revision));
      TranscriptEntryDescriptor marker = Assert.Single(history.Entries, entry => entry.Entry.Kind == TranscriptEntryKind.Compaction);
      Assert.Contains(marker.Preparation!, summary => summary.Category == "skills" && summary.State == "running");
      Assert.DoesNotContain(history.Entries, entry => entry.Entry.EntryId == current.SubmissionId);
    } finally {
      pruningRelease.TrySetResult();
    }
    await AssertExecutionOutcomeAsync(fixture.Session, execution, ExecutionOutcome.Completed);
    Assert.Empty((await fixture.Session.ReadSnapshotAsync()).PendingInputs);

    // The automatic compaction boundary prunes from the summary alone: neither the new
    // message nor the retained history is fed back into the pruning task input.
    Assert.Equal(2, pruningTasks.Count);
    string prunedTask = pruningTasks.ToArray()[^1];
    Assert.Contains(CompactedSummary, prunedTask, StringComparison.Ordinal);
    Assert.DoesNotContain(currentTurn, prunedTask, StringComparison.Ordinal);
    Assert.DoesNotContain(oldestMark, prunedTask, StringComparison.Ordinal);
    Assert.Contains(fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Pruning!,
        status => status.Category == "skills" && status.State == "completed" && status.Total == 1 && status.Retained == 0);

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) {
      switch (request.Purpose) {
        case "conversation":
          return TextUpdates(["done"], token);
        case "title":
          return TextUpdates([PublishedTitle], token);
        case "pruning.skills":
          pruningTasks.Enqueue(request.LastUserText);
          return request.LastUserText.Contains(CompactedSummary, StringComparison.Ordinal)
              ? HoldPruning(token) : TextUpdates([KeepNothing], token);
        default:
          throw new InvalidOperationException($"Unexpected purpose '{request.Purpose}'.");
      }
    }

    async IAsyncEnumerable<ChatResponseUpdate> HoldPruning([EnumeratorCancellation] CancellationToken token) {
      pruningStarted.TrySetResult();
      await pruningRelease.Task.WaitAsync(token);
      await foreach (ChatResponseUpdate update in TextUpdates([KeepNothing], token)) yield return update;
    }

    Task<ChatResponse> RouteResponse(ScriptedRequest request, CancellationToken token) {
      Assert.Equal("compaction", request.Purpose);
      return Task.FromResult(CompactedSummaryResponse());
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ColdResumeDoesNotRepeatPrepassesOrDuplicateUserInput(bool contextSaved) {
    const string prompt = "cold recovery orbit task";
    using var database = new TemporaryDatabase("urd-cold-resume");
    var held = Signal();
    var titleRequested = Signal();
    ScriptedRequest? originalMain = null;
    var initial = new ScriptedChatClient(Route);
    var (sessionId, executionId, interruptId) = await InterruptAsync();

    using var reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    using var providers = CreateProviders(reopened);
    using var client = new ScriptedChatClient((_, token) => TextUpdates(["recovered response"], token));
    try {
      await using var manager = new SessionManager(reopened, _ => client, [], Path.GetDirectoryName(database.Path)!,
          new ModelSelector(providers));
      PrimarySession session = await manager.GetPrimaryAsync(sessionId).WaitAsync(TestTimeout);
      var resume = new ContinuationSubmission(Guid.NewGuid(), 0, executionId, TestLlmSelection.Default,
          ResumePaused: true, ExpectedInterruptId: interruptId);
      var receipt = Assert.IsType<ContinuationReceipt>(await session.ContinueAsync(resume).WaitAsync(TestTimeout));
      Assert.Equal(executionId, receipt.ExecutionId);
      await AssertExecutionOutcomeAsync(session, executionId, ExecutionOutcome.Completed);
    } finally {
      await providers.ShutdownAsync().WaitAsync(TestTimeout);
    }

    // A purpose-aware client sees auxiliary calls too, including any that subsequently fall back.
    var recovered = new ScriptedRequest(Assert.Single(client.Requests), Assert.Single(client.Options));
    Assert.Equal("conversation", recovered.Purpose);
    Assert.Equal(prompt, recovered.LastUserText);
    Assert.Single(recovered.Messages, message => message.Text == prompt);
    if (contextSaved)
      Assert.Equal(originalMain!.Messages.Select(message => (message.Role.Value, message.Text)),
          recovered.Messages.Select(message => (message.Role.Value, message.Text)));
    StartingContext context = Assert.IsType<StartingContext>(reopened.StartingContexts.Read(sessionId));
    Assert.Equal(contextSaved, context.Instructions.Any(message => message.Text.Contains("fixture-skill", StringComparison.Ordinal)));

    async Task<(Guid Session, Guid Execution, Guid Interrupt)> InterruptAsync() {
      await using var fixture = new ExecutionFixture(initial, [], CreateProviders, database);
      await ConfigureAuxiliaryModelAsync(fixture);
      Guid execution = await fixture.StartExecutionAsync(prompt);
      await Task.WhenAll(held.Task, titleRequested.Task).WaitAsync(TestTimeout);
      PrimarySession session = fixture.Session;
      Assert.Equal(contextSaved, fixture.Store.StartingContexts.Read(session.Id) is not null);
      var settlement = session.WaitForExecutionFinishAsync(execution);
      var stop = await session.RequestStopAsync(execution, StopAction.Interrupt).WaitAsync(TestTimeout);
      Assert.Equal(StopStatus.Requested, stop.Status);
      SessionSnapshot paused = await WaitForPauseAsync(session, execution, settlement);
      return (session.Id, execution, Assert.IsType<Guid>(paused.InterruptId));
    }

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) {
      if (request.Purpose == "title") {
        titleRequested.TrySetResult();
        return TextUpdates([PublishedTitle], token);
      }
      if (request.Purpose == "pruning.skills" && contextSaved)
        return TextUpdates([PrepassTolerantChatClient.KeepAll(request.Messages)], token);
      Assert.Equal(contextSaved ? "conversation" : "pruning.skills", request.Purpose);
      if (request.Purpose == "conversation")
        originalMain = request;
      return Hold(token);
    }

    async IAsyncEnumerable<ChatResponseUpdate> Hold([EnumeratorCancellation] CancellationToken token) {
      held.TrySetResult();
      await Task.Delay(Timeout.Infinite, token);
      yield break;
    }
  }

  private static ExecutionOutcome? ReadTitleRequestOutcome(ExecutionFixture fixture) =>
      Assert.Single(fixture.Database.ReadRows<ExecutionOutcome?>("""
          SELECT r.outcome FROM auxiliary_requests r JOIN auxiliary_conversations c USING (conversation_id)
          WHERE c.purpose = 'title';
          """, row => row.IsDBNull(0) ? null : (ExecutionOutcome)row.GetInt64(0)));

  private static PrepassDetails TitleDetails(ExecutionFixture fixture, Guid execution) {
    var title = Assert.IsType<PrepassDetails>(fixture.Store.PrepassDetails.Read(fixture.Session.Id, 0, Guid.Empty, "title", 0, 0));
    Assert.Equal(execution, title.ExecutionId);
    return title;
  }

  private static async Task<Guid> SubmitAndSettleAsync(ExecutionFixture fixture, string text) {
    Guid execution = await fixture.StartExecutionAsync(text);
    await AssertExecutionOutcomeAsync(fixture.Session, execution, ExecutionOutcome.Completed);
    return execution;
  }

  private static ChatResponse CompactedSummaryResponse() =>
      new(new ChatMessage(ChatRole.Assistant, CompactedSummary)) { FinishReason = ChatFinishReason.Stop };

  private static TestAgentTool Tool(string name) =>
      new TestAgentTool(name, (_, _, _) => Task.FromResult(new ToolOutput("unused", [])));

  private static ProviderManager CreateProviders(UrdStore store) => new(store,
      () => new Uri("http://localhost:54321/api/providers/callback"),
      new ScriptedOpenAIHandler(Catalog(AuxiliaryModel), "application/json"));

  private static async Task ConfigureSkillAsync(ExecutionFixture fixture) {
    string workingDirectory = Path.GetDirectoryName(fixture.Database.Path)!;
    string skillDirectory = Path.Combine(workingDirectory, "fixture-skill");
    Directory.CreateDirectory(skillDirectory);
    string skill = Path.Combine(skillDirectory, "SKILL.md");
    await File.WriteAllTextAsync(skill, "---\nname: fixture-skill\ndescription: A test skill.\n---\n");
    var ignores = new SourceIgnoreRules { Skills = [InstructionResourceDiscovery.PackagedDirectory] };
    new PreferenceManager(fixture.Store).SetSourceIgnores(ignores);

    // A cold catalog can serve partial results; wait for this owned tree to settle before execution.
    using var timeout = new CancellationTokenSource(TestTimeout);
    DiscoveredInstructionResources resources;
    do {
      resources = await fixture.Store.InstructionDiscovery.FindAsync(workingDirectory, ignores, timeout.Token);
      if (resources.Index.Phase != InstructionResourceIndexPhase.Complete)
        await Task.Delay(10, timeout.Token);
    } while (resources.Index.Phase != InstructionResourceIndexPhase.Complete);
    Assert.Equal(skill, Assert.Single(resources.Skills).Path);
    Assert.Empty(resources.Instructions);
  }

  private static async Task ConfigureAuxiliaryModelAsync(ExecutionFixture fixture) {
    await ConfigureSkillAsync(fixture);
    ProviderConnection connection = await fixture.AddResponsesProviderAsync("prepass-auxiliary");
    new PreferenceManager(fixture.Store).SetBucketModels(ModelBucket.Small, [new(connection.Id, AuxiliaryModel)]);
  }

  private static string Catalog(string modelId) => JsonSerializer.Serialize(new {
    @object = "list",
    data = new[] { new { id = modelId, @object = "model", created = 1_700_000_000, owned_by = "fixture", context_window = 32_000 } }
  });
}
