using System.Runtime.InteropServices;

namespace Urd.Server;

internal static class ProcessParent {
  internal static int Id() {
    if (!OperatingSystem.IsWindows())
      return getppid();
    const int processBasicInformation = 0;
    return NtQueryInformationProcess(-1, processBasicInformation, out var info, Marshal.SizeOf<BasicInformation>(), out _) == 0
        ? (int)info.Parent : 0;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct BasicInformation {
    internal nint ExitStatus, EnvironmentBlock, Affinity, Priority, Pid, Parent;
  }

  [DllImport("ntdll.dll")]
  private static extern int NtQueryInformationProcess(nint process, int kind, out BasicInformation info, int length, out int size);

  [DllImport("libc")]
  private static extern int getppid();
}
