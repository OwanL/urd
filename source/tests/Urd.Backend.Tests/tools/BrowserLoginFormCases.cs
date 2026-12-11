using Xunit;

namespace Urd.Backend.Tests.Tools;

[CollectionDefinition(BrowserLoginFormCases.Name)]
public sealed class BrowserLoginFormCases : ICollectionFixture<BrowserLoginFormFixture> {
  internal const string Name = "BrowserLoginForm";
}
