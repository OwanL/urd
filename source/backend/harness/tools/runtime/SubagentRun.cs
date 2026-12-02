namespace Urd.Core.Tools;

// One bounded delegation through a resolved bucket model. The parent inherits none of the child's
// work; context controls which parent context the child starts with.
internal sealed record SubagentRunRequest(string Bucket, bool IncludeUserInput, string Task);

// The child's final report, or the reason the bounded run produced none. A result without a
// report is final: the child was stopped, failed, or answered without usable output.
internal sealed record SubagentRunResult(Guid ChildSessionId, string? Report, string? Error, bool Cancelled = false) {
  internal bool OwnerCancelled { get; init; }
}

// A cancelled child is not a failed tool. The caller's token may not be the cause.
internal sealed record SubagentCancelledOutput : ToolOutput {
  internal SubagentCancelledOutput(string message, bool ownerCancelled) : base(message, [], IsError: true) =>
      CancellationObserved = ownerCancelled;
}
