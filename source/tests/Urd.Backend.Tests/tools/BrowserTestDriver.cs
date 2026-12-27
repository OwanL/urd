using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

// xUnit serializes cases within each collection. Each collection gets its own driver so
// independent groups can run concurrently. Only stateless pages share a profile within a group.
public sealed class BrowserTestDriver : IAsyncLifetime, IBrowserLaunchSource {
  [CollectionDefinition(nameof(Snapshots))]
  public sealed class Snapshots : ICollectionFixture<BrowserTestDriver> { }

  [CollectionDefinition(nameof(Navigation))]
  public sealed class Navigation : ICollectionFixture<BrowserTestDriver> { }

  [CollectionDefinition(nameof(Pages))]
  public sealed class Pages : ICollectionFixture<BrowserTestDriver> { }

  private IPlaywright? driver;
  private BrowserTestHost? stateless;

  internal BrowserTestHost Stateless => stateless ??= new(this);

  string? IBrowserLaunchSource.ProbedUserAgent { get; set; }

  async Task<IPlaywright> IBrowserLaunchSource.GetDriverAsync() => driver ??= await Playwright.CreateAsync();

  public Task InitializeAsync() => Task.CompletedTask;

  public Task DisposeAsync() => RetireAsync();

  internal async Task RetireAsync() {
    BrowserTestHost? previous = stateless;
    stateless = null;
    try {
      if (previous is not null)
        await previous.DisposeAsync();
    } finally {
      IPlaywright? retiring = driver;
      driver = null;
      retiring?.Dispose();
    }
  }
}
