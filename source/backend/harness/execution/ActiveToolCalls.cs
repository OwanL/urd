using System.Diagnostics;
using System.Globalization;
using Urd.Core.ToolCallDisplay;
using Urd.Core.Tools;

namespace Urd.Core.Execution;

// Live invocations for one execution, in start order. The invoking task owns each entry.
internal sealed class ActiveToolCalls(CancellationToken executionStop) {
  private readonly object gate = new();
  private readonly Dictionary<(Guid RequestId, string CallId), LinkedListNode<Call>> calls = [];
  private readonly LinkedList<Call> startOrder = new();

  internal Call Start(Guid requestId, LlmToolCall call, bool background, bool canCancel, ToolCallLabel? toolLabel, CancellationToken ownerStop) {
    var row = new ActiveToolCall(requestId, call.CallId, call.Name, ReadLabel(call), DateTimeOffset.UtcNow,
        background, Stopping: false, CanCancel: canCancel);
    var invocation = new Call(row, toolLabel, executionStop, ownerStop);
    var node = new LinkedListNode<Call>(invocation);
    lock (gate) {
      if (!calls.TryAdd((requestId, call.CallId), node)) {
        invocation.Dispose();
        throw new InvalidOperationException("The active tool call already exists.");
      }
      startOrder.AddLast(node);
    }
    return invocation;
  }

  internal void Remove(Call call) {
    try {
      call.Dispose();
    } finally {
      lock (gate) {
        if (calls.Remove((call.Row.RequestId, call.Row.CallId), out LinkedListNode<Call>? node))
          startOrder.Remove(node);
      }
    }
  }

  internal IReadOnlyList<ActiveToolCall> Read(int limit, out int additionalCount) {
    lock (gate) {
      int count = Math.Clamp(limit, 0, calls.Count);
      additionalCount = calls.Count - count;
      return startOrder.Take(count).Select(call => call.Read()).ToArray();
    }
  }

  // Examine a bounded prefix; prefer foreground work without treating a reservation or save as invocation.
  internal (string Name, ToolCallLabel? Label)? ReadInvokingTool() {
    lock (gate) {
      (string Name, ToolCallLabel? Label)? background = null;
      foreach (Call call in startOrder.Take(16)) {
        if (!call.IsInvoking)
          continue;
        if (!call.Row.IsBackground)
          return (call.Row.Name, call.ToolLabel);
        background ??= (call.Row.Name, call.ToolLabel);
      }
      return background;
    }
  }

  internal bool Contains(Guid requestId, string callId) {
    lock (gate)
      return calls.ContainsKey((requestId, callId));
  }

  internal bool RequestCancel(Guid requestId, string callId) {
    lock (gate)
      return calls.TryGetValue((requestId, callId), out LinkedListNode<Call>? node) && node.Value.RequestCancel();
  }

  private static string? ReadLabel(LlmToolCall call) {
    try {
      if (call.Name is "read" or "Read" or "read_file" or "write" or "Write" or "write_file" or "edit" or "Edit" or "replace") {
        (string basename, _) = FileToolLabeler.GetFileLabel(call.Arguments, call.Name, workingDirectory: null);
        return basename == call.Name ? null : ToolCallLabelText.OneLine(basename, 120);
      }
      if (call.Name == SubagentTool.ToolName && ToolCallExcerpt.TryGetExactString(call.Arguments, "bucket", out string bucket)
          && bucket is "small" or "medium" or "large")
        return bucket;
    } catch (InvalidOperationException) {
      // Do not reject the invocation if a malformed JSON string cannot be decoded as a label.
    }
    return null;
  }

  // One call's user-stop request, source and callback ownership. Result selection closes admission.
  internal sealed class Call : IDisposable {
    private readonly object gate = new();
    private readonly CancellationTokenSource cancellation = new();
    private readonly CancellationToken executionStop;
    private readonly CancellationToken ownerStop;
    private readonly CancellationTokenRegistration ownerCancellation;
    private readonly long started = Stopwatch.GetTimestamp();
    private long stopped;
    private Task? cancellationCallbacks;
    private bool resultSelected;
    private int invoking;

    internal bool IsInvoking => Volatile.Read(ref invoking) != 0;
    internal void SetInvoking(bool value) => Volatile.Write(ref invoking, value ? 1 : 0);

    internal Call(ActiveToolCall row, ToolCallLabel? toolLabel, CancellationToken executionStop, CancellationToken ownerStop) {
      Row = row;
      ToolLabel = toolLabel;
      this.executionStop = executionStop;
      this.ownerStop = ownerStop;
      ownerCancellation = ownerStop.UnsafeRegister(static state => ((Call)state!).CancelFromOwner(), this);
    }

    internal ActiveToolCall Row { get; }
    internal ToolCallLabel? ToolLabel { get; }
    internal CancellationToken Token => cancellation.Token;
    internal bool IsOwnerStopping => ownerStop.IsCancellationRequested;
    private bool IsStopping => executionStop.IsCancellationRequested || IsOwnerStopping;

    internal ActiveToolCall Read() {
      lock (gate)
        return Row with {
          Stopping = cancellationCallbacks is not null || IsStopping,
          CanCancel = Row.CanCancel && !resultSelected && !IsStopping
        };
    }

    internal bool RequestCancel() {
      lock (gate) {
        if (cancellationCallbacks is not null)
          return true;
        if (!Row.CanCancel || resultSelected || IsStopping)
          return false;
        stopped = Stopwatch.GetTimestamp();
        // CancelAsync marks the token before returning and runs callbacks off this lock.
        cancellationCallbacks = cancellation.CancelAsync();
        return true;
      }
    }

    private void CancelFromOwner() {
      lock (gate) {
        if (cancellationCallbacks is not null)
          return; // Individual stop was first and already owns every invocation callback.
      }
      // The borrowed token is already signalled, so no individual stop can enter now.
      // Propagate callback failures to the execution Stop or background registry owner.
      cancellation.Cancel();
    }

    internal ToolOutput? SelectResult(bool cancellationObserved) {
      lock (gate) {
        resultSelected = true;
        if (!cancellationObserved || cancellationCallbacks is null)
          return null;
        TimeSpan elapsed = Stopwatch.GetElapsedTime(started, stopped);
        return new ToolOutput(string.Create(CultureInfo.InvariantCulture,
            $"The user stopped this tool call after it ran for {elapsed.TotalSeconds:0.0} seconds."), [], IsError: true);
      }
    }

    internal Task JoinCancellationAsync() {
      lock (gate) {
        resultSelected = true;
        return cancellationCallbacks ?? Task.CompletedTask;
      }
    }

    public void Dispose() {
      ownerCancellation.Dispose();
      cancellation.Dispose();
    }
  }
}
