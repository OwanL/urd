import assert from "node:assert/strict";
import test from "node:test";
import { isSelection } from "../../../src/chat/ChatState.ts";
import { sameContextModel } from "../../../src/providers/LlmSelection.ts";
import { ModelOptions } from "../../../src/providers/models/ModelOptions.ts";
import type { ProviderConnection } from "../../../src/providers/ProviderConnection.ts";
import type { ProviderModelCatalog } from "../../../src/providers/ProviderModels.ts";

void test("picker freezes Copilot protocol without rewriting the provider binding", async () => {
  const copilot: ProviderConnection = {
    id: "10000000-0000-0000-0000-000000000001",
    name: "GitHub Copilot",
    route: "gitHubCopilot",
    api: "openAIResponses",
    endpoint: "https://api.individual.githubcopilot.com/",
    authentication: "oAuth",
  };
  const openCodeGo: ProviderConnection = {
    ...copilot,
    id: "10000000-0000-0000-0000-000000000002",
    name: "OpenCode Go",
    route: "openCodeGo",
    api: "openAIChatCompletions",
    endpoint: "https://opencode.ai/inference/go/openai/v1/",
    authentication: "oAuth",
  };
  const custom: ProviderConnection = {
    ...copilot,
    id: "10000000-0000-0000-0000-000000000003",
    name: "Custom",
    route: "custom",
    endpoint: "https://fixture.invalid/",
    authentication: "none",
  };
  let modelApi: "anthropicMessages" | "openAIChatCompletions" = "anthropicMessages";
  const readCatalog = (id: string): ProviderModelCatalog => ({
    connectionId: id,
    refreshedAt: "2026-01-01T00:00:00Z",
    models: [
      { id: "model", name: "Supported", api: modelApi },
      { id: "no-protocol", name: "Missing protocol" },
    ],
  });
  const options = new ModelOptions({
    listAvailable: async () => [copilot, openCodeGo, custom],
    getModels: async (id) => readCatalog(id),
    getModelSettings: async () => [],
  });
  const cached = await options.readCached(new AbortController().signal);
  assert.deepEqual(
    cached.options?.map(({ selection }) => [selection.connection.id, selection.modelId]),
    [
      [copilot.id, "model"],
      [openCodeGo.id, "model"],
      [openCodeGo.id, "no-protocol"],
      [custom.id, "model"],
      [custom.id, "no-protocol"],
    ],
  );
  const oldSelection = cached.options![0]!.selection;
  assert.equal(oldSelection.connection, copilot);
  assert.equal(oldSelection.connection.api, "openAIResponses");
  assert.equal(oldSelection.modelApi, "anthropicMessages");
  assert.equal(isSelection(oldSelection), true);
  assert.equal(isSelection({ ...oldSelection, modelApi: null }), false);
  assert.equal(isSelection({ ...oldSelection, modelApi: "unknownApi" }), false);
  assert.equal(
    isSelection({ ...oldSelection, connection: { ...copilot, api: "anthropicMessages" } }),
    false,
  );
  const openCodeSelection = cached.options![1]!.selection;
  assert.equal(openCodeSelection.connection, openCodeGo);
  assert.equal(openCodeSelection.modelApi, undefined);
  assert.equal(isSelection(openCodeSelection), true);
  assert.equal(isSelection({ ...openCodeSelection, modelApi: "openAIChatCompletions" }), false);
  const legacy = cached.options![3]!.selection;
  assert.equal(legacy.modelApi, undefined);
  assert.equal(isSelection(legacy), true);
  assert.equal(isSelection({ ...legacy, modelApi: "anthropicMessages" }), false);
  assert.equal(sameContextModel(legacy, { ...legacy, modelApi: null }), true);

  modelApi = "openAIChatCompletions";
  const refreshed = await options.readCached(new AbortController().signal);
  const newSelection = refreshed.options![0]!.selection;
  assert.equal(newSelection.modelApi, "openAIChatCompletions");
  assert.equal(oldSelection.modelApi, "anthropicMessages");
  assert.equal(sameContextModel(oldSelection, newSelection), false);
  assert.equal(sameContextModel(oldSelection, { ...oldSelection }), true);
});
