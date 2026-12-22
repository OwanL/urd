import { sameContextModel, type LlmSelection } from "../../providers/LlmSelection.ts";
import type { ModelOption } from "../../providers/models/ModelOptions.ts";
import {
  preferredReasoningEffort,
  reasoningEffortOptions,
  type ReasoningEffort,
} from "../../providers/models/ReasoningEfforts.ts";

export interface ComposerModelPresentation {
  modelKey: string | null;
  modelLabel: string;
  reasoningEffort: ReasoningEffort;
  reasoningOptions: readonly ReasoningEffort[];
}

export function composerModelPresentation(
  selection: LlmSelection | null,
  models: readonly ModelOption[],
  offerReasoning: boolean,
): ComposerModelPresentation {
  const modelKey = selection ? `${selection.connection.id}/${selection.modelId}` : null;
  const modelOption = modelKey ? models.find(({ key }) => key === modelKey) : undefined;
  // A catalog refresh cannot give a frozen selection capabilities from a different API.
  const catalogEfforts =
    modelOption && sameContextModel(selection, modelOption.selection)
      ? modelOption.reasoningEfforts
      : undefined;
  const reasoningOptions =
    selection && offerReasoning
      ? (catalogEfforts ??
        (selection.connection.route === "gitHubCopilot" ? [] : reasoningEffortOptions))
      : [];

  return {
    modelKey,
    modelLabel: modelOption?.modelLabel ?? selection?.modelId ?? "Select model",
    reasoningEffort: preferredReasoningEffort(reasoningOptions, selection?.reasoningEffort),
    reasoningOptions,
  };
}
