namespace Urd.Core.Sessions;

internal enum DispatchDisposition { FenceSession, FaultRegisteredStart }

// The disposition describes the live handoff, not whether admission committed.
internal sealed record PromptDispatchFailure(Guid SessionId, DispatchDisposition Disposition,
    string ExceptionType, string[] Methods) {
  public Guid Build { get; } = typeof(SessionInputs).Module.ModuleVersionId;
  public string Stage { get; } = "scheduled-dispatch";

  internal static PromptDispatchFailure Capture(Guid sessionId, DispatchDisposition disposition, Exception failure) {
    var facts = FaultFacts.Capture(failure);
    return new(sessionId, disposition, facts.ExceptionType, facts.Methods);
  }
}
