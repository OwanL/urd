using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Urd.Core.Usage;
using Xunit;
using static Urd.Backend.Tests.Support.ModelsDevFeed;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Usage;

public sealed class ModelPriceCatalogTests {
  private static readonly ProviderConnection OpenAI = Connection("https://api.openai.com/v1/", ProviderRoute.OpenAI);
  private static readonly ProviderConnection Copilot = Connection("https://api.githubcopilot.com/v1");
  private static readonly ProviderConnection Ollama = Connection("https://ollama.com/v1");
  private static readonly ProviderConnection LocalOllama = Connection("http://127.0.0.1:11434/v1", api: LlmApi.OpenAIChatCompletions);
  private static readonly ProviderConnection Other = Connection("https://fixture.invalid/v1");

  [Fact]
  public void CopilotUsesTheSameStandardReferenceAndOnlyFeedAliases() {
    using var document = JsonDocument.Parse(ChatCatalog);
    ModelPriceSnapshot snapshot = ModelsDevPriceSource.Import(document.RootElement, DateTimeOffset.UtcNow);
    var rate = Assert.IsType<UsageRates>(snapshot.FindRates(OpenAI, "gpt-6.2-sol"));
    Assert.Equal((7m, 14m), (rate.Input, rate.Output)); // A batch-only discount doesn't change standard pricing.
    Assert.Equal(rate, snapshot.FindRates(Copilot, "GPT-6.2 Sol"));
    Assert.Null(snapshot.FindRates(Copilot, "6.2sol"));
  }

  [Fact]
  public void OllamaAliasesRequireUnambiguousLinkedIdsAndKeepRemoteIdentity() {
    using var document = JsonDocument.Parse(ChatCatalog);
    ModelPriceSnapshot snapshot = ModelsDevPriceSource.Import(document.RootElement, DateTimeOffset.UtcNow);

    Assert.Equal(4m, snapshot.FindRates(LocalOllama, "fixture-chat:397b")?.Input);
    Assert.Equal(4m, snapshot.FindRates(LocalOllama, "fixture-chat:397b-cloud")?.Input);
    Assert.Equal(4m, snapshot.FindRates(Ollama, "fixture-chat-397b")?.Input);
    Assert.Null(snapshot.FindRates(Other, "fixture-chat-397b"));
    Assert.Null(snapshot.FindRates(Ollama, "shared-1"));
    Assert.Null(snapshot.FindRates(Ollama, "generic"));
    Assert.Null(snapshot.FindRates(LocalOllama, "fixture-chat:397b-instruct"));
    Assert.Null(snapshot.FindRates(LocalOllama, "fixture-chat:397"));
    Assert.Null(snapshot.FindRates(LocalOllama, "fixture-chat:0731"));
    Assert.Equal(4m, snapshot.FindRates(LocalOllama, "fixture-chat:cloud", remoteModel: "fixture-chat:0731")?.Input);
    Assert.Null(snapshot.FindRates(LocalOllama, "fixture-chat:cloud", remoteModel: "fixture-chat:0732"));
    Assert.Equal(4m, snapshot.FindRates(LocalOllama, "fixture-chat:cloud", remoteModel: "fixture-chat-397b")?.Input);
    Assert.Null(snapshot.FindRates(LocalOllama, "fixture-chat:cloud", remoteModel: "unknown-1"));
    Assert.Equal(3m, snapshot.FindRates(LocalOllama, "fixture-chat:cloud", remoteModel: "fixture/chat-model")?.Input);
  }

  [Fact]
  public void FeedImportsExactAnthropicCacheWriteDurationsAndLongRates() {
    string feed = ChatCatalog.Replace("\"input\":{\"price\":7},\"output\":{\"price\":14}", """
        "input":{"price":3,"cache":{"read":0.3,"write":{"5m":3.75,"1h":6,"15m":9}},
          "overrides":[{"when":{"context":{"gt":200000}},"price":6,
            "cache":{"read":0.6,"write":{"5m":7.5,"1h":12,"15m":18}}}]},
        "output":{"price":15,"overrides":[{"when":{"context":{"gt":200000}},"price":22.5}]}
        """);
    using var document = JsonDocument.Parse(feed);
    ModelPriceSnapshot snapshot = ModelsDevPriceSource.Import(document.RootElement, DateTimeOffset.UtcNow);
    var rates = Assert.IsType<UsageRates>(snapshot.FindRates(OpenAI, "gpt-6.2-sol"));

    Assert.Equal((3.75m, 6m, 7.5m, 12m),
        (rates.CacheWrite5m, rates.CacheWrite1h, rates.LongCacheWrite5m, rates.LongCacheWrite1h));
    Assert.Null(rates.CacheWrite30m);
    Assert.Null(rates.CacheWrite12h);
    Assert.Equal(200_000, rates.LongContextThreshold);
    var tokens = new UsageTokens(200_000, 1, 100_000, CacheWrite5mTokens: 30_000, CacheWrite1hTokens: 20_000);
    Assert.Equal(412_515_000L, UsagePricing.NanoDollars(rates, tokens));
    Assert.Equal(825_028_500L, UsagePricing.NanoDollars(rates, tokens with { InputTokens = 200_001 }));
  }

