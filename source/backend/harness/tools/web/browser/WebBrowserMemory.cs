using System.Globalization;
using System.Runtime.InteropServices;

namespace Urd.Core.Tools;

// Sample host RAM, not the managed heap: Chromium and competing workloads live outside it.
internal static class WebBrowserMemory {
  internal static long? AvailableBytes() {
    if (OperatingSystem.IsWindows()) {
      var status = new MemoryStatus { Length = Marshal.SizeOf<MemoryStatus>() };
      return GlobalMemoryStatusEx(ref status) ? status.AvailablePhysical : null;
    }
    if (!OperatingSystem.IsLinux())
      return null;
    try {
      return LinuxAvailableBytes(File.ReadLines("/proc/meminfo"));
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      return null;
    }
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

  [StructLayout(LayoutKind.Sequential)]
  private struct MemoryStatus {
    public int Length, Load;
    public long TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
  }

  [DllImport("kernel32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
