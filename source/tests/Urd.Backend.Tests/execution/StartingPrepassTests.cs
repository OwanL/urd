using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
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
    ProviderManager providers = null!;
    await using var fixture = new ExecutionFixture(client, [], store => providers = CreateProviders(store));
    ProviderConnection connection = await providers.AddCustomAsync(new("prepass-auxiliary", LlmApi.OpenAIResponses,
        new Uri("https://fixture.invalid/v1"), AuthenticationMethod.None)).WaitAsync(TestTimeout);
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
    Assert.Equal(selection, fixture.Store.Executions.ReadLatestSelection(fixture.Session.Id));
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
    ProviderManager providers = null!;
    await using var fixture = new ExecutionFixture(client, tools, store => providers = CreateProviders(store));
    await ConfigureAuxiliaryModelAsync(fixture, providers);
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
    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout)).Outcome);

    // The failed skills category retains only protected resources; the successful category pruned,
    // and both outcomes were persisted for the execution's boundary.
    Assert.Equal(PublishedTitle, fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Title);
    Assert.Equal(new[] {
      new StartingResourcePruningStatus("tools", "completed", 5, 4, null),
      new StartingResourcePruningStatus("skills", "fallback", 1, 0,
          $"{FailingPruningMessage}. Retained only protected resources."),
      new StartingResourcePruningStatus("instructions", "completed", 0, 0, null)
    }, fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Pruning);
    string[] toolCandidates = ReadCandidateIds("tools");
    Assert.Equal(["lookup", "grep"], toolCandidates);
    Assert.DoesNotContain("read", toolCandidates);
    Assert.DoesNotContain("bash", toolCandidates);
    Assert.DoesNotContain("vault", toolCandidates);
    Assert.Equal(["lookup"], ReadResultIds("tools"));
    Assert.Equal("completed", ReadDetailState("tools"));
    string skillIdentity = Assert.Single(ReadCandidateIds("skills"));
    Assert.Equal(Path.Combine(Path.GetDirectoryName(fixture.Database.Path)!, "fixture-skill", "SKILL.md"), skillIdentity);
    Assert.Equal([], ReadResultIds("skills"));
    Assert.Equal("fallback", ReadDetailState("skills"));
    Assert.Equal([], ReadCandidateIds("instructions"));
    Assert.Equal([], ReadResultIds("instructions"));
    Assert.Equal("completed", ReadDetailState("instructions"));
    Assert.Equal("completed", ReadDetailState("title"));
    Assert.All(["tools", "skills", "instructions", "title"], category => Assert.Equal(0L, fixture.Database.Scalar(
        $"SELECT used_session_model FROM session_prepass_details WHERE run_id = '{execution:D}' AND category = '{category}';"))); // raw-sql: the configured auxiliary path never records the session-model stand-in
    StartingContext context = Assert.IsType<StartingContext>(fixture.Store.StartingContexts.Read(fixture.Session.Id));
    Assert.Equal(new[] { "read", "bash", "lookup", "vault" }, context.Tools.Select(tool => tool.Name));
    Assert.DoesNotContain("fixture-skill", string.Join('\n', context.Instructions.Select(message => message.Text)), StringComparison.Ordinal);

    string[] ReadCandidateIds(string category) => ReadJsonArray(category, "candidates_json");
    string[] ReadResultIds(string category) => ReadJsonArray(category, "results_json");
    string ReadDetailState(string category) => fixture.Database.ReadRows(
        $"SELECT state FROM session_prepass_details WHERE run_id = '{execution:D}' AND category = '{category}';",
        row => row.GetString(0)).Single();
    string[] ReadJsonArray(string category, string column) {
      string json = fixture.Database.ReadRows(
          $"SELECT {column} FROM session_prepass_details WHERE run_id = '{execution:D}' AND category = '{category}';",
          row => row.GetString(0)).Single();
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

  [Theory]
  [InlineData(false, "No model is configured for the small bucket.")]
  [InlineData(true, "No model is available for the small bucket.")]
  public async Task UnavailableSmallBucketFallsBackWithoutContactingAuxiliaryModels(bool staleConfiguredModel,
      string unavailabilityReason) {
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
    ProviderManager providers = null!;
    await using var fixture = new ExecutionFixture(client, [Tool("read"), Tool("lookup")],
        store => providers = CreateProviders(store));
    await ConfigureSkillAsync(fixture);
    ProviderConnection connection = await providers.AddCustomAsync(new("prepass-catalog", LlmApi.OpenAIResponses,
        new Uri("https://fixture.invalid/v1"), AuthenticationMethod.None)).WaitAsync(TestTimeout);
    await providers.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
    if (staleConfiguredModel)
      new PreferenceManager(fixture.Store).SetBucketModels(ModelBucket.Small, [new(connection.Id, "stale-model")]);
    new PreferenceManager(fixture.Store).SetProtectedItems(ProtectedResourceCategory.Tools, ["read"]);

    Guid execution = await fixture.StartExecutionAsync(launch);
    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout)).Outcome);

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
    Assert.Equal(unavailabilityReason, fixture.Database.ReadRows(
        $"SELECT error FROM session_prepass_details WHERE run_id = '{execution:D}' AND category = 'title';",
        row => row.GetString(0)).Single());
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
    ProviderManager providers = null!;
    await using var fixture = new ExecutionFixture(client, Array.Empty<AgentTool>(), store => providers = CreateProviders(store));
    await ConfigureAuxiliaryModelAsync(fixture, providers);

    Guid execution = await SubmitAndSettleAsync(fixture, "orbit compass title");

    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout)).Outcome);
    Assert.Equal("orbit compass title", fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Title);
    Assert.Equal("fallback", fixture.Database.ReadRows(
        $"SELECT state FROM session_prepass_details WHERE run_id = '{execution:D}' AND category = 'title';",
        row => row.GetString(0)).Single());
    Assert.NotNull(fixture.Database.ReadRows(
        $"SELECT error FROM session_prepass_details WHERE run_id = '{execution:D}' AND category = 'title';",
        row => row.GetString(0)).Single());
    Assert.Equal(1L, fixture.Database.Scalar("SELECT COUNT(*) FROM session_prepass_title;")); // raw-sql: the one-shot title claim survives failure
    Assert.Equal(1L, fixture.Database.Scalar("SELECT COUNT(*) FROM auxiliary_conversations WHERE purpose = 'title';")); // raw-sql: failed title work is not retried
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
    ProviderManager providers = null!;
    await using var fixture = new ExecutionFixture(client, Array.Empty<AgentTool>(), store => providers = CreateProviders(store));
    await ConfigureAuxiliaryModelAsync(fixture, providers);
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
      // Request completion has no public metadata notification while the title owns
      // settlement, so observe the durable boundary rather than a spurious UI notice.
      using (var wait = new CancellationTokenSource(TestTimeout)) {
        while (StoredExecutions.ReadRequests(fixture.Database) is not { Count: 2 } requests
            || requests.Any(request => request.Outcome != ExecutionOutcome.Completed))
          await Task.Delay(10, wait.Token);
      }
      Assert.Null(fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Title);

      titleRelease.TrySetResult();
      await titlePublished.Task.WaitAsync(TestTimeout);
      Assert.Equal(PublishedTitle, fixture.Store.Snapshots.ReadPersisted(fixture.Session.Id).Title);

      Assert.Equal(ExecutionOutcome.Completed,
          (await fixture.Session.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout)).Outcome);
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
    ProviderManager providers = null!;
    await using var fixture = new ExecutionFixture(client, Array.Empty<AgentTool>(), store => providers = CreateProviders(store));
    await ConfigureAuxiliaryModelAsync(fixture, providers);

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
  public async Task RejectedTitlesPublishFallbackAndSettleWhenTruncationLandsOnASpace() {
    const string expectedTitle = "Fix the context estimate"; // 24 scalars; truncation takes the following space.
    var client = new ScriptedChatClient((request, token) => request.Purpose switch {
      "conversation" => TextUpdates(["done"], token),
      "pruning.skills" => TextUpdates([KeepNothing], token),
      "title" => TextUpdates(["invalid\nmultiline title"], token),
      _ => throw new InvalidOperationException($"Unexpected purpose '{request.Purpose}'.")
    });
    ProviderManager providers = null!;
    await using var fixture = new ExecutionFixture(client, Array.Empty<AgentTool>(), store => providers = CreateProviders(store));
    await ConfigureAuxiliaryModelAsync(fixture, providers);

    Guid execution = await SubmitAndSettleAsync(fixture, expectedTitle + " indicator");

    SessionSnapshot snapshot = await fixture.Session.ReadSnapshotAsync();
    Assert.Equal(expectedTitle, snapshot.Title);
    Assert.Null(snapshot.UnsettledExecutionId);
    Assert.False(snapshot.AdmissionFenced);
    Assert.Equal("fallback", fixture.Database.ReadRows(
        $"SELECT state FROM session_prepass_details WHERE run_id = '{execution:D}' AND category = 'title';",
        row => row.GetString(0)).Single());
    Assert.Equal([0L, 1L], fixture.Database.ReadRows("""
        SELECT r.request_index FROM auxiliary_requests r JOIN auxiliary_conversations c ON c.conversation_id = r.conversation_id
        WHERE c.purpose = 'title' ORDER BY r.request_index;
        """, row => row.GetInt64(0)));
  }

  [Fact]
  public async Task InterruptJoinsHeldTitleCleanupWithoutPublishingLateOutput() {
    var titleHeld = Signal();
    var titleRelease = Signal();
    var mainCompleted = Signal();
    var client = new ScriptedChatClient(Route);
    ProviderManager providers = null!;
    await using var fixture = new ExecutionFixture(client, Array.Empty<AgentTool>(), store => providers = CreateProviders(store));
    await ConfigureAuxiliaryModelAsync(fixture, providers);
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
      Assert.Equal("fallback", fixture.Database.ReadRows(
          $"SELECT state FROM session_prepass_details WHERE run_id = '{execution:D}' AND category = 'title';",
          row => row.GetString(0)).Single());
      Assert.Equal("Title generation was cancelled.", fixture.Database.ReadRows(
          $"SELECT error FROM session_prepass_details WHERE run_id = '{execution:D}' AND category = 'title';",
          row => row.GetString(0)).Single());
      Assert.Equal([(long)ExecutionOutcome.Failed], fixture.Database.ReadRows("""
          SELECT r.outcome FROM auxiliary_requests r JOIN auxiliary_conversations c ON c.conversation_id = r.conversation_id
          WHERE c.purpose = 'title' ORDER BY r.request_index;
          """, row => row.GetInt64(0)));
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
    ProviderManager providers = null!;
    await using var fixture = new ExecutionFixture(client, Array.Empty<AgentTool>(), store => providers = CreateProviders(store));
    await ConfigureAuxiliaryModelAsync(fixture, providers);

    await SubmitAndSettleAsync(fixture, "ancient-turn: " + new string('x', 40_000));
    _ = await SubmitAndSettleAsync(fixture, latestTurn);
    long revision = (await fixture.Session.ReadSnapshotAsync()).HistoryRevision;
    CompactionReceipt manual = Assert.IsType<CompactionReceipt>(await fixture.Session.CompactAsync(
        new ManualCompactionRequest(Guid.NewGuid(), revision, TestLlmSelection.Default with { ContextWindow = 8_192 })));
    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(manual.ExecutionId).WaitAsync(TestTimeout)).Outcome);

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
    ProviderManager providers = null!;
    await using var fixture = new ExecutionFixture(client, Array.Empty<AgentTool>(), store => providers = CreateProviders(store));
    await ConfigureAuxiliaryModelAsync(fixture, providers);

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
    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout)).Outcome);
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

  private static async Task<Guid> SubmitAndSettleAsync(ExecutionFixture fixture, string text, LlmSelection? selection = null) {
    long revision = (await fixture.Session.ReadSnapshotAsync()).HistoryRevision;
    UserMessageReceipt receipt = await fixture.Session.SubmitUserMessageAsync(
        new UserMessageSubmission(Guid.NewGuid(), revision, text, selection ?? TestLlmSelection.Default));
    Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
    Guid execution = Assert.IsType<Guid>(receipt.ExecutionId);
    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout)).Outcome);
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

  private static async Task ConfigureAuxiliaryModelAsync(ExecutionFixture fixture, ProviderManager providers) {
    await ConfigureSkillAsync(fixture);
    ProviderConnection connection = await providers.AddCustomAsync(new("prepass-auxiliary", LlmApi.OpenAIResponses,
        new Uri("https://fixture.invalid/v1"), AuthenticationMethod.None)).WaitAsync(TestTimeout);
    await providers.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
    new PreferenceManager(fixture.Store).SetBucketModels(ModelBucket.Small, [new(connection.Id, AuxiliaryModel)]);
  }

  private static string Catalog(string modelId) => JsonSerializer.Serialize(new {
    @object = "list",
    data = new[] { new { id = modelId, @object = "model", created = 1_700_000_000, owned_by = "fixture", context_window = 32_000 } }
  });
}
