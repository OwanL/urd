using Urd.Core.Tools;

return OperatingSystem.IsLinux() && LinuxShellSupervisor.TryRun(args, out int exitCode) ? exitCode : 2;
