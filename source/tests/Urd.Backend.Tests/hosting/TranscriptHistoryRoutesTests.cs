using System.Net;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptHistoryRoutesTests {
  [Theory]
  [InlineData("history?mode=latest&expectedHistoryRevision=0")]
  [InlineData("positions?expectedHistoryRevision=0")]
  public async Task RemovedTranscriptRoutesAreUnavailable(string route) {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    Guid sessionId = await CreateSessionAsync(server.Client);

    using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Get,
        $"/api/sessions/{sessionId}/{route}");
    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    AssertPrivateResponse(response);
  }

  [Fact]
  public async Task PrepassDetailsRouteValidatesInputsAndChecksRevisionBeforeBoundaryLookup() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    Guid sessionId = await CreateSessionAsync(server.Client);
    string path = $"/api/sessions/{sessionId}/prepass/{Guid.Empty:D}";

    using (HttpResponseMessage invalidCategory = await RequestAsync(server.Client, HttpMethod.Get,
        $"{path}/unknown?historyRevision=0")) {
      Assert.Equal(HttpStatusCode.BadRequest, invalidCategory.StatusCode);
      AssertPrivateResponse(invalidCategory);
    }
    using (HttpResponseMessage invalidOffset = await RequestAsync(server.Client, HttpMethod.Get,
        $"{path}/tools?historyRevision=0&candidateOffset=-1")) {
      Assert.Equal(HttpStatusCode.BadRequest, invalidOffset.StatusCode);
      AssertPrivateResponse(invalidOffset);
    }
    using (HttpResponseMessage staleRevision = await RequestAsync(server.Client, HttpMethod.Get,
        $"{path}/tools?historyRevision=1")) {
      Assert.Equal(HttpStatusCode.Conflict, staleRevision.StatusCode);
      AssertPrivateResponse(staleRevision);
    }
    using HttpResponseMessage missing = await RequestAsync(server.Client, HttpMethod.Get,
        $"{path}/tools?historyRevision=0");
    Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    AssertPrivateResponse(missing);
  }

  private static async Task<Guid> CreateSessionAsync(HttpClient client) {
    using HttpResponseMessage response = await RequestAsync(client, HttpMethod.Post, "/api/sessions", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    AssertPrivateResponse(response);
    using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return body.RootElement.GetProperty("sessionId").GetGuid();
  }
}
