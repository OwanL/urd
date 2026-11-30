using System.Text.Json;
using Urd.Core.Preferences;

namespace Urd.Core.Providers;

internal static class OllamaModelMetadata {
  private const string CompatiblePath = "/v1";
  private const int DefaultPort = 11434;
  private const int MaximumTagsBytes = 2 * 1024 * 1024;
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

  internal static async Task<ProviderModel[]> EnrichAsync(HttpClient client, ProviderConnection connection,
      ProviderModel[] models, CancellationToken cancellationToken) {
    Uri endpoint = connection.Endpoint;
    if (!SupportsNativeTags(connection) || models.Length == 0 ||
        endpoint.Port != DefaultPort && !models.Any(model => HasCloudSuffix(model.Id)))
      return models;

    // This is optional metadata from the configured server, not a request to the reported remote host.
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(Timeout);
    try {
      var tags = new UriBuilder(endpoint) {
        Path = string.Concat(endpoint.AbsolutePath.AsSpan().TrimEnd('/')[..^CompatiblePath.Length], "/api/tags")
      };
      using HttpResponseMessage response = await client.GetAsync(tags.Uri, HttpCompletionOption.ResponseHeadersRead,
          deadline.Token).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode) return models;
      await response.Content.LoadIntoBufferAsync(MaximumTagsBytes, deadline.Token).ConfigureAwait(false);
      await using Stream content = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
      using var document = await JsonDocument.ParseAsync(content, cancellationToken: deadline.Token).ConfigureAwait(false);
      var remoteModels = ReadRemoteModels(document.RootElement);
      for (int i = 0; i < models.Length; i++) {
        if (remoteModels.TryGetValue(models[i].Id, out string? remoteModel) && remoteModel is not null)
          models[i] = models[i] with { OllamaRemoteModel = remoteModel };
      }
    } catch (Exception failure) when (failure is HttpRequestException or IOException or JsonException or
        InvalidOperationException or OperationCanceledException) {
      cancellationToken.ThrowIfCancellationRequested();
      // A missing or unavailable native API must not prevent normal model discovery.
    }
    return models;
  }

  private static Dictionary<string, string?> ReadRemoteModels(JsonElement envelope) {
    var result = new Dictionary<string, string?>(StringComparer.Ordinal);
    if (envelope.ValueKind != JsonValueKind.Object || !envelope.TryGetProperty("models", out JsonElement models) ||
        models.ValueKind != JsonValueKind.Array) return result;
    foreach (JsonElement model in models.EnumerateArray()) {
      string? name = Text(model, "name");
      if (name is null || !ModelChoice.IsValidModelId(name)) continue;
      string? remote = Text(model, "remote_model");
      if (!ModelChoice.IsValidModelId(remote) || !IsOllamaCloud(Text(model, "remote_host"))) remote = null;
      if (!result.TryAdd(name, remote) && result[name] != remote) result[name] = null;
    }
    return result;
  }

  private static string? Text(JsonElement model, string name) =>
      model.ValueKind == JsonValueKind.Object && model.TryGetProperty(name, out JsonElement value) &&
      value.ValueKind == JsonValueKind.String ? value.GetString() : null;

  private static bool IsOllamaCloud(string? host) => Uri.TryCreate(host, UriKind.Absolute, out Uri? uri) &&
      uri is { Scheme: "https", Host: "ollama.com", IsDefaultPort: true, AbsolutePath: "/", UserInfo.Length: 0,
          Query.Length: 0, Fragment.Length: 0 };

  internal static bool HasCloudSuffix(string model) => model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) ||
      model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase);

  internal static bool UsesDefaultEndpoint(ProviderConnection connection) =>
      SupportsNativeTags(connection) && connection.Endpoint.Port == DefaultPort;

  private static bool SupportsNativeTags(ProviderConnection connection) => connection.Route == ProviderRoute.Custom &&
      connection.Api == LlmApi.OpenAIChatCompletions && connection.Endpoint.IsAbsoluteUri &&
      connection.Endpoint.AbsolutePath.AsSpan().TrimEnd('/').EndsWith(CompatiblePath, StringComparison.Ordinal);
}
