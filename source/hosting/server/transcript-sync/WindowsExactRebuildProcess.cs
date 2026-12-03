using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Urd.Server;

[SupportedOSPlatform("windows")]
internal sealed class WindowsExactRebuildProcess : IDisposable {
  private const uint JobObjectExtendedLimitInformation = 9;
  private const uint JobObjectLimitActiveProcess = 0x00000008;
  private const uint JobObjectLimitProcessMemory = 0x00000100;
  private const uint JobObjectLimitKillOnJobClose = 0x00002000;
  private const uint CreateSuspended = 0x00000004;
  private const uint BelowNormalPriorityClass = 0x00004000;
  private const uint CreateUnicodeEnvironment = 0x00000400;
  private const uint ExtendedStartupInfoPresent = 0x00080000;
  private const uint CreateNoWindow = 0x08000000;
  private const uint WorkingSetMinimumDisable = 0x2;
  private const uint WorkingSetMaximumEnable = 0x4;
  private static readonly IntPtr JobListAttribute = new(0x0002000d);

  private readonly SafeFileHandle job;
  internal Process Process { get; }

  private WindowsExactRebuildProcess(SafeFileHandle job, Process process) {
    this.job = job;
    Process = process;
  }

  internal static WindowsExactRebuildProcess Start(string executable, string arguments, long workingSetBytes, long commitBytes) {
    ArgumentNullException.ThrowIfNull(executable);
    ArgumentNullException.ThrowIfNull(arguments);
    if (!Path.IsPathFullyQualified(executable) || executable.Contains('"') || executable.Contains('\0') || arguments.Contains('\0'))
      throw new ArgumentException("The executable must be an absolute path and the command line must not contain null characters.");
    if (workingSetBytes < 1024 * 1024 || commitBytes <= 0 || (IntPtr.Size == 4 && (workingSetBytes > uint.MaxValue || commitBytes > uint.MaxValue)))
      throw new ArgumentOutOfRangeException(nameof(workingSetBytes), "Invalid process memory limit.");

    var job = CreateJobObject(IntPtr.Zero, null);
    if (job.IsInvalid) {
      int error = Marshal.GetLastWin32Error();
      job.Dispose();
      throw new Win32Exception(error, "Could not create the rebuild job.");
    }

    try {
      var limits = new ExtendedLimitInformation {
        BasicLimitInformation = new BasicLimitInformation {
          LimitFlags = JobObjectLimitActiveProcess | JobObjectLimitProcessMemory | JobObjectLimitKillOnJobClose,
          ActiveProcessLimit = 1
        },
        ProcessMemoryLimit = checked((nuint)commitBytes)
      };
      if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not configure the rebuild job.");

      return StartInJob(job, executable, arguments, workingSetBytes);
    } catch {
      job.Dispose();
      throw;
    }
  }

