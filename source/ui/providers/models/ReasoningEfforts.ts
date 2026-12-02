import type { LlmApi } from "../ProviderConnection.ts";

// The legacy fallback must not offer capabilities that have not been advertised.
export const reasoningEffortOptions = ["none", "low", "medium", "high", "extraHigh"] as const;
const advertisedEffortOptions = [
  "none",
  "minimal",
  "low",
  "medium",
  "high",
  "extraHigh",
  "max",
] as const;
export type ReasoningEffort = (typeof advertisedEffortOptions)[number];

export function advertisedReasoningEfforts(
  advertised: readonly string[],
): readonly ReasoningEffort[] {
  return advertisedEffortOptions.filter((effort) =>
    advertised.includes(effort === "extraHigh" ? "xhigh" : effort),
  );
}

export function copilotReasoningEfforts(
  api: LlmApi | null | undefined,
  advertised: readonly string[] | null | undefined,
  supportsAdaptiveThinking?: boolean | null,
): readonly ReasoningEffort[] {
  if (!advertised?.length) return [];
  if (api === "anthropicMessages") {
    if (!supportsAdaptiveThinking) return [];
    return advertisedReasoningEfforts(advertised).filter(
      (effort) => effort !== "none" && effort !== "minimal",
    );
  }
  if (api !== "openAIResponses" && api !== "openAIChatCompletions") return [];
  return advertisedReasoningEfforts(advertised);
}

export function preferredReasoningEffort(
  supported: readonly ReasoningEffort[] | undefined,
  preferred: string | null | undefined,
): ReasoningEffort {
  // Keep known choices when the picker is hidden, without widening an unknown catalog's options.
  const options: readonly ReasoningEffort[] =
    supported?.length === 0 ? advertisedEffortOptions : (supported ?? reasoningEffortOptions);
  return (
    options.find((effort) => effort === preferred) ??
    (options.includes("high") ? "high" : (options[0] ?? "high"))
  );
}
