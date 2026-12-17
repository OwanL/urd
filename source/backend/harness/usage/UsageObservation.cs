using System.Diagnostics;
using Microsoft.Extensions.AI;
using Urd.Core.Providers;
using Urd.Core.Storage;

namespace Urd.Core.Usage;

// One model exchange. Progress replaces its own amount; final usage never adds a second charge.
internal sealed class UsageObservation {
  private readonly UsageStorage storage;
  private readonly ProviderConnection connection;
  private readonly ModelPriceCatalog? prices;
  private readonly PromptCacheCapture? promptCache;
  private readonly ProviderModelCatalog? catalog;
  private readonly string requestedModel;
  private readonly string? requestedRemoteModel;
  private readonly UsageTokenCounter counter;
  private readonly long? estimatedInput;
  private readonly Stopwatch checkpoint = Stopwatch.StartNew();
  private UsageRequest request;
  private UsageDetails? reported;
  private string? reportedModel;
  private bool finished, responseObserved, terminalObserved, modelChanged, usesRequestedModelRate;
  private int usageReports;
  private bool? finalReport;

  internal UsageObservation(UsageStorage storage, ProviderConnection connection, string model,
      UsageContext context, IReadOnlyList<ChatMessage> messages, ChatOptions options, ModelPriceCatalog? prices,
      PromptCacheCapture? promptCache = null, ProviderModelCatalog? catalog = null) {
    this.storage = storage;
    this.connection = connection;
    this.prices = prices;
    this.promptCache = promptCache;
    ArgumentException.ThrowIfNullOrWhiteSpace(model);
    this.catalog = connection is { Route: ProviderRoute.Custom, Api: LlmApi.OpenAIChatCompletions } ? catalog : null;
    requestedModel = model;
    requestedRemoteModel = this.catalog?.OllamaRemoteModelFor(model);
    ArgumentNullException.ThrowIfNull(context);
    ArgumentException.ThrowIfNullOrWhiteSpace(context.Purpose);
    counter = new(model, approximateVisibleOutput: connection.Api == LlmApi.AnthropicMessages);
    estimatedInput = counter.CountInput(messages, options);
    DateTimeOffset now = DateTimeOffset.UtcNow;
    request = new(Guid.NewGuid(), context.SessionId, connection.Name, model, context.Purpose, now, null,
        null, true, "Live usage is provisional.", null, FindRates(model),
        connection.Id, context.ExecutionId);
    request = Snapshot(final: false, out _);
    storage.Begin(request);
  }

  internal Guid Id => request.Id;

  internal void Append(ChatResponseUpdate update) {
    if (finished) throw new InvalidOperationException("Usage is already settled.");
    if (!string.IsNullOrWhiteSpace(update.ModelId)) {
      modelChanged |= reportedModel is not null && reportedModel != update.ModelId;
      reportedModel = update.ModelId;
      if (update.ModelId != request.Model)
        request = request with { Model = update.ModelId, Rates = FindRates(update.ModelId) };
    }
    terminalObserved |= update.FinishReason is not null;
    responseObserved |= terminalObserved
        || update.Contents.Any(content => content is TextContent or TextReasoningContent or FunctionCallContent);
    counter.Append(update);
    UsageReport? report = UsageReport.Read(update);
    bool checkpointReport = false;
    foreach (UsageDetails details in update.Contents.OfType<UsageContent>().Select(usage => usage.Details)) {
      checkpointReport |= usageReports == 0 || report?.IsFinal == true;
      usageReports++;
      finalReport = report?.IsFinal;
      if (reported is null || report?.IsSnapshot == true) reported = new();
      reported.Add(details);
    }
    // A provider may attach cumulative usage to every token. Only the first and final reports bypass the throttle.
    if (checkpoint.ElapsedMilliseconds >= 250 || checkpointReport) {
      request = Snapshot(final: false, out _);
      storage.Update(request);
      checkpoint.Restart();
    }
  }

  internal void Finish(bool streamEnded = false) {
    if (finished) return;
    finalReport ??= streamEnded && terminalObserved;
    request = Snapshot(final: true, out bool completeReportedUsage) with { FinishedAt = DateTimeOffset.UtcNow };
    storage.Update(request);
    finished = true;
    // The full-replay routes report one terminal usage snapshot, not deltas to sum for eligibility.
    promptCache?.Complete(reported?.InputTokenCount, request.Tokens?.CachedInputTokens,
        successful: streamEnded && terminalObserved && usageReports == 1 && completeReportedUsage && !modelChanged,
        reportedModel);
  }

  private UsageRates? FindRates(string model, bool allowRefresh = true) {
    // The stream may report the cloud target instead of the requested Ollama alias.
    string? remote = model == requestedModel || model == requestedRemoteModel
        ? requestedRemoteModel : catalog?.OllamaRemoteModelFor(model);
    return prices?.FindRates(connection, model, out usesRequestedModelRate, allowRefresh, remoteModel: remote,
        requestedModel: requestedModel);
  }

