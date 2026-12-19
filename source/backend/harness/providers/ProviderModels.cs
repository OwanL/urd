using System.Text.Json.Serialization;

namespace Urd.Core.Providers;

// Provider-supplied catalog metadata, enriched with reference model information on reads.
public sealed record ProviderModel(string Id, string Name, int? ContextWindow = null,
    LlmApi? Api = null, int? MaxOutputTokens = null, IReadOnlyList<string>? ReasoningEfforts = null,
    ProviderModelPrice? Price = null, ModelFamily? Family = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OllamaRemoteModel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReleaseDate = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelSeries = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CanonicalModelId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SupportsImages = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SupportsAdaptiveThinking = null) {
  // Only the account listing can prohibit images. Reference hints are user-overridable.
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
  public bool ImagesProhibited { get; init; }

  internal bool CanSelect(ProviderConnection connection) =>
      connection.Route != ProviderRoute.GitHubCopilot || Api is { } api && Enum.IsDefined(api);
}

// Reference API rates per million tokens, not a statement of subscription billing.
public sealed record ProviderModelPrice(decimal? InputPerMillion, decimal? OutputPerMillion,
    string Source, DateTimeOffset CapturedAt, decimal? CachedInputPerMillion = null);

// The last successfully fetched catalog; a null timestamp means it has never been fetched.
public sealed record ProviderModelCatalog(
    Guid ConnectionId, DateTimeOffset? RefreshedAt, IReadOnlyList<ProviderModel> Models,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ReferenceCapturedAt = null) {
  internal string? OllamaRemoteModelFor(string modelId) => Models.FirstOrDefault(model => model.Id == modelId)?.OllamaRemoteModel;
}

// The completed one-request diagnostic, not a saved agent conversation.
public sealed record ProviderModelTestResult(
    Guid ConnectionId, string ModelId, string Text, bool Truncated, ProviderUsage? Usage);

// Missing usage values remain unknown rather than being reported as zero.
public sealed record ProviderUsage(
    long? InputTokens, long? OutputTokens, long? TotalTokens, long? CachedInputTokens);
