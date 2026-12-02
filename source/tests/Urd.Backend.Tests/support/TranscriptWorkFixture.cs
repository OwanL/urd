using System.Text.Json;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Support;

internal sealed record TranscriptWorkFixture(ExecutionIdentity Run, TranscriptEntryRef First, TranscriptEntryRef Answer) {
  internal static TranscriptWorkFixture Append(UrdStore store, Guid session, int toolCount, bool includeCommentary = true) {
    ExecutionIdentity run = Begin(store, session);
    Guid first = Guid.NewGuid();
    foreach (int[] batch in Enumerable.Range(0, toolCount).Chunk(16)) {
      Guid request = StartRequest(store, run);
      Guid text = batch[0] == 0 ? first : Guid.NewGuid();
      LlmToolCall[] calls = batch.Select(index => new LlmToolCall($"tool-{index}", "fake",
          JsonSerializer.SerializeToElement(new { }))).ToArray();
      if (!includeCommentary && batch[0] == 0)
        Assert.Equal(first, store.LlmResponses.RecordToolCall(run, request, calls[0].CallId, calls[0].Name, first));
      Assert.True(store.LlmResponses.Append(run, new(request, text, 0, includeCommentary ? "working" : "", true)));
      Assert.True(store.LlmResponses.CompleteRequest(run, new(request, ExecutionOutcome.Completed, ToolCalls: calls)));
      foreach (LlmToolCall call in calls) {
        Assert.True(store.Tools.TryStart(run, request, call.CallId));
        Assert.True(store.Tools.Complete(run, request, new(call.CallId, ExecutionOutcome.Completed, new ToolOutput("result", []))));
      }
    }
    Guid answerRequest = StartRequest(store, run), answer = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(answerRequest, answer, 0, "answer", true)));
    Assert.True(store.LlmResponses.CompleteRequest(run, new(answerRequest, ExecutionOutcome.Completed)));
    TranscriptEntryKind firstKind = includeCommentary ? TranscriptEntryKind.Text : TranscriptEntryKind.Tool;
    return new(run, new(run.ExecutionId, first, firstKind, 0),
        new(run.ExecutionId, answer, TranscriptEntryKind.Text, 0));
  }

  internal void Settle(UrdStore store, long? workingMs = null) {
    WorkingTimeCheckpoint? checkpoint = workingMs is { } duration
        ? new(duration, [new(SessionWorkingTimeCategory.Model, "generation", null, duration)]) : null;
    Assert.Equal(ExecutionOutcome.Completed, store.Executions.TryFinish(Run.SessionId, Run.ExecutionId,
        ExecutionOutcome.Completed, canStartQueuedInput: false, checkpoint: checkpoint).Result!.Outcome);
  }

  internal static ExecutionIdentity Begin(UrdStore store, Guid session) {
    Guid run = Guid.NewGuid();
    Assert.True(store.UserMessages.Submit(session, 0, new(Guid.NewGuid(), 0, "request", TestLlmSelection.Default),
        true, run).NewlyAccepted);
    return new(session, run, 0);
  }

  internal static Guid StartRequest(UrdStore store, ExecutionIdentity run) {
    Guid request = store.Executions.CreateNextRequest(run)!.RequestId;
    Assert.True(store.Executions.StartRequest(run, request));
    return request;
  }
}
