import assert from "node:assert/strict";
import { test } from "node:test";
import { defaultModelSelection } from "../../workspace/DefaultModelSelection.ts";
import { selection } from "./WorkspaceCommandsFixture.ts";
import { ModelOptions, type ModelOption } from "../../providers/models/ModelOptions.ts";
import type { ProviderConnection } from "../../providers/ProviderConnection.ts";
import { replaceProviderOptions } from "../../providers/models/useModelOptions.ts";

const first: ModelOption = {
  key: "first",
  connectionId: selection.connection.id,
  modelId: "first",
  modelLabel: "First",
  providerLabel: "Provider",
  inputPrice: null,
  outputPrice: null,
  priceSource: null,
  priceCapturedAt: null,
  supportsImages: false,
  selection: { ...selection, modelId: "first", reasoningEffort: "high" },
};
const second: ModelOption = {
  key: "second",
  connectionId: selection.connection.id,
  modelId: "second",
  modelLabel: "Second",
  providerLabel: "Provider",
  inputPrice: null,
  outputPrice: null,
  priceSource: null,
  priceCapturedAt: null,
  supportsImages: true,
  selection: { ...selection, modelId: "second", supportsImages: true, reasoningEffort: "high" },
};
const remembered = { ...selection, modelId: "second", reasoningEffort: "medium" };
const history = { ...selection, modelId: "first", reasoningEffort: "low" };

void test("prefers the workspace choice, then the last used model, using current catalog metadata", () => {
  assert.deepEqual(defaultModelSelection([first, second], remembered, history, false), {
    ...second.selection,
    reasoningEffort: "medium",
  });
  assert.deepEqual(defaultModelSelection([first], remembered, history, false), {
    ...first.selection,
    reasoningEffort: "low",
  });
  assert.deepEqual(defaultModelSelection([second], null, history, false), second.selection);
  assert.equal(defaultModelSelection([], null, null, false), null);
});

void test("does not choose a temporary first model from a partial catalog", () => {
  assert.equal(defaultModelSelection([second], null, null, true), null);
  assert.deepEqual(defaultModelSelection([first, second], null, null, false), first.selection);
});

void test("waits for an unmatched higher priority identity during discovery", () => {
  assert.equal(defaultModelSelection([first], remembered, history, true), null);
  assert.equal(defaultModelSelection([second], null, history, true), null);
  assert.deepEqual(defaultModelSelection([first, second], remembered, history, true), {
    ...second.selection,
    reasoningEffort: "medium",
  });
  const wrongProvider = {
    ...remembered,
    connection: { ...remembered.connection, id: "different" },
  };
  assert.equal(defaultModelSelection([second], wrongProvider, null, true), null);
  assert.deepEqual(defaultModelSelection([second], wrongProvider, null, false), second.selection);
});

void test("fresh chats choose a supported Copilot effort or keep their choice when none can be sent", async () => {
  const connection: ProviderConnection = {
    ...selection.connection,
    route: "gitHubCopilot",
    endpoint: "https://api.individual.githubcopilot.com/",
    authentication: "oAuth",
  };
  const reader = new ModelOptions({
    listAvailable: async () => [connection],
    getModelSettings: async () => [],
    getModels: async () => ({
      connectionId: connection.id,
      refreshedAt: null,
      models: [
        {
          id: "first",
          name: "First",
          api: "openAIResponses",
          reasoningEfforts: ["xhigh", "medium"],
          releaseDate: "2026-01",
        },
        {
          id: "second",
          name: "Second",
          api: "anthropicMessages",
          reasoningEfforts: ["high"],
          releaseDate: "2026-02",
        },
      ],
    }),
  });
  const cached = await reader.readCached(new AbortController().signal);
  const options = replaceProviderOptions(
    [],
    cached.options!,
    cached.providers!,
    cached.successfulProviderIds,
  );
  const rememberedCopilot = { ...history, connection, modelApi: "openAIResponses" } as const;
  const historyCopilot = { ...remembered, connection, modelApi: "anthropicMessages" } as const;
  assert.equal(
    defaultModelSelection(options!, rememberedCopilot, null, false)?.reasoningEffort,
    "medium",
  );
  assert.equal(
    defaultModelSelection(
      options!,
      { ...rememberedCopilot, reasoningEffort: "extraHigh" },
      null,
      false,
    )?.reasoningEffort,
    "extraHigh",
  );
  assert.equal(
    defaultModelSelection(options!, null, historyCopilot, false)?.reasoningEffort,
    "medium",
  );
  assert.equal(
    defaultModelSelection(options!, null, { ...historyCopilot, reasoningEffort: null }, false)
      ?.reasoningEffort,
    "high",
  );
  const fallback = defaultModelSelection(options, null, null, false);
  assert.equal(fallback?.modelId, "second");
  assert.equal(fallback?.reasoningEffort, "high");
});
