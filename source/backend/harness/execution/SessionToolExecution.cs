using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Core.Sessions;
using Urd.Core.Providers;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Urd.Core.ToolCallDisplay;

namespace Urd.Core.Execution;

// Invokes foreground and background tools, saves their results, and drains background work.
internal sealed class SessionToolExecution {
  private readonly SessionBase session;
  private readonly SessionExecutionRecorder recorder;
  private IReadOnlyList<AgentTool> tools; // Frozen after remote discovery, before the first request.
  private readonly PendingToolCalls pendingToolCalls; // Shared registry; only this execution's entries are managed here.
  private readonly CancellationToken stopToken; // Borrowed; SessionExecution owns cancellation and disposal.
  private readonly bool supportsImages;
  private readonly ToolCatalog catalog;
  private readonly SessionWorkingTimer? timing;
  private readonly ActiveToolCalls activeCalls;
  private readonly SubagentActivity? subagentActivity;
  private int runningBackgroundTools;

  internal SessionToolExecution(SessionBase session, SessionExecutionRecorder recorder,
      IReadOnlyList<AgentTool> tools, PendingToolCalls pendingToolCalls, bool supportsImages,
      ToolCatalog catalog, SessionWorkingTimer? timing, CancellationToken stopToken, SubagentActivity? subagentActivity = null) {
    this.session = session;
    this.subagentActivity = subagentActivity;
    this.recorder = recorder;
    this.tools = tools;
    this.pendingToolCalls = pendingToolCalls;
    this.stopToken = stopToken;
    this.supportsImages = supportsImages;
    this.catalog = catalog;
    this.timing = timing;
    activeCalls = new(stopToken);
  }

  internal void AddRemoteTools(IReadOnlyList<AgentTool> remote) => tools = [.. tools, .. remote];

  private Guid ExecutionId => recorder.Identity.ExecutionId;
  private bool IsStopping => stopToken.IsCancellationRequested;
  internal bool HasRunningBackgroundTools => timing?.HasBackgroundTools ?? Volatile.Read(ref runningBackgroundTools) != 0;
  internal void CancelBackgroundTools() => pendingToolCalls.RequestCancelExecution(ExecutionId);
  internal Task JoinAsync() => pendingToolCalls.JoinExecutionAsync(ExecutionId);

  internal IReadOnlyList<ActiveToolCall> ReadActiveCalls() => activeCalls.Read(int.MaxValue, out _);
  internal IReadOnlyList<ActiveToolCall> ReadActiveCalls(int limit, out int additionalCount) => activeCalls.Read(limit, out additionalCount);
  internal (string Name, ToolCallLabel? Label)? ReadInvokingTool() => activeCalls.ReadInvokingTool();
  internal bool HasActiveCall(Guid requestId, string callId) => activeCalls.Contains(requestId, callId);
  internal bool RequestCancelCall(Guid requestId, string callId) => activeCalls.RequestCancel(requestId, callId);

  // The effective background mode is decided before the durable claim: a tool whose arguments
  // force it, such as an ask with wake false, must be claimed as background work directly.
  private bool RunsInBackground(LlmToolCall call) {
    AgentTool? tool = tools.FirstOrDefault(candidate =>
        string.Equals(candidate.Name, call.Name, StringComparison.Ordinal));
    return tool is not null && (tool.ForcesBackground(call.Arguments) || tool.SupportsBackgroundOption &&
        call.Arguments.TryGetProperty("background", out JsonElement option) && option.ValueKind == JsonValueKind.True);
  }

