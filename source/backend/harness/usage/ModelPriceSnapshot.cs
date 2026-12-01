using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Urd.Core.Providers;

namespace Urd.Core.Usage;

internal sealed class ModelPriceSnapshot {
  internal const string OllamaAliasScope = "ollama-alias";

  private readonly FrozenDictionary<string, UsageRates> rates;
  private readonly FrozenDictionary<(string Scope, string Label), string?> exact;
  private readonly FrozenDictionary<(string Scope, string Label), string?> normalized;

  internal ModelPriceSnapshot(ModelPriceData data, IReadOnlyList<UsageRates>? corrections = null) {
    if (data.Version != ModelPriceData.CurrentVersion || data.CapturedAt == default ||
        data.Rates is not { Length: > 0 } || data.Aliases is not { Length: > 0 })
      throw new InvalidDataException("Invalid model price catalog.");

    var byModel = new Dictionary<string, UsageRates>(StringComparer.Ordinal);
    foreach (UsageRates rate in data.Rates) {
      if (rate is null || !ValidCanonicalId(rate.Model) || !UsagePricing.IsValid(rate) ||
          rate.CapturedAt != data.CapturedAt || !byModel.TryAdd(rate.Model, rate))
        throw new InvalidDataException("Invalid or duplicate model rate.");
    }
    // Keep the feed capture intact. A verified correction supersedes only an older quote for the same model.
    Corrections = corrections ?? [];
    foreach (UsageRates correction in Corrections) {
      if (correction is null || !ValidCanonicalId(correction.Model) || !UsagePricing.IsValid(correction))
        throw new InvalidDataException("Invalid bundled model rate correction.");
      if (correction.CapturedAt > data.CapturedAt && byModel.ContainsKey(correction.Model))
        byModel[correction.Model] = correction;
    }

    var exactMatches = new Dictionary<(string, string), string?>();
    var normalizedMatches = new Dictionary<(string, string), string?>();
    foreach (ModelPriceAlias alias in data.Aliases) {
      if (alias is null || alias.Scope is null ||
          alias.Scope.Length > 0 && !HasProviderScope(alias.Scope) && alias.Scope != OllamaAliasScope ||
          !ValidLabel(alias.Label) || !ValidCanonicalId(alias.Model))
        throw new InvalidDataException("Invalid model price alias.");
      if (alias.Scope == OllamaAliasScope) {
        if (alias.IsId) Add(exactMatches, (alias.Scope, alias.Label.ToLowerInvariant()), alias.Model);
        continue;
      }
      if (alias.IsId) Add(exactMatches, (alias.Scope, alias.Label), alias.Model);
      string key = Normalize(alias.Label);
      if (key.Length > 0) Add(normalizedMatches, (alias.Scope, key), alias.Model);
    }

    AddVerifiedAlias("openai", "gpt-6.2-sol", "openai/gpt-6.2-sol", "6.2sol");
    AddVerifiedAlias("github-copilot", "gpt-6.2-sol", "openai/gpt-6.2-sol", "6.2sol");
    // GitHub lists fast mode as a separate display choice, but it uses the same model.
    AddVerifiedAlias("github-copilot", "claude-opus-4.8", "anthropic/claude-opus-4-8", "Claude Opus 4.8 (fast mode) (preview)");

    void AddVerifiedAlias(string scope, string id, string canonical, string label) {
      if (exactMatches.GetValueOrDefault((scope, id)) == canonical)
        Add(normalizedMatches, (scope, Normalize(label)), canonical);
    }
    Data = data;
    rates = byModel.ToFrozenDictionary(StringComparer.Ordinal);
    exact = exactMatches.ToFrozenDictionary();
    normalized = normalizedMatches.ToFrozenDictionary();
  }

  internal ModelPriceData Data { get; }
  internal IReadOnlyList<UsageRates> Corrections { get; }

  internal UsageRates? FindRates(ProviderConnection connection, string label, string? remoteModel = null) {
    if (!ValidLabel(label)) return null;
    if (remoteModel is not null) return ValidLabel(remoteModel) ? FindOllamaRates(remoteModel, verifiedRemote: true) : null;
    string? scope = ProviderScope(connection);
    if (scope is not null && exact.TryGetValue((scope, label), out string? model))
      return RateFor(model);

    string key = Normalize(label);
    if (exact.TryGetValue(("", label), out model)) return RateFor(model);
    if (scope is not null && normalized.TryGetValue((scope, key), out model))
      return RateFor(model);
    if (normalized.TryGetValue(("", key), out model)) return RateFor(model);

    // OpenAI's model pages list these snapshots. Feed aliases, including ambiguous
    // and unpriced ones, always take precedence.
    string? verifiedId = label switch {
      "gpt-5.4-2026-03-05" => "gpt-5.4", // https://developers.openai.com/api/docs/models/gpt-5.4
      "gpt-4.1-2025-04-14" => "gpt-4.1", // https://developers.openai.com/api/docs/models/gpt-4.1
      _ => null
    };
    if (scope == "openai" && verifiedId is not null &&
        exact.GetValueOrDefault((scope, verifiedId)) == $"openai/{verifiedId}")
      return RateFor($"openai/{verifiedId}");

    if (OllamaModelMetadata.HasCloudSuffix(label) || scope == "ollama-cloud" || OllamaModelMetadata.UsesDefaultEndpoint(connection))
      return FindOllamaRates(label);
    return null;
  }

