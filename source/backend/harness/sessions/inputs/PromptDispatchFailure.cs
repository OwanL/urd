using System.Diagnostics;

namespace Urd.Core.Sessions;

internal enum DispatchDisposition { FenceSession, FaultRegisteredStart }

// The disposition describes the live handoff, not whether admission committed.
internal sealed record PromptDispatchFailure(Guid SessionId, DispatchDisposition Disposition,
    string ExceptionType, string[] Methods) {
  public Guid Build { get; } = typeof(SessionInputs).Module.ModuleVersionId;
  public string Stage { get; } = "scheduled-dispatch";

  internal static PromptDispatchFailure Capture(Guid sessionId, DispatchDisposition disposition, Exception failure) {
    string type = failure.GetType().Name;
    return new(sessionId, disposition, type.Length <= 128 ? type : "Unknown", MethodNames(failure).Take(5).ToArray());
  }

  private static IEnumerable<string> MethodNames(Exception failure) {
    var trace = new StackTrace(failure, fNeedFileInfo: false);
    for (int index = 0; index < trace.FrameCount; index++) {
      var method = trace.GetFrame(index)?.GetMethod();
      if (method?.Module != typeof(SessionInputs).Module)
        continue;
      string name = method.Name;
      if (name == "MoveNext" && method.DeclaringType is { } stateMachine)
        name = stateMachine.Name;
      // Recover the original name from an async state machine or a generated callback.
      int end = name.IndexOf('>');
      if (name.StartsWith('<') && end > 1)
        name = name[1..end];
      yield return name;
    }
  }
}
