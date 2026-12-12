using Urd.Backend.Tests.Tools;
using Xunit;
using Xunit.Abstractions;

[assembly: TestCollectionOrderer("Urd.Backend.Tests.Support.TestCollectionOrder", "Urd.Backend.Tests")]

namespace Urd.Backend.Tests.Support;

// Each browser collection launches Chrome repeatedly. Start these long serial queues
// first, so the rest of the suite can progress while they wait on the browser.
public sealed class TestCollectionOrder : ITestCollectionOrderer {
  public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
      testCollections.OrderByDescending(collection => collection.DisplayName is
          nameof(BrowserTestDriver.Snapshots) or nameof(BrowserTestDriver.Navigation) or nameof(BrowserTestDriver.Pages));
}
