using Microsoft.Extensions.AI;
using Urd.Core.Compaction;
using Urd.Core.Concurrency;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

// Starts, stops and tracks a session's runs. The driver owns the work inside a run.
internal sealed class SessionExecutionController(SessionBase session, UrdStore store, AsyncLock sessionLock,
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

  // Caller holds the session lock. Keep the task so shutdown can still join the driver.
  internal void ReleaseDriver(SessionExecutionDriver driver, bool interrupted = false) {
    if (!ReferenceEquals(Current, driver))
      throw new InvalidOperationException("Only the current execution driver can be released.");

    driver.Release();
    if (interrupted)
      interruptedExecutionId = driver.ExecutionId;
    Current = null;
  }

  // The caller holds the root and live descendant session locks.
  internal StopReceipt StopTree(Guid executionId, SessionBase[] tree, StopAction? expectedAction, bool allowsInterruption) {
    if (Current is not { } current || current.ExecutionId != executionId)
      return StopSavedExecution(executionId, expectedAction);

    if (current.HasInterruptIntent)
      return AcknowledgeInterrupt(current, tree, expectedAction);

    if (allowsInterruption && !current.IsStopping) {
      bool paused = store.Pauses.ReadNotices(session.Id).Length != 0;
      StopAction action = paused ? StopAction.EndPaused : StopAction.Interrupt;
      if (expectedAction is not null && expectedAction != action)
        return new(executionId, StopStatus.Stale);
      if (!paused && InterruptTree(current, tree, shuttingDown: false) is { } interruptId)
        return new(executionId, StopStatus.Requested, Action: action, InterruptId: interruptId);
      if (!paused && expectedAction is not null)
        return new(executionId, StopStatus.Stale);
    } else if (expectedAction is not null) {
      return new(executionId, StopStatus.Unavailable);
    }

    try {
      // Cancellation starts even if saving Stop intent fails.
      _ = current.StopAsync();
      StopReceipt receipt = SaveRunningStop(executionId);
      return expectedAction == StopAction.EndPaused && receipt.Status == StopStatus.Requested
          ? receipt with { Action = StopAction.EndPaused } : receipt;
    } finally {
      SignalTreeStop(tree.Skip(1));
    }
  }

  private StopReceipt AcknowledgeInterrupt(SessionExecutionDriver current, SessionBase[] tree, StopAction? expectedAction) {
    Guid? interruptId = store.Pauses.ReadInterruptId(current.Identity);
    if (interruptId is null || tree.Any(member => member.CurrentExecution?.InterruptDrainFailed == true)) {
      session.PublishInterruptRecovery();
      return new(current.ExecutionId, StopStatus.Unavailable);
    }
    return expectedAction == StopAction.EndPaused ? new(current.ExecutionId, StopStatus.Stale)
        : new(current.ExecutionId, StopStatus.Requested, Action: StopAction.Interrupt, InterruptId: interruptId);
  }

  private StopReceipt StopSavedExecution(Guid executionId, StopAction? expectedAction) {
    StopReceipt receipt = session.WriteToStore(() => store.Executions.RequestStop(session.Id, executionId,
        ownsExecution: false, allowUnownedCancellation: expectedAction != StopAction.Interrupt));
    if (receipt.Status != StopStatus.Requested)
      return receipt;
    session.PublishColdStop(executionId);
    return receipt with { Action = StopAction.EndPaused };
  }

  // Same tree locks as StopTree. Shutdown preserves the run for later resume.
  internal void InterruptTreeForShutdown(SessionBase[] tree) {
    if (Current is { IsStopping: false } current)
      InterruptTree(current, tree, shuttingDown: true);
  }

  private Guid? InterruptTree(SessionExecutionDriver current, SessionBase[] tree, bool shuttingDown) {
    var interruptId = Guid.NewGuid();
    HashSet<Guid>? preserved;
    try {
      preserved = session.WriteToStore(() => store.Executions.RequestInterrupt(current.Identity, shuttingDown, interruptId));
    } catch {
      // A failed intent write must not prevent local cancellation.
      SignalTreeStop(tree);
      throw;
    }
    if (preserved is null)
      return null;

    // One owner's cancellation can wake another owner's tool. Close result selection
    // across the tree before signalling any of its callbacks.
    SessionExecutionDriver[] owners = tree.Select(member => member.CurrentExecution)
        .OfType<SessionExecutionDriver>().Where(owner => preserved.Contains(owner.ExecutionId)).ToArray();
    foreach (SessionExecutionDriver owner in owners)
      owner.BeginInterruptDrain();
    foreach (SessionExecutionDriver owner in owners)
      _ = owner.StopAsync();
    foreach (SessionBase member in tree)
      member.RefreshPauses();
    return interruptId;
  }

  private static void SignalTreeStop(IEnumerable<SessionBase> tree) {
    foreach (SessionBase member in tree) {
      if (member.CurrentExecution is { } owned)
        _ = owned.StopAsync();
    }
  }

  private StopReceipt SaveRunningStop(Guid executionId) {
    StopReceipt receipt = session.WriteToStore(() => store.Executions.RequestStop(session.Id, executionId, ownsExecution: true));
    if (receipt.Status == StopStatus.Requested)
      session.PublishChange();
    return receipt;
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
        SaveRunningStop(current.ExecutionId);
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
