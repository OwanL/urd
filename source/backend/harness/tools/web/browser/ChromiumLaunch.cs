using Microsoft.Playwright;

namespace Urd.Core.Tools;

internal static class ChromiumLaunch {
  // Playwright's sandbox failure includes an alternative that Urd deliberately does not support.
  internal static async Task<T> WithDiagnosticsAsync<T>(Task<T> launch, Func<string, string?>? readLinuxSetting = null) {
    try {
      return await launch.ConfigureAwait(false);
    } catch (PlaywrightException error) when (error.Message.Contains("Running as root without --no-sandbox is not supported", StringComparison.Ordinal)) {
      throw new InvalidOperationException("Chromium could not start its sandbox because it is running as root. Run Urd as an ordinary user.", error);
    } catch (PlaywrightException error) when (
        error.Message.Contains("Chromium sandboxing failed!", StringComparison.Ordinal) ||
        error.Message.Contains("No usable sandbox!", StringComparison.Ordinal)) {
      string hint = UbuntuRestrictsUserNamespaces(readLinuxSetting ?? ReadLinuxSetting)
          ? "Ubuntu's AppArmor user-namespace restriction may be blocking it. Use an external browser for manual browsing or continue with non-browser tools."
          : "Run Urd as an ordinary user and check the host or container's sandbox policy (user namespaces on Linux). Non-browser tools still work.";
      throw new InvalidOperationException($"Chromium could not start its sandbox. {hint} Urd requires Chromium's sandbox.", error);
    } catch (PlaywrightException error) {
      if (LinuxBrowserDependencies.MissingLibrary(error.Message) is not { } library)
        throw;
      throw new InvalidOperationException($"Chromium could not start: {LinuxBrowserDependencies.MissingLibraryDiagnostic(library)}", error);
    }
  }

  private static bool UbuntuRestrictsUserNamespaces(Func<string, string?> read) {
    try {
      string? release = read("/etc/os-release") ?? read("/usr/lib/os-release");
      return release?.Split('\n').Any(line => line.Trim() is "ID=ubuntu" or "ID=\"ubuntu\"" or "ID='ubuntu'") == true &&
          read("/proc/sys/kernel/apparmor_restrict_unprivileged_userns")?.Trim() == "1";
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      return false;
    }
  }

  private static string? ReadLinuxSetting(string path) {
    if (!OperatingSystem.IsLinux())
      return null;
    try {
      return File.ReadAllText(path);
    } catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException) {
      return null;
    }
  }
}
