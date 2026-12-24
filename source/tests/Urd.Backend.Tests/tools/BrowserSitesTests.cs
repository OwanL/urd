using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class BrowserSitesTests {
  private const string Origin = "https://work.example";
  private readonly BrowserSites sites = new();

  [Fact]
  public void CountsDistinctRequestsNotRepeatedVisitsOrAgentFanOut() {
    Guid first = Guid.NewGuid();
    Guid second = Guid.NewGuid();
    foreach (Guid request in new[] { first, first, second, first, second })
      sites.Observe(Origin, request, SiteEvidence.Visit, null);
    Assert.Empty(sites.Saved);
    Assert.Empty(sites.FirstVisits);
    Assert.Single(sites.Returning);
    sites.Observe(Origin, Guid.NewGuid(), SiteEvidence.Visit, "Work");
    Assert.Equal(new SavedSite(Origin, "Work"), Assert.Single(sites.Saved));
    Assert.Empty(sites.Returning);
  }

  [Fact]
  public void SignInNeedsAReturnButSuccessfulSaveOrFillDoesNot() {
    Guid first = Guid.NewGuid();
    sites.Observe(Origin, first, SiteEvidence.Visit, null);
    sites.Observe(Origin, first, SiteEvidence.SignIn, null);
    sites.Observe(Origin, first, SiteEvidence.Visit, null);
    Assert.Empty(sites.Saved);
    sites.Observe(Origin, Guid.NewGuid(), SiteEvidence.Visit, null);
    Assert.Equal(Origin, Assert.Single(sites.Saved).Origin);

    foreach (string origin in new[] { "http://work.example", "https://work.example:8080", "http://127.0.0.1:8080" })
      sites.Observe(origin, null, SiteEvidence.SavedLogin, null);
    Assert.Equal(4, sites.Saved.Count);
    Assert.Empty(sites.Returning);
  }

  [Fact]
  public void OneOffResearchCannotFlushReturningOrSavedSites() {
    for (int i = 0; i < 20; i++) {
      sites.Observe($"https://saved{i}.example", null, SiteEvidence.SavedLogin, null);
      sites.Observe($"https://return{i}.example", Guid.NewGuid(), SiteEvidence.SignIn, null);
    }
    sites.Observe("https://saved0.example", Guid.NewGuid(), SiteEvidence.Visit, null);
    for (int i = 0; i < 500; i++)
      sites.Observe($"https://once{i}.example", Guid.NewGuid(), SiteEvidence.Visit, null);
    Assert.Equal(64, sites.FirstVisits.Count);
    Assert.Equal(20, sites.Returning.Count);
    Assert.Equal("https://saved0.example", sites.Saved[0].Origin);
    sites.Observe("https://return0.example", Guid.NewGuid(), SiteEvidence.Visit, null);
    Assert.Equal(20, sites.Saved.Count);
    Assert.Equal("https://return0.example", sites.Saved[0].Origin);
    Assert.DoesNotContain(sites.Saved, site => site.Origin == "https://saved1.example");
  }

  [Theory]
  [InlineData("http://localhost:8000")]
  [InlineData("http://preview.localhost:8123")]
  [InlineData("http://0.0.0.0:8080")]
  [InlineData("https://127.0.0.1")]
  [InlineData("http://[::1]")]
  [InlineData("https://user@work.example")]
  [InlineData("https://work.example/private")]
  [InlineData("file:///tmp/file")]
  public void DoesNotLearnFromPreviewsOrInvalidOrigins(string origin) {
    for (int i = 0; i < 3; i++)
      Assert.False(sites.Observe(origin, Guid.NewGuid(), SiteEvidence.Visit, null));
    Assert.Empty(sites.FirstVisits);
    Assert.Empty(sites.Saved);
  }
}
