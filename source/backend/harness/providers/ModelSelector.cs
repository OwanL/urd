using Urd.Core.Preferences;

namespace Urd.Core.Providers;

// Resolves auxiliary choices and saved bucket assignments.
public sealed class ModelSelector {
  private readonly ProviderManager providers;

  public ModelSelector(ProviderManager providers) {
    ArgumentNullException.ThrowIfNull(providers);
    this.providers = providers;
  }

  public async Task<LlmSelection> ResolveAsync(
      AuxiliaryModelPurpose purpose, UserPreferences preferences, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(preferences);
    ModelChoice choice = preferences.ModelChoices.ChoiceFor(purpose);
    choice.Validate();

    return choice.ConfiguredModel() is { } configured
        ? await ResolveConfiguredAsync(configured, cancellationToken)
        : await ResolveAsync(choice.Bucket!.Value, preferences, cancellationToken);
  }

  public async Task<LlmSelection> ResolveAsync(
      string bucket, UserPreferences preferences, CancellationToken cancellationToken = default) =>
      await ResolveAsync(ParseBucket(bucket), preferences, cancellationToken);

  public Task<LlmSelection> ResolveAsync(
      ModelBucket bucket, UserPreferences preferences, CancellationToken cancellationToken = default) =>
      ResolveBucketAsync(bucket, preferences, null, false, cancellationToken);

  internal Task<LlmSelection> ResolveAsync(ModelBucket bucket, UserPreferences preferences,
      IReadOnlyList<Guid>? connectionIds, CancellationToken cancellationToken) =>
      ResolveBucketAsync(bucket, preferences, connectionIds, false, cancellationToken);

  public async Task<LlmSelection> ResolveSubagentAsync(string bucket, UserPreferences preferences,
      IReadOnlyList<Guid>? connectionIds, CancellationToken cancellationToken = default) =>
      await ResolveSubagentAsync(ParseBucket(bucket), preferences, connectionIds, cancellationToken);

  internal Task<LlmSelection> ResolveSubagentAsync(ModelBucket bucket, UserPreferences preferences,
      IReadOnlyList<Guid>? connectionIds, CancellationToken cancellationToken) =>
      ResolveBucketAsync(bucket, preferences, connectionIds, true, cancellationToken);

  internal Task<bool> HasSubagentProvidersAsync(IReadOnlyList<Guid>? connectionIds,
      CancellationToken cancellationToken = default) => providers.HasSelectedProvidersAsync(connectionIds, cancellationToken);

  private async Task<LlmSelection> ResolveBucketAsync(ModelBucket bucket, UserPreferences preferences,
      IReadOnlyList<Guid>? connectionIds, bool subagent, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(preferences);
    IReadOnlyList<ConfiguredModel> assignments = preferences.ModelChoices.ModelsFor(bucket);
    if (assignments.Count == 0)
      throw new AuxiliaryModelUnavailableException(subagent
          ? $"No model is configured for the {BucketName(bucket)} bucket. Assign a model in Settings → Model buckets."
          : $"No model is configured for the {BucketName(bucket)} bucket.");

    LlmSelection[] candidates = await providers.ListAssignedSelectionsAsync(assignments, connectionIds, cancellationToken);

    if (candidates.Length == 0) {
      string name = BucketName(bucket);
      throw new AuxiliaryModelUnavailableException(subagent
          ? $"No assigned {name} model is available from an enabled provider. Check Settings → Model buckets and refresh the provider catalog."
          : $"No model is available for the {name} bucket.");
    }

    LlmSelection chosen = candidates[Random.Shared.Next(candidates.Length)];
    if (!subagent || !providers.IsInferenceDown(chosen.Connection.Id))
      return chosen;

    Random.Shared.Shuffle(candidates);
    return candidates.FirstOrDefault(candidate => candidate.Connection.Id != chosen.Connection.Id
        && !providers.IsInferenceDown(candidate.Connection.Id)) ?? chosen;
  }

  internal async Task<IReadOnlyList<LlmSelection>> ListBucketSelectionsAsync(ModelBucket bucket,
      UserPreferences preferences, IReadOnlyList<Guid>? connectionIds, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(preferences);
    IReadOnlyList<ConfiguredModel> assignments = preferences.ModelChoices.ModelsFor(bucket);
    LlmSelection[] selections = await providers.ListAssignedSelectionsAsync(assignments, connectionIds, cancellationToken);
    Random.Shared.Shuffle(selections);
    return selections;
  }

  private async Task<LlmSelection> ResolveConfiguredAsync(ConfiguredModel configured, CancellationToken cancellationToken) {
    LlmSelection[] selections = await providers.ListAssignedSelectionsAsync([configured], null, cancellationToken);
    return selections.SingleOrDefault() ?? throw new AuxiliaryModelUnavailableException(
        "The configured model is unavailable. Reconnect its provider, refresh the catalog, or select a different model.");
  }

  internal static ModelBucket ParseBucket(string bucket) => bucket switch {
    "small" => ModelBucket.Small,
    "medium" => ModelBucket.Medium,
    "large" => ModelBucket.Large,
    _ => throw new ArgumentException($"Unknown model bucket '{bucket}'. Expected small, medium, or large.", nameof(bucket))
  };

  private static string BucketName(ModelBucket bucket) => bucket.ToString().ToLowerInvariant();
}
