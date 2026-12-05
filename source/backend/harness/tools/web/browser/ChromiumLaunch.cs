using Microsoft.Playwright;

namespace Urd.Core.Tools;

internal static class ChromiumLaunch {
  // Playwright's sandbox failure includes an alternative that Urd deliberately does not support.
  internal static async Task<T> WithDiagnosticsAsync<T>(Task<T> launch) {
    try {
      return await launch.ConfigureAwait(false);
    } catch (PlaywrightException error) when (
        error.Message.Contains("Chromium sandboxing failed!", StringComparison.Ordinal) ||
        error.Message.Contains("No usable sandbox!", StringComparison.Ordinal)) {
      throw new InvalidOperationException("Chromium could not start its sandbox. Run Urd as an ordinary user on a host that permits sandboxed Chromium. On Linux, check the host or container's user namespace policy.", error);
    } catch (PlaywrightException error) {
      if (LinuxBrowserDependencies.MissingLibrary(error.Message) is not { } library)
        throw;
      throw new InvalidOperationException($"Chromium could not start: missing system library {library}.", error);
    }
  }
}
