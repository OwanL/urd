using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using OpenAI;
using OpenAI.Models;

#pragma warning disable OPENAI001 // The pinned SDK's model client.

namespace Urd.Core.Providers;

// Catalog discovery only. Model tests use the same streaming path as conversations.
internal sealed class OpenAIModelProbe(HttpClient httpClient) {
  internal async Task<IReadOnlyList<ProviderModel>> GetModelsAsync(ProviderConnection connection,
      ProviderCredentials? credentials, CancellationToken ct) {
    try {
      ct.ThrowIfCancellationRequested();
      var client = new OpenAIModelClient(ProviderSdkAuthentication.Create(connection, credentials), Options(connection));
      if (connection.Route == ProviderRoute.ChatGpt) {
        var result = await client.GetModelsAsync(new RequestOptions { CancellationToken = ct }).ConfigureAwait(false);
        using var response = result.GetRawResponse();
        using var document = JsonDocument.Parse(response.Content);
        return ReadPlanModels(document.RootElement, connection);
      }

      var models = await client.GetModelsAsync(ct).ConfigureAwait(false);
      using var raw = models.GetRawResponse();
      using var envelope = JsonDocument.Parse(raw.Content);
      Dictionary<string, int> reportedContextWindows = ReadReportedContextWindows(RequireArray(envelope.RootElement, "data"));
      ProviderModel[] discovered = models.Value.Select(model => {
        string id = Required(model?.Id);
        int? reported = reportedContextWindows.TryGetValue(id, out int contextWindow) ? contextWindow : null;
        return new ProviderModel(id, id, ModelContextWindows.Resolve(connection, id, reported));
      }).ToArray();
      return await OllamaModelMetadata.EnrichAsync(httpClient, connection, discovered, ct).ConfigureAwait(false);
    } catch (Exception error) when (CanClassify(error, ct)) {
      ct.ThrowIfCancellationRequested();
      throw ProviderOperationException.FromProviderError(error, discovery: true, credentials: credentials);
    }
  }

  private OpenAIClientOptions Options(ProviderConnection connection) => new() {
    Endpoint = connection.Endpoint,
    Transport = new HttpClientPipelineTransport(httpClient),
    RetryPolicy = new ClientRetryPolicy(0)
  };

  private static ProviderModel[] ReadPlanModels(JsonElement envelope, ProviderConnection connection) =>
      RequireArray(envelope, "models").EnumerateArray()
      .Where(model => model.TryGetProperty("visibility", out var visibility) && visibility.GetString() == "list")
      .Select(model => {
        string id = Required(model.GetProperty("slug").GetString());
        string? name = model.TryGetProperty("display_name", out var display) ? display.GetString() : null;
        return new ProviderModel(id, string.IsNullOrWhiteSpace(name) ? id : name,
            ModelContextWindows.Resolve(connection, id, model), ReasoningEfforts: ReadPlanEfforts(model));
      }).ToArray();

  private static string[]? ReadPlanEfforts(JsonElement model) {
    if (!model.TryGetProperty("supported_reasoning_levels", out var levels) || levels.ValueKind != JsonValueKind.Array)
      return null;
    var efforts = new List<string>();
    foreach (JsonElement item in levels.EnumerateArray()) {
      if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("effort", out var value) &&
          value.ValueKind == JsonValueKind.String && value.GetString() is { } effort &&
          ModelReasoning.IsKnownWireEffort(effort) && !efforts.Contains(effort))
        efforts.Add(effort);
    }
    return efforts.ToArray();
  }

  private static Dictionary<string, int> ReadReportedContextWindows(JsonElement models) {
    var contextWindows = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (JsonElement model in models.EnumerateArray()) {
      if (!model.TryGetProperty("id", out JsonElement id) || id.ValueKind != JsonValueKind.String ||
          string.IsNullOrWhiteSpace(id.GetString()) || ModelContextWindows.ReadReported(model) is not { } contextWindow)
        continue;

      contextWindows[id.GetString()!] = contextWindow;
    }
    return contextWindows;
  }

  private static JsonElement RequireArray(JsonElement envelope, string name) {
    if (!envelope.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
      throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);
    return array;
  }

  private static string Required(string? value) => !string.IsNullOrWhiteSpace(value) ? value :
      throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);

  private static bool CanClassify(Exception error, CancellationToken ct) => error is not ProviderOperationException &&
      !(error is OperationCanceledException && ct.IsCancellationRequested) &&
      error is ClientResultException or HttpRequestException or IOException or OperationCanceledException or
          JsonException or FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException;
}

#pragma warning restore OPENAI001
