using Microsoft.Extensions.AI;

namespace Urd.Core.Providers;

public enum ProviderResponseWarningLocation {
  ChatChoiceDelta,
  ChatToolCall,
  ChatToolCallFunction,
  ResponsesOutputTextAnnotation,
  AnthropicContentBlock,
  AnthropicContentBlockDelta
}

public sealed record ProviderResponseWarning(LlmApi Api, ProviderResponseWarningLocation Location) {
  internal const string PropertyName = "urd.provider.response-warning";

  internal static ProviderResponseWarning? GetWarning(ChatResponseUpdate update) =>
      update.AdditionalProperties?.TryGetValue(PropertyName, out object? value) == true ? value as ProviderResponseWarning : null;
}
