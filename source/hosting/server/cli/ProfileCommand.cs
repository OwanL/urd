using System.CommandLine;
using System.CommandLine.Help;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Urd.Server;

internal static class ProfileCommand {
  internal const string RootVariable = "URD_PROFILE_ROOT";

  internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, Action<Uri>? open = null,
      TextReader? input = null) {
    string? root = Environment.GetEnvironmentVariable(RootVariable) ??
        DefaultRoot(Environment.GetEnvironmentVariable("HOME"), Environment.GetEnvironmentVariable("XDG_DATA_HOME"));
    // Never let a misplaced selector become a positional value on the default profile.
    int selector = Array.FindIndex(args, arg => arg == "--data-root" ||
        arg.StartsWith("--data-root=", StringComparison.Ordinal) || arg.StartsWith("--data-root:", StringComparison.Ordinal));
    if (selector >= 0) {
      if (args[selector] != "--data-root" || selector != args.Length - 2 || args.Contains("--")) {
        await error.WriteLineAsync("Append --data-root <absolute directory> once, at the end.");
        return 2;
      }
      root = args[^1];
      args = args[..selector];
    }
    if (args is ["sql", ..])
      return await SqlCommand.RunAsync(args[1..], root, output, error, input);
    if (args is ["open", "--help" or "-h"]) {
      await output.WriteLineAsync("Usage: urd open [--data-root <absolute directory>]\nOpen the verified URL in a browser.");
      return 0;
    }

    try {
      string? stdin = null;
      if (args is not ["open" or "status"]) {
        var parsed = ProfileOperations.Commands.Parse(args);
        if (parsed.Action is HelpAction)
          return await parsed.InvokeAsync(new InvocationConfiguration { Output = output, Error = error });
        var handler = ProfileOperations.Commands.Resolve(parsed);
        if (handler.InputType is not null)
          stdin = await ReadInputAsync(input, handler.InputType == typeof(SecretInput));
      }
      return await QueryAsync(root, args, stdin, output, error, open);
    } catch (CliException failure) {
      await error.WriteLineAsync(failure.Message);
      return failure.ExitCode;
    }
  }

  private static async Task<int> QueryAsync(string? root, string[] args, string? stdin, TextWriter output,
      TextWriter error, Action<Uri>? open) {
    if (root is null || !Path.IsPathFullyQualified(root)) {
      await error.WriteLineAsync("Specify an absolute profile directory with --data-root.");
      return 2;
    }
    if (!ProfileDiscovery.Supported) {
      await error.WriteLineAsync("Profile commands are unavailable on this platform.");
      return 1;
    }
    if (await ProfileDiscovery.QueryAsync(root, args, input: stdin) is not { } response) {
      await error.WriteLineAsync("Could not verify a reply. Check the running profile and use its bundled CLI. Check changes before retrying.");
      return 1;
    }
    if (response.Result is not null) {
      using var reply = JsonDocument.Parse(response.Result);
      if (reply.RootElement.TryGetProperty("error", out var message)) {
        await error.WriteLineAsync(message.GetString());
        return reply.RootElement.GetProperty("exit").GetInt32();
      }
      await output.WriteLineAsync(reply.RootElement.GetProperty("result").GetRawText());
      return 0;
    }
    if (args is ["open"]) {
      try {
        (open ?? OpenBrowser)(response.Origin);
      } catch (Exception failure) when (failure is InvalidOperationException or System.ComponentModel.Win32Exception
          or IOException or NotSupportedException) {
        await error.WriteLineAsync("Could not open the browser.");
        return 1;
      }
    }
    await output.WriteLineAsync(response.Origin.GetLeftPart(UriPartial.Authority));
    return 0;
  }

  private static async Task<string> ReadInputAsync(TextReader? input, bool secret) {
    if (input is null)
      throw new CliException(secret ? "Supply the credential via protected stdin, not an argument." : "Supply JSON via stdin.");
    char[] buffer = new char[ProfileDiscovery.MaximumRequest + 1];
    int length = await input.ReadBlockAsync(buffer.AsMemory());
    if (Encoding.UTF8.GetByteCount(buffer, 0, length) > ProfileDiscovery.MaximumRequest)
      throw new CliException("Input exceeds 16 KiB.");
    if (length == 0)
      throw new CliException("Expected input on stdin.");
    return new string(buffer, 0, length);
  }

  private static void OpenBrowser(Uri origin) =>
      Process.Start(new ProcessStartInfo(origin.AbsoluteUri) { UseShellExecute = true });

  internal static string? DefaultRoot(string? home, string? dataHome) {
    if (OperatingSystem.IsWindows()) {
      string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
      return Path.IsPathFullyQualified(local) ? Path.Combine(local, "Urd", "profile") : null;
    }
    if (OperatingSystem.IsLinux() && dataHome is not null && Path.IsPathFullyQualified(dataHome))
      return Path.Combine(dataHome, "urd", "profile");
    if (home is null || !Path.IsPathFullyQualified(home))
      return null;
    return Path.Combine(home, OperatingSystem.IsMacOS() ? "Library/Application Support/Urd/profile" : ".local/share/urd/profile");
  }
}
