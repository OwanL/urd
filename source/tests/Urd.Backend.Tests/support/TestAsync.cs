using Urd.Core.Execution;
using Urd.Core.Sessions;
using Xunit;

namespace Urd.Backend.Tests.Support;

// Shared timeout and signal helpers for asynchronous tests.
internal static class TestAsync {
  internal static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

  internal static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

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
    Assert.Equal(ExecutionOutcome.Cancelled,
        (await session.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout)).Outcome);
  }
}
