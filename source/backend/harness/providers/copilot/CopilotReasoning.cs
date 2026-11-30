using Microsoft.Extensions.AI;

namespace Urd.Core.Providers;

// Catalog values are upstream spellings; selection values use Urd's public spelling.
internal static class CopilotReasoning {
  private static readonly (string Selection, string Upstream, ReasoningEffort Effort)[] choices = [
    ("none", "none", ReasoningEffort.None),
    ("low", "low", ReasoningEffort.Low),
    ("medium", "medium", ReasoningEffort.Medium),
    ("high", "high", ReasoningEffort.High),
    ("extraHigh", "xhigh", ReasoningEffort.ExtraHigh)
  ];

  internal static string? Resolve(ProviderModel model, string? selected) =>
      ResolveChoice(model, selected)?.Selection;

  internal static ReasoningEffort? Resolve(ProviderModel model, ReasoningEffort selected) {
    if (!Enum.IsDefined(selected))
      return selected; // Preserve validation of invalid direct caller input.
    string? name = choices.FirstOrDefault(choice => choice.Effort == selected).Selection;
    return ResolveChoice(model, name)?.Effort;
  }

  private static (string Selection, string Upstream, ReasoningEffort Effort)? ResolveChoice(
      ProviderModel model, string? selected) {
    if (model.Api is not (LlmApi.OpenAIResponses or LlmApi.OpenAIChatCompletions) || model.ReasoningEfforts is null)
      return null;
    (string Selection, string Upstream, ReasoningEffort Effort)? fallback = null;
    foreach (var choice in choices) {
      if (!model.ReasoningEfforts.Contains(choice.Upstream, StringComparer.Ordinal))
        continue;
      if (choice.Selection == selected)
        return choice;
      if (fallback is null || choice.Effort == ReasoningEffort.High)
        fallback = choice;
    }
    return fallback;
  }
}
