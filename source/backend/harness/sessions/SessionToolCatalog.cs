using Urd.Core.Context;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

// Builds each session's tool catalog from shared tool instances: file tools, one process owner
// for working-directory sessions and the session-, call- and browser-scoped harness tools.
// Catalog construction starts no processes; each session owns the process owner it receives.
internal sealed class SessionToolCatalog(AgentToolSettings? toolSettings,
    WebBrowser browser, Func<BrowserHost?> browserHost, IReadOnlyList<AgentTool> injectedTools,
    IUserQuestions userQuestions) {

  private readonly FileMutationQueue files = new();
  // All sessions use the same keyless You.com quota.
  private readonly WebSearchTool search = new(browser);
  private readonly GitBash? gitBash = toolSettings is null ? null : ResolveGitBash(toolSettings);
  private readonly Dictionary<string, string>? environment = toolSettings?.Environment.ToDictionary(
      pair => pair.Key, pair => pair.Value, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

  private static GitBash? ResolveGitBash(AgentToolSettings settings) {
    if (OperatingSystem.IsWindows())
      return new GitBash(settings.GitBashPath);
    if (settings.GitBashPath is not null)
      throw new PlatformNotSupportedException("The Git Bash override is only supported on Windows.");
    return null;
  }

  private IChatProcesses CreateProcesses(Guid sessionId) {
    if (OperatingSystem.IsWindowsVersionAtLeast(10))
      return new ChatProcesses(gitBash!, sessionId);
    if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
      return new UnixChatProcesses("/bin/bash", sessionId: sessionId);
    throw new PlatformNotSupportedException("Native shell tools require Windows 10 or later, Linux or macOS.");
  }

  // Only sessions with configured agent tools capture a saved working directory.
  internal bool ProvidesWorkingDirectory => environment is not null || injectedTools.Count > 0;

  internal ToolCatalog Create(SessionKind kind, PendingToolCalls pending, bool processTools, Guid sessionId,
      out IChatProcesses? processes) {
    processes = null;
    AgentTool[] shared = [search, new WebReadTool(browser),
      new ListPendingCallsTool(pending), new CancelPendingCallsTool(pending), new SubagentTool(), new ListAgentsTool(),
      new AskAgentTool(), new AnswerAgentTool()];
    if (kind == SessionKind.Primary)
      shared = [.. shared, new AskUserTool(userQuestions)];
    if (browserHost() is { } host)
      shared = [.. shared, new BrowserTool(host)];
    if (environment is null || !processTools)
      return new([.. injectedTools, .. shared]);
    processes = CreateProcesses(sessionId);
    return new([
      new ReadTool(files), new WriteTool(files), new EditTool(files),
      new BashTool(processes, environment), .. shared
    ]);
  }
}
