using Microsoft.Extensions.AI;

#pragma warning disable MEAI001 // Map Urd's saved choices onto the pinned MEAI options and native extensions.

namespace Urd.Core.Providers;

internal static class ModelReasoning {
  internal const string Default = "high";
  internal const string NativeEffortProperty = "urd.reasoning.native-effort";
  private const string SelectionError = "Reasoning effort must be none, minimal, low, medium, high, extraHigh or max.";

  // In picker order. Provider values and Urd's saved selection values are separate spellings.
  private static readonly (string Selection, string Wire, ReasoningEffort? Effort)[] choices = [
    ("none", "none", ReasoningEffort.None),
    ("minimal", "minimal", null),
    ("low", "low", ReasoningEffort.Low),
    ("medium", "medium", ReasoningEffort.Medium),
    (Default, "high", ReasoningEffort.High),
    ("extraHigh", "xhigh", ReasoningEffort.ExtraHigh),
    ("max", "max", null)
  ];

  internal static void ValidateSelection(string? selected) {
    if (selected is not null && !choices.Any(choice => choice.Selection == selected))
      throw new ArgumentException(SelectionError, nameof(selected));
  }

  internal static void Apply(ChatOptions options, string? selected) {
    var choice = choices.FirstOrDefault(choice => choice.Selection == selected);
    if (selected is not null && choice.Selection is null)
      throw new ArgumentException(SelectionError, nameof(selected));
    var output = options.Reasoning?.Output;
    options.Reasoning = choice.Effort is null && output is null
        ? null : new ReasoningOptions { Effort = choice.Effort, Output = output };
    bool native = selected is not null && choice.Effort is null;
    if (native || options.AdditionalProperties?.ContainsKey(NativeEffortProperty) == true) {
      options.AdditionalProperties = options.AdditionalProperties is { } properties ? new(properties) : [];
      if (native) options.AdditionalProperties[NativeEffortProperty] = choice.Wire;
      else options.AdditionalProperties.Remove(NativeEffortProperty);
    }
  }

  internal static string? ReadExplicit(ChatOptions options) {
    if (ReadNative(options) is { } native) return native;
    if (options.Reasoning?.Effort is not { } effort) return null;
    return choices.FirstOrDefault(choice => choice.Effort == effort).Selection ?? throw InvalidOptions();
  }

  internal static string? ReadNative(ChatOptions options) {
    if (options.AdditionalProperties?.TryGetValue(NativeEffortProperty, out object? value) != true)
      return null;
    if (options.Reasoning?.Effort is null && value is "max" or "minimal") return (string)value;
    throw InvalidOptions();
  }

  internal static string? Resolve(ProviderConnection connection, ProviderModel? model, string selected) {
    bool copilot = connection.Route == ProviderRoute.GitHubCopilot;
    if (model?.ReasoningEfforts is not { } advertised) {
      if (copilot) return null;
      return selected is "max" or "minimal" ? Default : selected;
    }

    LlmApi? api = copilot ? model.Api : connection.Api;
    string? fallback = null;
    foreach (var choice in choices) {
      if (!CanSend(api, model, choice.Selection) || !advertised.Contains(choice.Wire, StringComparer.Ordinal))
        continue;
      if (choice.Selection == selected) return selected;
      if (fallback is null || choice.Selection == Default) fallback = choice.Selection;
    }
    return fallback;
  }

  internal static string? AnthropicEffort(ProviderModel? model, ChatOptions options) {
    string? selected = ReadExplicit(options);
    if (model is null || selected is null || !CanSend(LlmApi.AnthropicMessages, model, selected))
      return null;
    string wire = choices.First(choice => choice.Selection == selected).Wire;
    return model.ReasoningEfforts?.Contains(wire, StringComparer.Ordinal) == true ? wire : null;
  }

  internal static bool IsKnownWireEffort(string effort) => choices.Any(choice => choice.Wire == effort);

  private static bool CanSend(LlmApi? api, ProviderModel model, string selected) => api switch {
    LlmApi.OpenAIResponses or LlmApi.OpenAIChatCompletions => true,
    LlmApi.AnthropicMessages => model.SupportsAdaptiveThinking == true && selected is not ("none" or "minimal"),
    _ => false
  };

  private static ProviderOperationException InvalidOptions() => new(ProviderFailure.InvalidProviderResponse);
}

#pragma warning restore MEAI001
