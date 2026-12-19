import assert from "node:assert/strict";
import { test } from "node:test";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("ModelPreferencesFixture");
const connection = {
  id: "connection",
  name: "Fixture provider",
  route: "openAI",
  api: "openAIResponses",
  endpoint: "http://127.0.0.1/v1/",
  authentication: "none",
} as const;
const original = { bucket: "small", connectionId: null, modelId: null } as const;
const remote = { bucket: "medium", connectionId: null, modelId: null } as const;
const defaults = { bucket: "small", connectionId: null, modelId: null } as const;

void test("a model-choice conflict shows the refreshed choice instead of the rejected draft", async (t) => {
  const page = await fixture.newPage(t);
  let savedChoice: typeof original | typeof remote = original;
  const writes: unknown[] = [];
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (path === "/api/preferences" && request.method() === "GET") {
      return route.fulfill({
        json: {
          workingDirectory: "/work",
          savedWorkingDirectory: null,
          compactionTriggerTokenCount: null,
          modelChoices: {
            tools: savedChoice,
            skills: defaults,
            instructions: defaults,
            title: defaults,
            small: [],
            medium: [],
            large: [],
          },
          protectedResources: { tools: [], skills: [], instructions: [] },
          subagentProviderConnectionIds: null,
          modelFavorites: [],
          hiddenModels: [],
          maxSubagentDepth: 4,
          ui: { alwaysAnimate: null, attentionSounds: null },
        },
      });
    }
    if (path === "/api/preferences/model-choice" && request.method() === "POST") {
      writes.push(request.postDataJSON());
      savedChoice = remote;
      return route.fulfill({ status: 409, json: { error: "Model choice changed elsewhere." } });
    }
    if (path === "/api/providers/available") return route.fulfill({ json: [connection] });
    if (path === `/api/providers/${connection.id}/models`)
      return route.fulfill({
        json: {
          connectionId: connection.id,
          refreshedAt: "2026-01-01T00:00:00Z",
          models: [{ id: "model", name: "Fixture model" }],
        },
      });
    if (path === `/api/providers/${connection.id}/model-settings`)
      return route.fulfill({ json: [] });
    return route.fulfill({ status: 404, json: { error: `Unexpected endpoint ${path}` } });
  });
  await page.goto(await fixture.url());

  const tools = page.getByLabel("Tools");
  await tools.waitFor();
  await page.waitForFunction(
    () => !(document.querySelector<HTMLSelectElement>("#auxiliary-model-tools")?.disabled ?? true),
  );
  await tools.selectOption("large");
  await page.getByRole("alert").filter({ hasText: "Model choice changed elsewhere" }).waitFor();
  await page.waitForFunction(
    () =>
      document.querySelector<HTMLSelectElement>("#auxiliary-model-tools")?.value === "medium" &&
      !document.querySelector<HTMLSelectElement>("#auxiliary-model-tools")?.disabled,
  );
  assert.deepEqual(writes, [
    {
      purpose: "tools",
      choice: { bucket: "large", connectionId: null, modelId: null },
      expected: original,
    },
  ]);
});
