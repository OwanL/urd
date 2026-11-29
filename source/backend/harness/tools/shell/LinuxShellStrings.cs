using System.Runtime.InteropServices;

namespace Urd.Core.Tools;

// A null-terminated vector of UTF-8 strings for posix_spawn.
internal sealed class LinuxShellStrings : IDisposable {
  private readonly nint[] strings;
  public nint Values { get; }

  public LinuxShellStrings(IEnumerable<string> values) {
    string[] entries = values.ToArray();
    strings = new nint[entries.Length + 1];
    Values = Marshal.AllocHGlobal(checked(strings.Length * nint.Size));
    try {
      for (int index = 0; index < entries.Length; index++)
        strings[index] = Marshal.StringToCoTaskMemUTF8(entries[index]);
      Marshal.Copy(strings, 0, Values, strings.Length);
    } catch {
      Dispose();
      throw;
    }
  }

  public void Dispose() {
    foreach (nint value in strings)
      Marshal.FreeCoTaskMem(value);
    Marshal.FreeHGlobal(Values);
  }
}
