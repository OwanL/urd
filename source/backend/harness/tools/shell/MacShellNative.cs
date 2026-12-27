using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Urd.Core.Tools;

[SupportedOSPlatform("macos")]
internal static class MacShellNative {
  internal static int StartBash(UnixShellRequest request, Socket output) {
    // This single-purpose process never accepts a second request. Do not inherit launchd's cwd.
    Directory.SetCurrentDirectory(request.Directory);
    Check(posix_spawn_file_actions_init(out nint actions));
    try {
      Check(posix_spawn_file_actions_addopen(ref actions, 0, "/dev/null", 0, 0));
      Check(posix_spawn_file_actions_adddup2(ref actions, (int)output.Handle, 1));
      Check(posix_spawn_file_actions_adddup2(ref actions, 1, 2));
      Check(posix_spawnattr_init(out nint attributes));
      try {
        // A new group protects the supervisor from group signals. CLOEXEC_DEFAULT keeps the
        // lifetime and status sockets private even if runtime descriptor defaults change.
        const short setGroup = 2, setSignals = 4, closeByDefault = 0x4000;
        uint defaults = 1u << (13 - 1); // SIGPIPE
        Check(posix_spawnattr_setpgroup(ref attributes, 0));
        Check(posix_spawnattr_setsigdefault(ref attributes, ref defaults));
        Check(posix_spawnattr_setflags(ref attributes, setGroup | setSignals | closeByDefault));
        using var arguments = new UnixShellStrings([request.Executable, "-c", request.Command]);
        using var environment = new UnixShellStrings(request.Environment.Select(pair => $"{pair.Key}={pair.Value}"));
        Check(posix_spawn(out int pid, request.Executable, ref actions, ref attributes, arguments.Values, environment.Values));
        return pid;
      } finally {
        _ = posix_spawnattr_destroy(ref attributes);
      }
    } finally {
      _ = posix_spawn_file_actions_destroy(ref actions);
    }
  }

  internal static int? ReapShell(int pid) {
    int result = waitpid(pid, out int status, 1); // WNOHANG
    if (result == 0 || (result == -1 && Marshal.GetLastPInvokeError() == 4))
      return null;
    if (result != pid)
      throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot reap Bash.");
    int signal = status & 0x7f;
    return signal == 0 ? (status >> 8) & 0xff : 128 + signal;
  }

  private static void Check(int error) {
    if (error != 0)
      throw new Win32Exception(error, "Launch owned Bash: " + new Win32Exception(error).Message);
  }

  [DllImport("libc", SetLastError = true)]
  private static extern int waitpid(int pid, out int status, int options);
  [DllImport("libc")]
  private static extern int posix_spawn_file_actions_init(out nint actions);
  [DllImport("libc")]
  private static extern int posix_spawn_file_actions_destroy(ref nint actions);
  [DllImport("libc", BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int posix_spawn_file_actions_addopen(ref nint actions, int descriptor,
      [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, ushort mode);
  [DllImport("libc")]
  private static extern int posix_spawn_file_actions_adddup2(ref nint actions, int from, int to);
  [DllImport("libc")]
  private static extern int posix_spawnattr_init(out nint attributes);
  [DllImport("libc")]
  private static extern int posix_spawnattr_destroy(ref nint attributes);
  [DllImport("libc")]
  private static extern int posix_spawnattr_setpgroup(ref nint attributes, int group);
  [DllImport("libc")]
  private static extern int posix_spawnattr_setsigdefault(ref nint attributes, ref uint defaults);
  [DllImport("libc")]
  private static extern int posix_spawnattr_setflags(ref nint attributes, short flags);
  [DllImport("libc", BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
      ref nint actions, ref nint attributes, nint arguments, nint environment);
}
