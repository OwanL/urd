using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

// Browser profile lifetime is chosen by the test: per class for stateless pages, per case for login.
public sealed class BrowserTestHost(BrowserTestDriver driver) : IAsyncLifetime {
  private readonly string profileRoot = Path.Combine(Path.GetTempPath(), "urd-browser-tests", Guid.NewGuid().ToString("N"));
  private BrowserHost? host;

  internal BrowserHost Host => host ??= new(profileRoot, _ => Task.FromResult(false),
      browserCache: Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE"), savedLoginFill: SavedLoginFill,
      secretProtector: TestProfileSecrets.Protector, launchSource: driver);

  internal IBrowserLoginFill? SavedLoginFill { get; set; }

  Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

  internal async Task RetireAsync() {
    try {
      await DisposeAsync();
    } finally {
      driver.Retire();
    }
  }

  public async Task DisposeAsync() {
    if (host is not { } closing)
      return;
    await closing.DisposeAsync();
    for (int attempt = 0; attempt < 5 && Directory.Exists(profileRoot); attempt++) {
      try {
        Directory.Delete(profileRoot, recursive: true);
      } catch (IOException) when (attempt < 4) {
        await Task.Delay(200);
      }
    }
    host = null;
  }
}
