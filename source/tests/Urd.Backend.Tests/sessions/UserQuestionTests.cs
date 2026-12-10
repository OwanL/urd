using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.MarkdownRendering;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Sessions;

public sealed class UserQuestionTests {
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task DirectQuestionFreezesWorkingTimeUntilAnswered(bool background) {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    var followUp = Signal();
    var finish = Signal();
    int requests = 0;
    using var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) switch {
      1 => ToolBatch(token, new FunctionCallContent("ask", "ask_user", new Dictionary<string, object?> {
        ["question"] = "**Which** option?", ["context"] = "See `details`", ["choices"] = new[] { "**A**", "B" }, ["background"] = background
      })),
      2 when background => Complete(token),
      _ => Paused(followUp, finish, token)
    });
    await using var manager = new SessionManager(store, _ => client);
    PrimarySession primary = await manager.CreatePrimaryAsync();
    var parked = Signal();
    using IDisposable subscription = await primary.SubscribeAsync(change => {
      if (change.Status == "waiting")
        parked.TrySetResult();
    }, watched: true);
    UserMessageReceipt receipt = await primary.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "choose", TestLlmSelection.Default));
    try {
      PendingUserQuestion question = Assert.Single(await WaitForQuestionsAsync(primary, 1));
      Assert.Equal(background, question.Background);
      Assert.Equal("**Which** option?", question.Question);
      Assert.Contains(question.QuestionMarkdown!, block => block.Text.Any(piece => piece.Text.Contains("Which", StringComparison.Ordinal)));
      Assert.Contains(question.QuestionMarkdown!.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Strong);
      Assert.Contains(question.ContextMarkdown!.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.InlineCode);
      Assert.Equal(2, question.AnswersMarkdown.Count);
      Assert.All(question.AnswersMarkdown, markdown => Assert.NotNull(markdown));
      if (background)
        await parked.Task.WaitAsync(TestTimeout);
      SessionSnapshot waiting = await primary.ReadSnapshotAsync();
      Assert.Equal(receipt.ExecutionId, waiting.UnsettledExecutionId);
      Assert.Null(waiting.WorkingTime?.StartedAt);
      Assert.NotNull(waiting.WorkingTime?.Breakdown);
      Assert.Null(waiting.WorkingTime.Breakdown.Active);
      Assert.True(await primary.AnswerUserQuestionAsync(question.Id, "A"));
      await followUp.Task.WaitAsync(TestTimeout);
      Assert.Equal("generation", (await primary.ReadSnapshotAsync()).WorkingTime?.Breakdown?.Active?.Kind);
    } finally {
      finish.TrySetResult();
      await manager.ShutdownSessionsAsync().WaitAsync(TestTimeout);
    }
  }

  [Fact]
  public async Task InterruptRefusesQuestionBeforeToolCancellationArrives() {
    var askToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    var publish = new TaskCompletionSource<PrimarySession>(TaskCreationOptions.RunContinuationsAsynchronously);
    var askEnded = Signal();
    var ask = new AskUserTool(new ForwardUserQuestions(async (caller, question, context, choices, token) => {
      askToken.TrySetResult(token);
      try {
        PrimarySession session = await publish.Task.WaitAsync(TestTimeout, CancellationToken.None);
        return await session.AskUserAsync(question, context, choices, caller.Background, token, caller: caller);
      } finally {
        askEnded.TrySetResult();
      }
    }));

    var siblingStarted = Signal();
    var cancellationHeld = Signal();
    var releaseCancellation = Signal();
    // The sibling starts last, so its cancellation callback can hold up delivery to the ask.
    var sibling = new TestAgentTool("hold", async (_, _, token) => {
      using var registration = token.Register(() => {
        cancellationHeld.TrySetResult();
        releaseCancellation.Task.WaitAsync(TestTimeout).GetAwaiter().GetResult();
      });
      siblingStarted.TrySetResult();
      await releaseCancellation.Task;
      token.ThrowIfCancellationRequested();
      return new ToolOutput("done", []);
    });
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? ToolBatch(token, new FunctionCallContent("ask", "ask_user", new Dictionary<string, object?> {
          ["question"] = "Which option?", ["choices"] = Array.Empty<string>()
        }), new FunctionCallContent("hold", "hold", new Dictionary<string, object?>()))
        : Complete(token));
    await using var fixture = new ExecutionFixture(client, new AgentTool[] { ask, sibling });
    PrimarySession primary = fixture.Session;
    Guid execution = await fixture.StartExecutionAsync("choose");
    var questionPublished = Signal();
    using IDisposable subscription = await primary.SubscribeAsync(change => {
      if (change.HasPendingUserQuestion)
        questionPublished.TrySetResult();
    }, watched: true);
    try {
      CancellationToken pendingAsk = await askToken.Task.WaitAsync(TestTimeout);
      await siblingStarted.Task.WaitAsync(TestTimeout);
      Assert.Equal(StopStatus.Requested,
          (await primary.RequestStopAsync(execution, StopAction.Interrupt).WaitAsync(TestTimeout)).Status);
      await cancellationHeld.Task.WaitAsync(TestTimeout);
      Assert.False(pendingAsk.IsCancellationRequested);

      publish.TrySetResult(primary);
      await Task.WhenAny(askEnded.Task, questionPublished.Task).WaitAsync(TestTimeout);
      Assert.False(questionPublished.Task.IsCompleted);
    } finally {
      publish.TrySetResult(primary);
      releaseCancellation.TrySetResult();
    }

    SessionSnapshot paused = await WaitForPauseAsync(primary, execution);
    Assert.Empty(await primary.ReadUserQuestionsAsync());
    var result = Assert.Single(StoredTools.Read(fixture.Database), tool => tool.CallId == "ask");
    Assert.True(result.Started);
    Assert.Equal("interrupted; may or may not have run", result.Error);

    Assert.NotNull(await primary.ContinueAsync(new(Guid.NewGuid(), paused.HistoryRevision, execution,
        TestLlmSelection.Default, ResumePaused: true, ExpectedInterruptId: paused.InterruptId)));
    Assert.Equal(ExecutionOutcome.Completed,
        (await primary.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout)).Outcome);
    Assert.Equal(2, client.Calls);
    Assert.False(questionPublished.Task.IsCompleted);
  }

  [Fact]
  public async Task PrimaryHasPendingQuestionsUntilEachSettles() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    await using var manager = new SessionManager(store, _ => throw new InvalidOperationException("No model request."));
    PrimarySession primary = await manager.CreatePrimaryAsync();
    var tabChanges = new ConcurrentQueue<SessionChange>();
    using IDisposable subscription = await primary.SubscribeAsync(tabChanges.Enqueue, watched: false);
    Assert.False(Assert.Single(tabChanges).HasPendingUserQuestion);
    var watchedChanges = new ConcurrentQueue<SessionChange>();
    using IDisposable watched = await primary.SubscribeAsync(change => {
      if (change.Status is null)
        watchedChanges.Enqueue(change);
    }, watched: true);
    Assert.Equal(0, Assert.Single(watchedChanges).QuestionsVersion);
    using var firstCancellation = new CancellationTokenSource();
    using var secondCancellation = new CancellationTokenSource();
    Task<string> firstAsk = primary.AskUserAsync("First?", null, [], false, firstCancellation.Token);
    Task<string> secondAsk = primary.AskUserAsync("Second?", null, [], false, secondCancellation.Token);
    try {
      PendingUserQuestion[] published = await WaitForQuestionsAsync(primary, 2);
      PendingUserQuestion first = Assert.Single(published, item => item.Question == "First?");
      PendingUserQuestion second = Assert.Single(published, item => item.Question == "Second?");
      Assert.All(published, item => Assert.Equal(primary.Id, item.AskingSessionId));
      Assert.Equal(new[] { false, true, true }, tabChanges.Select(change => change.HasPendingUserQuestion));
      Assert.Equal(new long[] { 0, 1, 2 }, tabChanges.Select(change => change.QuestionsVersion));
      Assert.Equal(new long[] { 0, 1, 2 }, watchedChanges.Select(change => change.QuestionsVersion));
      SessionChange? initial = null;
      using IDisposable reopened = await primary.SubscribeAsync(change => initial = change, watched: false);
      Assert.True(initial?.HasPendingUserQuestion);
      Assert.True(await primary.HasPendingUserQuestionAsync(CancellationToken.None));

      Assert.False(await primary.AnswerUserQuestionAsync(Guid.NewGuid(), "not an answer"));
      Assert.True(await primary.AnswerUserQuestionAsync(first.Id, "first answer"));
      Assert.Equal("first answer", await firstAsk.WaitAsync(TestTimeout));
      Assert.False(await primary.AnswerUserQuestionAsync(first.Id, "too late"));
      Assert.Equal(new[] { false, true, true, true }, tabChanges.Select(change => change.HasPendingUserQuestion));
      Assert.Equal(new long[] { 0, 1, 2, 3 }, tabChanges.Select(change => change.QuestionsVersion));
      Assert.Equal(new long[] { 0, 1, 2, 3 }, watchedChanges.Select(change => change.QuestionsVersion));
      Assert.True(await primary.HasPendingUserQuestionAsync(CancellationToken.None));

      await secondCancellation.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondAsk.WaitAsync(TestTimeout));
      Assert.False(await primary.HasPendingUserQuestionAsync(CancellationToken.None));
      Assert.False(await primary.AnswerUserQuestionAsync(second.Id, "too late"));
      Assert.Equal(new[] { false, true, true, true, false }, tabChanges.Select(change => change.HasPendingUserQuestion));
      Assert.Equal(new long[] { 0, 1, 2, 3, 4 }, tabChanges.Select(change => change.QuestionsVersion));
      Assert.Equal(new long[] { 0, 1, 2, 3, 4 }, watchedChanges.Select(change => change.QuestionsVersion));
      Assert.All(tabChanges, change => Assert.Equal("idle", change.Status));
      Assert.Empty(await primary.ReadUserQuestionsAsync());
    } finally {
      await firstCancellation.CancelAsync();
      await secondCancellation.CancelAsync();
      await DrainAsync(firstAsk, secondAsk);
    }
  }

  [Fact]
  public async Task CancelledBeforePublicationDoesNotCreateAPendingQuestion() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    await using var manager = new SessionManager(store, _ => throw new InvalidOperationException("No model request."));
    PrimarySession primary = await manager.CreatePrimaryAsync();
    using var cancellation = new CancellationTokenSource();
    await cancellation.CancelAsync();

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
        primary.AskUserAsync("Question?", null, [], false, cancellation.Token));
    Assert.False(await primary.HasPendingUserQuestionAsync(CancellationToken.None));
    Assert.Empty(await primary.ReadUserQuestionsAsync());
  }

  [Fact]
  public async Task ManagerNotifiesForEachCommittedQuestionDespiteObserverFailure() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    using var client = new ScriptedChatClient(token => Paused(Signal(), Signal(), token));
    await using var manager = new SessionManager(store, _ => client);
    PrimarySession primary = await manager.CreatePrimaryAsync();
    var notices = new ConcurrentQueue<AttentionKind>();
    var bothNotified = Signal();
    manager.Attention += _ => throw new InvalidOperationException("Observer failed.");
    manager.Attention += kind => {
      notices.Enqueue(kind);
      if (notices.Count == 2)
        bothNotified.TrySetResult();
    };
    using var cancellation = new CancellationTokenSource(TestTimeout);
    HarnessToolContext caller = await StartCallerAsync(primary, store, manager);
    Task<string> first = manager.AskUserAsync(caller, "First?", null, [], cancellation.Token);
    Task<string> second = manager.AskUserAsync(caller with { Background = true }, "Second?", null, [], cancellation.Token);
    try {
      PendingUserQuestion[] questions = await WaitForQuestionsAsync(primary, 2);
      await bothNotified.Task.WaitAsync(TestTimeout);
      Assert.Equal(new[] { AttentionKind.Question, AttentionKind.Question }, notices);
      foreach (PendingUserQuestion question in questions)
        Assert.True(await primary.AnswerUserQuestionAsync(question.Id, "answer"));
      await Task.WhenAll(first, second).WaitAsync(TestTimeout);
      using var alreadyCancelled = new CancellationTokenSource();
      await alreadyCancelled.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
          manager.AskUserAsync(caller, "Cancelled?", null, [], alreadyCancelled.Token));
      Assert.Equal(2, notices.Count);
    } finally {
      await cancellation.CancelAsync();
      await DrainAsync(first, second);
    }
  }

  [Fact]
  public async Task ManagerChecksOnlyTheExactOpenAskingSession() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    using var client = new ScriptedChatClient(token => Paused(Signal(), Signal(), token));
    await using var manager = new SessionManager(store, _ => client);
    PrimarySession primary = await manager.CreatePrimaryAsync();
    PrimarySession other = await manager.CreatePrimaryAsync();
    Guid closedId = (await manager.CreatePrimaryAsync()).Id;
    Assert.Equal(SessionCloseStatus.Closed, await manager.ClosePrimaryAsync(closedId));
    Guid unopenedId = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid finishedChildId = store.Sessions.CreateSubagent(Guid.NewGuid(), primary.Id, "finished").Id;
    SessionRecord liveChild = store.Sessions.CreateSubagent(Guid.NewGuid(), primary.Id, "live");
    await manager.Registry.RunOpenAsync(() => {
      manager.Registry.TrackChild(new SubagentSession(liveChild, store, _ => throw new InvalidOperationException("No model request.")),
          parentExecutionId: Guid.Empty);
      return true;
    });
    Guid unknownId = Guid.NewGuid();
    using var cancellation = new CancellationTokenSource(TestTimeout);
    HarnessToolContext caller = (await StartCallerAsync(primary, store, manager)) with { Background = true };
    Task<string> ask = manager.AskUserAsync(caller, "Choose?", "Context", ["one", "two"], cancellation.Token);
    try {
      PendingUserQuestion question = Assert.Single(await WaitForQuestionsAsync(primary, 1));
      Assert.Equal(primary.Id, question.AskingSessionId);
      Assert.Equal("Choose?", question.Question);
      Assert.Equal("Context", question.Context);
      Assert.Equal(new[] { "one", "two" }, question.Answers);
      Assert.Null(question.SourceTitle);
      Assert.True(question.Background);
      HarnessToolContext childCaller = Caller(store, manager, liveChild.Id, "child-ask");
      var rejection = await Assert.ThrowsAsync<InvalidOperationException>(() =>
          manager.AskUserAsync(childCaller, "Child question?", null, [], cancellation.Token));
      Assert.Contains("Subagents must use ask_agent", rejection.Message);
      Assert.Equal(question, Assert.Single(await primary.ReadUserQuestionsAsync()));
      Assert.True(await manager.HasPendingUserQuestionAsync(primary.Id));
      Assert.False(await manager.HasPendingUserQuestionAsync(liveChild.Id));
      Assert.False(await manager.HasPendingUserQuestionAsync(other.Id));
      Assert.False(await manager.HasPendingUserQuestionAsync(finishedChildId));
      Assert.False(await manager.HasPendingUserQuestionAsync(unopenedId));
      Assert.False(await manager.HasPendingUserQuestionAsync(closedId));
      Assert.False(await manager.HasPendingUserQuestionAsync(question.Id));
      Assert.False(await manager.HasPendingUserQuestionAsync(unknownId));
      Assert.False(await manager.HasPendingUserQuestionAsync(Guid.Empty));

      Assert.True(await primary.AnswerUserQuestionAsync(question.Id, "one"));
      Assert.Equal("one", await ask.WaitAsync(TestTimeout));
      Assert.False(await manager.HasPendingUserQuestionAsync(primary.Id));
    } finally {
      await cancellation.CancelAsync();
      await DrainAsync(ask);
    }
  }

  [Fact]
  public async Task SubagentCannotSeeOrInvokeAskUser() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    ScriptedRequest? childRequest = null;
    using var client = new ScriptedChatClient(Route);
    using var providers = new ProviderManager(store, () => new Uri("http://localhost:54321/api/providers/callback"),
        new ScriptedOpenAIHandler(Catalog, "application/json"));
    ProviderConnection connection = await providers.AddCustomAsync(new("user-question-fixture", LlmApi.OpenAIResponses,
        new Uri("https://fixture.invalid/v1"), AuthenticationMethod.None)).WaitAsync(TestTimeout);
    await providers.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
    new PreferenceManager(store).SetBucketModels(ModelBucket.Small, [new(connection.Id, "user-question-fixture")]);
    using var owner = new LiveDelegationOwner();
    await using var manager = new SessionManager(store, binding => owner.SelectClient(binding, client), modelSelector: new ModelSelector(providers));
    PrimarySession primary = await manager.CreatePrimaryAsync();
    using var cancellation = new CancellationTokenSource();
    ISubagentRunner runner = manager;
    Task<SubagentRunResult> run = runner.RunSubagentAsync(await owner.StartAsync(store, manager, primary, "spawn"),
        new("small", false, "Ask the user"), cancellation.Token);
    try {
      SubagentRunResult result = await run.WaitAsync(TestTimeout);
      Assert.Null(result.Error);
      Assert.Equal("finished", result.Report);
      Assert.NotNull(childRequest);
      Assert.DoesNotContain(childRequest.Options!.Tools!, tool => tool.Name == "ask_user");
      Assert.Contains(childRequest.Options.Tools!, tool => tool.Name == "ask_agent");
      FunctionResultContent rejected = Assert.Single(client.Requests.SelectMany(messages => messages)
          .SelectMany(message => message.Contents).OfType<FunctionResultContent>(), item => item.CallId == "ask");
      Assert.Equal("Unknown tool 'ask_user'.", rejected.Result);
      Assert.Empty(await primary.ReadUserQuestionsAsync());
    } finally {
      await cancellation.CancelAsync();
      try {
        await run.WaitAsync(TestTimeout);
      } finally {
        try {
          await manager.ShutdownSessionsAsync().WaitAsync(TestTimeout);
        } finally {
          await providers.ShutdownAsync().WaitAsync(TestTimeout);
        }
      }
    }

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) {
      return request.Purpose switch {
        "title" => TextUpdates(["child title"], token),
        "conversation" when childRequest is null => AttemptAskUser(request, token),
        "conversation" => TextUpdates(["finished"], token),
        { } pruning when pruning.StartsWith("pruning.", StringComparison.Ordinal) =>
            TextUpdates([PrepassTolerantChatClient.KeepAll(request.Messages)], token),
        _ => throw new InvalidOperationException($"Unexpected purpose '{request.Purpose}'.")
      };
    }

    IAsyncEnumerable<ChatResponseUpdate> AttemptAskUser(ScriptedRequest request, CancellationToken token) {
      childRequest = request;
      return ToolBatch(token, new FunctionCallContent("ask", "ask_user", new Dictionary<string, object?> {
        ["question"] = "Which option?", ["choices"] = new[] { "option A", "option B" }
      }));
    }
  }

  private sealed class ForwardUserQuestions(
      Func<HarnessToolContext, string, string?, IReadOnlyList<string>, CancellationToken, Task<string>> ask) : IUserQuestions {
    public Task<string> AskUserAsync(HarnessToolContext caller, string question, string? context,
        IReadOnlyList<string> answers, CancellationToken cancellation) => ask(caller, question, context, answers, cancellation);
  }

  private static async Task<HarnessToolContext> StartCallerAsync(PrimarySession primary, UrdStore store, SessionManager manager) {
    UserMessageReceipt receipt = await primary.SubmitUserMessageAsync(
        new(Guid.NewGuid(), 0, "own a test question", TestLlmSelection.Default)).WaitAsync(TestTimeout);
    return Caller(store, manager, primary.Id, "ask") with { ExecutionId = Assert.IsType<Guid>(receipt.ExecutionId) };
  }

  private static HarnessToolContext Caller(UrdStore store, SessionManager manager, Guid sessionId, string callId) =>
      new(sessionId, Guid.NewGuid(), callId, new ToolSessionServices(store.Sessions, manager, manager)) {
        RequestId = Guid.NewGuid()
      };

  private static async Task<PendingUserQuestion[]> WaitForQuestionsAsync(PrimarySession primary, int count) {
    using var timeout = new CancellationTokenSource(TestTimeout);
    while (true) {
      PendingUserQuestion[] questions = await primary.ReadUserQuestionsAsync(timeout.Token);
      if (questions.Length == count)
        return questions;
      await Task.Delay(10, timeout.Token);
    }
  }

  private static async Task DrainAsync(params Task[] tasks) {
    try {
      await Task.WhenAll(tasks).WaitAsync(TestTimeout);
    } catch (OperationCanceledException) {
      // Cancelled asks are expected during cleanup.
    }
  }

  private static string Catalog => JsonSerializer.Serialize(new {
    @object = "list",
    data = new[] {
      new { id = "user-question-fixture", @object = "model", created = 1_700_000_000, owned_by = "fixture",
        context_window = 32_000 }
    }
  });
}
