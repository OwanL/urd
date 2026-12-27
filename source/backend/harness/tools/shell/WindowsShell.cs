using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Threading;

namespace Urd.Core.Tools;

// The Windows boundary: job assignment at creation, explicit handle inheritance and job accounting.
[SupportedOSPlatform("windows10.0")]
internal static class WindowsShell {
  private const uint TerminationExitCode = 1;
  private const uint CleanupTimeoutMilliseconds = 10_000;
  private const int BrokenPipe = 109;

  public static SafeFileHandle CreateJob() {
    SafeFileHandle job = PInvoke.CreateJobObject(null, null);
    try {
      if (job.IsInvalid)
        throw Error("Create job");
      var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
      limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
      Check(PInvoke.SetInformationJobObject(job, JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
          BytesOf(ref limits)), "Set kill-on-close job limit");
      return job;
    } catch {
      job.Dispose();
      throw;
    }
  }

  public static (SafeFileHandle Process, SafeFileHandle Output) Start(
      string executable, string command, string directory, IReadOnlyDictionary<string, string> environment,
      SafeFileHandle chatJob, SafeFileHandle callJob) {
    var security = new SECURITY_ATTRIBUTES { nLength = (uint)Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = true };
    bool created = PInvoke.CreatePipe(out SafeFileHandle read, out SafeFileHandle write, security, 4096);
    using SafeFileHandle outputWriter = write;
    try {
      Check(created, "Create output pipe");
      Check(PInvoke.SetHandleInformation(read, (uint)HANDLE_FLAGS.HANDLE_FLAG_INHERIT, 0), "Prevent output reader inheritance");
      using SafeFileHandle input = PInvoke.CreateFile("NUL", (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ,
          FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE, security, FILE_CREATION_DISPOSITION.OPEN_EXISTING, 0, null);
      if (input.IsInvalid)
        throw Error("Open shell input");
      return (StartInJobs(executable, command, directory, environment, input, outputWriter, chatJob, callJob), read);
    } catch {
      read.Dispose();
      throw;
    }
  }

#pragma warning disable S3869 // STARTUPINFOEX needs raw handles. The chat lock and caller's using scopes prevent concurrent disposal.
  private static SafeFileHandle StartInJobs(string executable, string command, string directory,
      IReadOnlyDictionary<string, string> environment, SafeFileHandle input, SafeFileHandle output,
      SafeFileHandle chatJob, SafeFileHandle callJob) {
    const uint attributeCount = 2;
    nuint size = 0;
    PInvoke.InitializeProcThreadAttributeList(default, attributeCount, ref size);
    var attributes = new LPPROC_THREAD_ATTRIBUTE_LIST(Marshal.AllocHGlobal(checked((nint)size)));
    try {
      Check(PInvoke.InitializeProcThreadAttributeList(attributes, attributeCount, ref size), "Initialize shell attributes");
      try {
        // Both arrays must stay at fixed addresses until deletion. Jobs are outermost first, never inherited.
        ReadOnlySpan<HANDLE> inherited = stackalloc HANDLE[] {
          (HANDLE)input.DangerousGetHandle(), (HANDLE)output.DangerousGetHandle()
        };
        ReadOnlySpan<HANDLE> jobs = stackalloc HANDLE[] {
          (HANDLE)chatJob.DangerousGetHandle(), (HANDLE)callJob.DangerousGetHandle()
        };
        Check(PInvoke.UpdateProcThreadAttribute(attributes, 0, PInvoke.PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
            MemoryMarshal.AsBytes(inherited), default, null), "Set inherited handle allowlist");
        Check(PInvoke.UpdateProcThreadAttribute(attributes, 0, PInvoke.PROC_THREAD_ATTRIBUTE_JOB_LIST,
            MemoryMarshal.AsBytes(jobs), default, null), "Set chat and call jobs");
        var startup = new STARTUPINFOEXW {
          StartupInfo = new STARTUPINFOW {
            cb = (uint)Marshal.SizeOf<STARTUPINFOEXW>(), dwFlags = STARTUPINFOW_FLAGS.STARTF_USESTDHANDLES,
            hStdInput = inherited[0], hStdOutput = inherited[1], hStdError = inherited[1]
          },
          lpAttributeList = attributes
        };
        char[] arguments = $"{Quote(executable)} -c {Quote(command)}\0".ToCharArray();
        const PROCESS_CREATION_FLAGS flags = PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT |
            PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT | PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW;
        Check(CreateProcessW(executable, arguments, 0, 0, true, flags, EnvironmentBlock(environment), directory,
            ref startup, out PROCESS_INFORMATION started), "Create Git Bash in chat and call jobs");
        using var thread = new SafeFileHandle(started.hThread, ownsHandle: true);
        return new SafeFileHandle(started.hProcess, ownsHandle: true);
      } finally {
        PInvoke.DeleteProcThreadAttributeList(attributes);
      }
    } finally {
      Marshal.FreeHGlobal(attributes);
      GC.KeepAlive(chatJob);
      GC.KeepAlive(callJob);
    }
  }
#pragma warning restore S3869

  private static string EnvironmentBlock(IReadOnlyDictionary<string, string> environment) {
    var entries = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach ((string key, string value) in environment) {
      if (string.IsNullOrEmpty(key) || key.Contains('=') || key.Contains('\0') || value is null || value.Contains('\0'))
        throw new ArgumentException("Shell environment requires nonempty names without '=' or NUL, and values without NUL.", nameof(environment));
      if (!entries.TryAdd(key, value))
        throw new ArgumentException("Shell environment contains duplicate Windows variable names.", nameof(environment));
    }
    return string.Join('\0', entries.Select(entry => $"{entry.Key}={entry.Value}")) + "\0\0";
  }

  // Windows argv quoting, including backslashes immediately before quotes or the closing quote.
  private static string Quote(string value) {
    var quoted = new StringBuilder("\"");
    int slashes = 0;
    foreach (char character in value) {
      if (character == '\\') {
        slashes++;
        continue;
      }
      quoted.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
      quoted.Append(character);
      slashes = 0;
    }
    return quoted.Append('\\', slashes * 2).Append('"').ToString();
  }

  public static int? ExitCode(SafeFileHandle process) {
    WAIT_EVENT wait = PInvoke.WaitForSingleObject(process, 0);
    if (wait == WAIT_EVENT.WAIT_TIMEOUT)
      return null;
    if (wait != WAIT_EVENT.WAIT_OBJECT_0)
      throw Error("Wait for shell exit");
    Check(PInvoke.GetExitCodeProcess(process, out uint code), "Read shell exit code");
    return unchecked((int)code);
  }

  public static int AvailableOutput(SafeFileHandle output) {
    if (PInvoke.PeekNamedPipe(output, default, out _, out uint available, out _))
      return checked((int)available);
    int error = Marshal.GetLastPInvokeError();
    if (error == BrokenPipe)
      return 0;
    throw new Win32Exception(error, "Inspect shell output pipe");
  }

  public static void Terminate(SafeFileHandle job) => Check(PInvoke.TerminateJobObject(job, TerminationExitCode), "Terminate shell job");

  public static uint ActiveProcesses(SafeFileHandle job) {
    var accounting = new JOBOBJECT_BASIC_ACCOUNTING_INFORMATION();
    Check(PInvoke.QueryInformationJobObject(job, JOBOBJECTINFOCLASS.JobObjectBasicAccountingInformation,
        BytesOf(ref accounting)), "Read job process count");
    return accounting.ActiveProcesses;
  }

  public static async Task WaitForEmptyAsync(SafeFileHandle job) {
    var elapsed = Stopwatch.StartNew();
    while (ActiveProcesses(job) != 0) {
      if (elapsed.Elapsed >= TimeSpan.FromMilliseconds(CleanupTimeoutMilliseconds))
        throw new TimeoutException("Windows job still contains processes after 10 seconds of cleanup.");
      await Task.Delay(20).ConfigureAwait(false);
    }
  }

  private static Span<byte> BytesOf<T>(ref T value) where T : unmanaged => MemoryMarshal.AsBytes(new Span<T>(ref value));

  private static Win32Exception Error(string operation) => new(Marshal.GetLastPInvokeError(), operation);
  private static void Check(bool success, string operation) {
    if (!success)
      throw Error(operation);
  }

  // Pass the full STARTUPINFOEXW and pin the UTF-16 environment block without a pointer cast.
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
  private static extern bool CreateProcessW(string application, [In, Out] char[] command, nint processSecurity, nint threadSecurity,
      [MarshalAs(UnmanagedType.Bool)] bool inherit, PROCESS_CREATION_FLAGS flags, string environment, string directory,
      ref STARTUPINFOEXW startup, out PROCESS_INFORMATION process);
}
