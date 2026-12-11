using Urd.Backend.Tests.Support;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Providers;

public sealed class CopilotReasoningPolicyTests {
  [Fact]
  public async Task BucketSelectionsResolveEffortAgainstTheCurrentCatalog() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    using var handler = new ControlledProviderHandler((_, _) => throw new InvalidOperationException("Offline selection made a request."));
    using var manager = new ProviderManager(store, () => new Uri("http://localhost/auth/callback"), handler,
        copilotClientId: "fixture");
    try {
      ProviderConnection connection = await manager.AddGitHubCopilotAsync("GitHub Copilot");
      ProviderState state = store.Providers.SetCredentials(connection.Id, 0, new("fixture", "account", null),
          new(null, "synthetic-copilot-access", "synthetic-github-access", null, DateTimeOffset.UtcNow.AddHours(1), []));
      Assert.True(store.Providers.SaveCatalog(connection.Id, state.Generation, new(connection.Id, DateTimeOffset.UtcNow, [
        new("preserve", "Preserve", Api: LlmApi.OpenAIResponses, ReasoningEfforts: ["high", "low"]),
        new("fallback", "Fallback", Api: LlmApi.OpenAIResponses, ReasoningEfforts: ["xhigh", "medium"]),
        new("messages", "Messages", Api: LlmApi.AnthropicMessages, ReasoningEfforts: ["high"]),
        new("no-efforts", "No efforts", Api: LlmApi.OpenAIResponses)
      ])));
      var preferences = new PreferenceManager(store);
      preferences.SetBucketModels(ModelBucket.Small, [new(connection.Id, "preserve", "low"),
          new(connection.Id, "fallback", "high"), new(connection.Id, "messages", "low"),
          new(connection.Id, "no-efforts")]);
      var selector = new ModelSelector(manager);
      IReadOnlyList<LlmSelection> selections = await selector.ListBucketSelectionsAsync(ModelBucket.Small, preferences.Read(), null, default);
      Assert.Equal("low", Assert.Single(selections, item => item.ModelId == "preserve").ReasoningEffort);
      Assert.Equal("medium", Assert.Single(selections, item => item.ModelId == "fallback").ReasoningEffort);
      Assert.Equal("low", Assert.Single(selections, item => item.ModelId == "messages").ReasoningEffort);
      Assert.Equal("high", Assert.Single(selections, item => item.ModelId == "no-efforts").ReasoningEffort);
      Assert.Equal("high", preferences.Read().ModelChoices.Small.Single(item => item.ModelId == "fallback").ReasoningEffort);
    } finally {
      await manager.ShutdownAsync();
    }
  }
}