  private static WindowsExactRebuildProcess StartInJob(SafeFileHandle job, string executable, string arguments, long workingSetBytes) {
    IntPtr attributeList = IntPtr.Zero;
    IntPtr jobList = IntPtr.Zero;
    IntPtr environment = IntPtr.Zero;
    bool attributesInitialized = false;
    try {
      nuint size = 0;
      InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
      if (size == 0)
        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not size the process attribute list.");
      attributeList = Marshal.AllocHGlobal(checked((nint)size));
      if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref size))
        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not initialize the process attribute list.");
      attributesInitialized = true;
      jobList = Marshal.AllocHGlobal(IntPtr.Size);
#pragma warning disable S3869 // The Win32 job-list attribute needs raw handles. Start owns this private job until CreateProcess returns.
      Marshal.WriteIntPtr(jobList, job.DangerousGetHandle());
#pragma warning restore S3869
      if (!UpdateProcThreadAttribute(attributeList, 0, JobListAttribute, jobList, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not attach the rebuild job to the process attributes.");

      environment = CreateChildEnvironment();
      var startup = new StartupInfoEx {
        StartupInfo = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfoEx>() },
        AttributeList = attributeList
      };
      char[] commandLine = $"\"{executable}\" {arguments}\0".ToCharArray();
      if (!CreateProcess(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
          CreateSuspended | BelowNormalPriorityClass | CreateUnicodeEnvironment | ExtendedStartupInfoPresent | CreateNoWindow,
          environment, null, ref startup, out var info))
        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the bounded rebuild process.");

      return ResumeInJob(job, info, workingSetBytes);
    } finally {
      if (attributesInitialized)
        DeleteProcThreadAttributeList(attributeList);
      if (attributeList != IntPtr.Zero)
        Marshal.FreeHGlobal(attributeList);
      if (jobList != IntPtr.Zero)
        Marshal.FreeHGlobal(jobList);
      if (environment != IntPtr.Zero)
        Marshal.FreeHGlobal(environment);
    }
  }

  private static WindowsExactRebuildProcess ResumeInJob(SafeFileHandle job, ProcessInformation info, long workingSetBytes) {
    using var processHandle = new SafeFileHandle(info.Process, true);
    using var threadHandle = new SafeFileHandle(info.Thread, true);
    Process? process = null;
    try {
      const nuint minWorkingSet = 1024 * 1024;
      nuint maxWorkingSet = checked((nuint)workingSetBytes);
      if (!SetProcessWorkingSetSizeEx(processHandle, minWorkingSet, maxWorkingSet, WorkingSetMinimumDisable | WorkingSetMaximumEnable))
        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not set the rebuild working set limit.");
      if (!GetProcessWorkingSetSizeEx(processHandle, out _, out var actualMaximum, out var flags))
        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not verify the rebuild working set limit.");
      if ((flags & WorkingSetMaximumEnable) == 0 || actualMaximum == 0 || actualMaximum > maxWorkingSet)
        throw new Win32Exception(50, "The rebuild working set limit was not enforced.");

      process = Process.GetProcessById(checked((int)info.ProcessId));
      // Retain a handle even if the child exits before the caller first awaits it.
      _ = process.Handle;
      if (ResumeThread(threadHandle) == uint.MaxValue)
        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not resume the rebuild process.");
      return new WindowsExactRebuildProcess(job, process);
    } catch {
      job.Dispose();
      _ = WaitForSingleObject(processHandle, uint.MaxValue);
      process?.Dispose();
      throw;
    }
  }

  // The child needs only OS and runtime locations. Do not inherit provider
  // credentials, startup hooks, profilers or server-sized GC settings.
  private static IntPtr CreateChildEnvironment() {
    string[] names = ["SystemRoot", "SystemDrive", "TEMP", "TMP", "ProgramFiles", "ProgramFiles(x86)",
      "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_X86", "DOTNET_ROOT_ARM64", "DOTNET_ROOT(x86)"];
    var entries = new List<string> { "DOTNET_EnableDiagnostics=0", "DOTNET_PROCESSOR_COUNT=1", "DOTNET_gcServer=0" };
    foreach (string name in names) {
      if (Environment.GetEnvironmentVariable(name) is { } value)
        entries.Add($"{name}={value}");
    }
    entries.Sort(StringComparer.OrdinalIgnoreCase);
    return Marshal.StringToHGlobalUni(string.Join('\0', entries) + "\0\0");
  }

  internal static bool IsCurrentProcessBounded(long workingSetBytes, long commitBytes) {
    if (workingSetBytes <= 0 || commitBytes <= 0)
      return false;
    var current = GetCurrentProcess();
    if (!IsProcessInJob(current, IntPtr.Zero, out bool inJob) || !inJob
        || !QueryInformationJobObject(IntPtr.Zero, JobObjectExtendedLimitInformation, out var limits,
          (uint)Marshal.SizeOf<ExtendedLimitInformation>(), IntPtr.Zero)
        || !GetCurrentWorkingSetSizeEx(current, out _, out var maximum, out var flags))
      return false;
    const uint required = JobObjectLimitActiveProcess | JobObjectLimitProcessMemory | JobObjectLimitKillOnJobClose;
    const uint breakaway = 0x00000800 | 0x00001000;
    return (limits.BasicLimitInformation.LimitFlags & required) == required
      && (limits.BasicLimitInformation.LimitFlags & breakaway) == 0
      && limits.BasicLimitInformation.ActiveProcessLimit == 1
      && limits.ProcessMemoryLimit.ToUInt64() > 0
      && limits.ProcessMemoryLimit.ToUInt64() <= (ulong)commitBytes
      && (flags & WorkingSetMaximumEnable) != 0
      && maximum.ToUInt64() > 0 && maximum.ToUInt64() <= (ulong)workingSetBytes;
  }

  internal bool OwnsPipeClient(SafePipeHandle pipe) =>
      GetNamedPipeClientProcessId(pipe, out uint id) && id == Process.Id;

  internal void Terminate() => job.Dispose();

  public void Dispose() {
    job.Dispose();
    Process.Dispose();
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct BasicLimitInformation {
    public long PerProcessUserTimeLimit;
    public long PerJobUserTimeLimit;
    public uint LimitFlags;
    public UIntPtr MinimumWorkingSetSize;
    public UIntPtr MaximumWorkingSetSize;
    public uint ActiveProcessLimit;
    public UIntPtr Affinity;
    public uint PriorityClass;
    public uint SchedulingClass;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct IoCounters {
    public ulong ReadOperationCount;
    public ulong WriteOperationCount;
    public ulong OtherOperationCount;
    public ulong ReadTransferCount;
    public ulong WriteTransferCount;
    public ulong OtherTransferCount;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct ExtendedLimitInformation {
    public BasicLimitInformation BasicLimitInformation;
    public IoCounters IoInfo;
    public UIntPtr ProcessMemoryLimit;
    public UIntPtr JobMemoryLimit;
    public UIntPtr PeakProcessMemoryUsed;
    public UIntPtr PeakJobMemoryUsed;
  }

  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  private struct StartupInfo {
    public uint Size;
    public IntPtr Reserved;
    public IntPtr Desktop;
    public IntPtr Title;
    public uint X;
    public uint Y;
    public uint XSize;
    public uint YSize;
    public uint XCountChars;
    public uint YCountChars;
    public uint FillAttribute;
    public uint Flags;
    public ushort ShowWindow;
    public ushort Reserved2Size;
    public IntPtr Reserved2;
    public IntPtr StdInput;
    public IntPtr StdOutput;
    public IntPtr StdError;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct StartupInfoEx {
    public StartupInfo StartupInfo;
    public IntPtr AttributeList;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct ProcessInformation {
    public IntPtr Process;
    public IntPtr Thread;
    public uint ProcessId;
    public uint ThreadId;
  }

  [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool SetInformationJobObject(SafeFileHandle job, uint informationClass, ref ExtendedLimitInformation information, uint length);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool InitializeProcThreadAttributeList(IntPtr list, uint count, uint flags, ref nuint size);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, nuint size, IntPtr previousValue, IntPtr returnSize);

  [DllImport("kernel32.dll")]
  private static extern void DeleteProcThreadAttributeList(IntPtr list);

  [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern bool CreateProcess(string application, [In, Out] char[] commandLine, IntPtr processAttributes, IntPtr threadAttributes,
    bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory, ref StartupInfoEx startup, out ProcessInformation information);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool SetProcessWorkingSetSizeEx(SafeFileHandle process, UIntPtr minimum, UIntPtr maximum, uint flags);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool GetProcessWorkingSetSizeEx(SafeFileHandle process, out UIntPtr minimum, out UIntPtr maximum, out uint flags);

  [DllImport("kernel32.dll", EntryPoint = "GetProcessWorkingSetSizeEx", SetLastError = true)]
  private static extern bool GetCurrentWorkingSetSizeEx(IntPtr process, out UIntPtr minimum, out UIntPtr maximum, out uint flags);

  [DllImport("kernel32.dll")]
  private static extern IntPtr GetCurrentProcess();

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool QueryInformationJobObject(IntPtr job, uint informationClass, out ExtendedLimitInformation information, uint length, IntPtr returnLength);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern uint ResumeThread(SafeFileHandle thread);

  [DllImport("kernel32.dll")]
  private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);

  [DllImport("kernel32.dll")]
  private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
