using Microsoft.Extensions.AI;
using Xunit;
using Urd.Backend.Tests.Support;
using Urd.Core.Compaction;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Tools;

namespace Urd.Backend.Tests.Compaction;

public sealed class HistoryCompactorTests {
  private static readonly StartingContext emptyStartingContext = new([], []);

  [Fact]
  public void CreatePlanValidatesStartingContextAndItsContents() {
    var history = new ModelHistory([]);

    Assert.Throws<ArgumentNullException>(() => HistoryCompactor.CreatePlan(history, TestLlmSelection.Default, null!, CompactionReason.Manual));
    Assert.Throws<ArgumentNullException>(() => HistoryCompactor.CreatePlan(history, TestLlmSelection.Default, new(null!, []), CompactionReason.Manual));
    Assert.Throws<ArgumentNullException>(() => HistoryCompactor.CreatePlan(history, TestLlmSelection.Default, new([], null!), CompactionReason.Manual));
  }

  [Fact]
  public void PrepareIncludesStartingInstructionsInContextEstimate() {
    var history = new ModelHistory([
      Entry(1, 0, true, ChatRole.User, "old"),
      Entry(2, 0, true, ChatRole.User, "current")
    ]);
    var startingContext = new StartingContext([new ChatMessage(ChatRole.System, new string('i', 1_000))], []);

    HistoryCompactionPlan emptyPlan = HistoryCompactor.CreatePlan(history, TestLlmSelection.Default, emptyStartingContext, CompactionReason.Manual)!;
    HistoryCompactionPlan instructionPlan = HistoryCompactor.CreatePlan(history, TestLlmSelection.Default, startingContext, CompactionReason.Manual)!;

    Assert.True(instructionPlan.EstimatedContextTokensBefore > emptyPlan.EstimatedContextTokensBefore);
  }

  [Fact]
  public void ThresholdUsesObservedTokensRatherThanEstimatedHistory() {
    var context = new ModelHistory([
      Entry(1, 0, true, ChatRole.User, "old"),
      Entry(1, 1, false, ChatRole.Assistant, "answer"),
      Entry(2, 0, true, ChatRole.User, "current")
    ], UsageBasedContextTokens: 900);
    LlmSelection selection = TestLlmSelection.Default with { ContextWindow = 1_000 };

    HistoryCompactionPlan? plan = HistoryCompactor.CreatePlan(context, selection, emptyStartingContext, CompactionReason.Threshold);

    Assert.Equal(2, plan?.FirstRetainedMessageIndex);
  }

  [Theory]
  [InlineData(null, null, 150_000, null)]
  [InlineData(null, null, 150_001, 1)]
  [InlineData(null, 200, 200, null)]
  [InlineData(null, 200, 201, 1)]
  [InlineData(1_000, 200, 201, 1)]
  [InlineData(1_000, 100, 101, 2)]
  [InlineData(1_000, 5_000, 801, 1)]
  public void TriggerRespectsHeadroomAndLimitsRetainedHistory(int? contextWindow, int? trigger,
      long observedTokens, int? expectedStart) {
    var history = new ModelHistory([
      Entry(1, 0, true, ChatRole.User, new string('o', 2_000)),
      Entry(2, 0, true, ChatRole.User, new string('m', 120)),
      Entry(3, 0, true, ChatRole.User, new string('n', 120))
    ], UsageBasedContextTokens: observedTokens);
    LlmSelection selection = TestLlmSelection.Default with { ContextWindow = contextWindow };

    HistoryCompactionPlan? plan = HistoryCompactor.CreatePlan(history, selection, emptyStartingContext,
        CompactionReason.Threshold, compactionTriggerTokenCount: trigger);

    Assert.Equal(expectedStart, plan?.FirstRetainedMessageIndex);
    if (plan is null) return;
    long retainedTokens = ContextTokenBudget.EstimateMessages(history.Messages.Skip(plan.FirstRetainedMessageIndex)
        .Select(message => message.Message));
    int effectiveTrigger = ContextTokenBudget.CompactionTrigger(contextWindow, trigger);
    Assert.True(retainedTokens <= effectiveTrigger / 2);
  }

  [Fact]
  public void ManualCompactionUsesConfiguredRetentionWithoutWaitingForTrigger() {
    var history = new ModelHistory([
      Entry(1, 0, true, ChatRole.User, "old"),
      Entry(2, 0, true, ChatRole.User, new string('m', 120)),
      Entry(3, 0, true, ChatRole.User, new string('n', 120))
    ], UsageBasedContextTokens: 50);

    Assert.Null(HistoryCompactor.CreatePlan(history, TestLlmSelection.Default, emptyStartingContext,
        CompactionReason.Threshold, compactionTriggerTokenCount: 100));
    Assert.Equal(2, HistoryCompactor.CreatePlan(history, TestLlmSelection.Default, emptyStartingContext,
        CompactionReason.Manual, compactionTriggerTokenCount: 100)?.FirstRetainedMessageIndex);
  }

