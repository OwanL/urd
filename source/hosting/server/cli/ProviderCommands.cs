using Urd.Core.Preferences;
using Urd.Core.Providers;

namespace Urd.Server;

internal sealed class ProviderCommands(ProviderManager providers, PreferenceManager preferences) {
  private const string CustomInput =
      "JSON stdin: {name, api: openAIResponses|openAIChatCompletions, endpoint, authentication: none|apiKey}.";

  [Command("providers list", "List saved connections without contacting providers.")]
  public Task<IReadOnlyList<ProviderConnection>> List(CancellationToken cancellationToken) =>
      providers.ListAsync(cancellationToken);

  [Command("providers add", "Add openai, chatgpt, github-copilot, opencode-go-oauth (browser sign-in), " +
      "opencode-go (Console API key) or ollama (existing local server, no key).",
      ChangesProfile = true)]
  public Task<ProviderConnection> Add(string kind, string? name = null) => kind switch {
    "openai" => providers.AddOpenAIAsync(name ?? "OpenAI"),
    "chatgpt" => providers.AddChatGptAsync(name ?? "ChatGPT"),
    "github-copilot" => providers.AddGitHubCopilotAsync(name ?? "GitHub Copilot"),
    "opencode-go-oauth" => providers.AddOpenCodeGoAsync(name ?? "OpenCode Go"),
    "opencode-go" => providers.AddCustomAsync(new(name ?? "OpenCode Go", LlmApi.OpenAIChatCompletions,
        OpenCodeGoRequest.InferenceEndpoint, AuthenticationMethod.ApiKey)),
    "ollama" => providers.AddCustomAsync(new(name ?? "Ollama", LlmApi.OpenAIChatCompletions,
        new UriBuilder(Uri.UriSchemeHttp, System.Net.IPAddress.Loopback.ToString(), 11434, "v1").Uri, AuthenticationMethod.None)),
    _ => throw new CliException("Expected openai, chatgpt, github-copilot, opencode-go-oauth, opencode-go or ollama. See providers add-custom.")
  };

  [Command("providers add-custom", "Add a custom provider. " + CustomInput, ChangesProfile = true)]
  public Task<ProviderConnection> AddCustom(JsonInput<CustomProviderSettings> input) => providers.AddCustomAsync(input.Value);

  [Command("providers inspect", "Show the binding, credential status and affected model choices.")]
  public async Task<object> Inspect(Guid id, CancellationToken cancellationToken) {
    ProviderConnection connection = await providers.GetAsync(id, cancellationToken);
    ProviderCredentialStatus credentials = await providers.GetCredentialStatusAsync(id, cancellationToken);
    UserPreferences settings = preferences.Read();
    AuxiliaryModelPreferences choices = settings.ModelChoices;
    return new {
      connection, credentials,
      buckets = Enum.GetValues<ModelBucket>().SelectMany(bucket => choices.ModelsFor(bucket)
          .Where(model => model.ConnectionId == id).Select(model => new { bucket, model.ModelId })),
      overrides = Enum.GetValues<AuxiliaryModelPurpose>().Where(purpose => choices.ChoiceFor(purpose).ConnectionId == id)
          .Select(purpose => new { purpose, choices.ChoiceFor(purpose).ModelId }),
      selectedForSubagents = settings.SubagentProviderConnectionIds?.Contains(id)
    };
  }

  [Command("providers rename", "Rename only if the current name matches expectedName from providers list.", ChangesProfile = true)]
  public Task<ProviderConnection> Rename(Guid id, string name, string expectedName) => providers.RenameAsync(id, name, expectedName);

  [Command("providers configure", "Changing the binding clears credentials and catalog. JSON stdin: {expected, settings}. " +
      "Copy expected from providers inspect's connection and use providers add-custom fields for settings.", ChangesProfile = true)]
  public Task<ProviderConnection> Configure(Guid id, JsonInput<ProviderRoutes.CustomProviderEdit> input) {
    var edit = input.Value;
    if (edit.Expected.Id != id)
      throw new CliException("Expected connection ID does not match. Inspect the provider again.");
    return providers.UpdateCustomAsync(edit.Expected, edit.Settings);
  }

  [Command("providers set-key", "Use the exact endpoint and API from inspect. Read the API key only from protected stdin.",
      ChangesProfile = true)]
  public async Task<ProviderCredentialStatus> SetKey(Guid id, string endpoint, string api, SecretInput secret,
      CancellationToken cancellationToken) {
    ProviderConnection connection = await providers.GetAsync(id, cancellationToken);
    if (connection.Endpoint.AbsoluteUri != endpoint || !connection.Api.ToString().Equals(api, StringComparison.OrdinalIgnoreCase)
        || connection.Authentication != AuthenticationMethod.ApiKey)
      throw new CliException("API key binding does not match. Inspect the provider again.");
    return await providers.SetApiKeyAsync(connection, secret.Value);
  }

