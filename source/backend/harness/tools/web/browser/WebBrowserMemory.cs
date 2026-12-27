using System.Globalization;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.System.SystemInformation;

namespace Urd.Core.Tools;

// Sample host RAM, not the managed heap: Chromium and competing workloads live outside it.
internal static class WebBrowserMemory {
  // A single Mach send right for this process, not one reference per memory sample.
  private static readonly Lazy<int> macHost = new(MachHostSelf);

  internal static long? AvailableBytes() {
    if (OperatingSystem.IsWindowsVersionAtLeast(10)) {
      var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
      return PInvoke.GlobalMemoryStatusEx(ref status) ? (long)status.ullAvailPhys : null;
    }
    if (OperatingSystem.IsMacOS()) {
      try {
        return MacAvailableBytes();
      } catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) {
        return null;
      }
    }
    if (!OperatingSystem.IsLinux())
      return null;
    try {
      return LinuxAvailableBytes(File.ReadLines("/proc/meminfo"));
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      return null;
    }
  }

  internal static long? MacAvailableBytes(uint freePages, uint inactivePages, int pageSize) {
    if (pageSize <= 0)
      return null;
    ulong pages = (ulong)freePages + inactivePages;
    return pages <= (ulong)(long.MaxValue / pageSize) ? (long)pages * pageSize : null;
  }

  private static long? MacAvailableBytes() {
    const int hostVmInfo = 2;
    // The original HOST_VM_INFO layout is frozen at fifteen 32-bit counters.
    // Free pages already include speculative pages. Also count the inactive list.
    var stats = new uint[15];
    uint count = (uint)stats.Length;
    if (macHost.Value == 0 || HostStatistics(macHost.Value, hostVmInfo, stats, ref count) != 0 || count < 3)
      return null;
    return MacAvailableBytes(stats[0], stats[2], Environment.SystemPageSize);
  }

  internal static long? LinuxAvailableBytes(IEnumerable<string> lines) {
    const string field = "MemAvailable:";
    string? line = lines.FirstOrDefault(line => line.StartsWith(field, StringComparison.Ordinal));
    if (line is null || !line.EndsWith(" kB", StringComparison.Ordinal))
      return null;
    ReadOnlySpan<char> value = line.AsSpan()[field.Length..^3].Trim();
    return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long kib) && kib <= long.MaxValue / 1024
        ? kib * 1024 : null;
  }

  [DllImport("libSystem.B.dylib", EntryPoint = "mach_host_self")]
  private static extern int MachHostSelf();

  [DllImport("libSystem.B.dylib", EntryPoint = "host_statistics")]
  private static extern int HostStatistics(int host, int flavor, [Out] uint[] statistics, ref uint count);
}
