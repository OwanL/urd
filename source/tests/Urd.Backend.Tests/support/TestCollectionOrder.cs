using Urd.Backend.Tests.Tools;
using Xunit;
using Xunit.Abstractions;

[assembly: TestCollectionOrderer("Urd.Backend.Tests.Support.TestCollectionOrder", "Urd.Backend.Tests")]

namespace Urd.Backend.Tests.Support;

// Start serial browser collections first so their launch and interaction waits overlap other work.
public sealed class TestCollectionOrder : ITestCollectionOrderer {
  public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
      testCollections.OrderByDescending(collection => collection.DisplayName is
          nameof(BrowserTestDriver.Snapshots) or nameof(BrowserTestDriver.Navigation) or nameof(BrowserTestDriver.Pages)
          or BrowserLoginFormCases.Name);
}
