using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Usage;
using Xunit;
using static Urd.Backend.Tests.Support.ModelsDevFeed;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Usage;

public sealed class ModelCatalogMetadataTests {
  private static readonly ProviderConnection OpenAI = Connection("https://api.openai.com/v1", ProviderRoute.OpenAI);
  private static readonly ProviderConnection Copilot = Connection("https://api.githubcopilot.com/v1", ProviderRoute.GitHubCopilot);
  private static readonly ProviderConnection Ollama = Connection("http://127.0.0.1:11434/v1");

  [Fact]
  public void MetadataUsesReleaseAndInputModalitiesFromTheSpecificProvider() {
    using var document = JsonDocument.Parse(ChatCatalog);
    ModelPriceSnapshot snapshot = ModelsDevPriceSource.Import(document.RootElement, DateTimeOffset.UtcNow);
    const string id = "gpt-6.2-sol";

    var maker = Assert.IsType<ModelCatalogMetadata>(snapshot.FindMetadata(OpenAI, id, null));
    Assert.Equal("openai/gpt-6.2-sol", maker.CanonicalModelId);
    Assert.Equal("2026-11-17", maker.ReleaseDate);
    Assert.Equal("gpt-sol", maker.ModelSeries);
    Assert.True(maker.SupportsImages);
    Assert.False(snapshot.FindMetadata(Copilot, id, null)?.SupportsImages);
    var chatGpt = Assert.IsType<ModelCatalogMetadata>(snapshot.FindMetadata(OpenAI with { Route = ProviderRoute.ChatGpt }, id, null));
    Assert.Equal(maker.ReleaseDate, chatGpt.ReleaseDate);
    Assert.Null(chatGpt.SupportsImages);
    Assert.Null(snapshot.FindMetadata(Connection("https://fixture.invalid/v1"), id, null));
    Assert.Null(snapshot.FindMetadata(Copilot, "GPT 6.2 Sol", null));
  }

  [Fact]
  public void MetadataWorksWithoutPricingAndDoesNotGuessOnMalformedDataOrVariants() {
    using var document = JsonDocument.Parse(ChatCatalog);
    ModelPriceSnapshot snapshot = ModelsDevPriceSource.Import(document.RootElement, DateTimeOffset.UtcNow);

    Assert.Null(snapshot.FindRates(Copilot, "unpriced-2"));
    var unpriced = Assert.IsType<ModelCatalogMetadata>(snapshot.FindMetadata(Copilot, "unpriced-2", null));
    Assert.True(unpriced.SupportsImages);
    Assert.Equal("2026-11", unpriced.ReleaseDate);
    var invalid = Assert.IsType<ModelCatalogMetadata>(snapshot.FindMetadata(Copilot, "unpriced-1", null));
    Assert.Null(invalid.ReleaseDate);
    Assert.Null(invalid.SupportsImages);
    Assert.True(snapshot.FindMetadata(Ollama, "fixture-chat:cloud", null)?.SupportsImages);
    Assert.True(snapshot.FindMetadata(Ollama, "my-alias", "fixture-chat")?.SupportsImages);
    Assert.Null(snapshot.FindMetadata(Ollama, "fixture-chat:cloud", "unknown-target"));
    Assert.Null(snapshot.FindMetadata(Ollama, "fixture-chat:0731-cloud", null));
    Assert.Null(snapshot.FindMetadata(Ollama, "fixture-chat", null));
    Assert.Null(snapshot.FindMetadata(Connection("https://fixture.invalid/v1"), "fixture-chat:cloud", null));
  }

  [Fact]
  public async Task RatesOnlyCachePreservesRatesDuringEnrichmentAndMetadataSurvivesReopen() {
    using var profile = new TemporaryDatabase("urd-model-metadata");
    string path = Path.ChangeExtension(profile.Path, ".prices.json");
    TimeProvider clock = TimeProvider.System;
    using var document = JsonDocument.Parse(ChatCatalog);
    ModelPriceData data = ModelsDevPriceSource.Import(document.RootElement, clock.GetUtcNow()).Data;
    var ratesOnly = JsonSerializer.SerializeToNode(data, JsonSerializerOptions.Web)!.AsObject();
    ratesOnly.Remove("metadata");
    await File.WriteAllTextAsync(path, ratesOnly.ToJsonString());
    var entered = Signal();
    var release = Signal();
    using var feed = new ModelsDevFeed(async (_, token) => {
      entered.TrySetResult();
      await release.Task.WaitAsync(token);
      return ChatCatalog;
    });
    const string model = "gpt-6.2-sol";
    await using (var catalog = new ModelPriceCatalog(path, feed, clock)) {
      try {
        await entered.Task.WaitAsync(TestTimeout);
        Assert.Equal(7m, catalog.FindRates(OpenAI, model)?.Input);
        Assert.Null(catalog.FindMetadata(OpenAI, model, null));
      } finally {
        release.TrySetResult();
      }
      await catalog.RefreshAsync().WaitAsync(TestTimeout);
      Assert.True(catalog.FindMetadata(OpenAI, model, null)?.SupportsImages);
    }

    using var offline = new ModelsDevFeed(static (_, _) => throw new InvalidOperationException("Unexpected catalog fetch."));
    await using var reopened = new ModelPriceCatalog(path, offline, clock);
    Assert.True(reopened.FindMetadata(OpenAI, model, null)?.SupportsImages);
    Assert.False(reopened.FindMetadata(Copilot, model, null)?.SupportsImages);
    Assert.Equal(0, offline.Calls);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task ObservationWaitsForAnActiveAttemptOnlyAndCancellingAReaderDoesNotStopIt(bool publishes) {
    using var profile = new TemporaryDatabase("urd-model-metadata-observe");
    string path = Path.ChangeExtension(profile.Path, ".prices.json");
    var entered = Signal();
    var release = Signal();
    using var feed = new ModelsDevFeed(async (_, token) => {
      entered.TrySetResult();
      await release.Task.WaitAsync(token);
      if (!publishes) throw new HttpRequestException("offline");
      return ChatCatalog;
    });
    var clock = new ManualProviderClock();
    await using var catalog = new ModelPriceCatalog(path, feed, clock);
    await entered.Task.WaitAsync(TestTimeout);

    Task<bool> watching = catalog.ObserveMetadataAsync(null, CancellationToken.None);
    Assert.False(watching.IsCompleted);
    using var disconnected = new CancellationTokenSource();
    Task<bool> abandoned = catalog.ObserveMetadataAsync(null, disconnected.Token);
    await disconnected.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
    Assert.False(watching.IsCompleted);
    release.TrySetResult();
    Assert.Equal(publishes, await watching.WaitAsync(TestTimeout));
    Assert.Equal(publishes, await catalog.ObserveMetadataAsync(null, CancellationToken.None));
    clock.Advance(TimeSpan.FromDays(2)); // The cache could now start another attempt if requested.
    Task<bool> unchanged = catalog.ObserveMetadataAsync(catalog.MetadataCapturedAt, CancellationToken.None);
    Assert.True(unchanged.IsCompletedSuccessfully);
    Assert.False(await unchanged);
    Assert.Equal(1, feed.Calls);
  }

  private static ProviderConnection Connection(string endpoint, ProviderRoute route = ProviderRoute.Custom) =>
      new(Guid.NewGuid(), "fixture", route, LlmApi.OpenAIChatCompletions, new(endpoint), AuthenticationMethod.None);
}
