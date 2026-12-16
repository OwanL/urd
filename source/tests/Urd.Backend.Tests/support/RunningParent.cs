using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Support;

internal sealed class RunningParent(ExecutionFixture fixture, Guid executionId, TaskCompletionSource mainRelease)
    : IAsyncDisposable {
  internal ExecutionFixture Fixture => fixture;

  internal static async Task<RunningParent> StartAsync(bool expectFencedExecution = false) {
    var mainWaiting = Signal();
    var mainRelease = Signal();
    var main = new ScriptedChatClient(token => Paused(mainWaiting, mainRelease, token));
    var fixture = new ExecutionFixture(main) { ExpectFencedExecution = expectFencedExecution };
    Guid executionId = await fixture.StartExecutionAsync("main input");
    await mainWaiting.Task.WaitAsync(TestTimeout);
    return new(fixture, executionId, mainRelease);
  }

  public async ValueTask DisposeAsync() {
    mainRelease.TrySetResult();
    if (fixture.ExpectFencedExecution)
      await Assert.ThrowsAsync<AggregateException>(() => fixture.Session.WaitForExecutionFinishAsync(executionId).WaitAsync(TestTimeout));
    else
      await fixture.Session.WaitForExecutionFinishAsync(executionId).WaitAsync(TestTimeout);
    await fixture.DisposeAsync();
  }
}