  private UsageRequest Snapshot(bool final, out bool hasCompleteReportedUsage) {
    // A catalog may have arrived since the attempt began. Never wait or replace a pinned quote.
    if (request.Rates is null && prices is not null && FindRates(request.Model, allowRefresh: false) is { } rates)
      request = request with { Rates = rates };
    long? cached = reported?.CachedInputTokenCount;
    long? write30 = Additional("cache_write_30m_tokens");
    long? write12 = Additional("cache_write_12h_tokens");
    long? defaultAnthropicWrite = connection.Api == LlmApi.AnthropicMessages ? null : 0;
    long? write5m = Additional("cache_write_5m_tokens") ?? defaultAnthropicWrite;
    long? write1h = Additional("cache_write_1h_tokens") ?? defaultAnthropicWrite;
    long? reportedInput = reported?.InputTokenCount;
    bool invalidCached = Additional(ProviderTokenUsage.InvalidCachedInput) is > 0 || cached < 0 || cached > reportedInput;
    bool invalidWrites = Additional(ProviderTokenUsage.InvalidCacheWrites) is > 0 ||
        write30 < 0 || write12 < 0 || write5m < 0 || write1h < 0 ||
        (decimal)(write30 ?? 0) + (write12 ?? 0) + (write5m ?? 0) + (write1h ?? 0) +
        (invalidCached ? 0 : cached ?? 0) > reportedInput;
    long? reportedOutput = reported?.OutputTokenCount;
    long? output = reportedOutput;
    if ((output is null || finalReport != true) && counter.OutputTokens is long visible && (output is null || visible > output))
      output = visible;
    long? total = reported?.TotalTokenCount;
    long? reasoning = reported?.ReasoningTokenCount;
    bool invalidTotal = total < 0 || (total is long sum && reportedInput is long input && reportedOutput is long completion &&
        (decimal)input + completion != sum);
    bool invalidReasoning = reasoning < 0 || reasoning > reportedOutput;
    bool invalidUsage = invalidTotal || invalidReasoning || reportedInput < 0 || reportedOutput < 0;
    var tokens = new UsageTokens(reportedInput ?? estimatedInput, output, invalidCached ? null : cached,
        invalidWrites ? null : write30, invalidWrites ? null : write12,
        invalidReasoning ? null : reasoning, invalidTotal || output != reportedOutput ? null : total,
        CacheWrite5mTokens: invalidWrites ? null : write5m, CacheWrite1hTokens: invalidWrites ? null : write1h);
    hasCompleteReportedUsage = finalReport == true && !invalidUsage && reportedInput is not null && reportedOutput is not null &&
        tokens.CachedInputTokens is >= 0 && tokens.CacheWrite30mTokens is >= 0 && tokens.CacheWrite12hTokens is >= 0 &&
        tokens.CacheWrite5mTokens is >= 0 && tokens.CacheWrite1hTokens is >= 0;
    // Quote missing cache decisions provisionally, but never persist an unknown quantity as zero.
    UsageTokens quote = tokens with {
      CachedInputTokens = tokens.CachedInputTokens ?? 0,
      CacheWrite30mTokens = tokens.CacheWrite30mTokens ?? 0,
      CacheWrite12hTokens = tokens.CacheWrite12hTokens ?? 0,
      CacheWrite5mTokens = tokens.CacheWrite5mTokens ?? 0,
      CacheWrite1hTokens = tokens.CacheWrite1hTokens ?? 0
    };
    bool hasUnsupportedPricingTokens = Additional("unsupported_pricing_tokens") is > 0;
    bool noEvidence = final && reported is null && !responseObserved;
    long? nanoDollars = hasUnsupportedPricingTokens || invalidCached || invalidWrites || invalidUsage || noEvidence
        ? null : UsagePricing.NanoDollars(request.Rates, quote);
    string? problem = ExplainProblem(final, hasCompleteReportedUsage, hasUnsupportedPricingTokens, nanoDollars);
    return request with {
      Tokens = tokens,
      CostUsd = nanoDollars / 1_000_000_000m,
      IsEstimate = !final || !hasCompleteReportedUsage || usesRequestedModelRate,
      HasMeasuredCacheInput = final && reportedInput > 0 && tokens.CachedInputTokens is >= 0,
      Problem = problem
    };
  }

  private string? ExplainProblem(bool final, bool hasCompleteReportedUsage, bool hasUnsupportedPricingTokens, long? nanoDollars) {
    if (request.Rates is null) return "No catalog rate for this model.";
    if (hasUnsupportedPricingTokens) return "Usage includes unsupported pricing dimensions.";
    if (nanoDollars is null) return "Usage quantities or applicable rates are incomplete or invalid.";
    if (usesRequestedModelRate && final) return hasCompleteReportedUsage
        ? $"Estimated using the requested model's rate ({requestedModel})."
        : $"Estimated using the requested model's rate ({requestedModel}) and incomplete provider usage.";
    if (hasCompleteReportedUsage) return null;
    return final ? "Provider did not report complete final usage."
        : "Live estimate; cache, framing and hidden output usage are not yet confirmed.";
  }

  private long? Additional(string name) => reported?.AdditionalCounts is { } counts
      && counts.TryGetValue(name, out long count) ? count : null;
}
