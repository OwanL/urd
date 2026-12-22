using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

// Reuse the browser process. WithPageAsync owns a fresh context and proxy per visit.
public sealed class WebBrowserFixture : IAsyncLifetime {
  internal WebBrowser Browser { get; } = new(Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE"));

  public Task InitializeAsync() => Task.CompletedTask;
  public Task DisposeAsync() => Browser.DisposeAsync().AsTask();
}
