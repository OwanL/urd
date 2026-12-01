using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Core.Sessions;
using Urd.Core.Providers;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Urd.Core.Tools;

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
  private int runningBackgroundTools;

  internal SessionToolExecution(SessionBase session, SessionExecutionRecorder recorder,
      IReadOnlyList<AgentTool> tools, PendingToolCalls pendingToolCalls, bool supportsImages,
      ToolCatalog catalog, SessionWorkingTimer? timing, CancellationToken stopToken) {
    this.session = session;
    this.recorder = recorder;
    this.tools = tools;
    this.pendingToolCalls = pendingToolCalls;
    this.stopToken = stopToken;
    this.supportsImages = supportsImages;
    this.catalog = catalog;
    this.timing = timing;
  }

  internal void AddRemoteTools(IReadOnlyList<AgentTool> remote) => tools = [.. tools, .. remote];

  private Guid ExecutionId => recorder.Identity.ExecutionId;
  private bool IsStopping => stopToken.IsCancellationRequested;
  internal bool HasRunningBackgroundTools => timing?.HasBackgroundTools ?? Volatile.Read(ref runningBackgroundTools) != 0;
  internal void CancelBackgroundTools() => pendingToolCalls.RequestCancelExecution(ExecutionId);
  internal Task JoinAsync() => pendingToolCalls.JoinExecutionAsync(ExecutionId);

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
        if (runInBackground)
          StartBackgroundTool(requestId, call, cancellation => InvokeAndSaveToolAsync(requestId, call,
              offeredDefinitions, runInBackground, contextStamp, cancellation));
        else
          foregroundTasks.Add(InvokeAndSaveToolAsync(requestId, call, offeredDefinitions, runInBackground,
              contextStamp, stopToken));
      }
    } catch (Exception failure) {
      failures.Add(failure);
      await session.ReportToolOutcomeAsync(ExecutionId, failure);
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
        if (delegation.Background) {
          var call = new LlmToolCall(delegation.CallId, SubagentTool.ToolName, arguments.RootElement.Clone());
          StartBackgroundTool(delegation.RequestId, call, cancellation => RejoinAsync(delegation, bucket, cancellation));
        } else {
          foreground.Add(RejoinForegroundAsync(delegation, bucket));
        }
      }
    } catch (Exception failure) {
      await session.ReportToolOutcomeAsync(ExecutionId, failure);
      throw;
    } finally {
      await Task.WhenAll(foreground);
    }
  }

  private async Task RejoinForegroundAsync(RecoveredDelegation call, ModelBucket bucket) {
    timing?.StartForeground(call.RequestId, call.CallId, SubagentTool.ToolName);
    try {
      await RejoinAsync(call, bucket, stopToken);
    } catch (Exception failure) {
      // A sibling may be paused indefinitely. Cancel the execution before joining all rejoins.
      await session.ReportToolOutcomeAsync(ExecutionId, failure);
      throw;
    } finally {
      timing?.FinishForeground(call.RequestId, call.CallId);
    }
  }

  private async Task RejoinAsync(RecoveredDelegation call, ModelBucket bucket, CancellationToken cancellation) {
    SubagentRunResult? report = await recorder.RejoinSubagentAsync(call, bucket, cancellation);
    if (report is null || recorder.IsInterrupted())
      return;
    ToolOutput output = await ToolOutputLimit.ApplyAsync(SubagentTool.FormatReport(report));
    ExecutionOutcome outcome = output.IsError ? ExecutionOutcome.Failed : ExecutionOutcome.Completed;
    var result = new LlmToolResult(call.CallId, report.Cancelled ? ExecutionOutcome.Cancelled : outcome, output);
    if (!await recorder.CompleteToolAsync(call.RequestId, result))
      throw new InvalidOperationException("The recovered subagent report could not be saved.");
  }

  private void StartBackgroundTool(Guid requestId, LlmToolCall call,
      Func<CancellationToken, Task> run) {
    // The registry is the only cancellation owner; linked-source callbacks would bypass its join.
    var cancellation = new CancellationTokenSource();
    var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    if (timing is null)
      Interlocked.Increment(ref runningBackgroundTools);
    else
      timing.StartBackground(requestId, call.CallId, ReadToolKind(call.Name));
    try {
      pendingToolCalls.Add(ExecutionId, requestId, call, completion.Task, cancellation,
          failure => session.ReportToolOutcomeAsync(ExecutionId, failure));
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
    _ = RunBackgroundToolAsync(requestId, call.CallId, run, completion, cancellation.Token);
  }

  private async Task RunBackgroundToolAsync(Guid requestId, string callId,
      Func<CancellationToken, Task> run, TaskCompletionSource completion,
      CancellationToken cancellation) {
    Exception? failure = null;
    try {
      await run(cancellation);
    } catch (Exception error) {
      failure = error;
    }
    // Update the live list and wait predicate before signalling under the session gate.
    // The registry still owns this task and cleanup, which settlement joins outside the gate.
    pendingToolCalls.MarkInvocationFinished(requestId, callId);
    FinishBackgroundTool(requestId, callId);
    try {
      await session.ReportToolOutcomeAsync(ExecutionId, failure);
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

  private async Task InvokeAndSaveToolAsync(Guid requestId, LlmToolCall call,
      IReadOnlyList<AIFunctionDeclaration> offeredDefinitions, bool runInBackground, ContextStamp? contextStamp,
      CancellationToken cancellation) {
    if (!runInBackground)
      timing?.StartForeground(requestId, call.CallId, ReadToolKind(call.Name));
    try {
      int reportedProgress = 0;
      Action<ToolOutput> reportProgress = output => {
        if (cancellation.IsCancellationRequested)
          return;
        Interlocked.Exchange(ref reportedProgress, 1);
        recorder.ReportToolProgress(requestId, call.CallId, output);
      };
      try {
        LlmToolResult? result = await ToolInvoker.InvokeAsync(requestId, call, tools, offeredDefinitions,
            session.WorkingDirectory, supportsImages, runInBackground, recorder.IsInterrupted, cancellation, contextStamp,
            recorder.CreateHarnessToolContext, reportProgress);
        // A rejected or failed save leaves effects uncertain, never an ordinary tool error.
        if (result is not null && !await recorder.CompleteToolAsync(requestId, result))
          throw new InvalidOperationException("The tool result could not be saved.");
      } finally {
        if (Volatile.Read(ref reportedProgress) != 0)
          recorder.ClearToolProgress(requestId, call.CallId);
        if (!runInBackground)
          timing?.FinishForeground(requestId, call.CallId);
      }
    } catch (Exception failure) {
      await session.ReportToolOutcomeAsync(ExecutionId, failure);
      throw;
    }
  }

}
