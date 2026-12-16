import assert from "node:assert/strict";
import test from "node:test";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import type { ModelOption } from "../../providers/models/ModelOptions.ts";
import type { ReasoningEffort } from "../../providers/models/ReasoningEfforts.ts";
import type { ProviderConnection } from "../../providers/ProviderConnection.ts";
import { composerModelPresentation } from "../../chat/ComposerModelPresentation.ts";

const connection: ProviderConnection = {
  id: "10000000-0000-0000-0000-000000000001",
  name: "Fixture provider",
  route: "custom",
  api: "openAIResponses",
  endpoint: "http://127.0.0.1:1234/v1/",
  authentication: "none",
};

const selection: LlmSelection = {
  connection,
  modelId: "model",
  family: "other",
  supportsImages: false,
  contextWindow: null,
  reasoningEffort: "high",
};

function modelOption(
  selected: LlmSelection,
  reasoningEfforts?: readonly ReasoningEffort[],
  modelLabel = selected.modelId,
): ModelOption {
  return {
    key: `${selected.connection.id}/${selected.modelId}`,
    connectionId: selected.connection.id,
    modelId: selected.modelId,
    modelLabel,
    providerLabel: "Fixture provider",
    inputPrice: null,
    outputPrice: null,
    priceSource: null,
    priceCapturedAt: null,
    supportsImages: selected.supportsImages,
    selection: selected,
    ...(reasoningEfforts === undefined ? {} : { reasoningEfforts }),
  };
}

void test("does not offer reasoning when no model is selected", () => {
  const presentation = composerModelPresentation(null, [modelOption(selection)], true);

  assert.equal(presentation.modelKey, null);
  assert.equal(presentation.modelLabel, "Select model");
  assert.deepEqual(presentation.reasoningOptions, []);
});

void test("keeps a paused unavailable model visible without offering reasoning", () => {
  const pausedSelection = { ...selection, modelId: "paused-model", reasoningEffort: "medium" };
  const presentation = composerModelPresentation(pausedSelection, [], false);

  assert.equal(presentation.modelKey, `${connection.id}/paused-model`);
  assert.equal(presentation.modelLabel, "paused-model");
  assert.equal(presentation.reasoningEffort, "medium");
  assert.deepEqual(presentation.reasoningOptions, []);
});

void test("uses the effective queued selection and its catalog capabilities", () => {
  const queuedSelection = { ...selection, modelId: "queued-model", reasoningEffort: "low" };
  const queuedOption = modelOption(queuedSelection, ["low", "high"], "Queued model");
  const presentation = composerModelPresentation(queuedSelection, [queuedOption], true);

  assert.equal(presentation.modelKey, queuedOption.key);
  assert.equal(presentation.modelLabel, "Queued model");
  assert.equal(presentation.reasoningEffort, "low");
  assert.deepEqual(presentation.reasoningOptions, ["low", "high"]);
});

void test("does not widen an empty advertised effort list", () => {
  const presentation = composerModelPresentation(selection, [modelOption(selection, [])], true);

  assert.deepEqual(presentation.reasoningOptions, []);
});

void test("uses the legacy effort fallback for an uncatalogued model", () => {
  const presentation = composerModelPresentation(selection, [], true);

  assert.equal(presentation.modelKey, `${connection.id}/model`);
  assert.deepEqual(presentation.reasoningOptions, ["none", "low", "medium", "high", "extraHigh"]);
});

void test("does not apply refreshed capabilities after the provider API changes", () => {
  const refreshedConnection: ProviderConnection = {
    ...connection,
    api: "openAIChatCompletions",
  };
  const refreshedSelection = { ...selection, connection: refreshedConnection };
  const refreshedOption = modelOption(refreshedSelection, ["max"]);
  const frozenSelection = { ...selection, reasoningEffort: "max" };
  const presentation = composerModelPresentation(frozenSelection, [refreshedOption], true);

  assert.deepEqual(presentation.reasoningOptions, ["none", "low", "medium", "high", "extraHigh"]);
  assert.equal(presentation.reasoningEffort, "high");
});

void test("Copilot does not fall back to generic efforts without current capabilities", () => {
  const copilotSelection = {
    ...selection,
    connection: {
      ...connection,
      name: "GitHub Copilot",
      route: "gitHubCopilot",
      authentication: "oAuth",
    },
  } satisfies LlmSelection;
  const presentation = composerModelPresentation(copilotSelection, [], true);

  assert.deepEqual(presentation.reasoningOptions, []);
});
