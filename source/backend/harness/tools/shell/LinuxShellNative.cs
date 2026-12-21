using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Urd.Core.Tools;

[SupportedOSPlatform("linux")]
internal static class LinuxShellNative {
  private const int Interrupted = 4;
  private const int NoSuchProcess = 3;
  private const int NoChild = 10;
  private const int PermissionDenied = 1;
  private const int SetChildSubreaper = 36;
  private const int SetDumpable = 4;
  private const int KillSignal = 9;
  private const int PipeSignal = 13;
  private const int ChildSignal = 17;
  private const int PidFileDescriptor = 3;
  private const int NoHang = 1;
  private const int Exited = 4;
  private const int KeepWaitable = 0x01000000;
  private const int AllChildren = 0x40000000;
  private const short PollInput = 1;
  private const short SetProcessGroup = 2;
  private const short SetDefaultSignals = 4;
  private const uint ReadableBytes = 0x541B;

  public static void InitializeOwner() {
    Check(setsid() < 0, "Create shell owner session");
    Check(prctl(SetDumpable, 0, 0, 0, 0) < 0, "Protect shell owner control pipes");
    Check(prctl(SetChildSubreaper, 1, 0, 0, 0) < 0, "Create shell subreaper");
    // SIG_IGN on SIGCHLD would auto-reap children. A closed status pipe must not kill the owner.
    Check(signal(ChildSignal, 0) == -1, "Enable shell child reaping");
    Check(signal(PipeSignal, 1) == -1, "Protect shell owner against a closed status pipe");
    // Fail before launching user code if ownership facilities are unavailable.
    _ = File.ReadAllText("/proc/thread-self/children");
    using SafeFileHandle self = OpenPid(getpid());
    Check(self.IsInvalid, "Open Linux PID handle");
    if (waitid(PidFileDescriptor, self, out _, Exited | NoHang | KeepWaitable | AllChildren) != -1
        || Marshal.GetLastPInvokeError() != NoChild)
      throw new IOException("Linux cannot verify a shell child by PID handle.");
  }

  public static int StartBash(LinuxShellRequest request) {
    // Opaque glibc objects (80 and 336 bytes on Linux x64/arm64 respectively).
    CheckSpawn(posix_spawn_file_actions_init(out SpawnActions actions));
    try {
      CheckSpawn(posix_spawn_file_actions_addopen(ref actions, 0, "/dev/null", 0, 0));
      CheckSpawn(posix_spawn_file_actions_adddup2(ref actions, 2, 1));
      CheckSpawn(posix_spawn_file_actions_addclosefrom_np(ref actions, 3));
      CheckSpawn(posix_spawnattr_init(out SpawnAttributes attributes));
      try {
        // Group-directed signals from Bash cannot hit the supervisor or Urd.
        CheckSpawn(posix_spawnattr_setpgroup(ref attributes, 0));
        Check(sigemptyset(out SignalSet defaults) < 0 || sigaddset(ref defaults, PipeSignal) < 0,
            "Prepare Bash signal defaults");
        CheckSpawn(posix_spawnattr_setsigdefault(ref attributes, ref defaults));
        CheckSpawn(posix_spawnattr_setflags(ref attributes, SetProcessGroup | SetDefaultSignals));
        using var arguments = new LinuxShellStrings([request.Executable, "-c", request.Command]);
        using var environment = new LinuxShellStrings(request.Environment.Select(entry => $"{entry.Key}={entry.Value}"));
        CheckSpawn(posix_spawn(out int pid, request.Executable, ref actions, ref attributes, arguments.Values, environment.Values));
        return pid;
      } finally {
        _ = posix_spawnattr_destroy(ref attributes);
      }
    } finally {
      _ = posix_spawn_file_actions_destroy(ref actions);
    }
  }

  // -1 means ECHILD, 0 means there are children but none are ready to reap.
  public static int ReapChild(out int status) {
    while (true) {
      int pid = waitpid(-1, out status, NoHang | AllChildren);
      if (pid >= 0 || Marshal.GetLastPInvokeError() == NoChild)
        return pid;
      Check(Marshal.GetLastPInvokeError() != Interrupted, "Reap shell child");
    }
  }

  public static void KillDirectChildren() {
    foreach (string thread in Directory.EnumerateDirectories("/proc/self/task")) {
      string children;
      try {
        children = File.ReadAllText(Path.Combine(thread, "children"));
      } catch (FileNotFoundException) {
        continue; // The runtime thread departed; the next scan covers any newly adopted children.
      } catch (DirectoryNotFoundException) {
        continue;
      }
      foreach (string value in children.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
        int pid = int.Parse(value, CultureInfo.InvariantCulture);
        using SafeFileHandle child = OpenPid(pid);
        if (child.IsInvalid) {
          Check(Marshal.GetLastPInvokeError() != NoSuchProcess, "Open shell child PID handle");
          continue;
        }
        // /proc is discovery only. Confirm this pinned identity is our child before signalling it.
        if (waitid(PidFileDescriptor, child, out _, Exited | NoHang | KeepWaitable | AllChildren) < 0) {
          Check(Marshal.GetLastPInvokeError() is not (NoChild or Interrupted), "Verify shell child identity");
          continue;
        }
        if (pidfd_send_signal(child, KillSignal, 0, 0) < 0)
          Check(Marshal.GetLastPInvokeError() is not (NoSuchProcess or PermissionDenied or Interrupted), "Kill owned shell child");
      }
    }
  }