  [Command("providers sign-in", "Start or resume a user handoff. Prints the private authorization URL and any user code.")]
  public Task<ProviderSignIn> SignIn(Guid id) => providers.BeginSignInAsync(id);

  [Command("providers sign-in-status", "Check a sign-in attempt without revealing the handoff.")]
  public async Task<object> SignInStatus(Guid attemptId, CancellationToken cancellationToken) =>
      Status(await providers.GetSignInAsync(attemptId, cancellationToken));

  [Command("providers sign-in-cancel", "Cancel a sign-in attempt.")]
  public async Task<object> SignInCancel(Guid attemptId) => Status(await providers.CancelSignInAsync(attemptId));

  private static object Status(ProviderSignIn attempt) => new {
    attempt.Id, attempt.ConnectionId, attempt.Status, attempt.ExpiresAt, attempt.Error, attempt.CatalogRefreshFailed
  };

  [Command("providers disconnect", "Clear local credentials and report remote revocation separately.",
      ChangesProfile = true)]
  public Task<ProviderDisconnectResult> Disconnect(Guid id) => providers.DisconnectAsync(id);

  [Command("providers remove", "Delete the connection and credentials locally. Inspect affected choices first.",
      ChangesProfile = true)]
  public Task Remove(Guid id) => providers.RemoveAsync(id);

  [Command("providers models", "List cached models. Offset starts at 0, limit is 1–100.")]
  public Task<object> Models(Guid id, CancellationToken cancellationToken, int offset = 0, int limit = 50) =>
      ModelPage(id, offset, limit, cancellationToken);

  [Command("providers refresh", "Start or join model discovery. Check the operation ID with providers refresh-status, " +
      "then read providers models.")]
  public async Task<object> Refresh(Guid id, CancellationToken cancellationToken) {
    ProviderModelRefreshOperation operation = await providers.StartModelCatalogRefreshAsync(id, cancellationToken);
    return new { operation.OperationId, operation.ConnectionId };
  }

  [Command("providers refresh-status", "Read running, completed or failed without starting work. " +
      "Only the last 64 results from the past 10 minutes are retained.")]
  public Task<ProviderModelRefreshOperation> RefreshStatus(Guid operationId, CancellationToken cancellationToken) =>
      providers.GetModelCatalogRefreshStatusAsync(operationId, cancellationToken);

  private async Task<object> ModelPage(Guid id, int offset, int limit, CancellationToken cancellationToken) {
    if (offset < 0 || limit is < 1 or > 100)
      throw new CliException("Use a nonnegative offset and a limit of 1–100.");
    ProviderConnection connection = await providers.GetAsync(id, cancellationToken);
    ProviderModelCatalog catalog = await providers.GetModelCatalogAsync(id, cancellationToken);
    return new {
      catalog.ConnectionId, catalog.RefreshedAt, offset, total = catalog.Models.Count,
      models = catalog.Models.Skip(offset).Take(limit).Select(model => new {
        model.Id, model.Name, model.ContextWindow, model.MaxOutputTokens, model.ReasoningEfforts,
        model.SupportsImages, model.ImagesProhibited, selectable = model.CanSelect(connection)
      })
    };
  }

  [Command("providers suggestions", "Suggest models from the cached catalog for empty buckets.")]
  public Task<BucketSuggestions> Suggestions(Guid id, CancellationToken cancellationToken) =>
      providers.GetBucketSuggestionsAsync(id, preferences, cancellationToken);

  [Command("providers confirm", "Apply exact suggestions JSON from stdin: {connection, assignments: [{bucket, modelId}]}.",
      ChangesProfile = true)]
  public async Task Confirm(Guid id, JsonInput<BucketSuggestions> input, CancellationToken cancellationToken) {
    if (!await providers.ConfirmBucketSuggestionsAsync(id, input.Value, preferences, cancellationToken))
      throw new CliException("Suggestions changed. Review providers suggestions again.");
  }

  [Command("providers go-usage", "Fetch current OpenCode Go subscription usage and reset times.")]
  public Task<OpenCodeGoUsage> GoUsage(Guid id, CancellationToken cancellationToken) =>
      providers.GetOpenCodeGoUsageAsync(id, cancellationToken);

  [Command("providers test", "Send one live model request. May spend tokens; does not verify tool use.")]
  public async Task<object> Test(Guid id, string modelId, CancellationToken cancellationToken) {
    ProviderModelTestResult result = await providers.TestModelAsync(id, modelId, cancellationToken);
    return new { result.ConnectionId, result.ModelId, result.Usage };
  }
}
