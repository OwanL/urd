using System.Diagnostics;

namespace Urd.Core.Sessions;

internal sealed record FaultFacts(string ExceptionType, string[] Methods) {
  public Guid Build { get; } = typeof(FaultFacts).Module.ModuleVersionId;

  internal static FaultFacts Capture(Exception failure) {
    string type = failure.GetType().Name;
    return new(type.Length <= 128 ? type : "Unknown", MethodNames(failure).Take(5).ToArray());
  }

  private static IEnumerable<string> MethodNames(Exception failure) {
    var trace = new StackTrace(failure, fNeedFileInfo: false);
    for (int index = 0; index < trace.FrameCount; index++) {
      var method = trace.GetFrame(index)?.GetMethod();
      if (method?.Module != typeof(FaultFacts).Module)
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
