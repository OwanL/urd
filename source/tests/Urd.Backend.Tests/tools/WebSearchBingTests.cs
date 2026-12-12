using Microsoft.AspNetCore.WebUtilities;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class WebSearchBingTests {
  [Theory]
  [InlineData("vancouver.shopdutyfree.com \"lot no. 40\" Canadian whisky")]
  [InlineData("\"fish & chips\" + 50% #1 in Montréal, Canada")]
  public void SendsTheOriginalQueryWithoutForcingAMarket(string query) {
    var uri = new Uri(WebSearchBing.BuildSearchUrl(query));
    var parameters = QueryHelpers.ParseQuery(uri.Query);

    Assert.Equal("https://www.bing.com/search", uri.GetLeftPart(UriPartial.Path));
    Assert.Equal(query, Assert.Single(parameters["q"]));
    Assert.Equal("5", Assert.Single(parameters["count"]));
    Assert.Equal(2, parameters.Count);
  }
}
