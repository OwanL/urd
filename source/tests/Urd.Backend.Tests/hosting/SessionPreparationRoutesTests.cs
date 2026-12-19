using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class SessionPreparationRoutesTests {
  [Fact]
  public async Task PreparationKeepsExactIdentityAndOriginalSettingsAcrossRestartAndCannotReopenAfterClosure() {
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsForIsolatedWorkspace(database);
    string workingDirectory = Path.Combine(Path.GetDirectoryName(database.Path)!, "workspace");
    Guid sessionId = Guid.NewGuid(), providerId = Guid.NewGuid();
    string path = $"/api/sessions/{sessionId}/preparation";
    var original = new { workingDirectory = (string?)null, connectionIds = new[] { providerId } };
    await using (var server = new RunningServer(options)) {
      await server.WaitForReadyAsync();
      using (HttpResponseMessage missing = await RequestAsync(server.Client, HttpMethod.Get, path))
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
      using (HttpResponseMessage legacy = await RequestAsync(server.Client, HttpMethod.Post, "/api/sessions", JsonBody("{}"))) {
        Guid legacyId = (await legacy.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
        string legacyPreparation = $"/api/sessions/{legacyId}/preparation";
        using HttpResponseMessage lookup = await RequestAsync(server.Client, HttpMethod.Get, legacyPreparation);
        Assert.Equal(HttpStatusCode.NotFound, lookup.StatusCode);
        using HttpResponseMessage collision = await RequestAsync(server.Client, HttpMethod.Put, legacyPreparation, JsonContent.Create(original));
        Assert.Equal(HttpStatusCode.Conflict, collision.StatusCode);
      }
      using (HttpResponseMessage invalid = await RequestAsync(server.Client, HttpMethod.Put, path,
          JsonBody("""{"workingDirectory":null}""")))
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
      using (HttpResponseMessage prepared = await RequestAsync(server.Client, HttpMethod.Put, path, JsonContent.Create(original)))
        await AssertPreparedAsync(prepared, sessionId);
      using (HttpResponseMessage different = await RequestAsync(server.Client, HttpMethod.Put, path,
          JsonContent.Create(new { workingDirectory, connectionIds = Array.Empty<Guid>() })))
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
      using (HttpResponseMessage setDefault = await RequestAsync(server.Client, HttpMethod.Post,
          "/api/preferences/working-directory", JsonContent.Create(new { workingDirectory = Path.GetDirectoryName(workingDirectory), expected = workingDirectory })))
        Assert.Equal(HttpStatusCode.OK, setDefault.StatusCode);
    }
    Directory.Delete(workingDirectory);

    await using (var server = new RunningServer(options)) {
      await server.WaitForReadyAsync();
      using (HttpResponseMessage found = await RequestAsync(server.Client, HttpMethod.Get, path))
        await AssertPreparedAsync(found, sessionId);
      using (HttpResponseMessage retry = await RequestAsync(server.Client, HttpMethod.Put, path, JsonContent.Create(original)))
        await AssertPreparedAsync(retry, sessionId);
      using (HttpResponseMessage snapshot = await RequestAsync(server.Client, HttpMethod.Get, $"/api/sessions/{sessionId}/snapshot")) {
        Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
        JsonElement body = await snapshot.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(workingDirectory, body.GetProperty("workingDirectory").GetString());
      }
      using (HttpResponseMessage scope = await RequestAsync(server.Client, HttpMethod.Get, $"/api/sessions/{sessionId}/subagent-providers"))
        Assert.Equal(providerId, Assert.Single((await scope.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionIds").EnumerateArray()).GetGuid());
      using (HttpResponseMessage closed = await RequestAsync(server.Client, HttpMethod.Post, $"/api/sessions/{sessionId}/close", JsonBody("{}")))
        Assert.Equal(HttpStatusCode.NoContent, closed.StatusCode);
      using (HttpResponseMessage closedLookup = await RequestAsync(server.Client, HttpMethod.Get, path))
        Assert.Equal(HttpStatusCode.Gone, closedLookup.StatusCode);
      using (HttpResponseMessage closedRetry = await RequestAsync(server.Client, HttpMethod.Put, path, JsonContent.Create(original)))
        Assert.Equal(HttpStatusCode.Gone, closedRetry.StatusCode);
    }

    using UrdStore reopened = TestStore.Open(database);
    Assert.Equal(SessionPreparationStatus.Closed, reopened.Sessions.ReadPreparation(sessionId));
    Assert.Null(reopened.Sessions.Read(sessionId));
    Assert.Throws<SqliteException>(() => reopened.Sessions.CreatePrimary(sessionId));
  }

  private static async Task AssertPreparedAsync(HttpResponseMessage response, Guid id) {
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    AssertPrivateResponse(response);
    JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal(id, body.GetProperty("sessionId").GetGuid());
    Assert.Equal("prepared", body.GetProperty("status").GetString());
  }
}
