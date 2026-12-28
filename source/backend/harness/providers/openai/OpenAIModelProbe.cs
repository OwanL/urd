using System.Buffers;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using OpenAI;
using OpenAI.Models;
using Urd.Core.Preferences;
using Urd.Core.Usage;

#pragma warning disable OPENAI001 // The pinned SDK's model client.

namespace Urd.Core.Providers;

// Catalog discovery only. Model tests use the same streaming path as conversations.
internal sealed class OpenAIModelProbe(HttpClient httpClient) {
  private const int MaximumCatalogBytes = 8 * 1024 * 1024;
  private const int MaximumCatalogRows = 16_384;

  internal async Task<IReadOnlyList<ProviderModel>> GetModelsAsync(ProviderConnection connection,
      ProviderCredentials? credentials, CancellationToken ct) {
    try {
      ct.ThrowIfCancellationRequested();
      var client = new OpenAIModelClient(ProviderSdkAuthentication.Create(connection, credentials), Options(connection));
      var options = new RequestOptions { CancellationToken = ct, BufferResponse = false };
      if (connection.IsOpenCodeGo)
        options.AddPolicy(new OpenCodeGoRequest(credentials?.OpenCodeOrgId), PipelinePosition.BeforeTransport);
      else if (connection.IsOpenRouter)
        options.AddPolicy(new OpenRouterUserModelsPolicy(), PipelinePosition.BeforeTransport);
      var result = await client.GetModelsAsync(options).ConfigureAwait(false);
      using var response = result.GetRawResponse();
      using var document = await ReadCatalogAsync(response.ContentStream, ct).ConfigureAwait(false);
      if (connection.Route == ProviderRoute.ChatGpt)
        return ReadPlanModels(document.RootElement, connection);

      ProviderModel[] discovered = ReadModels(document.RootElement, connection);
      if (connection.IsOpenRouter || connection.IsOpenCodeGo) return discovered;
      return await OllamaModelMetadata.EnrichAsync(httpClient, connection, discovered, ct).ConfigureAwait(false);
    } catch (Exception error) when (CanClassify(error, ct)) {
      ct.ThrowIfCancellationRequested();
      throw ProviderOperationException.FromProviderError(error, discovery: true, credentials: credentials);
    }
  }

