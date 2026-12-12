using System.Net;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class HiddenModelsRoutesTests {
  [Fact]
  public async Task HiddenModelsAreUpdatedAsASetAndInvalidBatchesAreAtomic() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    HttpClient client = server.Client;
    const string path = "/api/preferences/hidden-models";
    var first = new { connectionId = Guid.NewGuid(), modelId = "first" };
    var second = new { connectionId = Guid.NewGuid(), modelId = "second" };
    AssertHiddenModels(await GetJsonAsync(client, "/api/preferences"));
    JsonElement saved = await ReadJsonAsync<JsonElement>(client, HttpMethod.Post, path,
        JsonBody(JsonSerializer.Serialize(new { models = new[] { first, second, first }, hidden = true })));
    Assert.True(saved.TryGetProperty("workingDirectory", out _));
    AssertHiddenModels(saved, (first.connectionId, first.modelId), (second.connectionId, second.modelId));

    foreach (string body in new[] {
        "{}", "null", "[]", "{\"models\":[],\"hidden\":null}", "{\"models\":[]}", "{\"hidden\":true}",
        "{\"models\":null,\"hidden\":true}", "{\"models\":[null],\"hidden\":true}",
        JsonSerializer.Serialize(new { models = new[] { first, new { connectionId = Guid.Empty, modelId = "model" } }, hidden = false }),
        JsonSerializer.Serialize(new { models = new[] { first, new { first.connectionId, modelId = " " } }, hidden = false })
    })
      await AssertStatusAsync(client, HttpMethod.Post, path, HttpStatusCode.BadRequest, JsonBody(body));
    JsonElement current = await GetJsonAsync(client, "/api/preferences");
    AssertHiddenModels(current, (first.connectionId, first.modelId), (second.connectionId, second.modelId));

    JsonElement updated = await ReadJsonAsync<JsonElement>(client, HttpMethod.Post, path,
        JsonBody(JsonSerializer.Serialize(new { models = new[] { first, first }, hidden = false })));
    AssertHiddenModels(updated, (second.connectionId, second.modelId));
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
