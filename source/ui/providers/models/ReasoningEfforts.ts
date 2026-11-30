import type { LlmApi } from "../ProviderConnection.ts";

export const reasoningEffortOptions = ["none", "low", "medium", "high", "extraHigh"] as const;
export type ReasoningEffort = (typeof reasoningEffortOptions)[number];

export function copilotReasoningEfforts(
  api: LlmApi | null | undefined,
  advertised: readonly string[] | null | undefined,
): readonly ReasoningEffort[] {
  if ((api !== "openAIResponses" && api !== "openAIChatCompletions") || !advertised?.length)
    return [];
  return reasoningEffortOptions.filter((effort) =>
    advertised.includes(effort === "extraHigh" ? "xhigh" : effort),
  );
}

export function preferredReasoningEffort(
  options: readonly ReasoningEffort[],
  preferred: string | null | undefined,
): ReasoningEffort | null {
  return (
    options.find((effort) => effort === preferred) ??
    (options.includes("high") ? "high" : (options[0] ?? null))
  );
}
