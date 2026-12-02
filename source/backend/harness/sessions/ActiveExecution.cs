using Microsoft.Extensions.AI;
using Urd.Core.Compaction;
using Urd.Core.Concurrency;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

// Owns the current driver and its registration, stop and completion lifetime.
internal sealed class ActiveExecution(SessionBase session, UrdStore store, AsyncLock sessionLock,
    Func<ProviderConnection, LlmApi?, IChatClient> createChatClient, ToolCatalog tools, PendingToolCalls pending,
    ISubagentRunner? subagents) {
  private readonly StartingContextBuilder startingContextBuilder = new(tools, instructionDiscovery: store.InstructionDiscovery);
  private ChatGptSocketFallback? socketFallback;
  private Guid? interruptedExecutionId;

  internal SessionExecutionDriver? Current { get; private set; }
  internal Task? RetainedTask { get; private set; }

  // Caller holds the session lock; the start signal is released after admission unlocks.
  internal TaskCompletionSource Register(Guid executionId, LlmSelection selection,
      ManualCompactionRequest? compaction = null, ClaimedLlmRequest? firstRequest = null, string? compactionSkipReason = null,
      bool recovering = false) {
    var executionStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var identity = new ExecutionIdentity(session.Id, executionId, session.HistoryRevision);
    var recorder = new SessionExecutionRecorder(session, store, sessionLock, identity, subagents);
    var fallback = selection.Connection.Route == ProviderRoute.ChatGpt ? socketFallback ??= new() : null;
    var work = new SessionExecution(recorder, session, createChatClient, selection,
        startingContextBuilder, tools, pending, compaction, compactionSkipReason,
        (subagents as SessionManager)?.RemoteMcpTools, fallback);
    interruptedExecutionId = null;
    Current = new SessionExecutionDriver(session, sessionLock, work, store);
    RetainedTask = Current.RunAsync(executionStart.Task, firstRequest, recovering);
    return executionStart;
  }

  // Caller holds the session lock.
  internal bool IsCurrent(Guid executionId) => Current?.ExecutionId == executionId;

  // Caller holds the session lock; retain the task after settlement for shutdown.
  internal void Clear() => Current = null;

  internal void ReleaseInterruptedDriver(Guid executionId) {
    interruptedExecutionId = executionId;
    Clear();
  }

  internal async Task StopAndDrainAsync(bool includeDescendants = false) {
    Task drained;
    if (includeDescendants && subagents is SessionManager manager) {
      drained = manager.SignalEditStopAsync(session, BeginStop);
    } else {
      using var _ = await sessionLock.AcquireAsync();
      drained = BeginStop();
    }
    try {
      await drained;
    } catch (Exception failure) {
      throw new AggregateException($"Session '{session.Id}' could not shut down.", drained.Exception ?? failure);
    }
  }

  // Callers hold the session lock for signalling and release it before joining the driver.
  private Task BeginStop() {
    Task pendingExecution = RetainedTask ?? Task.CompletedTask;
    if (Current is not { } current)
      return pendingExecution;

    Task pendingSettlement = JoinSettlementAsync(current.Settlement);
    Task stopSaved = Task.CompletedTask;
    try {
      if (current.InterruptDrainFailed) {
        current.FenceFaultedInterrupt();
      } else if (!current.IsDrainingInterrupt) {
        StopReceipt stop = session.WriteToStore(() => store.Executions.RequestStop(session.Id, current.ExecutionId, ownsExecution: true));
        if (stop.Status == StopStatus.Requested)
          session.PublishChange();
      }
    } catch (Exception failure) {
      stopSaved = Task.FromException(failure);
    }

    return Task.WhenAll(stopSaved, current.StopAsync(), pendingExecution, pendingSettlement);
  }

  private static async Task JoinSettlementAsync(Task settled) {
    try {
      await settled;
    } catch (OperationCanceledException) when (settled.IsCanceled) {
      // A drained interruption releases the driver without a terminal settlement.
    }
  }

  // Caller holds the session lock. Cancellation starts even if saving Stop intent fails.
  internal StopReceipt RequestTerminalStop(Guid executionId, bool allowUnownedCancellation = true) {
    bool ownsExecution = IsCurrent(executionId);
    if (ownsExecution)
      _ = Current!.StopAsync();

    StopReceipt receipt = session.WriteToStore(() => store.Executions.RequestStop(session.Id, executionId,
        ownsExecution, allowUnownedCancellation));
    if (receipt.Status == StopStatus.Requested) {
      if (ownsExecution)
        session.PublishChange();
      else
        session.PublishColdStop(executionId);
    }
    return receipt;
  }

  internal async Task<SessionExecutionResult> WaitForFinishAsync(Guid executionId, CancellationToken cancellation = default) {
    Task pendingExecution;
    Task<SessionExecutionResult> pendingSettlement;
    using (await sessionLock.AcquireAsync(cancellation)) {
      if (!IsCurrent(executionId)) {
        if (store.Executions.ReadSettlement(session.Id, executionId) is { } saved)
          return saved;
        if (interruptedExecutionId == executionId)
          throw new OperationCanceledException("The execution was interrupted without settling.");
        throw new InvalidOperationException($"Execution '{executionId}' has no known settlement in this session.");
      }

      pendingExecution = RetainedTask!;
      pendingSettlement = Current!.Settlement;
    }

    await pendingExecution.WaitAsync(cancellation);
    return await pendingSettlement.WaitAsync(cancellation);
  }
}
