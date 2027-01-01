using Urd.Backend.Tests.Execution;
using Urd.Backend.Tests.Sessions;
using Urd.Backend.Tests.Tools;
using Xunit;
using Xunit.Abstractions;

[assembly: TestCollectionOrderer("Urd.Backend.Tests.Support.TestCollectionOrder", "Urd.Backend.Tests")]

namespace Urd.Backend.Tests.Support;

// Overlap browser launch and long serial collections with the rest of the suite.
public sealed class TestCollectionOrder : ITestCollectionOrderer {
  public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
      testCollections.OrderByDescending(collection => StartEarly(collection.DisplayName));

  private static bool StartEarly(string name) =>
      name is nameof(BrowserTestDriver.Navigation) or nameof(BrowserTestDriver.Pages) or BrowserLoginFormCases.Name
      // xUnit names a default collection after the fully qualified test class.
      || name.EndsWith(nameof(SubagentRunTests), StringComparison.Ordinal)
      || name.EndsWith(nameof(ProviderSessionExecutionTests), StringComparison.Ordinal)
      || name.EndsWith(nameof(StartingPrepassTests), StringComparison.Ordinal)
      || name.EndsWith(nameof(UnixChatProcessesTests), StringComparison.Ordinal)
      || name.EndsWith(nameof(WebPageVisitorLiveTests), StringComparison.Ordinal)
      || name.Contains(".TranscriptProjection.", StringComparison.Ordinal);
}