  [Fact]
  public void BoundarySelectionPrefersWholeTurnsAndOldestAffordableCut() {
    var history = new ModelHistory([
      Entry(1, 0, true, ChatRole.User, "old"),
      Entry(1, 1, false, ChatRole.Assistant, "earlier assistant"),
      Entry(2, 0, true, ChatRole.User, "middle turn"),
      Entry(3, 0, true, ChatRole.User, "latest turn")
    ]);

    HistoryCompactionPlan? plan = HistoryCompactor.CreatePlan(history, TestLlmSelection.Default, emptyStartingContext, CompactionReason.Manual);

    Assert.Equal(2, plan?.FirstRetainedMessageIndex);
  }

  [Fact]
  public void PreviousBoundaryMustAdvance() {
    var previousLocation = new HistoryMessageLocation(Guid.NewGuid(), 1, 0, 0);
    var history = new ModelHistory([
      Entry(0, 0, true, ChatRole.User, "summarized"),
      Entry(1, 0, true, ChatRole.User, "at previous boundary"),
      Entry(2, 0, true, ChatRole.User, "new turn")
    ], new SavedHistoryCompaction(Guid.NewGuid(), previousLocation, "summary"));

    HistoryCompactionPlan? plan = HistoryCompactor.CreatePlan(history, TestLlmSelection.Default, emptyStartingContext, CompactionReason.Manual);

    Assert.Equal(2, plan?.FirstRetainedMessageIndex);
    Assert.True(plan!.FirstRetainedMessage.Location.IsAfter(previousLocation));
  }

  [Fact]
  public void LocationsCompareExecutionRequestAndMessageOrderRegardlessOfIds() {
    var location = new HistoryMessageLocation(Guid.NewGuid(), 4, 2, 3);

    Assert.True(new HistoryMessageLocation(Guid.NewGuid(), 5, 0, 0).IsAfter(location));
    Assert.True(new HistoryMessageLocation(Guid.NewGuid(), 4, 3, 0).IsAfter(location));
    Assert.True(new HistoryMessageLocation(Guid.NewGuid(), 4, 2, 4).IsAfter(location));
    Assert.False(new HistoryMessageLocation(Guid.NewGuid(), 3, 9, 9).IsAfter(location));
    Assert.False(new HistoryMessageLocation(Guid.NewGuid(), 4, 1, 9).IsAfter(location));
    var sameOrderDifferentId = new HistoryMessageLocation(Guid.NewGuid(), 4, 2, 3);
    Assert.False(sameOrderDifferentId.IsAfter(location));
    Assert.False(location.IsAfter(sameOrderDifferentId));
  }

  [Fact]
  public void ManualAndOverflowCanKeepAnOverBudgetLatestTurn() {
    var context = new ModelHistory([
      Entry(0, 0, true, ChatRole.User, "older"),
      Entry(1, 0, true, ChatRole.User, new string('o', 2_500)),
      Entry(2, 0, true, ChatRole.User, new string('n', 2_500))
    ]);
    LlmSelection selection = TestLlmSelection.Default with { ContextWindow = 1_000 };

    Assert.Equal(2, HistoryCompactor.CreatePlan(context, selection, emptyStartingContext, CompactionReason.Manual)?.FirstRetainedMessageIndex);
    Assert.Equal(2, HistoryCompactor.CreatePlan(context, selection, emptyStartingContext, CompactionReason.Overflow)?.FirstRetainedMessageIndex);
  }

  [Fact]
  public void OversizedTurnCanCutBeforeAssistantButNeverBeforeToolResult() {
    var context = new ModelHistory([
      Entry(1, 0, true, ChatRole.User, new string('u', 100_000)),
      Entry(1, 1, false, ChatRole.Assistant, "call", new FunctionCallContent("call", "search", new Dictionary<string, object?>())),
      Entry(1, 2, false, ChatRole.Tool, "", new FunctionResultContent("call", new string('r', 100_000))),
      Entry(1, 3, false, ChatRole.Assistant, "answer")
    ]);

    HistoryCompactionPlan? plan = HistoryCompactor.CreatePlan(context, TestLlmSelection.Default, emptyStartingContext, CompactionReason.Manual);

    Assert.Equal(3, plan?.FirstRetainedMessageIndex);
    Assert.Equal(ChatRole.Assistant, plan?.FirstRetainedMessage.Message.Role);
    Assert.DoesNotContain(plan!.History.Messages.Skip(plan.FirstRetainedMessageIndex).Take(1),
        entry => entry.Message.Role == ChatRole.Tool);
  }

