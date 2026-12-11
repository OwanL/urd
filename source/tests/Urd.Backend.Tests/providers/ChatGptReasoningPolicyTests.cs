using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Providers;

public sealed class ChatGptReasoningPolicyTests {
  [Fact]
  public async Task PlanRequestsAndBucketSelectionsUseTheRefreshedAccountCatalog() {
    const string catalog = """
        {"models":[
          {"slug":"astra","visibility":"list","default_reasoning_level":"medium","supported_reasoning_levels":[
            {"effort":"low"},{"effort":"medium"},{"effort":"high"},{"effort":"xhigh"},{"effort":"max"},{"effort":"ultra"}]},
          {"slug":"limited","visibility":"list","supported_reasoning_levels":[{"effort":"max"},{"effort":"low"}]},
          {"slug":"empty","visibility":"list","supported_reasoning_levels":[]},
          {"slug":"missing","visibility":"list"}]}
        """;
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    using var handler = new ControlledProviderHandler((request, _) => Task.FromResult(new HttpResponseMessage {
      RequestMessage = request,
      Content = request.Method == HttpMethod.Get ? new StringContent(catalog, null, "application/json")
          : new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(ProviderModelStreams.Responses()))) {
            Headers = { ContentType = new("text/event-stream") }
          }
    }));
    using var manager = new ProviderManager(store, () => new Uri("http://localhost/auth/callback"), handler);
    try {
      ProviderConnection connection = await manager.AddChatGptAsync("Plan");
      store.Providers.SetCredentials(connection.Id, 0, new("fixture-client", "fixture-account", null),
          new(null, "synthetic-access", "synthetic-refresh", null, DateTimeOffset.UtcNow.AddHours(1),
              FakeOpenAIIdentity.GrantedScopes.Split(' ')));
      await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      var preferences = new PreferenceManager(store);
      preferences.SetBucketModels(ModelBucket.Small, [new(connection.Id, "astra", "max"), new(connection.Id, "limited", "high"),
          new(connection.Id, "empty", "extraHigh"), new(connection.Id, "missing", "extraHigh")]);
      var selector = new ModelSelector(manager);
      IReadOnlyList<LlmSelection> selections = await selector.ListBucketSelectionsAsync(ModelBucket.Small, preferences.Read(), null, default);
      Assert.Equal("max", Find("astra").ReasoningEffort);
      Assert.Equal("low", Find("limited").ReasoningEffort);
      Assert.Equal("extraHigh", Find("empty").ReasoningEffort);
      Assert.Equal("high", preferences.Read().ModelChoices.Small.Single(model => model.ModelId == "limited").ReasoningEffort);

      using IChatClient client = manager.CreateChatClient(connection);
      await SendAsync(Find("astra"));
      await SendAsync(Find("astra") with { ReasoningEffort = null });
      await SendAsync(Find("limited") with { ReasoningEffort = "extraHigh" });
      await SendAsync(Find("empty"));
      await SendAsync(Find("missing"));
      await SendAsync(Find("missing") with { ReasoningEffort = "max" });
      Assert.Equal(["max", "high", "low", null, "xhigh", "high"],
          handler.Requests.Where(request => request.Method == HttpMethod.Post).Select(ReadEffort));

      LlmSelection Find(string modelId) => Assert.Single(selections, selection => selection.ModelId == modelId);
      Task<ChatResponse> SendAsync(LlmSelection selection) =>
          client.GetResponseAsync([new(ChatRole.User, "hello")], selection.CreateChatOptions()).WaitAsync(TestTimeout);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  private static string? ReadEffort(ScriptedOpenAIRequest request) {
    using var body = JsonDocument.Parse(request.Body);
    return body.RootElement.TryGetProperty("reasoning", out var reasoning) && reasoning.TryGetProperty("effort", out var effort)
        ? effort.GetString() : null;
  }
}
