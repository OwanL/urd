using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Urd.Launcher;

internal static class Program {
  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

  [DllImport("kernel32.dll")]
  private static extern IntPtr GetStdHandle(int handle);

  [DllImport("kernel32.dll")]
  private static extern uint GetFileType(IntPtr handle);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern int MessageBoxW(IntPtr window, string text, string caption, uint type);

  private static int RunCommand(string[] args) {
    string command = Environment.ProcessPath ?? throw new IOException("The urd command path is unavailable.");
    string targetFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(command))!, ".urd-target");
    const string recovery = "Missing Urd runtime. Start a build or run Urd.Server.exe --cli setup.";
    if (!File.Exists(targetFile) || new FileInfo(targetFile).Length > 32768)
      throw new IOException(recovery);
    byte[] bytes = File.ReadAllBytes(targetFile);
    string target;
    try {
      target = new UTF8Encoding(false, true).GetString(bytes);
    } catch (DecoderFallbackException error) {
      throw new IOException("The urd command target is not valid UTF-8.", error);
    }
    if (target.StartsWith('\uFEFF') || !target.EndsWith('\n') || target.EndsWith("\r\n", StringComparison.Ordinal) ||
        target.AsSpan(0, target.Length - 1).IndexOfAny('\r', '\n') >= 0)
      throw new IOException("The urd command target file is invalid.");
    target = target[..^1];
    if (!Path.IsPathFullyQualified(target) || target.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
        !Path.GetFileName(target).Equals("Urd.Server.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(target))
      throw new IOException(recovery);
    var start = new ProcessStartInfo(Path.GetFullPath(target)) {
      UseShellExecute = false
    };
    start.ArgumentList.Add("--cli");
    foreach (string argument in args)
      start.ArgumentList.Add(argument);
    using var child = Process.Start(start) ?? throw new IOException("Could not run the urd command.");
    child.WaitForExit();
    return child.ExitCode;
  }

  private static int Main(string[] args) {
    bool command = string.Equals(Path.GetFileName(Environment.ProcessPath), "urd.exe", StringComparison.OrdinalIgnoreCase);
    bool noOpen = command || args.Contains("--no-open", StringComparer.Ordinal);
    try {
      if (!OperatingSystem.IsWindows())
        throw new InvalidOperationException("This launcher requires Windows.");
      if (command)
        return RunCommand(args);
      var options = LauncherOptions.Parse(args);
      string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
      string custom = Path.Combine(root, "custom", "app", "Urd.Server.exe");
      string executable = options.Staged
          ? custom : Path.Combine(root, "app", "Urd.Server.exe");
      string key = LauncherPipeName.KeyForProfile(options.DataRoot);
      string pipeName = LauncherPipeName.Prefix + key;
      using var mutex = new Mutex(false, @"Local\urd-launch-" + key);
      bool acquired = false;
      try {
        try {
          acquired = mutex.WaitOne(TimeSpan.FromSeconds(75));
        } catch (AbandonedMutexException) {
          acquired = true;
        }
        if (!acquired)
          throw new InvalidOperationException("Another Urd launch did not finish in time.");

        Uri? origin = ReadOrigin(pipeName, executable, 200);
        if (origin is null) {
          if (!File.Exists(executable))
            throw new FileNotFoundException("Urd server was not found. Check that the app is extracted and built.", executable);
          string? portableBash = PortableGit.ResolveBash();
          var start = new ProcessStartInfo(executable) {
            UseShellExecute = false, WorkingDirectory = root, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true
          };
          bool restart = start.Environment.Remove("URD_PORTABLE_START", out var intent) && intent == "restart";
          if (!options.Staged && (options.DefaultProfile || restart && !options.IsolatedProfile) &&
              Environment.GetEnvironmentVariable("URD_SKIP_CLI_SETUP") != "1" && !start.Environment.ContainsKey("URD_BUILD_OUTPUT_ROOT") &&
              !start.Environment.Keys.Any(name => name.StartsWith("URD_HOST_", StringComparison.OrdinalIgnoreCase)))
            start.Environment["URD_PORTABLE_START"] = "launcher";
          if (!options.Staged)
            start.ArgumentList.Add("--portable");
          start.ArgumentList.Add("--data-root");
          start.ArgumentList.Add(options.DataRoot);
          start.ArgumentList.Add("--port");
          start.ArgumentList.Add("0");
          start.ArgumentList.Add("--launcher-pipe");
          start.ArgumentList.Add(pipeName);
          if (portableBash is not null) {
            start.ArgumentList.Add("--git-bash");
            start.ArgumentList.Add(portableBash);
          }
          if (options.NoTray)
            start.ArgumentList.Add("--no-tray");
          // Process.Start redirects the server streams but Windows can also inherit the
          // caller's original pipe handles. Keep those private so callers see EOF on exit.
          KeepRedirectedHandlesPrivate();
          using Process server = Process.Start(start) ?? throw new InvalidOperationException("Could not start Urd server.");
          // The detached server must not hold the launcher's caller's stdio open.
          Task<string> startupError = server.StandardError.ReadToEndAsync();
          _ = server.StandardOutput.ReadToEndAsync();
          server.StandardInput.Close();
          var timer = Stopwatch.StartNew();
          while (origin is null && timer.Elapsed < TimeSpan.FromSeconds(60)) {
            if (server.HasExited) {
              string error = startupError.WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult().Trim();
              string detail = error.Length == 0 ? "Check server.log in the data folder." : error.Split('\n')[0].Trim();
              throw new InvalidOperationException($"Urd server exited before it was ready (exit code {server.ExitCode}). {detail}");
            }
            origin = ReadOrigin(pipeName, executable, 300);
          }
          if (origin is null)
            throw new TimeoutException("Urd server did not become ready. Check the server log in the data folder; it may still be starting.");
        }
        if (options.NoOpen)
          Console.WriteLine(origin.GetLeftPart(UriPartial.Authority));
        else
          Process.Start(new ProcessStartInfo(origin.AbsoluteUri) { UseShellExecute = true });
        return 0;
      } finally {
        if (acquired)
          mutex.ReleaseMutex();
      }
    } catch (Exception failure) {
      string message = $"Could not start Urd: {failure.Message}";
      Console.Error.WriteLine(message);
      if (!noOpen && OperatingSystem.IsWindows())
        _ = MessageBoxW(IntPtr.Zero, message, "Urd", 0x10);
      return 1;
    }
  }

  private static void KeepRedirectedHandlesPrivate() {
    const uint file = 1, pipe = 3, inherit = 1;
    for (int id = -12; id <= -10; id++) { // Windows standard error, output, input.
      IntPtr handle = GetStdHandle(id);
      if (GetFileType(handle) is file or pipe && !SetHandleInformation(handle, inherit, 0))
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not isolate the launcher's standard streams.");
    }
  }

  private static Uri? ReadOrigin(string name, string executable, int timeout) {
    using var pipe = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.CurrentUserOnly);
    try {
      pipe.Connect(timeout);
    } catch (TimeoutException) {
      return null;
    }
    if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint id))
      throw new InvalidOperationException("Could not identify the running Urd server.");
    using Process process = Process.GetProcessById(checked((int)id));
    string? image = process.MainModule?.FileName;
    if (!string.Equals(image, executable, StringComparison.OrdinalIgnoreCase))
      throw new InvalidOperationException("Another app generation is using this profile. Stop it before switching builds.");
    using var reader = new StreamReader(pipe, Encoding.UTF8);
    string line = reader.ReadLine() ?? throw new InvalidOperationException("The Urd server returned no address.");
    using JsonDocument response = JsonDocument.Parse(line);
    string? reportedImage = response.RootElement.GetProperty("executable").GetString();
    string? text = response.RootElement.GetProperty("origin").GetString();
    if (!string.Equals(reportedImage, executable, StringComparison.OrdinalIgnoreCase) ||
        !Uri.TryCreate(text, UriKind.Absolute, out Uri? origin) || origin.Scheme != Uri.UriSchemeHttp ||
        origin.Host != "127.0.0.1" || origin.Port is < 1 or > 65535 || origin.UserInfo.Length != 0 ||
        origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0)
      throw new InvalidOperationException("The Urd server returned an invalid address or executable.");
    return origin;
  }
}
