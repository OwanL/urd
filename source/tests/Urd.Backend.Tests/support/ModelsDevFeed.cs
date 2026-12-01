using System.Net;
using Urd.Core.Usage;
using Xunit;

namespace Urd.Backend.Tests.Support;

internal sealed class ModelsDevFeed(Func<int, CancellationToken, Task<string>> respond) : HttpMessageHandler {
  private int calls;
  internal int Calls => Volatile.Read(ref calls);

  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
    Assert.Equal(HttpMethod.Get, request.Method);
    Assert.Equal(ModelsDevPriceSource.Feed, request.RequestUri);
    Assert.Null(request.Headers.Authorization);
    string body = await respond(Interlocked.Increment(ref calls), cancellationToken);
    return new(HttpStatusCode.OK) { Content = new StringContent(body) };
  }

  internal static string WithDatedSnapshot => ChatCatalog.Replace(
      "\"openai\":{\"models\":{",
      """
      "openai":{"models":{"gpt-5.4-2026-03-05":{"id":"gpt-5.4-2026-03-05","canonical_id":"openai/gpt-5.4-2026-03-05","type":"chat","name":"Fixture Dated","cost":{"text":{"input":{"price":4},"output":{"price":20}}}},
      """, StringComparison.Ordinal);

  internal static async Task<ModelPriceCatalog> CreatePriceCatalogAsync(string databasePath) {
    var catalog = new ModelPriceCatalog(Path.ChangeExtension(databasePath, ".prices.json"),
        new ModelsDevFeed((_, _) => Task.FromResult(ChatCatalog)), TimeProvider.System);
    try {
      await catalog.RefreshAsync().WaitAsync(TestAsync.TestTimeout);
      return catalog;
    } catch {
      await catalog.DisposeAsync();
      throw;
    }
  }

  internal const string ChatCatalog = """
    {
      "openai":{"models":{
        "gpt-5.4":{"id":"gpt-5.4","canonical_id":"openai/gpt-5.4","type":"chat","name":"Fixture Base",
          "cost":{"text":{"input":{"price":2,"cache":{"read":0.1}},"output":{"price":10}}}},
        "gpt-4o-mini":{"id":"gpt-4o-mini","canonical_id":"openai/gpt-4o-mini","type":"chat","name":"GPT 4o Mini",
          "cost":{"text":{"input":{"price":2,"cache":{"read":1}},"output":{"price":4}}}},
        "gpt-6.2-sol":{"id":"gpt-6.2-sol","canonical_id":"openai/gpt-6.2-sol","type":"chat","name":"GPT-6.2 Sol",
          "family":"gpt-sol","release_date":"2026-11-17","last_updated":"2026-11-30",
          "modalities":{"input":["text","image/png","application/pdf"],"output":["text"]},
          "cost":{"text":{"input":{"price":7},"output":{"price":14}},
            "multipliers":[{"when":{"batch":{"equals":true}},"factor":{"text":0.5}}]}}
      }},
      "anthropic":{"models":{
        "fixture-anthropic":{"id":"fixture-anthropic","canonical_id":"anthropic/fixture-anthropic","type":"chat","name":"Fixture Anthropic",
          "cost":{"text":{"input":{"price":0.4,"cache":{"read":0.04,"write":{"5m":0.5,"1h":0.8}}},"output":{"price":1}}}}
      }},
      "github-copilot":{"models":{
        "gpt-6.2-sol":{"id":"gpt-6.2-sol","canonical_id":"openai/gpt-6.2-sol","type":"chat","name":"GPT-6.2 Sol",
          "family":"gpt-sol","release_date":"2026-11-17","modalities":{"input":["text"],"output":["text","image/png"]},
          "cost":{"text":{"input":{"price":8},"output":{"price":16}}}},
        "unpriced-2":{"id":"unpriced-2","canonical_id":"fixture/unpriced-2","type":"chat","name":"Unpriced 2",
          "family":"unpriced","release_date":"2026-11","modalities":{"input":["image"]}},
        "unpriced-1":{"id":"unpriced-1","canonical_id":"fixture/unpriced-1","type":"chat","name":"Unpriced 1",
          "family":"unpriced","release_date":"2026-02-30","modalities":{"input":[null]}}
      }},
      "ollama-cloud":{"models":{
        "fixture-chat":{"id":"fixture-chat","canonical_id":"fixture/chat-model","type":"chat","name":"Fixture Chat",
          "family":"fixture","release_date":"2026-01-17","modalities":{"input":["text","image/jpeg"]},
          "cost":{"text":{"input":{"price":0.1},"output":{"price":0.2}},"multipliers":[{"when":{"utc_hours":{"gte":"18:00"}},"factor":2}]}},
        "fixed-chat":{"id":"fixed-chat","canonical_id":"fixture/fixed-chat","type":"chat","name":"Fixed Chat",
          "cost":{"text":{"input":{"price":1},"output":{"price":2}}}}
      }},
      "openrouter":{"models":{
        "fixture/chat-model":{"id":"fixture/chat-model","canonical_id":"fixture/chat-model","type":"chat","name":"Fixture Chat",
          "cost":{"text":{"input":{"price":3},"output":{"price":5}}}},
        "fixture/chat-model-397b-a17b":{"id":"fixture/chat-model-397b-a17b","canonical_id":"fixture/chat-model-397b-a17b","type":"chat","name":"Fixture Chat 397B A17B",
          "cost":{"text":{"input":{"price":4},"output":{"price":8}}}}
      }},
      "fixture-host":{"models":{
        "fixture-chat-397b":{"id":"fixture-chat-397b","canonical_id":"fixture/chat-model-397b-a17b","type":"chat","name":"Fixture Chat 397B A17B"},
        "fixture-chat-0731":{"id":"fixture-chat-0731","canonical_id":"fixture/chat-model-397b-a17b","type":"chat","name":"Fixture Release"},
        "shared-1":{"id":"shared-1","canonical_id":"fixture/chat-model","type":"chat","name":"Shared One"},
        "generic":{"id":"generic","canonical_id":"fixture/chat-model","type":"chat","name":"Generic"}
      }},
      "another-host":{"models":{
        "shared-1":{"id":"shared-1","canonical_id":"fixture/chat-model-397b-a17b","type":"chat","name":"Shared One"}
      }}
    }
    """;
}
