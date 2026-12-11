using Urd.Core.Execution;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

public sealed partial class SessionManager {
  internal async Task PublishPrimaryPauseChangeAsync(Guid primaryId) {
    if (await registry.FindLivePrimaryAsync(primaryId) is { } primary)
      await primary.PublishSavedPauseAsync();
  }

  internal async Task PublishInterruptRecoveryAsync(ExecutionIdentity primary) {
    if (await registry.FindLivePrimaryAsync(primary.SessionId) is { } session)
      await session.PublishInterruptRecoveryAsync(primary);
  }

  internal Task<StopReceipt> StopTreeAsync(SessionBase primary, Guid executionId, StopAction? expectedAction,
      Guid? expectedResumeOperationId, Guid? expectedInterruptId) =>
      registry.WithTreeAsync(primary, tree => primary.StopTree(executionId, tree, expectedAction, expectedResumeOperationId, expectedInterruptId));

  internal Task SignalEditStopAsync(SessionBase primary, Func<Task> beginStop) =>
      registry.WithTreeAsync(primary, tree => {
        // The primary still owns the full join, but one cancellation callback may block
        // propagation through its tool. Signal each child while admission is fenced.
        try {
          return beginStop();
        } finally {
          foreach (SessionBase child in tree.Skip(1)) {
            if (child.CurrentExecution is { } execution)
              _ = execution.StopAsync();
          }
        }
      }).Unwrap();

  private Task InterruptRunningTreesAsync(SessionBase[] sessions) => Task.WhenAll(sessions
      .OfType<PrimarySession>()
      .Select(primary => registry.WithTreeAsync(primary, tree => primary.InterruptTreeForShutdown(tree))));

  internal Task<SubagentRunResult?> RejoinSubagentAsync(ExecutionIdentity parent, int depth, RecoveredDelegation call,
      ModelBucket bucket, CancellationToken cancellation) =>
      subagentRuns.RejoinAsync(parent, depth, call, bucket, cancellation);
}
