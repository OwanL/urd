import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer } from "vite";
import { newChat } from "../../chat/ChatState.ts";
import type { ConfiguredModel } from "../../preferences/PreferencesClient.ts";
import type { ProviderModelCatalog } from "../../providers/ProviderModels.ts";
import {
  decodeWorkspace,
  emptyWorkspace,
  encodeWorkspace,
} from "../../workspace/WorkspaceState.ts";
import { deferred } from "../providers/settings/ProviderSettingsFixtures.ts";
import { selection, sessionId, snapshot } from "../workspace/WorkspaceCommandsFixture.ts";

void test("Copilot chat and bucket pickers show only sendable efforts without rewriting old choices", async (t) => {
  const savedProvidersRead = deferred<void>();
  const catalogRefresh = deferred<void>();
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  let browser: Browser | undefined;
  t.after(async () => {
    savedProvidersRead.resolve();
    catalogRefresh.resolve();
    try {
      await browser?.close();
    } finally {
      await server.close();
    }
  });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/copilot-reasoning-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/IdleWorkspaceFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch();
  const page = await browser.newPage();
  page.setDefaultTimeout(5_000);
  const connection = {
    ...selection.connection,
    route: "gitHubCopilot",
    endpoint: "https://api.individual.githubcopilot.com/",
    authentication: "oAuth",
  } as const;
  const chatGpt = {
    ...connection,
    id: "50000000-0000-0000-0000-000000000008",
    route: "chatGpt",
  } as const;
  const disconnected = { ...connection, id: "50000000-0000-0000-0000-000000000006" };
  const catalog = {
    connectionId: connection.id,
    refreshedAt: "2026-11-01T00:00:00Z",
    models: [
      {
        id: "first",
        name: "Responses First",
        api: "openAIResponses",
        reasoningEfforts: ["xhigh", "unknown", "medium", "none"],
      },
      {
        id: "second",
        name: "Chat Second",
        api: "openAIChatCompletions",
        reasoningEfforts: ["high", "medium"],
      },
      {
        id: "third",
        name: "Responses Third",
        api: "openAIResponses",
        reasoningEfforts: ["low", "high"],
      },
      {
        id: "fourth",
        name: "Claude Opus 5.5",
        api: "anthropicMessages",
        reasoningEfforts: ["none", "low", "medium", "high", "xhigh", "max"],
        supportsAdaptiveThinking: true,
      },
      {
        id: "fifth",
        name: "Chat Fifth",
        api: "openAIChatCompletions",
        reasoningEfforts: ["medium"],
      },
      { id: "sixth", name: "Messages Sixth", api: "anthropicMessages" },
    ],
  } satisfies ProviderModelCatalog;
  const stale = {
    ...selection,
    connection,
    modelId: "first",
    modelApi: "openAIResponses",
    reasoningEffort: "low",
  } as const;
  const frozenId = "10000000-0000-0000-0000-000000000002";
  const frozen = { ...stale, modelApi: "anthropicMessages" } as const;
  const workspace = emptyWorkspace();
  workspace.tabs = [sessionId, frozenId];
  workspace.activeId = sessionId;
  workspace.lastSelection = stale;
  workspace.chats[sessionId] = newChat(stale);
  workspace.chats[frozenId] = { ...newChat(frozen), title: "Old protocol" };
  const storageKey = "urd.workspace.v1";
  await page.addInitScript(
    ([key, json]) => sessionStorage.setItem(key!, json!),
    [storageKey, encodeWorkspace(workspace)],
  );
  const stored = async () =>
    decodeWorkspace(await page.evaluate((key) => sessionStorage.getItem(key)!, storageKey));
  const bucketMember = (modelId: string) => ({ connectionId: connection.id, modelId });
  const savedModels = [
    { ...bucketMember("first"), reasoningEffort: "low" },
    bucketMember("fourth"),
    { connectionId: disconnected.id, modelId: "offline", reasoningEffort: "high" },
    { connectionId: "50000000-0000-0000-0000-000000000007", modelId: "removed" },
  ] as const;
  let models: readonly ConfiguredModel[] = savedModels;
  let bucketWrites = 0;
  let cachedCatalog: ProviderModelCatalog = catalog;
  const preferences = () => ({
    modelChoices: { small: models, medium: [], large: [] },
    modelFavorites: [],
  });
  await page.route("**/api/**", async (route) => {
    switch (new URL(route.request().url()).pathname) {
      case "/api/workspace/tabs":
        return route.fulfill({ json: { revision: 0, tabs: workspace.tabs, pinnedCount: 0 } });
      case "/api/sessions":
        return route.fulfill({ json: { sessionIds: workspace.tabs, nextCursor: null } });
      case `/api/sessions/${sessionId}/snapshot`:
        return route.fulfill({ json: snapshot({ latestLlmSelection: stale }) });
      case `/api/sessions/${frozenId}/snapshot`:
        return route.fulfill({
          json: snapshot({
            sessionId: frozenId,
            title: "Old protocol",
            latestLlmSelection: frozen,
          }),
        });
      case "/api/sessions/snoozed":
        return route.fulfill({ json: { now: catalog.refreshedAt, sessions: [] } });
      case "/api/providers/model-reference":
        return route.fulfill({ json: { changed: false } });
      case "/api/providers":
        await savedProvidersRead.promise;
        return route.fulfill({ json: [connection, disconnected, chatGpt] });
      case "/api/providers/available":
        return route.fulfill({ json: [connection, chatGpt] });
      case `/api/providers/${chatGpt.id}/models`:
      case `/api/providers/${chatGpt.id}/models/refresh`:
        return route.fulfill({
          json: {
            connectionId: chatGpt.id,
            refreshedAt: catalog.refreshedAt,
            models: [
              {
                id: "astra",
                name: "GPT 6 Astra",
                reasoningEfforts: ["minimal", "high", "xhigh", "max", "ultra"],
              },
            ],
          },
        });
      case `/api/providers/${chatGpt.id}/model-settings`:
        return route.fulfill({ json: [] });
      case `/api/providers/${connection.id}/models`:
        return route.fulfill({ json: cachedCatalog });
      case `/api/providers/${connection.id}/models/refresh`:
        await catalogRefresh.promise;
        return route.fulfill({ json: cachedCatalog });
      case `/api/providers/${connection.id}/model-settings`:
        return route.fulfill({ json: [] });
      case "/api/preferences":
        return route.fulfill({ json: preferences() });
      case "/api/preferences/model-bucket": {
        const request = route.request().postDataJSON() as {
          bucket: string;
          models: ConfiguredModel[];
        };
        assert.equal(request.bucket, "small");
        models = request.models;
        bucketWrites++;
        return route.fulfill({ json: preferences() });
      }
      default:
        return route.fulfill({ status: 404 });
    }
  });
  await page.goto(`${server.resolvedUrls!.local[0]}copilot-reasoning-test`);
  const composer = page.getByRole("form", { name: "Message composer" });
  const effort = composer.getByRole("button", { name: /^Reasoning effort:/ });
  const chooseModel = async (name: string) => {
    await composer.getByRole("button", { name: /^Model:/ }).click();
    await page.getByRole("option", { name: new RegExp(name) }).click();
  };
  await composer.getByRole("button", { name: "Model: Responses First" }).waitFor();
  assert.equal(
    await effort.textContent(),
    "None",
    "stale Low falls back to first supported effort",
  );
  assert.equal((await stored()).chats[sessionId]?.selection?.reasoningEffort, "low");
  await effort.click();
  const options = page.getByRole("listbox", { name: "Reasoning effort" }).getByRole("option");
  assert.deepEqual(await options.allTextContents(), ["None", "Medium", "Extra high"]);
  const focusedEffort = () => options.and(page.locator(":focus")).textContent();
  assert.equal(await focusedEffort(), "None");
  await page.keyboard.press("ArrowUp");
  assert.equal(await focusedEffort(), "Extra high");
  await page.keyboard.press("Home");
  await page.keyboard.press("ArrowDown");
  assert.equal(await focusedEffort(), "Medium");
  await page.keyboard.press("Enter");
  await chooseModel("Chat Second");
  assert.equal((await stored()).chats[sessionId]?.selection?.reasoningEffort, "medium");
  await chooseModel("Responses Third");
  assert.equal((await stored()).chats[sessionId]?.selection?.reasoningEffort, "high");
  await effort.click();
  await options.getByText("Low", { exact: true }).click();
  await chooseModel("Claude Opus 5.5");
  assert.equal(await effort.textContent(), "Low");
  await effort.click();
  assert.deepEqual(await options.allTextContents(), ["Low", "Medium", "High", "Extra high", "Max"]);
  await options.getByText("Max", { exact: true }).click();
  await chooseModel("GPT 6 Astra");
  assert.equal(await effort.textContent(), "Max");
  await effort.click();
  assert.deepEqual(await options.allTextContents(), ["Minimal", "High", "Extra high", "Max"]);
  await options.getByText("Extra high", { exact: true }).click();
  assert.equal((await stored()).chats[sessionId]?.selection?.reasoningEffort, "extraHigh");
  await chooseModel("Responses Third");
  assert.equal(await effort.textContent(), "High");

  await page.getByRole("tab", { name: "Old protocol" }).click();
  await composer.getByRole("button", { name: "Model: Responses First" }).waitFor();
  assert.equal(
    await effort.count(),
    0,
    "catalog capabilities do not apply to a different frozen API",
  );
  assert.deepEqual((await stored()).chats[frozenId]?.selection, frozen);
  await chooseModel("Responses First");
  assert.equal((await stored()).chats[frozenId]?.selection?.modelApi, "openAIResponses");
  assert.equal(await effort.textContent(), "None");

  await page.getByRole("button", { name: "Settings" }).click();
  await page.getByRole("tab", { name: "Model buckets" }).click();
  const small = page.getByRole("region", { name: "Small bucket" });
  await small
    .getByText(/Checking saved catalog/)
    .first()
    .waitFor();
  assert.equal(await small.getByRole("button", { name: /^Reasoning effort:/ }).count(), 0);
  savedProvidersRead.resolve();
  await small.getByText("GitHub Copilot · Responses First").waitFor();
  assert.deepEqual(
    await small.getByRole("button", { name: /^Reasoning effort:/ }).allTextContents(),
    ["None", "High"],
  );
  cachedCatalog = {
    ...catalog,
    models: catalog.models.map((model) =>
      model.id === "first" ? { ...model, reasoningEfforts: ["high"] } : model,
    ),
  };
  catalogRefresh.resolve();
  await small.getByRole("button", { name: "Reasoning effort: High" }).waitFor();
  assert.equal(bucketWrites, 0);
  await small.getByRole("button", { name: "Add model to Small bucket" }).click();
  await page.getByRole("option", { name: /Chat Fifth/ }).click();
  await small.getByRole("button", { name: "Reasoning effort: Medium" }).waitFor();
  await small.getByRole("button", { name: "Add model to Small bucket" }).click();
  await page.getByRole("option", { name: /Messages Sixth/ }).click();
  await small.getByText("GitHub Copilot · Messages Sixth").waitFor();
  assert.deepEqual(
    await small.getByRole("button", { name: /^Reasoning effort:/ }).allTextContents(),
    ["High", "High", "Medium"],
  );
  await small.getByRole("button", { name: "Add model to Small bucket" }).click();
  await page.getByRole("option", { name: /GPT 6 Astra/ }).click();
  const astraMember = small.getByRole("listitem").filter({ hasText: "GPT 6 Astra" });
  await astraMember.getByRole("button", { name: "Reasoning effort: High" }).click();
  assert.deepEqual(await options.allTextContents(), ["Minimal", "High", "Extra high", "Max"]);
  await options.getByText("Max", { exact: true }).click();
  assert.deepEqual(models, [
    ...savedModels,
    { ...bucketMember("fifth"), reasoningEffort: "medium" },
    { ...bucketMember("sixth"), reasoningEffort: "high" },
    { connectionId: chatGpt.id, modelId: "astra", reasoningEffort: "max" },
  ]);
});