  [Fact]
  public void NormalizedCollisionIsUnknownEvenWhenOneCandidateIsUnpriced() {
    var date = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    var rate = new UsageRates("maker/one", "test", date, 1, 1, null);
    var snapshot = new ModelPriceSnapshot(new(ModelPriceData.CurrentVersion, date, [rate], [
        new("", "GPT-6.2 Sol", "maker/one"), new("", "GPT 6.2-sol", "other/two"),
        new("ollama-cloud", "gpt-6.2-sol", "maker/one", IsId: true),
        new("ollama-cloud", "gpt-6.2-sol", "other/two")
    ]));
    Assert.Null(snapshot.FindRates(Other, "GPT-6.2 Sol"));
    Assert.Equal(rate, snapshot.FindRates(Ollama, "gpt-6.2-sol"));
    Assert.Null(snapshot.FindRates(Ollama, "gpt-6.2sol"));
  }

  [Fact]
  public async Task RefreshIsSharedPersistsAcrossReopenAndDoesNotReplaceLastGoodOnInvalidFeed() {
    using var profile = new TemporaryDatabase("urd-model-prices");
    string path = Path.ChangeExtension(profile.Path, ".prices.json");
    var clock = new ManualClock();
    var entered = Signal();
    var release = Signal();
    using var handler = new ModelsDevFeed(async (call, token) => {
      if (call > 1) return "{\"openai\":{\"models\":{}}}";
      entered.TrySetResult();
      await release.Task.WaitAsync(token);
      return ChatCatalog;
    });
    await using (var catalog = new ModelPriceCatalog(path, handler, clock)) {
      await entered.Task.WaitAsync(TestTimeout);
      Assert.Null(catalog.FindRates(Ollama, "fixture-chat"));
      for (int i = 0; i < 5; i++) Assert.Null(catalog.FindRates(OpenAI, $"missing-{i}"));
      Assert.Equal(1, handler.Calls);
      release.TrySetResult();
      await catalog.RefreshAsync().WaitAsync(TestTimeout);
      Assert.Equal(1, handler.Calls);
      var rate = Assert.IsType<UsageRates>(catalog.FindRates(Ollama, "fixture-chat"));
      Assert.Equal(3m, rate.Input);
      Assert.Contains("#openrouter/fixture/chat-model", rate.Source);
      Assert.Equal(1m, catalog.FindRates(Ollama, "fixed-chat")?.Input);
      Assert.Equal(4m, catalog.FindRates(LocalOllama, "fixture-chat:397b")?.Input);
      Assert.Null(catalog.FindRates(LocalOllama, "fixture-chat:free"));

      clock.Now = clock.Now.AddHours(2);
      Assert.Null(catalog.FindRates(Ollama, "missing"));
      await catalog.RefreshAsync().WaitAsync(TestTimeout);
      Assert.Equal(2, handler.Calls);
      Assert.Equal(rate, catalog.FindRates(Ollama, "fixture-chat"));
    }

    using var offline = new ModelsDevFeed(static (_, _) => throw new InvalidOperationException("Unexpected catalog network call."));
    await using var reopened = new ModelPriceCatalog(path, offline, clock);
    Assert.Equal(3m, reopened.FindRates(Ollama, "fixture-chat")?.Input);
    Assert.Equal(0, offline.Calls);
  }

