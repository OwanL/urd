using System.Net.Http.Json;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Urd.Core.Usage;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Hosting;

public sealed class ModelReferenceRoutesTests {
  [Fact]
  public async Task PublishedReferenceCanBeObservedAfterACachedCatalogWasRead() {
    using var profile = new TemporaryDatabase("urd-model-reference-routes");
    var options = RunningServer.OptionsFor(profile);
    var entered = Signal();
    var release = Signal();
    using var feed = new ModelsDevFeed(async (_, token) => {
      entered.TrySetResult();
      await release.Task.WaitAsync(token);
      return ModelsDevFeed.ChatCatalog;
    });
    await using var prices = new ModelPriceCatalog(Path.Combine(options.DataRoot, "model-prices.json"), feed, TimeProvider.System);
    var connection = new ProviderConnection(Guid.NewGuid(), "Fixture", ProviderRoute.Custom, LlmApi.OpenAIResponses,
        new("https://api.openai.com/v1/"), AuthenticationMethod.None);
    using (UrdStore store = UrdStore.Open(profile.Path)) {
      ProviderState state = store.Providers.Add(connection);
      Assert.True(store.Providers.SaveCatalog(connection.Id, state.Generation, new(connection.Id, DateTimeOffset.UtcNow,
          [new("gpt-6.2-sol", "Fixture")])));
    }
    await using var server = new RunningServer(options, createProviders: (store, callback) => new(store, callback, prices));
    await server.WaitForReadyAsync();
    await entered.Task.WaitAsync(TestTimeout);
    string modelsRoute = $"/api/providers/{connection.Id}/models";
    const string referenceRoute = "/api/providers/model-reference";

    JsonElement cached = await ReadAsync(server, modelsRoute);
    Assert.False(cached.TryGetProperty("referenceCapturedAt", out _));
    Assert.False(Assert.Single(cached.GetProperty("models").EnumerateArray()).TryGetProperty("releaseDate", out _));
    release.TrySetResult();
    await prices.RefreshAsync().WaitAsync(TestTimeout);

    // The request has not started yet, so it must detect publication by the catalog's old stamp.
    Assert.True((await ReadAsync(server, referenceRoute)).GetProperty("changed").GetBoolean());
    JsonElement updated = await ReadAsync(server, modelsRoute);
    Assert.Equal(cached.GetProperty("refreshedAt").GetString(), updated.GetProperty("refreshedAt").GetString());
    Assert.Equal("2026-11-17", Assert.Single(updated.GetProperty("models").EnumerateArray()).GetProperty("releaseDate").GetString());
    string stamp = Uri.EscapeDataString(updated.GetProperty("referenceCapturedAt").GetString()!);
    Assert.False((await ReadAsync(server, $"{referenceRoute}?since={stamp}")).GetProperty("changed").GetBoolean());
    Assert.Equal(1, feed.Calls);
  }

  private static async Task<JsonElement> ReadAsync(RunningServer server, string path) {
    using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Get, path);
    response.EnsureSuccessStatusCode();
    AssertPrivateResponse(response);
    return await response.Content.ReadFromJsonAsync<JsonElement>();
  }
}
