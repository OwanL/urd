using System.ComponentModel;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using static Urd.Core.Tools.UnixShellProtocol;

namespace Urd.Core.Tools;

// Each call runs in a separate subreaper. Orphaned descendants are adopted here even if they
// change process group/session or double-fork. This is process ownership, not a same-UID sandbox.
[SupportedOSPlatform("linux")]
internal static class LinuxShellSupervisor {
  public static bool TryRun(string[] args, out int exitCode) {
    exitCode = 0;
    if (args.Length != 1 || args[0] != LinuxArgument)
      return false;
    Run();
    // Exit zero confirms cleanup, not successful Bash launch. Launch failures travel on stdout.
    return true;
  }

  private static void Run() {
    using var status = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
    int shellPid = 0;
    try {
      shellPid = StartBash();
      if (shellPid == 0)
        return;
      status.WriteLine(Ready);
      Supervise(shellPid, status, stopping: false);
    } catch (EndOfStreamException) when (shellPid == 0) {
      // Host stopped before sending a full launch request. Nothing was launched.
    } catch (Exception failure) {
      try {
        string message = failure is JsonException
            ? "Invalid Linux shell launch request."
            : failure.Message;
        status.WriteLine(ErrorPrefix + JsonSerializer.Serialize(message, UnixShellJson.Default.String));
      } catch (IOException) {
        // The host may be gone. Cleanup still belongs to this supervisor.
      }
      if (shellPid != 0)
        StopAfterFailure();
    }
  }

  private static int StartBash() {
    UnixShellRequest request = ReadRequest(Console.OpenStandardInput());
    LinuxShellNative.InitializeOwner();
    return LinuxShellNative.StopRequested(0) ? 0 : LinuxShellNative.StartBash(request);
  }

  private static void Supervise(int shellPid, StreamWriter? status, bool stopping) {
    int shellDescriptor = -1;
    using var shell = shellPid == 0 ? null : LinuxShellNative.OpenPid(shellPid, out shellDescriptor);
    while (true) {
      if (!stopping)
        stopping = LinuxShellNative.StopRequested(0);
      if (stopping)
        LinuxShellNative.KillDirectChildren();

      for (int count = 0; count < 64; count++) {
        int child = LinuxShellNative.ReapChild(out int waitStatus);
        if (child < 0)
          return; // Only the kernel's ECHILD proves no live or zombie child remains.
        if (child == 0)
          break;
        if (child == shellPid && (waitStatus & 0x7F) != 0x7F) {
          int signal = waitStatus & 0x7F;
          int exitCode = signal == 0 ? (waitStatus >> 8) & 0xFF : 128 + signal;
          status!.WriteLine(exitCode.ToString(CultureInfo.InvariantCulture));
          shellPid = 0;
          shell?.Dispose(); // Descendants can keep this supervisor alive for the rest of the chat.
        }
      }

      // Do not rely on a single proc scan. Killing the current direct children causes deeper
      // descendants to be adopted; repeat until waitpid confirms the entire ownership is empty.
      if (stopping)
        Thread.Sleep(10);
      else
        stopping = shellPid == 0
            ? LinuxShellNative.StopRequested(250)
            : LinuxShellNative.StopRequested(10, shellDescriptor);
    }
  }

  private static void StopAfterFailure() {
    while (true) {
      try {
        Supervise(0, null, stopping: true);
        return;
      } catch (Exception retry) when (retry is IOException or Win32Exception or UnauthorizedAccessException) {
        // Keep ownership while cleanup is uncertain. The host's wait can time out and retry.
        Thread.Sleep(250);
      }
    }
  }
}
