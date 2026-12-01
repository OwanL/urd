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
  public void BundledRatesShareOneReferenceAndKeepVersionAndVariantBoundaries() {
    ModelPriceSnapshot snapshot = ModelPriceCatalog.Bundled;
    var sol = Assert.IsType<UsageRates>(snapshot.FindRates(OpenAI, "gpt-6.2-sol"));
    Assert.Equal("openai/gpt-6.2-sol", sol.Model);
    Assert.Contains("#openai/gpt-6.2-sol", sol.Source);
    Assert.Equal((2m, 10m, 272_000L), (sol.Input, sol.Output, sol.LongContextThreshold));
    Assert.Equal((2.5m, 5m, 5m, 10m), (sol.CacheWrite30m, sol.CacheWrite12h, sol.LongCacheWrite30m, sol.LongCacheWrite12h));
    Assert.Equal(sol, snapshot.FindRates(Copilot, "6.2sol"));
    Assert.Equal(sol, snapshot.FindRates(OpenAI, "6.2-sol"));
    Assert.Equal(sol, snapshot.FindRates(Other, "GPT-6.2-Sol"));
    Assert.Null(snapshot.FindRates(Other, "6.2sol"));
    Assert.Null(snapshot.FindRates(OpenAI, "GPT-62-Sol"));
    Assert.Null(snapshot.FindRates(OpenAI, "GPT-6.2-Sol-Pro"));

    var beam = Assert.IsType<UsageRates>(snapshot.FindRates(Ollama, "beam"));
    Assert.Contains("#openrouter/", beam.Source);
    Assert.Equal(beam, snapshot.FindRates(Other, "reflection/beam-1.0-501b-a23b"));
    Assert.Equal(0.25m, beam.Input);
    var flash = Assert.IsType<UsageRates>(snapshot.FindRates(Ollama, "deepseek-v4.1-flash:1017"));
    Assert.Contains("#mistral/", flash.Source); // The maker and OpenRouter listings switch rates by time of day.
    Assert.Equal(.3m, flash.Input);
    var grok = Assert.IsType<UsageRates>(snapshot.FindRates(Copilot, "grok-4.5"));
    Assert.Equal(.3m, grok.CachedInput);
    Assert.Equal(199_999, grok.LongContextThreshold); // This source uses >=, not >.
    var opus = Assert.IsType<UsageRates>(snapshot.FindRates(Copilot, "claude-opus-4.8"));
    Assert.Null(opus.CacheWrite30m); // Anthropic's 5-minute bucket is not the OpenAI 30-minute bucket.
    Assert.Equal(5m, opus.Input);
    Assert.Equal(opus, snapshot.FindRates(Copilot, "Claude Opus 4.8 (fast mode) (preview)"));
    Assert.Contains("#github-copilot/mai-code-2-flash", snapshot.FindRates(Copilot, "mai-code-2-flash")?.Source);

    var kimi = Assert.IsType<UsageRates>(snapshot.FindRates(LocalOllama, "kimi-k3.1-pro:cloud"));
    Assert.Equal("moonshotai/kimi-k3.1-pro", kimi.Model);
    Assert.Equal(kimi, snapshot.FindRates(Ollama, "kimi-k3.1-pro"));
    var gptOss = Assert.IsType<UsageRates>(snapshot.FindRates(LocalOllama, "gpt-oss:20b-cloud"));
    Assert.Equal("openai/gpt-oss-20b", gptOss.Model);
    Assert.Equal(gptOss, snapshot.FindRates(Ollama, "gpt-oss:20b"));
    Assert.Null(snapshot.FindRates(LocalOllama, "kimi-k3.1-pro:cloud-plus"));
  }

  [Fact]
  public void VerifiedOpenAISnapshotUsesBaseRateOnlyWhenNoExplicitAliasExists() {
    const string dated = "gpt-5.4-2026-03-05";
    ModelPriceSnapshot bundled = ModelPriceCatalog.Bundled;
    var baseRate = Assert.IsType<UsageRates>(bundled.FindRates(OpenAI, "gpt-5.4"));
    Assert.Equal(baseRate, bundled.FindRates(OpenAI, dated));
    Assert.Null(bundled.FindRates(OpenAI, "gpt-5.4-2026-03-06"));
    Assert.Null(bundled.FindRates(Other, dated));
    var gpt41 = Assert.IsType<UsageRates>(bundled.FindRates(OpenAI, "gpt-4.1"));
    Assert.Equal(gpt41, bundled.FindRates(OpenAI, "gpt-4.1-2025-04-14"));
    Assert.Null(bundled.FindRates(Other, "gpt-4.1-2025-04-14"));
    Assert.Null(bundled.FindRates(OpenAI, "gpt-4.1-2025-04-15"));

    var explicitRate = baseRate with { Model = "openai/snapshot", Input = 9m };
    var data = new ModelPriceData(ModelPriceData.CurrentVersion, baseRate.CapturedAt, [baseRate, explicitRate], [
        new("openai", "gpt-5.4", baseRate.Model, true),
        new("openai", dated, explicitRate.Model, true)
    ]);
    Assert.Equal(explicitRate, new ModelPriceSnapshot(data).FindRates(OpenAI, dated));
    data = data with { Aliases = [.. data.Aliases, new("openai", dated, baseRate.Model, true)] };
    Assert.Null(new ModelPriceSnapshot(data).FindRates(OpenAI, dated));
    data = data with { Aliases = [new("openai", "gpt-5.4", baseRate.Model, true),
        new("openai", dated, explicitRate.Model)] };
    Assert.Equal(explicitRate, new ModelPriceSnapshot(data).FindRates(OpenAI, dated));
  }

  [Fact]
  public void BundledSolUsesCurrentStandardAndLongContextRates() {
    var rate = Assert.IsType<UsageRates>(ModelPriceCatalog.Bundled.FindRates(OpenAI, "gpt-5.6-sol"));
    Assert.Equal((5m, 30m, .5m, 6.25m, 12.5m),
        (rate.Input, rate.Output, rate.CachedInput, rate.CacheWrite30m, rate.CacheWrite12h));
    Assert.Equal((272_000L, 10m, 45m, 1m, 12.5m, 25m),
        (rate.LongContextThreshold, rate.LongInput, rate.LongOutput, rate.LongCachedInput, rate.LongCacheWrite30m, rate.LongCacheWrite12h));
    Assert.Contains("developers.openai.com", rate.Source);
    Assert.True(rate.CapturedAt > ModelPriceCatalog.Bundled.Data.CapturedAt);
    Assert.Equal(ModelPriceCatalog.Bundled.Data.CapturedAt,
        ModelPriceCatalog.Bundled.FindRates(OpenAI, "gpt-5.4")?.CapturedAt);
  }

  [Fact]
  public async Task CorrectionSupersedesOlderCachedRateWithoutChangingCatalogCapture() {
    using var profile = new TemporaryDatabase("urd-corrected-prices");
    string path = Path.ChangeExtension(profile.Path, ".prices.json");
    ModelPriceData seed = ModelPriceCatalog.Bundled.Data;
    UsageRates current = Assert.IsType<UsageRates>(ModelPriceCatalog.Bundled.FindRates(OpenAI, "gpt-5.6-sol"));
    DateTimeOffset oldCapture = seed.CapturedAt.AddDays(1);
    UsageRates[] oldRates = seed.Rates.Select(rate => rate with { CapturedAt = oldCapture }).ToArray();
    await File.WriteAllTextAsync(path, JsonSerializer.Serialize(seed with { CapturedAt = oldCapture, Rates = oldRates }, JsonSerializerOptions.Web));
    using var offline = new ModelsDevFeed(static (_, _) => throw new InvalidOperationException("Unexpected catalog network call."));
    var clock = new ManualClock { Now = current.CapturedAt.AddMinutes(1) };
    await using var catalog = new ModelPriceCatalog(path, offline, clock);

    Assert.Equal(current, catalog.FindRates(OpenAI, "gpt-5.6-sol", allowRefresh: false));
    Assert.Equal(oldCapture, catalog.FindRates(OpenAI, "gpt-5.4", allowRefresh: false)?.CapturedAt);
    Assert.Equal(0, offline.Calls);
    await catalog.DisposeAsync();

    DateTimeOffset newerCapture = current.CapturedAt.AddMinutes(2);
    UsageRates[] newerRates = seed.Rates.Select(rate => rate with { CapturedAt = newerCapture }).ToArray();
    newerRates = newerRates.Select(rate => rate.Model == current.Model ? rate with { Input = 7m } : rate).ToArray();
    await File.WriteAllTextAsync(path, JsonSerializer.Serialize(seed with { CapturedAt = newerCapture, Rates = newerRates }, JsonSerializerOptions.Web));
    clock.Now = newerCapture.AddMinutes(1);
    using var newerOffline = new ModelsDevFeed(static (_, _) => throw new InvalidOperationException("Unexpected catalog network call."));
    await using var newerCatalog = new ModelPriceCatalog(path, newerOffline, clock);
    Assert.Equal(7m, newerCatalog.FindRates(OpenAI, "gpt-5.6-sol", allowRefresh: false)?.Input);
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
    var date = ModelPriceCatalog.Bundled.Data.CapturedAt;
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
  public async Task LegacyPriceCacheWithoutAnthropicWriteRatesFallsBackToSeed() {
    using var profile = new TemporaryDatabase("urd-legacy-model-prices");
    string path = Path.ChangeExtension(profile.Path, ".prices.json");
    const string model = "claude-haiku-5.5";
    var clock = new ManualClock();
    var rate = Assert.IsType<UsageRates>(ModelPriceCatalog.Bundled.FindRates(Copilot, model));
    var oldRate = rate with {
      CapturedAt = clock.GetUtcNow(), CacheWrite5m = null, CacheWrite1h = null,
      LongCacheWrite5m = null, LongCacheWrite1h = null
    };
    var legacy = new ModelPriceData(1, oldRate.CapturedAt, [oldRate], [new("github-copilot", model, oldRate.Model, true)]);
    await File.WriteAllTextAsync(path, JsonSerializer.Serialize(legacy, JsonSerializerOptions.Web));
    using var offline = new ModelsDevFeed(static (_, _) => throw new InvalidOperationException("Unexpected catalog network call."));
    await using var catalog = new ModelPriceCatalog(path, offline, clock);

    Assert.Equal(.125m, catalog.FindRates(Copilot, model, allowRefresh: false)?.CacheWrite5m);
    Assert.Equal(0, offline.Calls);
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
      Assert.Null(catalog.FindRates(Ollama, "fixture-chat"));
      await entered.Task.WaitAsync(TestTimeout);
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
  public async Task SettlementCanUseAnArrivedRateButDoesNotChangePinnedOrFinishedQuotes() {
    using var database = new TemporaryDatabase("urd-usage-price-settlement");
    using UrdStore store = UrdStore.Open(database.Path);
    var release = Signal();
    using var handler = new ModelsDevFeed(async (_, token) => {
      await release.Task.WaitAsync(token);
      return ChatCatalog;
    });
    await using var catalog = new ModelPriceCatalog(Path.ChangeExtension(database.Path, ".prices.json"), handler, new ManualClock());
    Guid session = Guid.NewGuid();
    UsageObservation Start(string purpose, ProviderConnection provider, string requested) =>
        new(store.Usage, provider, requested, new(session, null, purpose), [], new ChatOptions(), catalog);

    var pinned = Start("pinned", OpenAI, "gpt-6.2-sol");
    var replaced = Start("replaced", Ollama, "gpt-6.2-sol");
    var early = Start("early", Ollama, "fixture-chat");
    var late = Start("late", Ollama, "fixture-chat");
    early.Append(Reported());
    early.Finish();
    release.TrySetResult();
    await catalog.RefreshAsync().WaitAsync(TestTimeout);
    pinned.Append(Reported());
    pinned.Finish();
    replaced.Append(Reported("fixture-chat"));
    replaced.Finish();
    late.Append(Reported());
    late.Finish();

    var records = store.ReadUsage(session).Recent.ToDictionary(request => request.Purpose);
    Assert.Equal(2m, records["pinned"].Rates?.Input);
    Assert.Equal(7m, catalog.FindRates(OpenAI, "gpt-6.2-sol")?.Input);
    Assert.Equal("fixture-chat", records["replaced"].Model);
    Assert.Equal(0.000016m, records["replaced"].CostUsd);
    Assert.Null(records["early"].CostUsd);
    Assert.Equal("fixture/chat-model", records["late"].Rates?.Model);
    Assert.Equal(records["replaced"].CostUsd, records["late"].CostUsd);
  }

  private static ChatResponseUpdate Reported(string? model = null) => new() {
    ModelId = model,
    Contents = [new UsageContent(new UsageDetails { InputTokenCount = 2, OutputTokenCount = 2, CachedInputTokenCount = 0 })]
  };

  private static ProviderConnection Connection(string endpoint, ProviderRoute route = ProviderRoute.Custom,
      LlmApi api = LlmApi.OpenAIResponses) =>
      new(Guid.NewGuid(), "test", route, api, new Uri(endpoint), AuthenticationMethod.None);

  private sealed class ManualClock : TimeProvider {
    internal DateTimeOffset Now { get; set; } = ModelPriceCatalog.Bundled.Data.CapturedAt.AddDays(2);
    public override DateTimeOffset GetUtcNow() => Now;
  }

}
