using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Urd.Core.Tools;

// launchd gives each one-shot job a resource coalition. Unlike process groups this membership
// survives fork, exec, setsid and reparenting. Never signal a process on PID evidence alone.
[SupportedOSPlatform("macos")]
internal sealed class MacShellCoalition {
  private const int uniqueIdentifier = 17, coalitionInfo = 20;
  private readonly int owner;
  private readonly ulong id;

  private MacShellCoalition(int owner) {
    this.owner = owner;
    id = Coalition(owner);
    // XNU counts exec copies too. Only started minus exited counts live tasks.
    if (id <= 1 || id == Coalition(1) || !SupervisorAlone)
      throw new IOException("macOS could not verify a fresh launchd coalition. Bash was not started.");
  }

  internal static MacShellCoalition Verify(int pid) {
    var job = new MacShellCoalition(pid);
    ulong server = Coalition(Environment.ProcessId);
    if (server == 0 || job.id == server)
      throw new IOException("macOS did not isolate the shell supervisor.");
    return job;
  }

  internal static MacShellCoalition ForSupervisor() {
    int pid = Environment.ProcessId;
    if (getppid() != 1 || !Processes().Contains(pid) || !TryIdentity(pid, out var self))
      throw new IOException("macOS could not verify a private launchd job. Bash was not started.");
    // SIGCONT on ourselves is harmless. A kernel which ignores the version is unsafe too.
    const int resume = 19;
    var stale = self;
    stale.Version++;
    if (proc_signal_with_audittoken(ref stale, resume) == 0 || proc_signal_with_audittoken(ref self, resume) != 0)
      throw new IOException("macOS cannot verify process identity for Bash cleanup.");
    return new MacShellCoalition(pid);
  }

  internal bool HasLiveTasks {
    get {
      var usage = Usage();
      return usage.Started > usage.Exited;
    }
  }

  internal bool SupervisorAlone {
    get {
      var usage = Usage();
      return usage.Started > usage.Exited && usage.Started - usage.Exited == 1;
    }
  }

  private TaskCounts Usage() {
    if (coalition_info_resource_usage(id, out var usage, 16) != 0)
      throw new IOException("Cannot verify macOS shell job accounting.");
    return usage;
  }

  // Enumeration is discovery only. The kernel's live task count, not a scan, confirms cleanup.
  internal void StopMembers() {
    foreach (int pid in Processes()) {
      if (pid <= 1 || pid == owner || Coalition(pid) != id || !TryIdentity(pid, out var token))
        continue;
      // Check membership again after obtaining the version. The kernel then checks that
      // version atomically when signalling, including if a PID was reused during this scan.
      if (Coalition(pid) == id)
        _ = proc_signal_with_audittoken(ref token, 9);
    }
  }

  private static ReadOnlySpan<int> Processes() {
    int estimate = proc_listallpids(null, 0);
    if (estimate > 0) {
      for (int capacity = estimate + 64; capacity <= 262144; capacity *= 2) {
        int[] pids = new int[capacity];
        int count = proc_listallpids(pids, capacity * sizeof(int));
        if (count > 0 && count < capacity)
          return pids.AsSpan(0, count);
      }
    }
    throw new IOException("Cannot list macOS shell job members.");
  }

  private static ulong Coalition(int pid) =>
      GetCoalition(pid, coalitionInfo, 0, out var info, 40) == 40 ? info.Resource : 0;

  private static bool TryIdentity(int pid, out AuditToken token) {
    int size = GetIdentity(pid, uniqueIdentifier, 0, out var identity, 56);
    token = new AuditToken { Pid = pid, Version = identity.Version };
    return size == 56 && identity.Version != 0;
  }

  // Darwin proc_info_private.h and mach/coalition.h. Use only the stable prefix of resource usage.
  [StructLayout(LayoutKind.Sequential)]
  private struct TaskCounts { internal ulong Started, Exited; }
  [StructLayout(LayoutKind.Explicit, Size = 40)]
  private struct Coalitions { [FieldOffset(0)] internal ulong Resource; }
  [StructLayout(LayoutKind.Explicit, Size = 56)]
  private struct Identity { [FieldOffset(32)] internal int Version; }
  [StructLayout(LayoutKind.Explicit, Size = 32)]
  private struct AuditToken {
    [FieldOffset(20)] internal int Pid;
    [FieldOffset(28)] internal int Version;
  }

  [DllImport("libc")]
  private static extern int getppid();
  [DllImport("libSystem.B.dylib")]
  private static extern int coalition_info_resource_usage(ulong id, out TaskCounts usage, nuint size);
  [DllImport("libSystem.B.dylib")]
  private static extern int proc_listallpids([Out] int[]? buffer, int size);
  [DllImport("libSystem.B.dylib", EntryPoint = "proc_pidinfo")]
  private static extern int GetCoalition(int pid, int flavor, ulong argument, out Coalitions info, int size);
  [DllImport("libSystem.B.dylib", EntryPoint = "proc_pidinfo")]
  private static extern int GetIdentity(int pid, int flavor, ulong argument, out Identity info, int size);
  [DllImport("libSystem.B.dylib")]
  private static extern int proc_signal_with_audittoken(ref AuditToken identity, int signal);
}