  [Fact]
  public async Task SummaryPromptDistinguishesHumanAnswersFromAgentReportsInUserRoleMessages() {
    var reviewer = new BackgroundCall("subagent", 1);
    var question = new BackgroundCall("ask_user", 2);
    var history = new ModelHistory([
      Entry(1, 0, true, ChatRole.User, "Review the release."),
      Entry(1, 1, false, ChatRole.Assistant, "",
          new FunctionCallContent("review", reviewer.Name, new Dictionary<string, object?> { ["background"] = true }),
          new FunctionCallContent("ask", question.Name, new Dictionary<string, object?> { ["question"] = "Deploy?", ["background"] = true })),
      Entry(1, 2, false, ChatRole.Tool, "",
          new FunctionResultContent("review", reviewer.Started), new FunctionResultContent("ask", question.Started)),
      Entry(1, 3, false, ChatRole.User, question.CompletionHeader(ExecutionOutcome.Completed), new TextContent("Do not deploy.")),
      Entry(1, 4, false, ChatRole.User, reviewer.CompletionHeader(ExecutionOutcome.Completed), new TextContent("I recommend deploying.")),
      Entry(2, 0, true, ChatRole.User, "Retained follow-up")
    ]);
    HistoryCompactionPlan plan = HistoryCompactor.CreatePlan(history, TestLlmSelection.Default, emptyStartingContext, CompactionReason.Manual)!;
    using var client = CreateClient("Review only.");

    await HistoryCompactor.GenerateSummaryAsync(new(TestLlmSelection.Default, client), plan, default);

    string prompt = Assert.Single(Assert.Single(client.Requests)).Text;
    Assert.DoesNotContain("Merge the previous summary", prompt);
    Assert.Contains("[user] role does not by itself establish human authorship or approval", prompt);
    Assert.Contains("human messages and answers to ask_user", prompt);
    Assert.Contains("session-local label", prompt);
    Assert.Contains("do not infer that it is still running", prompt);
    Assert.Contains("Started subagent#1", prompt);
    Assert.Contains("Started ask_user#2", prompt);
    Assert.Matches(@"\[user\]\s+ask_user#2 completed:\s+Do not deploy\.", prompt);
    Assert.Matches(@"\[user\]\s+subagent#1 completed:\s+I recommend deploying\.", prompt);
    Assert.DoesNotContain("Retained follow-up", prompt);
  }

  [Fact]
  public async Task SummaryIsIterativeSafeBoundedAndDoesNotDisposeBorrowedClient() {
    var previous = new SavedHistoryCompaction(Guid.NewGuid(), new(Guid.NewGuid(), 0, 0, 0),
        "Awaiting permission to search src/old.cs. Do not edit it.");
    var context = new ModelHistory([
      Entry(1, 0, true, ChatRole.User, "Go ahead and search for " + new string('x', 5_000),
          new DataContent(new byte[] { 1, 2, 3 }, "image/png")),
      Entry(1, 1, false, ChatRole.Assistant, "", new FunctionCallContent("call", "search", new Dictionary<string, object?> { ["query"] = "x" })),
      Entry(1, 2, false, ChatRole.Tool, "", new FunctionResultContent("call", new string('r', 3_000))),
      Entry(2, 0, true, ChatRole.User, "current")
    ], previous);
    HistoryCompactionPlan plan = HistoryCompactor.CreatePlan(context, TestLlmSelection.Default, emptyStartingContext, CompactionReason.Manual)!;
    plan = plan with { BackgroundToolCalls = [new(new("search", 1), "{\"query\":\"x\"}")] };
    const string updated = "Search approved. Keep src/old.cs read-only.";
    using var client = CreateClient(updated);

    GeneratedCompactionSummary result = await HistoryCompactor.GenerateSummaryAsync(new(TestLlmSelection.Default, client), plan, default);

    Assert.True(result.EstimatedContextTokensAfter < plan.EstimatedContextTokensBefore);
    Assert.Equal(updated, result.Summary);
    Assert.Equal(ContextTokenBudget.EstimateMessages(
        new[] { ModelHistory.SummaryMessage(plan.AppendBackgroundToolCalls(result.Summary)) }
            .Concat(context.Messages.Skip(plan.FirstRetainedMessageIndex).Select(entry => entry.Message))),
        result.EstimatedContextTokensAfter);
    IReadOnlyList<ChatMessage> request = Assert.Single(client.Requests);
    ChatOptions options = Assert.IsType<ChatOptions>(Assert.Single(client.Options));
    string prompt = Assert.Single(request).Text.ReplaceLineEndings("\n");
    Assert.Empty(options.Tools!);
    Assert.Equal(8_192, options.MaxOutputTokens);
    Assert.Contains("Decision checkpoints", prompt);
    Assert.Contains("Omit exhaustive inventories", prompt);
    Assert.Contains("Merge the previous summary with the newer history", prompt);
    Assert.Contains("remove resolved blockers and answered questions", prompt);
    Assert.Contains($"[PREVIOUS HISTORY SUMMARY — retain what still matters to continue]\n{previous.Summary}\n[REMOVED HISTORY]", prompt);
    Assert.Contains("[user]\nGo ahead and search for ", prompt);
    Assert.DoesNotContain("[BACKGROUND TOOL CALLS:", prompt);
    Assert.Contains("[image or binary content omitted]", prompt);
    Assert.Contains("…[truncated]", prompt);
    Assert.Equal(0, client.DisposeCalls);
  }

