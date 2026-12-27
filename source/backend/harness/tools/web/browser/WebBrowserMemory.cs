using System.Globalization;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.System.SystemInformation;

namespace Urd.Core.Tools;

// Sample host RAM, not the managed heap: Chromium and competing workloads live outside it.
internal static class WebBrowserMemory {
  internal static long? AvailableBytes() {
    if (OperatingSystem.IsWindowsVersionAtLeast(10)) {
      var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
      return PInvoke.GlobalMemoryStatusEx(ref status) ? (long)status.ullAvailPhys : null;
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
}
