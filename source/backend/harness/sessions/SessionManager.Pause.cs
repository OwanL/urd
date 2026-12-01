using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

public sealed partial class SessionManager {
  internal async Task PublishPrimaryPauseChangeAsync(Guid primaryId) {
    if (await registry.FindLivePrimaryAsync(primaryId) is { } primary)
      await primary.PublishSavedPauseAsync();
  }

  private Task PreparePausedShutdownAsync(SessionBase[] sessions) {
    HashSet<Guid> preserved = store.Pauses.ReadPausedTreeRuns();
    return preserved.Count == 0 ? Task.CompletedTask
        : Task.WhenAll(sessions.Select(session => session.PreparePausedShutdownAsync(preserved)));
  }

  internal Task<SubagentRunResult?> RejoinSubagentAsync(ExecutionIdentity parent, int depth, RecoveredDelegation call,
      ModelBucket bucket, CancellationToken cancellation) =>
      subagentRuns.RejoinAsync(parent, depth, call, bucket, cancellation);
}
