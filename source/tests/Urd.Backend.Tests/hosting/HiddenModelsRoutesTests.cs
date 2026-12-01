using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class HiddenModelsRoutesTests {
  [Fact]
  public async Task HiddenModelsAreUpdatedAsASetAndInvalidBatchesAreAtomic() {
    using var database = new TemporaryDatabase();
    Guid connectionId = Guid.NewGuid();
    Guid disconnectedId = Guid.NewGuid();
    var first = new { connectionId, modelId = "first" };
    var second = new { connectionId = disconnectedId, modelId = "second" };
    const string path = "/api/preferences/hidden-models";

    await using (var server = new RunningServer(RunningServer.OptionsFor(database))) {
      await server.WaitForReadyAsync();
      using (HttpResponseMessage initial = await RequestAsync(server.Client, HttpMethod.Get, "/api/preferences")) {
        Assert.Empty((await initial.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hiddenModels").EnumerateArray());
      }

      using (HttpResponseMessage saved = await RequestAsync(server.Client, HttpMethod.Post, path,
          JsonBody(JsonSerializer.Serialize(new { models = new[] { first, second, first }, hidden = true })))) {
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        AssertPrivateResponse(saved);
        JsonElement preferences = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(preferences.TryGetProperty("workingDirectory", out _));
        AssertHiddenModels(preferences, (connectionId, "first"), (disconnectedId, "second"));
      }

      foreach (string body in new[] {
          "{}", "null", "[]", "{\"models\":[],\"hidden\":null}",
          "{\"models\":[]}", "{\"hidden\":true}", "{\"models\":null,\"hidden\":true}",
          "{\"models\":[null],\"hidden\":true}",
          "{\"models\":[{\"connectionId\":\"00000000-0000-0000-0000-000000000000\",\"modelId\":\"model\"}],\"hidden\":true}",
          JsonSerializer.Serialize(new { models = new[] { first, new { connectionId, modelId = " " } }, hidden = false })
      }) {
        using HttpResponseMessage invalid = await RequestAsync(server.Client, HttpMethod.Post, path, JsonBody(body));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        AssertPrivateResponse(invalid);
        using HttpResponseMessage current = await RequestAsync(server.Client, HttpMethod.Get, "/api/preferences");
        AssertHiddenModels(await current.Content.ReadFromJsonAsync<JsonElement>(), (connectionId, "first"), (disconnectedId, "second"));
      }

      using HttpResponseMessage unhidden = await RequestAsync(server.Client, HttpMethod.Post, path,
          JsonBody(JsonSerializer.Serialize(new { models = new[] { first, first }, hidden = false })));
      Assert.Equal(HttpStatusCode.OK, unhidden.StatusCode);
      AssertHiddenModels(await unhidden.Content.ReadFromJsonAsync<JsonElement>(), (disconnectedId, "second"));
    }

    await using (var reopened = new RunningServer(RunningServer.OptionsFor(database))) {
      await reopened.WaitForReadyAsync();
      using HttpResponseMessage current = await RequestAsync(reopened.Client, HttpMethod.Get, "/api/preferences");
      AssertHiddenModels(await current.Content.ReadFromJsonAsync<JsonElement>(), (disconnectedId, "second"));
      using HttpResponseMessage unhidden = await RequestAsync(reopened.Client, HttpMethod.Post, path,
          JsonBody(JsonSerializer.Serialize(new { models = new[] { second }, hidden = false })));
      Assert.Equal(HttpStatusCode.OK, unhidden.StatusCode);
      AssertHiddenModels(await unhidden.Content.ReadFromJsonAsync<JsonElement>());
    }
  }

  private static void AssertHiddenModels(JsonElement preferences, params (Guid ConnectionId, string ModelId)[] expected) {
    var actual = preferences.GetProperty("hiddenModels").EnumerateArray()
        .Select(model => (model.GetProperty("connectionId").GetGuid(), model.GetProperty("modelId").GetString()))
        .ToArray();
    Assert.Equal(expected.Length, actual.Length);
    foreach (var item in expected)
      Assert.Contains(item, actual);
  }
}
