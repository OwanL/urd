using Urd.Core.Context;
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

  internal Task<StopReceipt> StopTreeAsync(SessionBase primary, Guid executionId) =>
      registry.WithTreeAsync(primary, tree => primary.StopTree(executionId, tree));

  private Task<bool[]> InterruptRunningTreesAsync(SessionBase[] sessions) => Task.WhenAll(sessions
      .Where(session => session.Kind == SessionKind.Primary)
      .Select(primary => registry.WithTreeAsync(primary, tree => primary.InterruptTreeForShutdown(tree))));

  internal Task<SubagentRunResult?> RejoinSubagentAsync(ExecutionIdentity parent, int depth, RecoveredDelegation call,
      ModelBucket bucket, CancellationToken cancellation) =>
      subagentRuns.RejoinAsync(parent, depth, call, bucket, cancellation);
}
