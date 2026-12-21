using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class BackgroundExecutionStorageTests {
  [Fact]
  public void CompletionPublicationWaitsForTheStreamingTailAndAnAuthorizedClaim() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, origin) = Start(store);
    var identity = new ExecutionIdentity(session, execution, 0);
    const string callId = "background\"\n]";
    CompleteReply(store, identity, origin, callId);
    Assert.True(store.Tools.TryStart(identity, origin, callId, background: true));
    LlmRequest streaming = store.SessionExecutions.CreateNextRequest(identity)!;
    Assert.True(store.SessionExecutions.StartRequest(identity, streaming.RequestId));
    Guid output = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(identity, new(streaming.RequestId, output, 0, "part", false)));
    Assert.True(store.Tools.Complete(identity, origin, Result(callId, "actual output")));
    Assert.Empty(Completions(store, session));
    Assert.DoesNotContain(Read(database, session, execution, streaming.RequestId), IsCompletion);
    Assert.True(store.LlmResponses.Append(identity, new(streaming.RequestId, output, 1, " done", true)));
    Assert.True(store.LlmResponses.CompleteRequest(identity, new(streaming.RequestId, ExecutionOutcome.Completed)));
    TranscriptPositionState before = store.Positions.Summary(session, 0);
    Assert.Null(store.SessionExecutions.CreateNextRequest(identity with { SessionId = Guid.NewGuid() }));
    Assert.Null(store.SessionExecutions.CreateNextRequest(identity with { HistoryRevision = 1 }));
    Assert.Equal(before, store.Positions.Summary(session, 0));
    Assert.Empty(Completions(store, session));
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "steering", TestLlmSelection.Default), true, execution, execution);

    LlmRequest next = store.SessionExecutions.CreateNextRequest(identity)!;
    TranscriptEntryDescriptor completion = Assert.Single(Completions(store, session));
    Assert.Equal(execution, completion.Entry.ExecutionId);
    Assert.Equal(origin, completion.Tool!.RequestId);
    Assert.Equal(callId, completion.Tool.CallId);
    Assert.Equal("fake", completion.Tool.Name);
    Assert.Equal(ExecutionOutcome.Completed, completion.Tool.Outcome);
    Assert.True(completion.Tool.IsClosed);
    Assert.NotNull(completion.CreatedAt);
    TranscriptPosition position = store.Positions.LocateEntry(session, 0, completion.Entry).Target!;
    Assert.Equal(before.EntryCount, position.Rank);
    Assert.Equal(before.TotalWeight, position.PrefixWeight);
    Assert.Equal(256, position.Weight);
    Assert.Equal("part done", next.Messages[^3].Text);
    Assert.True(IsCompletion(next.Messages[^2]));
    Assert.Equal("fake#1 completed:\n",
        next.Messages[^2].Contents.OfType<TextContent>().First().Text);
    Assert.Equal("steering", next.Messages[^1].Text);
    Assert.DoesNotContain(Read(database, session, execution, streaming.RequestId), IsCompletion);
    Assert.True(store.SessionExecutions.StartRequest(identity, next.RequestId));
    Assert.True(store.SessionExecutions.StartRequest(identity, next.RequestId));
    TranscriptHistoryPage history = store.History.Read(session, new(TranscriptHistoryMode.Latest, 0));
    Assert.Equal(completion.Entry, history.Entries[^2].Entry);
    Assert.Equal(TranscriptEntryKind.User, history.Entries[^1].Entry.Kind);
    Assert.Single(Completions(store, session));
  }

  [Fact]
  public void BackgroundNumbersFollowSuccessfulStartsNotCallOrCompletionOrder() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, origin) = Start(store);
    var identity = new ExecutionIdentity(session, execution, 0);
    JsonElement arguments = JsonSerializer.SerializeToElement(new { background = true });
    Assert.True(store.LlmResponses.Append(identity, new(origin, Guid.NewGuid(), 0, "", true)));
    Assert.True(store.LlmResponses.CompleteRequest(identity, new(origin, ExecutionOutcome.Completed, ToolCalls: [
      new("first", "bash", arguments), new("direct", "read", JsonSerializer.SerializeToElement(new { })),
      new("last", "subagent", arguments)
    ])));
    Assert.True(store.Tools.TryStart(identity, origin, "last", background: true));
    Assert.False(store.Tools.TryStart(identity, origin, "last", background: true));
    Assert.True(store.Tools.TryStart(identity, origin, "direct"));
    Assert.True(store.Tools.TryStart(identity, origin, "first", background: true));
    Assert.True(store.Tools.Complete(identity, origin, Result("first", "A")));
    Assert.True(store.Tools.Complete(identity, origin, Result("direct", "B")));
    Assert.True(store.Tools.Complete(identity, origin, Result("last", "C")));

    LlmRequest next = store.SessionExecutions.CreateNextRequest(identity)!;
    var results = next.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>();
    Assert.Equal([("first", "Started bash#2"), ("direct", "B"), ("last", "Started subagent#1")],
        results.Select(result => (result.CallId, Assert.IsType<string>(result.Result))));
    Assert.Equal(["bash#2 completed:\nA", "subagent#1 completed:\nC"],
        next.Messages.Where(message => message.Role == ChatRole.User).Skip(1).Select(message => message.Text));
  }

  [Fact]
  public void Schema75BackfillsEachSessionAndRollsBackTogetherBeforeRetry() {
    using var database = new TemporaryDatabase();
    var sessions = new List<(ExecutionIdentity Identity, Guid Request)>();
    using (UrdStore store = TestStore.Open(database)) {
      for (int i = 0; i < 2; i++) {
        var (session, execution, request) = Start(store);
        var identity = new ExecutionIdentity(session, execution, 0);
        sessions.Add((identity, request));
        CompleteReply(store, identity, request, "one", "foreground", "two", "new");
        Assert.True(store.Tools.TryStart(identity, request, "one", background: true));
        Assert.True(store.Tools.TryStart(identity, request, "foreground"));
        Assert.True(store.Tools.TryStart(identity, request, "two", background: true));
        Assert.True(store.Tools.Complete(identity, request, Result("two", "saved")));
      }
    }
    database.RecreateSchema(75, """
      CREATE TRIGGER reject_number BEFORE UPDATE OF last_background_number ON sessions
      BEGIN SELECT RAISE(ABORT, 'reject number'); END;
      """);
    database.AssertMigrationFails(75, "reject number");
    database.Execute("DROP TRIGGER reject_number;");
    using (UrdStore upgraded = database.OpenCurrent()) {
      foreach (var (identity, request) in sessions) {
        Assert.Equal("saved", upgraded.Tools.ReadOutput(identity.SessionId, request, "two")!.Text);
        Assert.True(upgraded.Tools.TryStart(identity, request, "new", background: true));
      }
    }
    using UrdStore reopened = database.OpenCurrent();
    foreach (var (identity, request) in sessions) {
      string? Receipt(string call) => reopened.Tools.ReadTranscript(identity.SessionId, 0, request, call, false)!.Value.Transcript.Output;
      Assert.Equal("Started fake#1", Receipt("one"));
      Assert.Null(Receipt("foreground"));
      Assert.Equal("Started fake#2", Receipt("two"));
      Assert.Equal("Started fake#3", Receipt("new"));
    }
  }

  [Fact]
  public void EditingAwayTheLastCallDoesNotReuseItsNumber() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, request) = Start(store);
    var original = new ExecutionIdentity(session, execution, 0);
    CompleteReply(store, original, request, "removed");
    Assert.True(store.Tools.TryStart(original, request, "removed", background: true));
    Assert.True(store.Tools.Complete(original, request, Result("removed", "discarded")));
    store.SessionExecutions.RequestStop(session, execution, ownsExecution: true);
    Assert.NotNull(store.SessionExecutions.TryFinish(session, execution, ExecutionOutcome.Cancelled));
    Guid input = Assert.Single(StoredExecutions.Read(database)).SubmissionId;
    MessageEditReceipt edit = store.MessageEdits.Replace(session, new(Guid.NewGuid(),
        new(execution, input, MessageRole.User, 0), "replacement", TestLlmSelection.Default));
    Assert.Equal(0L, database.Scalar("SELECT count(*) FROM execution_background_calls;")); // raw-sql: the deleted tool must not leave an orphaned label.
    var replacement = new ExecutionIdentity(session, edit.ExecutionId, 1);
    Guid next = store.SessionExecutions.CreateNextRequest(replacement)!.RequestId;
    Assert.True(store.SessionExecutions.StartRequest(replacement, next));
    CompleteReply(store, replacement, next, "new");
    Assert.True(store.Tools.TryStart(replacement, next, "new", background: true));
    Assert.Equal("Started fake#2", store.Tools.ReadTranscript(session, 1, next, "new", false)!.Value.Transcript.Output);
  }

  [Fact]
  public void CompletionBatchFollowsDeliveryBoundaryRatherThanOriginatingOrRecipientCalls() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, origin) = Start(store);
    var identity = new ExecutionIdentity(session, execution, 0);
    CompleteReply(store, identity, origin, "older-one", "older-two", "later");
    foreach (string call in new[] { "older-one", "older-two", "later" })
      Assert.True(store.Tools.TryStart(identity, origin, call, background: true));

    LlmRequest foregroundRequest = store.SessionExecutions.CreateNextRequest(identity)!;
    Assert.True(store.SessionExecutions.StartRequest(identity, foregroundRequest.RequestId));
    CompleteReply(store, identity, foregroundRequest.RequestId, "foreground");
    Assert.True(store.Tools.TryStart(identity, foregroundRequest.RequestId, "foreground"));
    Assert.True(store.Tools.Complete(identity, foregroundRequest.RequestId, Result("foreground", "foreground result")));
    Assert.True(store.Tools.Complete(identity, origin, Result("older-one", "first result")));
    Assert.True(store.Tools.Complete(identity, origin, Result("older-two", "second result")));

    LlmRequest recipient = store.SessionExecutions.CreateNextRequest(identity)!;
    Assert.Equal(2, recipient.Messages.Count(IsCompletion));
    Assert.True(store.SessionExecutions.StartRequest(identity, recipient.RequestId));
    CompleteReply(store, identity, recipient.RequestId, "recipient-call");
    Assert.True(store.Tools.TryStart(identity, recipient.RequestId, "recipient-call"));
    Assert.True(store.Tools.Complete(identity, recipient.RequestId, Result("recipient-call", "recipient result")));
    Assert.True(store.Tools.Complete(identity, origin, Result("later", "later result")));
    LlmRequest next = store.SessionExecutions.CreateNextRequest(identity)!;
    Assert.Single(next.Messages.Where(IsCompletion), message => message.Text.EndsWith("later result", StringComparison.Ordinal));

    var batches = store.History.Read(session, new(TranscriptHistoryMode.Latest, 0)).Entries
        .Where(entry => entry.Tool is not null && (entry.Tool.RequestId != origin || entry.Entry.Kind == TranscriptEntryKind.ToolCompletion))
        .Select(entry => (entry.Tool!.CallId, entry.Tool.BatchedWithPrevious, entry.Tool.BatchedWithNext));
    Assert.Equal([("foreground", false, true), ("older-one", true, true), ("older-two", true, false),
        ("recipient-call", false, true), ("later", true, false)], batches);
  }

  [Theory]
  [InlineData(false, false)]
  [InlineData(true, false)]
  [InlineData(false, true)]
  [InlineData(true, true)]
  public void SettlementOrRecoveryReleasesOnlyNeverAttemptedCompletionRecipients(bool attempted, bool recovery) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, origin) = Start(store);
    var identity = new ExecutionIdentity(session, execution, 0);
    CompleteReply(store, identity, origin, "background");
    Assert.True(store.Tools.TryStart(identity, origin, "background", background: true));
    Assert.True(store.Tools.Complete(identity, origin, Result("background", "saved")));
    LlmRequest recipient = store.SessionExecutions.CreateNextRequest(identity)!;
    TranscriptEntryRef completionIdentity = Assert.Single(Completions(store, session)).Entry;
    if (attempted)
      Assert.True(store.SessionExecutions.StartRequest(identity, recipient.RequestId));
    if (recovery) {
      store.RecoverInterruptedExecutions();
    } else {
      store.SessionExecutions.RequestStop(session, execution, ownsExecution: true);
      Assert.Equal(ExecutionOutcome.Cancelled, store.SessionExecutions.TryFinish(session, execution, ExecutionOutcome.Cancelled)!.Outcome);
    }
    object? owner = database.Scalar("SELECT claimed_request_id FROM execution_tool_completions;"); // raw-sql: No reader exposes recipient ownership; settlement must atomically release only never-attempted claims.
    Assert.Equal(attempted ? recipient.RequestId.ToString("D") : null, owner as string);
    Assert.Equal(attempted, Assert.Single(Completions(store, session)).Tool!.BatchedWithPrevious);
    Guid nextExecution = Guid.NewGuid();
    var nextIdentity = new ExecutionIdentity(session, nextExecution, 0);
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "deliberate continuation", TestLlmSelection.Default), true, nextExecution);
    LlmRequest next = store.SessionExecutions.CreateNextRequest(nextIdentity)!;
    Assert.Equal((attempted ? recipient.RequestId : next.RequestId).ToString("D"), database.Scalar("SELECT claimed_request_id FROM execution_tool_completions;")); // raw-sql: A new execution must reclaim the original event only when its earlier recipient was never attempted.
    TranscriptEntryDescriptor reclaimed = Assert.Single(Completions(store, session));
    Assert.Equal(completionIdentity, reclaimed.Entry);
    Assert.Equal(attempted, reclaimed.Tool!.BatchedWithPrevious);
    Assert.Single(next.Messages, IsCompletion);
    Assert.Equal("deliberate continuation", next.Messages[^1].Text);
  }

  [Fact]
  public void CompactionRetainsBackgroundInputsUntilTheirCompletionsLeaveRetainedHistory() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, origin) = Start(store);
    var identity = new ExecutionIdentity(session, execution, 0);
    CompleteReply(store, identity, origin, "running", "delivered", "awaiting", "foreground");
    foreach (string call in new[] { "running", "delivered", "awaiting", "foreground" }) {
      Assert.True(store.Tools.TryStart(identity, origin, call, background: call != "foreground"));
      if (call is "delivered" or "foreground")
        Assert.True(store.Tools.Complete(identity, origin, Result(call, "done")));
    }
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "receiving", TestLlmSelection.Default), true, execution, execution);
    LlmRequest delivered = store.SessionExecutions.CreateNextRequest(identity)!;
    Assert.True(store.SessionExecutions.StartRequest(identity, delivered.RequestId));
    CompleteReply(store, identity, delivered.RequestId);
    Assert.True(store.Tools.Complete(identity, origin, Result("awaiting", "waiting for delivery")));

    var (otherSession, otherExecution, otherOrigin) = Start(store);
    var other = new ExecutionIdentity(otherSession, otherExecution, 0);
    CompleteReply(store, other, otherOrigin, "unrelated");
    Assert.True(store.Tools.TryStart(other, otherOrigin, "unrelated", background: true));

    HistoryMessageLocation beforeCompletion = delivered.Context!.Messages.First(entry => entry.Message.Role == ChatRole.Assistant).Location;
    Assert.Equal(["fake#1", "fake#2", "fake#3"],
        store.Compactions.ReadBackgroundToolCalls(session, 0, beforeCompletion).Select(input => input.Call.Id));
    HistoryMessageLocation deliveredCut = delivered.Context.Messages[^1].Location;
    Assert.Equal(["fake#1", "fake#3"],
        store.Compactions.ReadBackgroundToolCalls(session, 0, deliveredCut).Select(input => input.Call.Id));
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "next", TestLlmSelection.Default), true, execution, execution);
    LlmRequest unsent = store.SessionExecutions.CreateNextRequest(identity)!;
    HistoryMessageLocation unsentCut = unsent.Context!.Messages[^1].Location;
    IReadOnlyList<BackgroundToolCallInput> inputs = store.Compactions.ReadBackgroundToolCalls(session, 0, unsentCut);
    Assert.Equal(["fake#1", "fake#3"], inputs.Select(input => input.Call.Id));
    Assert.True(store.SessionExecutions.StartRequest(identity, unsent.RequestId));
    CompleteReply(store, identity, unsent.RequestId);
    Assert.Equal("fake#1", Assert.Single(store.Compactions.ReadBackgroundToolCalls(session, 0, unsentCut)).Call.Id);
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "later", TestLlmSelection.Default), true, execution, execution);
    LlmRequest later = store.SessionExecutions.CreateNextRequest(identity)!;
    Assert.Equal("fake#1", Assert.Single(store.Compactions.ReadBackgroundToolCalls(
        session, 0, later.Context!.Messages[^1].Location)).Call.Id);
  }

  [Fact]
  public void SettlementMarksSyntheticToolResultsAsInterrupted() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, origin) = Start(store);
    var identity = new ExecutionIdentity(session, execution, 0);
    CompleteReply(store, identity, origin, "unstarted", "started");
    Assert.True(store.Tools.TryStart(identity, origin, "started"));
    store.SessionExecutions.RequestStop(session, execution, ownsExecution: true);

    Assert.Equal(ExecutionOutcome.Cancelled,
        store.SessionExecutions.TryFinish(session, execution, ExecutionOutcome.Cancelled)!.Outcome);
    TranscriptEntryDescriptor[] tools = store.History.Read(session,
        new(TranscriptHistoryMode.Latest, 0)).Entries
        .Where(entry => entry.Entry.Kind == TranscriptEntryKind.Tool).ToArray();
    Assert.All(tools, entry => {
      Assert.True(entry.Tool!.Interrupted);
      Assert.Equal(ExecutionOutcome.Cancelled, entry.Tool.Outcome);
    });
    Assert.False(Assert.Single(tools, entry => entry.Tool!.CallId == "unstarted").Tool!.Started);
    Assert.True(Assert.Single(tools, entry => entry.Tool!.CallId == "started").Tool!.Started);
  }

  [Fact]
  public void GenuineToolFailureIsNotMarkedInterrupted() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, origin) = Start(store);
    var identity = new ExecutionIdentity(session, execution, 0);
    CompleteReply(store, identity, origin, "failed");
    Assert.True(store.Tools.TryStart(identity, origin, "failed"));
    var failure = new LlmToolResult("failed", ExecutionOutcome.Failed,
        new ToolOutput("tool returned an error", [], IsError: true));

    Assert.True(store.Tools.Complete(identity, origin, failure));
    TranscriptToolFacts tool = Assert.Single(store.History.Read(session,
        new(TranscriptHistoryMode.Latest, 0)).Entries,
        entry => entry.Tool?.CallId == "failed").Tool!;
    Assert.True(tool.Started);
    Assert.Equal(ExecutionOutcome.Failed, tool.Outcome);
    Assert.False(tool.Interrupted);
  }

  [Fact]
  public void ExplicitRecoveryClosesInterruptedWorkWithoutReplayingOrDuplicatingResults() {
    using var database = new TemporaryDatabase();
    Guid session, execution, origin, streamingSession, streamingExecution, streamingRequest, pendingInput = Guid.NewGuid();
    ExecutionIdentity identity, streamingIdentity;
    string savedJson;
    using (UrdStore store = TestStore.Open(database)) {
      (session, execution, origin) = Start(store);
      identity = new ExecutionIdentity(session, execution, 0);
      CompleteReply(store, identity, origin, "unstarted", "foreground", "background", "saved");
      Assert.True(store.Tools.TryStart(identity, origin, "foreground"));
      Assert.True(store.Tools.TryStart(identity, origin, "background", background: true));
      Assert.True(store.Tools.TryStart(identity, origin, "saved", background: true));
      Assert.True(store.Tools.Complete(identity, origin, Result("saved", "actual saved result")));
      savedJson = Assert.Single(StoredTools.Read(database), tool => tool.CallId == "saved").ResultJson!;
      (streamingSession, streamingExecution, streamingRequest) = Start(store);
      streamingIdentity = new ExecutionIdentity(streamingSession, streamingExecution, 0);
      Assert.True(store.LlmResponses.Append(streamingIdentity,
          new(streamingRequest, Guid.NewGuid(), 0, "interrupted text", false)));
      store.UserMessages.Submit(streamingSession, 0,
          new(pendingInput, 0, "not yet sent", TestLlmSelection.Default), true, streamingExecution, streamingExecution);
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Null(reopened.SessionExecutions.ReadSettlement(session, execution));
    Assert.Empty(Completions(reopened, session));
    reopened.RecoverInterruptedExecutions();
    TranscriptEntryDescriptor[] recoveredTools = reopened.History.Read(session,
        new(TranscriptHistoryMode.Latest, 0)).Entries
        .Where(entry => entry.Entry.Kind == TranscriptEntryKind.Tool).ToArray();
    TranscriptToolFacts recoveredUnstarted = Assert.Single(recoveredTools,
        entry => entry.Tool?.CallId == "unstarted").Tool!;
    Assert.False(recoveredUnstarted.Started);
    Assert.True(recoveredUnstarted.Interrupted);
    Assert.Equal(ExecutionOutcome.Failed, recoveredUnstarted.Outcome);
    foreach (string call in new[] { "foreground", "background" }) {
      TranscriptToolFacts recoveredStarted = Assert.Single(recoveredTools,
          entry => entry.Tool?.CallId == call).Tool!;
      Assert.True(recoveredStarted.Started);
      Assert.True(recoveredStarted.Interrupted);
      Assert.Equal(ExecutionOutcome.Failed, recoveredStarted.Outcome);
    }
    TranscriptToolFacts savedToolFacts = Assert.Single(recoveredTools, entry => entry.Tool?.CallId == "saved").Tool!;
    Assert.False(savedToolFacts.Interrupted);
    Assert.All(StoredExecutions.Read(database), run => Assert.Equal(ExecutionOutcome.Failed, run.Outcome));
    Assert.Equal(ExecutionOutcome.Failed, Assert.Single(StoredExecutions.ReadRequests(database), request => request.RequestId == streamingRequest).Outcome);
    Assert.All(StoredDeliveries.Read(database), input => Assert.NotNull(input.Outcome));
    Assert.Equal(pendingInput, Assert.Single(reopened.NotSentInputs.Read(streamingSession, null).Inputs).SubmissionId);
    Assert.Null(reopened.Snapshots.ReadPersisted(session).UnsettledExecutionId);
    Assert.Empty(reopened.Snapshots.ReadPersisted(streamingSession).PendingInputs);
    TranscriptTextFacts text = Assert.Single(reopened.History.Read(streamingSession,
        new(TranscriptHistoryMode.Latest, 0)).Entries, entry => entry.Entry.Kind == TranscriptEntryKind.Text).Text!;
    Assert.True(text.IsClosed);
    Assert.False(text.FinalOutputCommitted);
    Assert.Equal(1, text.AvailableThrough.SegmentIndex);
    ToolOutput unstarted = reopened.Tools.ReadOutput(session, origin, "unstarted")!;
    Assert.Contains("not executed", unstarted.Text);
    Assert.False(Assert.Single(StoredTools.Read(database), tool => tool.CallId == "unstarted").Started);
    foreach (string call in new[] { "foreground", "background" }) {
      ToolOutput unknown = reopened.Tools.ReadOutput(session, origin, call)!;
      Assert.True(unknown.IsError);
      Assert.Contains("effects may have occurred", unknown.Text);
      Assert.False(reopened.Tools.TryStart(identity, origin, call, background: call == "background"));
    }
    Assert.Equal(savedJson, Assert.Single(StoredTools.Read(database), tool => tool.CallId == "saved").ResultJson);
    Assert.Equal("actual saved result", reopened.Tools.ReadOutput(session, origin, "saved")!.Text);
    TranscriptEntryRef[] identities = Completions(reopened, session).Select(entry => entry.Entry).ToArray();
    Assert.Equal(2, identities.Length);
    TranscriptPositionState positions = reopened.Positions.Summary(session, 0);
    reopened.RecoverInterruptedExecutions();
    Assert.Equal(identities, Completions(reopened, session).Select(entry => entry.Entry));
    Assert.Equal(positions, reopened.Positions.Summary(session, 0));
    Guid nextExecution = Guid.NewGuid();
    var nextIdentity = new ExecutionIdentity(session, nextExecution, 0);
    reopened.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "continue deliberately", TestLlmSelection.Default), true, nextExecution);
    LlmRequest next = reopened.SessionExecutions.CreateNextRequest(nextIdentity)!;
    Assert.Equal(2, next.Messages.Count(IsCompletion));
    ChatMessage saved = Assert.Single(next.Messages.Where(IsCompletion),
        message => message.Text.EndsWith("actual saved result", StringComparison.Ordinal));
    Assert.Same(saved, next.Messages.First(IsCompletion)); // Saved completion predates the recovery event, despite call order.
    Assert.Equal("fake#2 completed:\n",
        saved.Contents.OfType<TextContent>().First().Text);
    Assert.Equal("continue deliberately", next.Messages[^1].Text);
    Assert.Equal(identities, Completions(reopened, session).Select(entry => entry.Entry));
  }

  private static bool IsCompletion(ChatMessage message) =>
      message.Role == ChatRole.User && message.Text.StartsWith("fake#", StringComparison.Ordinal);

  private static TranscriptEntryDescriptor[] Completions(UrdStore store, Guid session) =>
      store.History.Read(session, new(TranscriptHistoryMode.Latest, 0)).Entries
          .Where(entry => entry.Entry.Kind == TranscriptEntryKind.ToolCompletion).ToArray();

  private static LlmToolResult Result(string call, string text) =>
      new(call, ExecutionOutcome.Completed, new ToolOutput(text, []));

  private static ReadOnlyCollection<ChatMessage> Read(TemporaryDatabase fixture, Guid session, Guid execution, Guid request) {
    using var database = new Database(fixture.OpenReadOnlyConnection());
    var results = new ToolResultCodec(new ToolImageStore(fixture.Path + ".tool-images"));
    return database.Read(transaction => new LlmContextReader(database, results).Read(transaction, session, execution, 0, request));
  }

  private static (Guid Session, Guid Execution, Guid Request) Start(UrdStore store) {
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id, execution = Guid.NewGuid();
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "request", TestLlmSelection.Default), true, execution);
    var identity = new ExecutionIdentity(session, execution, 0);
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    Assert.True(store.SessionExecutions.StartRequest(identity, request));
    return (session, execution, request);
  }

  private static void CompleteReply(UrdStore store, ExecutionIdentity identity, Guid request, params string[] tools) {
    Assert.True(store.LlmResponses.Append(identity, new(request, Guid.NewGuid(), 0, "", true)));
    Assert.True(store.LlmResponses.CompleteRequest(identity,
        new(request, ExecutionOutcome.Completed, ToolCalls: tools.Select(call =>
            new LlmToolCall(call, "fake", JsonSerializer.SerializeToElement(new { background = true }))).ToArray())));
  }
}
