using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Providers;

public sealed class ModelImageSupportTests {
  [Fact]
  public async Task CatalogRestrictionsTakePriorityOverReferenceHintsAndSettings() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    await using var prices = await ModelsDevFeed.CreatePriceCatalogAsync(database.Path);
    using var handler = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    var manager = new ProviderManager(store, () => new Uri("http://localhost:54321/"), handler, prices: prices);
    try {
      ProviderConnection connection = await manager.AddCustomAsync(new("Fixture", LlmApi.OpenAIResponses,
          new("https://api.openai.com/v1"), AuthenticationMethod.None));
      const string id = "gpt-6.2-sol";
      var state = store.Providers.Get(connection.Id);
      Assert.True(store.Providers.SaveCatalog(connection.Id, state.Generation, new(connection.Id, DateTimeOffset.UtcNow,
          [new(id, "GPT-6.2 Sol", SupportsImages: false)])));
      var entry = Assert.Single((await manager.GetModelCatalogAsync(connection.Id)).Models);
      Assert.False(entry.SupportsImages);
      Assert.True(entry.ImagesProhibited);
      Assert.Equal("gpt-sol", entry.ModelSeries);
      await manager.SaveModelSettingsAsync(new(connection.Id, id, ModelFamily.OpenAI, SupportsImages: true));
      var selection = Assert.Single(await manager.ListAssignedSelectionsAsync([new(connection.Id, id)], null, default));
      Assert.False(selection.SupportsImages);

      using IChatClient client = manager.CreateChatClient(connection);
      var input = new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1, 2, 3 }, "image/png")]);
      var failure = await Assert.ThrowsAsync<ProviderOperationException>(() =>
          client.GetResponseAsync([input], new() { ModelId = id }).WaitAsync(TestTimeout));
      Assert.Equal(ProviderFailure.ImageInputUnsupported, failure.Failure);
      Assert.Empty(handler.Requests);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
      manager.Dispose();
    }
  }

  [Fact]
  public async Task LearnedToolImageRejectionOverridesProviderMetadataForOnlyThatConnection() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    await using var prices = await ModelsDevFeed.CreatePriceCatalogAsync(database.Path);
    using var handler = new ScriptedOpenAIHandler("""
      {"error":{"message":"This model does not support image inputs.","code":"invalid_value"}}
      """, "application/json", HttpStatusCode.BadRequest);
    var manager = new ProviderManager(store, () => new Uri("http://localhost:54321/"), handler, prices: prices);
    const string id = "gpt-6.2-sol";
    try {
      async Task<ProviderConnection> AddAsync(string name, string endpoint) {
        ProviderConnection connection = await manager.AddCustomAsync(new(name, LlmApi.OpenAIResponses,
            new(endpoint), AuthenticationMethod.None));
        ProviderState state = store.Providers.Get(connection.Id);
        Assert.True(store.Providers.SaveCatalog(connection.Id, state.Generation, new(connection.Id, DateTimeOffset.UtcNow,
            [new(id, "GPT-6.2 Sol")])));
        return connection;
      }

      ProviderConnection first = await AddAsync("first", "https://api.openai.com/v1");
      ProviderConnection second = await AddAsync("second", "https://api.openai.com/v1");
      ProviderConnection textOnly = await AddAsync("text-only", "https://api.githubcopilot.com/v1");
      async Task<LlmSelection> ReadSelectionAsync(ProviderConnection connection) =>
          Assert.Single(await manager.ListAssignedSelectionsAsync([new(connection.Id, id)], null, CancellationToken.None));

      var entry = Assert.Single((await manager.GetModelCatalogAsync(first.Id)).Models);
      Assert.Equal("2026-11-17", entry.ReleaseDate);
      Assert.Equal("gpt-sol", entry.ModelSeries);
      Assert.Equal("openai/gpt-6.2-sol", entry.CanonicalModelId);
      Assert.True(entry.SupportsImages);
      Assert.True((await ReadSelectionAsync(first)).SupportsImages);
      Assert.False((await ReadSelectionAsync(textOnly)).SupportsImages);

      using IChatClient client = manager.CreateChatClient(first);
      var call = new FunctionCallContent("call-image", "read", new Dictionary<string, object?>());
      var result = new FunctionResultContent(call.CallId, new AIContent[] {
        new TextContent("Image read"), new DataContent(new byte[] { 1, 2, 3 }, "image/png")
      });
      var rejection = await Assert.ThrowsAsync<ProviderOperationException>(() => client.GetResponseAsync([
          new(ChatRole.Assistant, [call]), new(ChatRole.Tool, [result])
        ], new() { ModelId = id }).WaitAsync(TestTimeout));
      Assert.Equal(ProviderFailure.ImageInputUnsupported, rejection.Failure);
      Assert.Contains("input_image", Assert.Single(handler.Requests).Body, StringComparison.Ordinal);
      Assert.False((await ReadSelectionAsync(first)).SupportsImages);
      Assert.True((await ReadSelectionAsync(second)).SupportsImages);
      Assert.True(Assert.Single((await manager.GetModelCatalogAsync(first.Id)).Models).SupportsImages);

      await manager.SaveModelSettingsAsync(new(first.Id, id, ModelFamily.OpenAI, SupportsImages: true));
      await manager.SaveModelSettingsAsync(new(textOnly.Id, id, ModelFamily.OpenAI, SupportsImages: true));
      Assert.True((await ReadSelectionAsync(first)).SupportsImages);
      Assert.True((await ReadSelectionAsync(textOnly)).SupportsImages);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
      manager.Dispose();
    }
  }

  [Theory]
  [InlineData(true, false, "This model does not support image inputs.", true)]
  [InlineData(true, true, "This model does not support image inputs.", false)]
  [InlineData(false, false, "This model does not support image inputs.", false)]
  [InlineData(true, false, "Unsupported image format.", false)]
  public async Task OnlyExplicitModelRejectionOfAnImageSetsAnUnconfiguredModelOff(
      bool hasImage, bool savedOverride, string message, bool learn) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    string errorBody = JsonSerializer.Serialize(new { error = new { message, code = "invalid_value" } });
    using var handler = new ScriptedOpenAIHandler(errorBody, "application/json", HttpStatusCode.BadRequest);
    var manager = new ProviderManager(store, () => new Uri("http://localhost:54321/"), handler);
    try {
      ProviderConnection connection = await manager.AddCustomAsync(new("Fixture", LlmApi.OpenAIResponses,
          new Uri("https://fixture.invalid/v1"), AuthenticationMethod.None));
      const string model = "fixture-model";
      if (savedOverride)
        await manager.SaveModelSettingsAsync(new(connection.Id, model, ModelFamily.OpenAI, true, 16_000));
      using IChatClient client = manager.CreateChatClient(connection);
      var input = new ChatMessage(ChatRole.User, "hello");
      if (hasImage)
        input.Contents.Add(new DataContent(new byte[] { 1, 2, 3 }, "image/png"));

      Task<ChatResponse> Send() => client.GetResponseAsync([input], new() { ModelId = model }).WaitAsync(TestTimeout);
      await Assert.ThrowsAsync<ProviderOperationException>(Send);
      Assert.Single(handler.Requests);
      Assert.Equal(hasImage, handler.Requests[0].Body.Contains("input_image", StringComparison.Ordinal));
      IReadOnlyList<ModelSettings> settings = await manager.GetModelSettingsAsync(connection.Id);
      if (learn) {
        var learned = Assert.Single(settings);
        Assert.Equal(model, learned.ModelId);
        Assert.False(learned.FamilyExplicit);
        Assert.False(learned.SupportsImages);
        var repeated = await Assert.ThrowsAsync<ProviderOperationException>(Send);
        Assert.Contains("disabled", repeated.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);
      } else if (savedOverride) {
        Assert.Equal(new(connection.Id, model, ModelFamily.OpenAI, true, 16_000), Assert.Single(settings));
      } else {
        Assert.Empty(settings);
      }
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
      manager.Dispose();
    }
  }
}