  [Fact]
  public async Task SummaryRejectsNonreducingOrIncompleteResponses() {
    var history = new ModelHistory([
      Entry(1, 0, true, ChatRole.User, new string('x', 2_000)),
      Entry(2, 0, true, ChatRole.User, "current")
    ]);
    HistoryCompactionPlan plan = HistoryCompactor.CreatePlan(history, TestLlmSelection.Default, emptyStartingContext, CompactionReason.Manual)!;

    await Assert.ThrowsAsync<CompactionSummaryException>(() => HistoryCompactor.GenerateSummaryAsync(
        new(TestLlmSelection.Default, CreateClient(new string('s', 4_000))), plan, default));
    await Assert.ThrowsAsync<CompactionSummaryException>(() => HistoryCompactor.GenerateSummaryAsync(
        new(TestLlmSelection.Default, CreateClient("summary", includeToolCall: true)), plan, default));
  }

  [Fact]
  public async Task CancelledSummaryRecordsCompactionWithoutProducingAResult() {
    var context = new ModelHistory([
      Entry(1, 0, true, ChatRole.User, new string('x', 2_000)),
      Entry(2, 0, true, ChatRole.User, "current")
    ]);
    HistoryCompactionPlan plan = HistoryCompactor.CreatePlan(context, TestLlmSelection.Default, emptyStartingContext, CompactionReason.Manual)!;
    using var client = new ScriptedChatClient(_ => throw new NotSupportedException(), WaitForCancellation);
    using var cancellation = new CancellationTokenSource();
    var clock = new ManualProviderClock();
    var timing = new SessionWorkingTimer(clock);
    timing.Start();
    Task<GeneratedCompactionSummary> pending = HistoryCompactor.GenerateSummaryAsync(
        new(TestLlmSelection.Default, client), plan, cancellation.Token, timing: timing);
    clock.Advance(TimeSpan.FromMilliseconds(75));
    timing.SetProviderWait(ProviderWaitReason.RetryDelay);
    clock.Advance(TimeSpan.FromMilliseconds(25));
    timing.SetProviderWait(null);
    await cancellation.CancelAsync();

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    Assert.Single(client.Requests);
    Assert.Equal(SessionWorkingTimeCategory.Other, timing.Overlay(null).Breakdown?.Active?.Category);
    WorkingTimeCheckpoint checkpoint = timing.Finish();
    Assert.Equal(100, checkpoint.Milliseconds);
    Assert.Equal<SessionWorkingTimeBucket>([
      new(SessionWorkingTimeCategory.Model, "historyCompaction", null, 75),
      new(SessionWorkingTimeCategory.RetryWait, "retryDelay", null, 25)
    ], checkpoint.Buckets);
  }

  private static HistoryMessage Entry(long run, int index, bool startsTurn, ChatRole role, string text,
      params AIContent[] contents) {
    ChatMessage message;
    if (contents.Length == 0)
      message = new ChatMessage(role, text);
    else if (text.Length == 0)
      message = new ChatMessage(role, contents);
    else
      message = new ChatMessage(role, [new TextContent(text), .. contents]);
    return new HistoryMessage(new(Guid.NewGuid(), run, 0, index), startsTurn, message);
  }

  private static ScriptedChatClient CreateClient(string summary, ChatFinishReason? finishReason = null,
      bool includeToolCall = false) => new(_ => throw new NotSupportedException(), _ => {
    var text = new TextContent(summary) { RawRepresentation = new object() };
    ChatMessage response = includeToolCall
        ? new ChatMessage(ChatRole.Assistant, [text,
            new FunctionCallContent("summary-call", "lookup", new Dictionary<string, object?>())])
        : new ChatMessage(ChatRole.Assistant, [text]);
    return Task.FromResult(new ChatResponse(response) { FinishReason = finishReason ?? ChatFinishReason.Stop });
  });

  private static async Task<ChatResponse> WaitForCancellation(CancellationToken cancellationToken) {
    var completion = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
    using CancellationTokenRegistration registration = cancellationToken.Register(
        () => completion.TrySetCanceled(cancellationToken));
    return await completion.Task.ConfigureAwait(false);
  }
}