  public static bool StopRequested(int milliseconds, int shellDescriptor = -1) {
    // A negative descriptor is ignored by poll. Keep the timed reap if the extra pidfd couldn't be opened.
    var descriptors = new SupervisorPoll {
      Control = new PollDescriptor { Descriptor = 0, Events = PollInput },
      Shell = new PollDescriptor { Descriptor = shellDescriptor, Events = PollInput }
    };
    while (true) {
      int ready = poll(ref descriptors, 2, milliseconds);
      // Shell readiness only wakes the reaper. Only activity on the lifetime pipe requests a stop.
      if (ready >= 0)
        return descriptors.Control.ReturnedEvents != 0;
      Check(Marshal.GetLastPInvokeError() != Interrupted, "Watch shell owner lifetime pipe");
    }
  }

  public static bool DrainOutput(SafePipeHandle pipe, byte[] buffer, Action<ReadOnlyMemory<byte>> receiveOutput) {
    Check(ioctl(pipe, ReadableBytes, out int remaining) < 0, "Inspect Bash output pipe");
    if (remaining == 0)
      return false;
    while (remaining > 0) {
      nint readCount = read(pipe, buffer, (nuint)Math.Min(buffer.Length, remaining));
      if (readCount == 0)
        return false;
      if (readCount < 0) {
        Check(Marshal.GetLastPInvokeError() != Interrupted, "Read Bash output pipe");
        continue;
      }
      int count = (int)readCount;
      receiveOutput(buffer.AsMemory(0, count));
      remaining -= count;
    }
    return true;
  }

  private static SafeFileHandle OpenPid(int pid) => OpenPid(pid, out _);

  public static SafeFileHandle OpenPid(int pid, out int descriptor) {
    descriptor = pidfd_open(pid, 0);
    return new SafeFileHandle(descriptor, ownsHandle: true);
  }

  private static void CheckSpawn(int error) {
    if (error != 0)
      throw new Win32Exception(error, "Launch owned Bash: " + new Win32Exception(error).Message);
  }

  private static void Check(bool failed, string operation) {
    if (failed)
      throw new Win32Exception(Marshal.GetLastPInvokeError(), operation);
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct SupervisorPoll {
    public PollDescriptor Control;
    public PollDescriptor Shell;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct PollDescriptor {
    public int Descriptor;
    public short Events;
    public short ReturnedEvents;
  }

  [StructLayout(LayoutKind.Sequential, Size = 128)]
  private struct SignalInfo { private long alignment; }

  [StructLayout(LayoutKind.Sequential, Size = 128)]
  private struct SignalSet { private long alignment; }

  [StructLayout(LayoutKind.Sequential, Size = 80)]
  private struct SpawnActions { private long alignment; }

  [StructLayout(LayoutKind.Sequential, Size = 336)]
  private struct SpawnAttributes { private long alignment; }

  [DllImport("libc", SetLastError = true)]
  private static extern int setsid();
  [DllImport("libc", SetLastError = true)]
  private static extern int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
  [DllImport("libc")]
  private static extern int getpid();
  [DllImport("libc", SetLastError = true)]
  private static extern nint signal(int signal, nint action);
  [DllImport("libc", SetLastError = true)]
  private static extern int sigemptyset(out SignalSet set);
  [DllImport("libc", SetLastError = true)]
  private static extern int sigaddset(ref SignalSet set, int signal);
  [DllImport("libc", SetLastError = true)]
  private static extern int pidfd_open(int pid, uint flags);
  [DllImport("libc", SetLastError = true)]
  private static extern int pidfd_send_signal(SafeFileHandle pid, int signal, nint info, uint flags);
  [DllImport("libc", SetLastError = true)]
  private static extern int waitid(int idType, SafeFileHandle id, out SignalInfo info, int options);
  [DllImport("libc", SetLastError = true)]
  private static extern int waitpid(int pid, out int status, int options);
  [DllImport("libc", SetLastError = true)]
  private static extern int poll(ref SupervisorPoll descriptors, nuint count, int timeout);
  [DllImport("libc", SetLastError = true)]
  private static extern int ioctl(SafePipeHandle descriptor, nuint request, out int result);
  [DllImport("libc", SetLastError = true)]
  private static extern nint read(SafePipeHandle descriptor, [Out] byte[] buffer, nuint count);

#pragma warning disable CA2101 // glibc paths are explicitly marshalled as UTF-8, not Windows ANSI.
  [DllImport("libc")]
  private static extern int posix_spawn_file_actions_init(out SpawnActions actions);
  [DllImport("libc")]
  private static extern int posix_spawn_file_actions_destroy(ref SpawnActions actions);
  [DllImport("libc")]
  private static extern int posix_spawn_file_actions_addopen(ref SpawnActions actions, int descriptor,
      [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);
  [DllImport("libc")]
  private static extern int posix_spawn_file_actions_adddup2(ref SpawnActions actions, int from, int to);
  [DllImport("libc")]
  private static extern int posix_spawn_file_actions_addclosefrom_np(ref SpawnActions actions, int from);
  [DllImport("libc")]
  private static extern int posix_spawnattr_init(out SpawnAttributes attributes);
  [DllImport("libc")]
  private static extern int posix_spawnattr_destroy(ref SpawnAttributes attributes);
  [DllImport("libc")]
  private static extern int posix_spawnattr_setpgroup(ref SpawnAttributes attributes, int processGroup);
  [DllImport("libc")]
  private static extern int posix_spawnattr_setsigdefault(ref SpawnAttributes attributes, ref SignalSet defaults);
  [DllImport("libc")]
  private static extern int posix_spawnattr_setflags(ref SpawnAttributes attributes, short flags);
  [DllImport("libc")]
  private static extern int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
      ref SpawnActions actions, ref SpawnAttributes attributes, nint arguments, nint environment);
#pragma warning restore CA2101
}
