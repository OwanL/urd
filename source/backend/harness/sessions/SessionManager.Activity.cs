using Urd.Core.Concurrency;
using Urd.Core.Execution;

namespace Urd.Core.Sessions;

public sealed partial class SessionManager {
  private const int MaxActivityRows = 64;
  private const int MaxActivityDepth = 6;
  private const int MaxActivityCallIdLength = 1024;
  private const int MaxActivityDisplayLength = 160;

  internal async Task<int> CountActiveSessionsAsync() {
    int count = 0;
    foreach (SessionBase session in await registry.SnapshotAsync()) {
      using var held = await session.LockAsync();
      if (session.ReadActivityExecution() is not null)
        count++;
    }
    return count;
  }

  // Reads only the addressed live primary execution; saved or settled work is not activity.
  public Task<ActivityNode?> ReadActivityAsync(Guid rootId, Guid executionId, CancellationToken cancellation = default) =>
      registry.WithActivityRootAsync<ActivityNode>(rootId, readOnly: true, async root => {
        if (root.ReadActivityExecution() is not { } execution || execution.ExecutionId != executionId)
          return null;
        return (await ReadActivityNodeAsync(root, execution, MaxActivityRows, depth: 0, cancellation)).Node;
      }, cancellation);

  private async Task<(ActivityNode Node, int Remaining)> ReadActivityNodeAsync(SessionBase session,
      SessionExecution execution, int remaining, int depth, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    remaining--;
    ActivityPhase? phase = execution.Activity.Read();
    var activeCalls = execution.ReadActivityCalls(remaining, out int additionalCount);
    var calls = new List<ActivityCall>(activeCalls.Count);
    for (int index = 0; index < activeCalls.Count; index++) {
      if (remaining == 0) {
        additionalCount += activeCalls.Count - index;
        break;
      }
      ActiveToolCall call = activeCalls[index];
      // Never truncate a cancellation identity; the truncated ID could address other work.
      if (call.CallId.Length > MaxActivityCallIdLength) {
        additionalCount++;
        continue;
      }
      remaining--;
      ActivityNode? agent = null;
      if (await registry.FindActivityChildAsync(session.Id, execution.ExecutionId, call.RequestId, call.CallId, cancellation)
          is { } child) {
        using var childLease = await child.LockAsync(cancellation);
        if (child.ReadActivityExecution() is { } childExecution) {
          if (depth == MaxActivityDepth || remaining == 0)
            additionalCount++;
          else
            (agent, remaining) = await ReadActivityNodeAsync(child, childExecution, remaining, depth + 1, cancellation);
        }
      }
      calls.Add(new(call.RequestId, call.CallId, BoundDisplay(call.Name), call.Label, call.StartedAt,
          call.IsBackground, call.Stopping, agent, call.CanCancel ? null : false));
    }
    string? title = session.ActivityTitle is { } value ? BoundDisplay(value) : null;
    return (new(session.Id, execution.ExecutionId, phase, calls.AsReadOnly(), title,
        additionalCount == 0 ? null : additionalCount), remaining);
  }

  // Validates the full live ownership chain, then signals only the addressed owned call. A true
  // result is an acknowledgement, not a claim about cleanup or the effects of the tool.
  public Task<bool> RequestCancelActivityCallAsync(Guid rootId, Guid rootExecutionId, Guid sessionId,
      Guid executionId, Guid requestId, string callId, CancellationToken cancellation = default) =>
      callId.Length > MaxActivityCallIdLength ? Task.FromResult(false)
          : registry.WithActivityRootAsync<bool>(rootId, readOnly: false, root =>
              root.ReadActivityExecution() is { IsStopping: false } execution && execution.ExecutionId == rootExecutionId
                  ? RequestCancelInTreeAsync(execution, rootId, sessionId, executionId, requestId, callId, cancellation)
                  : Task.FromResult(false), cancellation);

  private async Task<bool> RequestCancelInTreeAsync(SessionExecution execution, Guid rootId, Guid sessionId,
      Guid executionId, Guid requestId, string callId, CancellationToken cancellation) {
    // Verify ancestry without taking unrelated session locks, then acquire the path root to leaf.
    List<SubagentSession>? lineage = await registry.FindActivityPathAsync(rootId, sessionId, MaxActivityDepth, cancellation);
    if (lineage is null)
      return false;

    var leases = new AsyncLock.Lease[lineage.Count];
    int acquired = 0;
    try {
      for (int i = lineage.Count - 1; i >= 0; i--) {
        SubagentSession child = lineage[i];
        if (child.ParentExecutionId != execution.ExecutionId || child.OwningRequestId is not { } owningRequestId
            || !execution.HasActiveCall(owningRequestId, child.OwningCallId))
          return false;
        leases[acquired] = await child.LockAsync(cancellation);
        acquired++;
        if (child.ReadActivityExecution() is not { IsStopping: false } childExecution)
          return false;
        execution = childExecution;
      }
      cancellation.ThrowIfCancellationRequested();
      return execution.ExecutionId == executionId && await registry.SignalActivityStopAsync(
          () => execution.RequestCancelCall(requestId, callId), cancellation);
    } finally {
      while (acquired > 0)
        leases[--acquired].Dispose();
    }
  }

  private static string BoundDisplay(string value) => value.Length <= MaxActivityDisplayLength
      ? value : TitleGenerator.LimitScalars(value, MaxActivityDisplayLength);
}