  private static async Task<JsonDocument> ReadCatalogAsync(Stream? stream, CancellationToken ct) {
    if (stream is null) throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);
    var buffer = new ArrayBufferWriter<byte>(16 * 1024);
    while (buffer.WrittenCount < MaximumCatalogBytes) {
      Memory<byte> remaining = buffer.GetMemory();
      int count = Math.Min(remaining.Length, MaximumCatalogBytes - buffer.WrittenCount);
      int read = await stream.ReadAsync(remaining[..count], ct).ConfigureAwait(false);
      if (read == 0) break;
      buffer.Advance(read);
    }
    // Probe EOF without growing the full catalog buffer again.
    if (buffer.WrittenCount == MaximumCatalogBytes && await stream.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
      throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);
    return JsonDocument.Parse(buffer.WrittenMemory, new JsonDocumentOptions { AllowDuplicateProperties = false });
  }

  private OpenAIClientOptions Options(ProviderConnection connection) => new() {
    Endpoint = connection.IsOpenCodeGo ? OpenCodeGoRequest.AccountEndpoint : connection.Endpoint,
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

  private static ProviderModel[] ReadModels(JsonElement envelope, ProviderConnection connection) {
    JsonElement data = RequireArray(envelope, "data");
    if ((connection.IsOpenRouter || connection.IsOpenCodeGo) && Property(Property(envelope, "links"), "next").ValueKind
        is not (JsonValueKind.Null or JsonValueKind.Undefined))
      throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);

    var models = new List<ProviderModel>(data.GetArrayLength());
    var ids = new HashSet<string>(StringComparer.Ordinal);
    foreach (JsonElement row in data.EnumerateArray()) {
      string id = Required(row.GetProperty("id").GetString());
      if (!ids.Add(id)) throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);
      if (ReadModel(connection, row, id) is { } model) models.Add(model);
    }
    return models.ToArray();
  }

  private static ProviderModel? ReadModel(ProviderConnection connection, JsonElement row, string id) {
    if (connection.IsOpenCodeGo) return ReadOpenCodeGoModel(row, id);
    bool llamaCpp = connection.Route == ProviderRoute.Custom && connection.Api == LlmApi.OpenAIChatCompletions &&
        Property(row, "owned_by") is { ValueKind: JsonValueKind.String } owner && owner.ValueEquals("llamacpp");
    if (!connection.IsOpenRouter && !llamaCpp)
      return new(id, id, ModelContextWindows.Resolve(connection, id, row));

    JsonElement architecture = Property(row, "architecture");
    if (Lists(architecture, "output_modalities", "text") == false ||
        Lists(architecture, "input_modalities", "text") == false) return null;
    bool? images = Lists(architecture, "input_modalities", "image");
    if (!connection.IsOpenRouter) {
      // n_ctx_train describes training, not this server's runtime window.
      int? runtime = PositiveInteger(Property(row, "meta"), "n_ctx");
      return new(id, id, runtime ?? ModelContextWindows.ReadReported(row), SupportsImages: images);
    }

    if (Lists(row, "endpoints", "/api/v1/chat/completions") == false) return null;
    JsonElement top = Property(row, "top_provider");
    int? context = PositiveInteger(row, "context_length");
    if (PositiveInteger(top, "context_length") is { } routeLimit)
      context = Math.Min(context ?? routeLimit, routeLimit);
    JsonElement name = Property(row, "name");
    string? display = name.ValueKind == JsonValueKind.String ? name.GetString() : null;
    return new(id, ModelChoice.IsValidModelId(display) ? display! : id, context,
        MaxOutputTokens: PositiveInteger(top, "max_completion_tokens"), SupportsImages: images);
  }

  private static ProviderModel? ReadOpenCodeGoModel(JsonElement row, string id) {
    // An ID-only fallback catalog cannot distinguish chat from decisions and embeddings.
    JsonElement type = Property(row, "type");
    if (type.ValueKind != JsonValueKind.String) throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);
    // Go translates every chat model, including models whose native API isn't Chat Completions.
    if (!type.ValueEquals("chat")) return null;
    JsonElement capabilities = Property(row, "capabilities");
    JsonElement limits = Property(row, "limit");
    JsonElement reasoning = Property(capabilities, "reasoning");
    JsonElement levels = Property(reasoning, "effort");
    string[] efforts = levels.ValueKind == JsonValueKind.Array && Property(reasoning, "supported").ValueKind != JsonValueKind.False
        ? levels.EnumerateArray().Where(level => level.ValueKind == JsonValueKind.String)
            .Select(level => level.GetString()!).Where(ModelReasoning.IsKnownWireEffort).Distinct().ToArray() : [];
    string? name = Property(row, "name") is { ValueKind: JsonValueKind.String } display ? display.GetString() : null;
    string? canonical = Property(row, "canonical_id") is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    ModelCatalogMetadata metadata = ModelsDevPriceSource.ReadMetadata("opencode-go", id,
        ModelPriceSnapshot.ValidCanonicalId(canonical) ? canonical : null, row);
    return new(id, ModelChoice.IsValidModelId(name) ? name! : id, PositiveInteger(limits, "context"),
        MaxOutputTokens: PositiveInteger(limits, "output"), ReasoningEfforts: efforts, SupportsImages: metadata.SupportsImages,
        ReleaseDate: metadata.ReleaseDate, ModelSeries: metadata.ModelSeries, CanonicalModelId: metadata.CanonicalModelId);
  }

  private static bool? Lists(JsonElement model, string property, string expected) {
    JsonElement values = Property(model, property);
    if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0) return null;
    bool found = false;
    foreach (JsonElement value in values.EnumerateArray()) {
      if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())) return null;
      found |= value.ValueEquals(expected);
    }
    return found;
  }

  private static JsonElement Property(JsonElement row, string name) =>
      row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out JsonElement value) ? value : default;

  private static int? PositiveInteger(JsonElement row, string name) =>
      Property(row, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out int value) && value > 0
          ? value : null;

  private static JsonElement RequireArray(JsonElement envelope, string name) {
    if (!envelope.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array ||
        array.GetArrayLength() > MaximumCatalogRows)
      throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);
    return array;
  }

  private static string Required(string? value) => ModelChoice.IsValidModelId(value) ? value! :
      throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse);

  private static bool CanClassify(Exception error, CancellationToken ct) => error is not ProviderOperationException &&
      !(error is OperationCanceledException && ct.IsCancellationRequested) &&
      error is ClientResultException or HttpRequestException or IOException or OperationCanceledException or
          JsonException or FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException;
}

#pragma warning restore OPENAI001