  [Fact]
  public async Task ColdOfflineCatalogRemainsUnknownUntilALaterLookupCanRetry() {
    using var profile = new TemporaryDatabase("urd-model-price-cold-offline");
    string path = Path.ChangeExtension(profile.Path, ".prices.json");
    var entered = Signal();
    var release = Signal();
    var clock = new ManualClock();
    using var feed = new ModelsDevFeed(async (call, token) => {
      if (call > 1) return ChatCatalog;
      entered.TrySetResult();
      await release.Task.WaitAsync(token);
      throw new HttpRequestException("offline");
    });
    await using var catalog = new ModelPriceCatalog(path, feed, clock);
    await entered.Task.WaitAsync(TestTimeout);
    Assert.Null(catalog.FindRates(OpenAI, "gpt-5.4"));
    release.TrySetResult();
    await catalog.RefreshAsync().WaitAsync(TestTimeout);
    Assert.Null(catalog.FindRates(OpenAI, "gpt-5.4"));
    Assert.Equal(1, feed.Calls);
    Assert.False(File.Exists(path));

    clock.Now = clock.Now.AddMinutes(15);
    Assert.Null(catalog.FindRates(OpenAI, "gpt-5.4"));
    await catalog.RefreshAsync().WaitAsync(TestTimeout);
    Assert.Equal(2m, catalog.FindRates(OpenAI, "gpt-5.4")?.Input);
    Assert.Equal(2, feed.Calls);
  }

  [Theory]
  [InlineData("invalid")]
  [InlineData("obsolete")]
  [InlineData("future")]
  [InlineData("stale")]
  public async Task InvalidOrStaleCacheStartsFetchAndFailureRetainsOnlyValidStaleRates(string kind) {
    using var profile = new TemporaryDatabase("urd-model-price-cache");
    string path = Path.ChangeExtension(profile.Path, ".prices.json");
    var clock = new ManualClock();
    using var document = JsonDocument.Parse(ChatCatalog);
    DateTimeOffset capturedAt = kind == "future" ? clock.Now.AddDays(1) : clock.Now.AddDays(-2);
    ModelPriceData data = ModelsDevPriceSource.Import(document.RootElement, capturedAt).Data;
    string contents = kind switch {
      "invalid" => "not json",
      "obsolete" => JsonSerializer.Serialize(data with { Version = 1 }, JsonSerializerOptions.Web),
      _ => JsonSerializer.Serialize(data, JsonSerializerOptions.Web)
    };
    await File.WriteAllTextAsync(path, contents);
    var entered = Signal();
    var release = Signal();
    using var feed = new ModelsDevFeed(async (_, token) => {
      entered.TrySetResult();
      await release.Task.WaitAsync(token);
      throw new HttpRequestException("offline");
    });
    await using var catalog = new ModelPriceCatalog(path, feed, clock);
    await entered.Task.WaitAsync(TestTimeout);
    Assert.Equal(kind == "stale" ? 3m : (decimal?)null, catalog.FindRates(Ollama, "fixture-chat", allowRefresh: false)?.Input);
    release.TrySetResult();
    await catalog.RefreshAsync().WaitAsync(TestTimeout);
    Assert.Equal(kind == "stale" ? 3m : (decimal?)null, catalog.FindRates(Ollama, "fixture-chat", allowRefresh: false)?.Input);
    Assert.Equal(contents, await File.ReadAllTextAsync(path));
    Assert.Equal(1, feed.Calls);
  }

  [Fact]
  public async Task FreshCacheStaysOfflineUntilMissAndNewFeedModelNeedsNoCodeChange() {
    using var profile = new TemporaryDatabase("urd-model-price-new-model");
    string path = Path.ChangeExtension(profile.Path, ".prices.json");
    var clock = new ManualClock();
    using var document = JsonDocument.Parse(ChatCatalog);
    ModelPriceData data = ModelsDevPriceSource.Import(document.RootElement, clock.Now).Data;
    await File.WriteAllTextAsync(path, JsonSerializer.Serialize(data, JsonSerializerOptions.Web));
    var entered = Signal();
    var release = Signal();
    using var feed = new ModelsDevFeed(async (_, token) => {
      entered.TrySetResult();
      await release.Task.WaitAsync(token);
      return ChatCatalog.Replace("fixed-chat", "arbitrary-new-873");
    });
    await using var catalog = new ModelPriceCatalog(path, feed, clock);
    Assert.Equal(3m, catalog.FindRates(Ollama, "fixture-chat")?.Input);
    Assert.Equal(0, feed.Calls);
    clock.Now = clock.Now.AddMinutes(16);
    Assert.Null(catalog.FindRates(Ollama, "arbitrary-new-873"));
    await entered.Task.WaitAsync(TestTimeout);
    release.TrySetResult();
    await catalog.RefreshAsync().WaitAsync(TestTimeout);
    Assert.Equal(1m, catalog.FindRates(Ollama, "arbitrary-new-873")?.Input);
    Assert.Equal(1, feed.Calls);
  }

