using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

// Only the Chromium process is shared. WithPageAsync owns a fresh context and proxy per visit.
public sealed class LiveWebBrowser : IAsyncLifetime {
  internal WebBrowser? Browser { get; } = Environment.GetEnvironmentVariable("URD_TEST_LIVE_WEB") == "1"
      ? new WebBrowser(Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE")) : null;

  Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
  Task IAsyncLifetime.DisposeAsync() => Browser?.DisposeAsync().AsTask() ?? Task.CompletedTask;
}
