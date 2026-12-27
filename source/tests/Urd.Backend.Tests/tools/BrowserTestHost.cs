using Urd.Backend.Tests.Support;
using Urd.Core.Tools;

namespace Urd.Backend.Tests.Tools;

// The collection owns its stateless profile. Login and context-wide event cases own theirs.
internal sealed class BrowserTestHost(BrowserTestDriver driver) : IAsyncDisposable {
  private readonly string profileRoot = Path.Combine(Path.GetTempPath(), "urd-browser-tests", Guid.NewGuid().ToString("N"));
  private BrowserHost? host;

  internal BrowserHost Host => host ??= new(profileRoot, _ => Task.FromResult(false),
      browserCache: Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE"), savedLoginFill: SavedLoginFill,
      secretProtector: TestProfileSecrets.Protector, launchSource: driver);

  internal IBrowserLoginFill? SavedLoginFill { get; set; }

  internal async Task RetireAsync() {
    try {
      await DisposeAsync();
    } finally {
      await driver.RetireAsync();
    }
  }

  public async ValueTask DisposeAsync() {
    if (host is not { } closing)
      return;
    host = null;
    try {
      await closing.DisposeAsync();
    } finally {
      await DeleteProfileAsync();
    }
  }

  private async Task DeleteProfileAsync() {
    for (int attempt = 0; attempt < 5 && Directory.Exists(profileRoot); attempt++) {
      try {
        Directory.Delete(profileRoot, recursive: true);
      } catch (IOException) when (attempt < 4) {
        await Task.Delay(200);
      }
    }
  }
}