  [Fact]
  public async Task ShutdownCancelsAndJoinsRefresh() {
    using var profile = new TemporaryDatabase("urd-model-price-shutdown");
    string path = Path.ChangeExtension(profile.Path, ".prices.json");
    var entered = Signal();
    var exited = Signal();
    using var handler = new ModelsDevFeed(async (_, token) => {
      entered.TrySetResult();
      try {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        return ChatCatalog;
      } finally {
        exited.TrySetResult();
      }
    });
    await using var catalog = new ModelPriceCatalog(path, handler, new ManualClock());
    _ = catalog.FindRates(Ollama, "missing");
    await entered.Task.WaitAsync(TestTimeout);
    await catalog.DisposeAsync().AsTask().WaitAsync(TestTimeout);
    Assert.True(exited.Task.IsCompletedSuccessfully);
    Assert.False(File.Exists(path));
  }

  [Fact]
  public async Task SettlementPinsRatesAndFinishedUnknownRowsAcrossPriceChanges() {
    using var database = new TemporaryDatabase("urd-usage-price-settlement");
    using UrdStore store = UrdStore.Open(database.Path);
    var entered = Signal();
    var release = Signal();
    using var handler = new ModelsDevFeed(async (call, token) => {
      if (call == 1) return ChatCatalog;
      entered.TrySetResult();
      await release.Task.WaitAsync(token);
      return ChatCatalog.Replace("\"price\":3}", "\"price\":9}")
          .Replace("fixed-chat", "arbitrary-new-873");
    });
    var clock = new ManualClock();
    await using var catalog = new ModelPriceCatalog(Path.ChangeExtension(database.Path, ".prices.json"), handler, clock);
    await catalog.RefreshAsync().WaitAsync(TestTimeout);
    Guid session = Guid.NewGuid();
    UsageObservation Start(string purpose, string model) =>
        new(store.Usage, Ollama, model, new(session, null, purpose), [], new ChatOptions(), catalog);

    var pinned = Start("pinned", "fixture-chat");
    var unknown = Start("unknown", "arbitrary-new-873");
    var late = Start("late", "arbitrary-new-873");
    var switched = Start("switched", "arbitrary-new-873");
    unknown.Append(Reported());
    unknown.Finish();
    clock.Now = clock.Now.AddHours(2);
    Task refresh = catalog.RefreshAsync();
    await entered.Task.WaitAsync(TestTimeout);
    release.TrySetResult();
    await refresh.WaitAsync(TestTimeout);
    pinned.Append(Reported());
    pinned.Finish();
    late.Append(Reported());
    UsageRequest live = Assert.Single(store.ReadUsage(session).Recent, row => row.Purpose == "late");
    Assert.Null(live.FinishedAt);
    Assert.Equal(0.000006m, live.CostUsd);
    late.Finish();
    switched.Append(Reported("fixture-chat"));
    switched.Finish();
    var updated = Start("updated", "fixture-chat");
    updated.Append(Reported());
    updated.Finish();

    var records = store.ReadUsage(session).Recent.ToDictionary(request => request.Purpose);
    Assert.Equal(3m, records["pinned"].Rates?.Input);
    Assert.Equal(9m, records["updated"].Rates?.Input);
    Assert.Contains("#openrouter/fixture/chat-model", records["updated"].Rates?.Source);
    Assert.Null(records["unknown"].CostUsd);
    Assert.Equal(1m, records["late"].Rates?.Input);
    Assert.Equal(0.000006m, records["late"].CostUsd);
    Assert.Equal("fixture-chat", records["switched"].Model);
    Assert.Equal(9m, records["switched"].Rates?.Input);
    Assert.Equal(0.000028m, records["switched"].CostUsd);
    Assert.Equal(0.000016m, records["pinned"].CostUsd);
    Assert.Equal(0.000028m, records["updated"].CostUsd);
  }

  private static ChatResponseUpdate Reported(string? model = null) => new() {
    ModelId = model,
    Contents = [new UsageContent(new UsageDetails { InputTokenCount = 2, OutputTokenCount = 2, CachedInputTokenCount = 0 })]
  };

  private static ProviderConnection Connection(string endpoint, ProviderRoute route = ProviderRoute.Custom,
      LlmApi api = LlmApi.OpenAIResponses) =>
      new(Guid.NewGuid(), "test", route, api, new Uri(endpoint), AuthenticationMethod.None);

  private sealed class ManualClock : TimeProvider {
    internal DateTimeOffset Now { get; set; } = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
  }
}