  internal async Task<ExecutionOutcome> RunBatchAsync(Guid requestId, IReadOnlyList<LlmToolCall> calls,
      IReadOnlyList<AIFunctionDeclaration> offeredDefinitions, ContextStamp? contextStamp) {
    var foregroundTasks = new List<Task>(calls.Count);
    var failures = new List<Exception>();
    HarnessToolContext CreateHarnessContext(string callId, bool background) =>
        new(recorder.Identity.SessionId, ExecutionId, callId, session.ToolServices) {
          Background = background,
          SetWaitingForUser = timing is null ? null : waiting => timing.SetUserWait(requestId, callId, waiting)
        };
    try {
      foreach (LlmToolCall call in calls) {
        if (IsStopping)
          break;
        bool runInBackground = RunsInBackground(call);
        if (!await recorder.TryStartToolAsync(requestId, call.CallId, runInBackground)) {
          if (IsStopping)
            break;
          throw new InvalidOperationException("The tool call could not be started.");
        }

        // Invoke immediately after the durable claim, before claiming the next call. File tools
        // admit to their shared path queue synchronously, preserving emitted order without Task.Run.
        RunTool run = (activity, reportProgress) => ToolInvoker.InvokeAsync(requestId, call, tools,
            offeredDefinitions, session.WorkingDirectory, supportsImages, runInBackground, recorder.IsInterrupted,
            activity.Token, contextStamp, CreateHarnessContext, reportProgress, activity, session.ReportToolRejection);
        if (runInBackground)
          StartBackgroundTool(requestId, call, run);
        else
          foregroundTasks.Add(RunTrackedToolAsync(requestId, call, background: false, run, stopToken));
      }
    } catch (Exception failure) {
      failures.Add(failure);
      await recorder.RecheckReadinessAsync(failure);
    }

    // Even a failed start/save/encoding must join all launched siblings before fencing.
    Task foregroundCompletion = Task.WhenAll(foregroundTasks);
    try {
      await foregroundCompletion;
    } catch (Exception failure) {
      failures.Add(foregroundCompletion.Exception ?? failure);
    }
    if (failures.Count != 0)
      throw new AggregateException("The tool batch could not be completed safely.", failures);

    return IsStopping ? ExecutionOutcome.Cancelled : ExecutionOutcome.Completed;
  }

  internal async Task RejoinSubagentsAsync() {
    var foreground = new List<Task>();
    try {
      foreach (RecoveredDelegation delegation in recorder.ReadRecoveredDelegations()) {
        if (IsStopping)
          break;
        using JsonDocument arguments = JsonDocument.Parse(delegation.Arguments);
        ModelBucket bucket = ModelSelector.ParseBucket(ToolArguments.RequireString(arguments.RootElement, "bucket"));
        var call = new LlmToolCall(delegation.CallId, SubagentTool.ToolName, arguments.RootElement);
        RunTool run = (activity, _) => RejoinAsync(delegation, bucket, activity);
        if (delegation.Background)
          StartBackgroundTool(delegation.RequestId, call, run);
        else
          foreground.Add(RunTrackedToolAsync(delegation.RequestId, call, background: false, run, stopToken));
      }
    } catch (Exception failure) {
      await recorder.RecheckReadinessAsync(failure);
      throw;
    } finally {
      await Task.WhenAll(foreground);
    }
  }

  private async Task<LlmToolResult?> RejoinAsync(RecoveredDelegation call, ModelBucket bucket, ActiveToolCalls.Call activity) {
    SubagentRunResult? report = await session.RejoinSubagentAsync(recorder.Identity,
        call, bucket, activity.Token);
    if (report is null) {
      // Cancellation beat child startup. Report it only after saving the branch cancellation.
      if (!await recorder.TryCancelSavedDelegationAsync(call))
        return null;
      report = SubagentRuns.Cancelled(call.ChildId) with { OwnerCancelled = true };
    }
    if (recorder.IsInterrupted())
      return null;
    ToolOutput output = SubagentTool.FormatReport(report);
    output = activity.SelectResult(output.CancellationObserved) ?? output;
    ExecutionOutcome outcome = output.IsError ? ExecutionOutcome.Failed : ExecutionOutcome.Completed;
    return new(call.CallId, report.Cancelled ? ExecutionOutcome.Cancelled : outcome, await ToolOutputLimit.ApplyAsync(output));
  }

  private void StartBackgroundTool(Guid requestId, LlmToolCall call, RunTool run) {
    // The registry owns background cancellation and joins the invocation's cleanup and save.
    var cancellation = new CancellationTokenSource();
    var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    if (timing is null)
      Interlocked.Increment(ref runningBackgroundTools);
    else
      timing.StartBackground(requestId, call.CallId, ReadToolKind(call.Name));
    try {
      pendingToolCalls.Add(ExecutionId, requestId, call, completion.Task, cancellation,
          recorder.RecheckReadinessAsync);
    } catch {
      FinishBackgroundTool(requestId, call.CallId);
      cancellation.Dispose();
      throw;
    }
    // Stop may have raced the durable start before registration. Cancel the newly owned
    // source before invocation; later Stops see it in the registry.
    if (IsStopping)
      CancelBackgroundTools();
    // Registration precedes invocation, including tools that finish synchronously.
    _ = RunBackgroundToolAsync(requestId, call, run, completion, cancellation.Token);
  }

