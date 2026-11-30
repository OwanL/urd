using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class WorkspaceTabRoutesTests {
  [Fact]
  public async Task RoutesValidateAndReturnAuthoritativeSnapshots() {
    using var database = new TemporaryDatabase();
    Guid a = Guid.NewGuid(), b = Guid.NewGuid();
    using (UrdStore store = UrdStore.Open(database.Path)) {
      store.Sessions.CreatePrimary(a);
      store.Sessions.CreatePrimary(b);
    }
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    server.Client.DefaultRequestHeaders.Add("X-Urd-Client", "browser");
    using HttpResponseMessage accepted = await server.Client.PostAsJsonAsync("/api/workspace/tabs", new { revision = 0, sessionId = b, pinned = true });
    Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    JsonElement snapshot = await accepted.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal(1, snapshot.GetProperty("revision").GetInt64());
    Assert.Equal(b, snapshot.GetProperty("tabs")[0].GetGuid());
    Assert.Equal(1, snapshot.GetProperty("pinnedCount").GetInt32());
    using HttpResponseMessage stale = await server.Client.PostAsJsonAsync("/api/workspace/tabs", new { revision = 0, sessionId = a, beforeId = b });
    Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    Assert.Equal(1, (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetInt64());
    using HttpResponseMessage malformed = await server.Client.PostAsJsonAsync("/api/workspace/tabs", new { revision = 1, sessionId = a, pinned = true, beforeId = b });
    Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    using HttpResponseMessage get = await server.Client.GetAsync("/api/workspace/tabs");
    Assert.Equal(1, (await get.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetInt64());
  }
}
