using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Playwright;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class ChromiumLaunchTests {
  [Theory]
  [InlineData("Chromium sandboxing failed!\nLaunch Chromium without sandbox using 'chromiumSandbox: false' option")]
  [InlineData("FATAL:zygote_host_impl_linux.cc:144] No usable sandbox!")]
  public async Task SandboxRefusalReplacesUpstreamAdvice(string log) {
    var failure = new PlaywrightException(log);
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      ChromiumLaunch.WithDiagnosticsAsync(Task.FromException<int>(failure), _ => null));
    Assert.Contains("could not start its sandbox", error.Message);
    Assert.Contains("ordinary user", error.Message);
    Assert.Contains("host or container", error.Message);
    Assert.DoesNotContain("AppArmor", error.Message);
    Assert.DoesNotContain("chromiumSandbox: false", error.Message);
    Assert.Same(failure, error.InnerException);
  }

  [Theory]
  [InlineData("ID=ubuntu", false)]
  [InlineData("ID=\"ubuntu\"", false)]
  [InlineData("ID='ubuntu'", true)]
  public async Task UbuntuWithRestrictedUserNamespacesGetsAnAppArmorHint(string identity, bool useVendorFile) {
    var failure = new PlaywrightException("No usable sandbox!");
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      ChromiumLaunch.WithDiagnosticsAsync(Task.FromException<int>(failure), path => path switch {
        "/etc/os-release" => useVendorFile ? null : $"NAME=Ubuntu\n{identity}\n",
        "/usr/lib/os-release" when useVendorFile => identity,
        "/proc/sys/kernel/apparmor_restrict_unprivileged_userns" => "1\n",
        _ => throw new InvalidOperationException($"Unexpected probe: {path}")
      }));
    Assert.Contains("Ubuntu's AppArmor user-namespace restriction may be blocking it", error.Message);
    Assert.Contains("external browser for manual browsing", error.Message);
    Assert.Contains("non-browser tools", error.Message);
    Assert.Contains("requires Chromium's sandbox", error.Message);
    Assert.True(error.Message.Length <= 300);
    Assert.Same(failure, error.InnerException);
  }

  [Theory]
  [InlineData("ID=linuxmint\nID_LIKE=ubuntu", "1")]
  [InlineData("ID=ubuntu", "0")]
  [InlineData("ID=ubuntu", "unknown")]
  [InlineData("ID=ubuntu", null)]
  public async Task UnknownOrDisabledAppArmorRestrictionUsesGenericAdvice(string identity, string? restriction) {
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      ChromiumLaunch.WithDiagnosticsAsync(Task.FromException<int>(new PlaywrightException("No usable sandbox!")),
        path => path == "/etc/os-release" ? identity : restriction));
    Assert.DoesNotContain("AppArmor", error.Message);
    Assert.Contains("host or container", error.Message);
  }

  [Fact]
  public async Task UnreadableSettingsDoNotMaskTheLaunchFailure() {
    var failure = new PlaywrightException("No usable sandbox!");
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      ChromiumLaunch.WithDiagnosticsAsync(Task.FromException<int>(failure), _ => throw new UnauthorizedAccessException()));
    Assert.DoesNotContain("AppArmor", error.Message);
    Assert.Same(failure, error.InnerException);
  }

  [Fact]
  public async Task RunningAsRootDoesNotSuggestChangingAppArmor() {
    var failure = new PlaywrightException("Running as root without --no-sandbox is not supported.\nChromium sandboxing failed!");
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      ChromiumLaunch.WithDiagnosticsAsync(Task.FromException<int>(failure), _ => throw new InvalidOperationException("Unexpected probe")));
    Assert.Contains("Run Urd as an ordinary user.", error.Message);
    Assert.DoesNotContain("--no-sandbox", error.Message);
    Assert.Same(failure, error.InnerException);
  }

  [Fact]
  public async Task LaunchFailureNamesMissingSystemLibrary() {
    var failure = new PlaywrightException("""
        Browser logs:
        [pid=123][err] ./chrome: error while loading shared libraries: libatk-1.0.so.0: cannot open shared object file: No such file or directory
        """);
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      ChromiumLaunch.WithDiagnosticsAsync(Task.FromException<int>(failure)));
    Assert.Contains("missing system library libatk-1.0.so.0", error.Message);
    Assert.Contains("Install the package that provides it for your distribution", error.Message);
    Assert.Same(failure, error.InnerException);
  }

  [Fact]
  public async Task SandboxRefusalReachesBothBrowserToolsAndOnlyDisablesBingSearch() {
    if (OperatingSystem.IsWindows())
      return;
    bool supported = (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64) ||
        (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64);
    if (!supported)
      return;

    DirectoryInfo cache = Directory.CreateTempSubdirectory("urd-sandbox-refusal-");
    try {
      string driver = Path.Combine(AppContext.BaseDirectory, ".playwright");
      string platform = OperatingSystem.IsMacOS() ? "mac-arm64" : "linux-x64";
      string nodeDirectory = OperatingSystem.IsMacOS() ? "darwin-arm64" : "linux-x64";
      string relative = await WebBrowserInstall.ResolveExecutableAsync(Path.Combine(driver, "node", nodeDirectory, "node"),
        Path.Combine(driver, "package"), cache.FullName, CancellationToken.None);
      string revision = relative.Split(Path.DirectorySeparatorChar)[0]["chromium-".Length..];
      string executable = Path.Combine(cache.FullName, $"playwright-{platform}-{revision}", relative);
      Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
      await File.WriteAllTextAsync(executable, """
        #!/bin/sh
        for arg do
          [ "$arg" != --no-sandbox ] || exit 2
        done
        echo 'No usable sandbox!' >&2
        exit 1
        """);
      File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);

      await using var host = new BrowserHost(cache.FullName, _ => Task.FromResult(false), browserCache: cache.FullName, secretProtector: TestProfileSecrets.Protector);
      await using var web = new WebBrowser(cache.FullName);
      var browser = new BrowserTool(host);
      var read = new WebReadTool(web);
      var search = new WebSearchTool((_, _) => Task.FromResult(new WebSearchSourceResult(WebSearchStatus.Completed,
        [new WebSearchHit("Fixture", "https://example.test/", "", null, 1)])),
        (query, token) => WebSearchBing.SearchAsync(web, query, token));
      using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
      const string url = "https://example.test/";
      var harnessContext = new HarnessToolContext(Guid.NewGuid(), Guid.NewGuid(), "browser", null!);
      var context = new ToolContext("", Guid.NewGuid(), "web", false, _ => { });

      var error = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.RunAsync(
        JsonSerializer.SerializeToElement(new { action = "navigate", url }), harnessContext, cancellation.Token));
      ToolOutput readOutput = await read.RunAsync(JsonSerializer.SerializeToElement(new { url }), context, cancellation.Token);
      ToolOutput searchOutput = await search.RunAsync(JsonSerializer.SerializeToElement(new { query = "fixture" }), context, cancellation.Token);

      Assert.StartsWith("Chromium could not start its sandbox.", error.Message, StringComparison.Ordinal);
      Assert.DoesNotContain("No usable sandbox!", error.Message);
      Assert.True(readOutput.IsError);
      Assert.Equal($"web_read failed: {error.Message}", readOutput.Text);
      Assert.False(searchOutput.IsError);
      Assert.Contains($"Bing: failed: {error.Message}", searchOutput.Text);
      Assert.Contains("Partial results", searchOutput.Text);
      Assert.Contains(url, searchOutput.Text);
    } finally {
      cache.Delete(recursive: true);
    }
  }

  [Fact]
  public async Task UnrelatedLaunchFailureIsUnchanged() {
    var failure = new PlaywrightException("Target page, context or browser has been closed");
    var error = await Assert.ThrowsAsync<PlaywrightException>(() =>
      ChromiumLaunch.WithDiagnosticsAsync(Task.FromException<int>(failure)));
    Assert.Same(failure, error);
  }
}