  private async Task RunBackgroundToolAsync(Guid requestId, LlmToolCall call, RunTool run,
      TaskCompletionSource completion, CancellationToken cancellation) {
    Exception? failure = null;
    try {
      await RunTrackedToolAsync(requestId, call, background: true, run, cancellation);
    } catch (Exception error) {
      failure = error;
    }
    // Update the live list and wait predicate before signalling under the session gate.
    // The registry still owns this task and cleanup, which settlement joins outside the gate.
    pendingToolCalls.MarkInvocationFinished(requestId, call.CallId);
    FinishBackgroundTool(requestId, call.CallId);
    try {
      await recorder.RecheckReadinessAsync(failure);
    } catch (Exception error) {
      failure = failure is null ? error : new AggregateException(failure, error);
    }
    if (failure is null)
      completion.TrySetResult();
    else
      completion.TrySetException(failure);
  }

  private void FinishBackgroundTool(Guid requestId, string callId) {
    if (timing is null)
      Interlocked.Decrement(ref runningBackgroundTools);
    else
      timing.FinishBackground(requestId, callId);
  }

  private string ReadToolKind(string name) {
    string capability = catalog.CapabilityName(name);
    return capability switch {
      "bash" or "read" or "write" or "edit" or "browser" or "web_read" or "web_search"
          or "ask_user" or "ask_agent" or "answer_agent" or "list_agents" or SubagentTool.ToolName
          or "list_pending_calls" or "cancel_pending_calls" => capability,
      _ => "other"
    };
  }

  private delegate Task<LlmToolResult?> RunTool(ActiveToolCalls.Call activity, Action<ToolOutput> reportProgress);

  private async Task RunTrackedToolAsync(Guid requestId, LlmToolCall call, bool background, RunTool run,
      CancellationToken ownerStop) {
    ToolCallLabel? label = subagentActivity is null ? null : SubagentActivity.CreateToolLabel(call, session.WorkingDirectory);
    ActiveToolCalls.Call activity = activeCalls.Start(requestId, call, background, label, ownerStop);
    CancellationToken cancellation = activity.Token;
    int reportedProgress = 0;
    void ReportProgress(ToolOutput output) {
      if (cancellation.IsCancellationRequested)
        return;
      Interlocked.Exchange(ref reportedProgress, 1);
      recorder.ReportToolProgress(requestId, call.CallId, output);
    }

    try {
      LlmToolResult? result = await InvokeAndDrainCancellationAsync(activity, run, ReportProgress);
      // A rejected or failed save leaves effects uncertain, never an ordinary tool error.
      if (result is not null && !await recorder.CompleteToolAsync(requestId, result, background))
        throw new InvalidOperationException("The tool result could not be saved.");
    } catch (Exception failure) when (!background) {
      // A sibling may be paused indefinitely. Fence the execution before joining the batch.
      await recorder.RecheckReadinessAsync(failure);
      throw;
    } finally {
      try {
        if (Volatile.Read(ref reportedProgress) != 0)
          recorder.ClearToolProgress(requestId, call.CallId);
        if (!background)
          timing?.FinishForeground(requestId, call.CallId);
      } finally {
        activeCalls.Remove(activity);
      }
    }
  }

  private async Task<LlmToolResult?> InvokeAndDrainCancellationAsync(ActiveToolCalls.Call activity,
      RunTool run, Action<ToolOutput> reportProgress) {
    LlmToolResult? result;
    try {
      ActiveToolCall call = activity.Row;
      if (call.IsBackground)
        pendingToolCalls.MarkInvocationStarted(call.RequestId, call.CallId, activity.Token);
      else
        timing?.StartForeground(call.RequestId, call.CallId, ReadToolKind(call.Name));
      activity.SetInvoking(true);
      subagentActivity?.ObserveTool(call.Name, activity.ToolLabel);
      try {
        result = await run(activity, reportProgress);
      } finally {
        activity.SetInvoking(false);
      }
    } catch (Exception invocationFailure) {
      try {
        await activity.JoinCancellationAsync();
      } catch (Exception callbackFailure) {
        throw new AggregateException(invocationFailure, callbackFailure);
      }
      throw;
    }
    await activity.JoinCancellationAsync();
    return result;
  }
}
