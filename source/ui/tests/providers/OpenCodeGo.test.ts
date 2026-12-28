import assert from "node:assert/strict";
import { test } from "node:test";
import type { ProviderConnection } from "../../src/providers/ProviderConnection.ts";
import { isOpenCodeGo, openCodeGoPreset } from "../../src/providers/OpenCodeGo.ts";

void test("OpenCode Go has a fixed custom binding and matches it without the editable name", () => {
  assert.deepEqual(openCodeGoPreset, {
    name: "OpenCode Go",
    endpoint: "https://opencode.ai/inference/go/openai/v1/",
    api: "openAIChatCompletions",
    authentication: "apiKey",
  });
  assert.equal(Object.isFrozen(openCodeGoPreset), true);

  const connection: ProviderConnection = { id: "go", route: "custom", ...openCodeGoPreset };
  assert.equal(isOpenCodeGo(connection), true);
  assert.equal(isOpenCodeGo({ ...connection, name: "Renamed Go" }), true);
  assert.equal(isOpenCodeGo({ ...connection, route: "openAI" }), false);
  assert.equal(isOpenCodeGo({ ...connection, endpoint: "https://other.example/v1/" }), false);
  assert.equal(isOpenCodeGo({ ...connection, api: "openAIResponses" }), false);
  assert.equal(isOpenCodeGo({ ...connection, authentication: "none" }), false);

  const oauth: ProviderConnection = {
    ...connection,
    route: "openCodeGo",
    authentication: "oAuth",
  };
  assert.equal(isOpenCodeGo(oauth), true);
  assert.equal(isOpenCodeGo({ ...oauth, authentication: "apiKey" }), false);
  assert.equal(isOpenCodeGo({ ...oauth, route: "chatGpt" }), false);
});
