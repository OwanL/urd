using Urd.Core.Execution;
using Urd.Core.Sessions;
using Xunit;

namespace Urd.Backend.Tests.Support;

// Shared timeout and signal helpers for asynchronous tests.
internal static class TestAsync {
  internal static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

  internal static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

  internal static Task WaitUntilAsync(Func<bool> ready) => WaitUntilAsync(() => Task.FromResult(ready()));

  internal static async Task WaitUntilAsync(Func<Task<bool>> ready) {
    using var timeout = new CancellationTokenSource(TestTimeout);
    while (!await ready())
      await Task.Delay(10, timeout.Token);
  }

  internal static async Task AssertExecutionOutcomeAsync(SessionBase session, Guid execution, ExecutionOutcome expected) {
    SessionExecutionResult result = await session.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout);
    Assert.Equal(expected, result.Outcome);
  }

  internal static async Task AssertPromptQueueAsync(PrimarySession session, bool held, IEnumerable<UserMessageSubmission> expected) {
    PromptQueueView view = await session.ReadPromptQueueAsync().WaitAsync(TestTimeout);
    Assert.Equal(session.Id, view.SessionId);
    Assert.Equal(held, view.Held);
    Assert.Equal(expected, view.Entries.Select(entry => entry.Submission));
  }

  internal static async Task<SessionSnapshot> WaitForPauseAsync(SessionBase session, Guid execution,
      Task<SessionExecutionResult>? draining = null) {
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
        (draining ?? session.WaitForExecutionFinishAsync(execution)).WaitAsync(TestTimeout));
    SessionSnapshot paused = await session.ReadSnapshotAsync();
    Assert.Equal(execution, paused.UnsettledExecutionId);
    Assert.Contains(paused.Pauses!, pause => pause.Reason == PauseReason.Interrupted);
    Assert.False(paused.StopRequested);
    return paused;
  }

  internal static async Task EndInterruptedExecutionAsync(SessionBase session, Guid execution,
      Task<SessionExecutionResult>? draining = null) {
    await WaitForPauseAsync(session, execution, draining);
    Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(execution).WaitAsync(TestTimeout)).Status);
    await AssertExecutionOutcomeAsync(session, execution, ExecutionOutcome.Cancelled);
  }
}
