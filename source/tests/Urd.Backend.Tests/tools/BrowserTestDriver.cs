using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

// xUnit serializes cases within each collection. Each collection gets its own driver so
// independent groups can still run concurrently, without sharing profiles or contexts.
public sealed class BrowserTestDriver : IAsyncLifetime, IBrowserLaunchSource {
  [CollectionDefinition(nameof(Snapshots))]
  public sealed class Snapshots : ICollectionFixture<BrowserTestDriver> { }

  [CollectionDefinition(nameof(Navigation))]
  public sealed class Navigation : ICollectionFixture<BrowserTestDriver> { }

  [CollectionDefinition(nameof(Pages))]
  public sealed class Pages : ICollectionFixture<BrowserTestDriver> { }

  private IPlaywright? driver;

  string? IBrowserLaunchSource.ProbedUserAgent { get; set; }

  async Task<IPlaywright> IBrowserLaunchSource.GetDriverAsync() => driver ??= await Playwright.CreateAsync();

  public Task InitializeAsync() => Task.CompletedTask;

  internal void Retire() {
    driver?.Dispose();
    driver = null;
  }

  public Task DisposeAsync() {
    Retire();
    return Task.CompletedTask;
  }
}
