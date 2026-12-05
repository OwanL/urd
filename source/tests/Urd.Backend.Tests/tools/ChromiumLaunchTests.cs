using Microsoft.Playwright;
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
      ChromiumLaunch.WithDiagnosticsAsync(Task.FromException<int>(failure)));
    Assert.Contains("could not start its sandbox", error.Message);
    Assert.DoesNotContain(log, error.Message);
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
    Assert.Same(failure, error.InnerException);
  }

  [Fact]
  public async Task UnrelatedLaunchFailureIsUnchanged() {
    var failure = new PlaywrightException("Target page, context or browser has been closed");
    var error = await Assert.ThrowsAsync<PlaywrightException>(() =>
      ChromiumLaunch.WithDiagnosticsAsync(Task.FromException<int>(failure)));
    Assert.Same(failure, error);
  }
}