  private UsageRates? FindOllamaRates(string label, bool verifiedRemote = false) {
    string cloudLabel = verifiedRemote ? label : StripCloudSuffix(label);
    if (FindOllamaLabel(cloudLabel, out string? model)) return RateFor(model);
    int colon = cloudLabel.LastIndexOf(':');
    if (colon > 0 && (IsParameterSize(cloudLabel.AsSpan(colon + 1)) ||
        verifiedRemote && IsDigits(cloudLabel.AsSpan(colon + 1)))) {
      string sizeLabel = string.Concat(cloudLabel.AsSpan(0, colon), "-", cloudLabel.AsSpan(colon + 1));
      if (FindOllamaLabel(sizeLabel, out model)) return RateFor(model);
    }
    return null;
  }

  private bool FindOllamaLabel(string label, out string? model) {
    if (exact.TryGetValue(("ollama-cloud", label), out model)) return true;
    if (exact.TryGetValue(("", label), out model)) return true;
    string key = Normalize(label);
    if (normalized.TryGetValue(("ollama-cloud", key), out model)) return true;
    if (normalized.TryGetValue(("", key), out model)) return true;
    return exact.TryGetValue((OllamaAliasScope, label.ToLowerInvariant()), out model);
  }

  private static bool IsParameterSize(ReadOnlySpan<char> value) => value.Length >= 2 &&
      (value[^1] is 'b' or 'B' or 'm' or 'M') && IsDigits(value[..^1]);

  private static bool IsDigits(ReadOnlySpan<char> value) => !value.IsEmpty && value.IndexOfAnyExceptInRange('0', '9') < 0;

  private static string StripCloudSuffix(string label) => OllamaModelMetadata.HasCloudSuffix(label) ? label[..^6] : label;

  internal static bool IsUsefulCrossProviderId(string id) => id.Any(char.IsAsciiDigit) || id.Contains('/');

  internal static bool HasProviderScope(string provider) => provider is "openai" or "github-copilot" or "ollama-cloud" or "openrouter";

  internal static bool ValidCanonicalId(string? value) => ValidLabel(value) &&
      value.IndexOf('/') is > 0 && value.LastIndexOf('/') < value.Length - 1 &&
      value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':');

  internal static bool ValidLabel([NotNullWhen(true)] string? value) =>
      !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl);

  private static string? ProviderScope(ProviderConnection connection) {
    if (connection.Route == ProviderRoute.GitHubCopilot)
      return "github-copilot";
    Uri endpoint = connection.Endpoint;
    if (endpoint is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } ||
        !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment)) return null;
    return (endpoint.Host, endpoint.AbsolutePath.TrimEnd('/')) switch {
      ("api.openai.com", "/v1") => "openai",
      ("ollama.com", "/v1") => "ollama-cloud",
      ("api.githubcopilot.com", "" or "/v1") => "github-copilot",
      ("openrouter.ai", "/api/v1") => "openrouter",
      _ => null
    };
  }

  private static string Normalize(string label) {
    var result = new StringBuilder(label.Length);
    for (int i = 0; i < label.Length; i++) {
      char c = label[i];
      if (char.IsWhiteSpace(c)) continue;
      // A numeric hyphen, like a decimal point, can delimit a model version.
      if (c == '-') {
        ReadOnlySpan<char> next = label.AsSpan(i + 1).TrimStart();
        if (result.Length == 0 || !char.IsAsciiDigit(result[^1]) || next.IsEmpty || !char.IsAsciiDigit(next[0])) continue;
      }
      result.Append(char.ToLowerInvariant(c));
    }
    return result.ToString();
  }

  private UsageRates? RateFor(string? model) => model is null ? null : rates.GetValueOrDefault(model);

  private static void Add(Dictionary<(string, string), string?> index, (string, string) key, string model) {
    if (!index.TryAdd(key, model) && index[key] != model) index[key] = null;
  }
}

internal sealed record ModelPriceAlias(string Scope, string Label, string Model, bool IsId = false);

internal sealed record ModelPriceData(int Version, DateTimeOffset CapturedAt, UsageRates[] Rates, ModelPriceAlias[] Aliases) {
  // Version 1 snapshots discarded 5-minute and 1-hour cache-write rates.
  internal const int CurrentVersion = 2;
}
