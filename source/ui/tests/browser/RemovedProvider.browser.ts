import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import { editDraft, newChat } from "../../chat/ChatState.ts";
import type { ContinuationSubmission } from "../../sessions/inputs/Continuation.ts";
import {
  emptyWorkspace,
  encodeWorkspace,
  decodeWorkspace,
} from "../../workspace/WorkspaceState.ts";
import {
  continuableSnapshot,
  selection,
  sessionId,
} from "../workspace/WorkspaceCommandsFixture.ts";

void test("a removed connection cannot send until its same-label replacement is selected", async (t) => {
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/removed-provider-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/RemovedProviderFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  page.setDefaultTimeout(5_000);

  const replacement = { ...selection.connection, id: "50000000-0000-0000-0000-000000000006" };
  const workspace = emptyWorkspace();
  workspace.tabs = [sessionId];
  workspace.activeId = sessionId;
  workspace.lastSelection = selection;
  workspace.chats[sessionId] = editDraft(newChat(selection), "A draft to keep");
  await page.addInitScript(
    (json) => sessionStorage.setItem("urd.workspace.v1", json),
    encodeWorkspace(workspace),
  );
  let continuation: ContinuationSubmission | undefined;
  await page.route("**/api/**", async (route) => {
    const path = new URL(route.request().url()).pathname;
    switch (path) {
      case "/api/workspace/tabs":
        return route.fulfill({ json: { revision: 0, tabs: [sessionId], pinnedCount: 0 } });
      case "/api/sessions":
        return route.fulfill({ json: { sessionIds: [sessionId], nextCursor: null } });
      case "/api/sessions/snoozed":
        return route.fulfill({ json: { now: "2026-11-01T00:00:00Z", sessions: [] } });
      case "/api/providers/model-reference":
        return route.fulfill({ json: { changed: false } });
      case "/api/providers":
      case "/api/providers/available":
        return route.fulfill({ json: [replacement] });
      case `/api/providers/${replacement.id}/models`:
      case `/api/providers/${replacement.id}/models/refresh`:
        return route.fulfill({
          json: {
            connectionId: replacement.id,
            refreshedAt: "2026-11-01T00:00:00Z",
            models: [{ id: selection.modelId, name: selection.modelId, api: "openAIResponses" }],
          },
        });
      case `/api/providers/${replacement.id}/model-settings`:
        return route.fulfill({ json: [] });
      case "/api/preferences":
        return route.fulfill({
          json: { modelChoices: { small: [], medium: [], large: [] }, modelFavorites: [] },
        });
      case `/api/sessions/${sessionId}/snapshot`:
        return route.fulfill({ json: continuableSnapshot() });
      case `/api/sessions/${sessionId}/history`:
        return route.fulfill({
          json: {
            sessionId,
            historyRevision: 7,
            entries: [],
            toolLabels: {},
            settlements: [],
            hasBefore: false,
            hasAfter: false,
          },
        });
      case `/api/sessions/${sessionId}/user-questions`:
        return route.fulfill({ json: [] });
      case `/api/sessions/${sessionId}/subagents/live`:
        return route.fulfill({ json: [] });
      case `/api/sessions/${sessionId}/continuations`:
        continuation = route.request().postDataJSON() as ContinuationSubmission;
        return route.fulfill({
          json: {
            sessionId,
            operationId: continuation.operationId,
            executionId: continuation.operationId,
          },
        });
      default:
        return route.fulfill({ status: 404 });
    }
  });
  await page.goto(`${server.resolvedUrls!.local[0]}removed-provider-test`);
  const composer = page.getByRole("form", { name: "Message composer" });
  const draft = composer.getByRole("textbox", { name: "Message" });
  const send = composer.getByRole("button", { name: "Send" });
  await send.waitFor();
  await page
    .getByText("Selected provider is unavailable. Select a model or reconnect the provider.")
    .waitFor();
  assert.equal(await draft.inputValue(), "A draft to keep");
  assert.equal(await send.isDisabled(), true);
  await draft.fill("");
  assert.equal(await composer.getByRole("button", { name: "Continue" }).isDisabled(), true);
  await draft.fill("A draft to keep");
  assert.equal(await send.isDisabled(), true, "Send remains disabled after the session loads");
  await composer.getByRole("button", { name: "Model: Select model" }).click();
  await page.getByRole("option", { name: /model-id/ }).click();
  assert.equal(await draft.inputValue(), "A draft to keep");
  assert.equal(await send.isEnabled(), true);
  const saved = decodeWorkspace(
    await page.evaluate(() => sessionStorage.getItem("urd.workspace.v1")!),
  );
  assert.equal(saved.chats[sessionId]?.selection?.connection.id, replacement.id);
  await draft.fill("");
  const continueButton = composer.getByRole("button", { name: "Continue" });
  assert.equal(await continueButton.isEnabled(), true);
  const request = page.waitForRequest(
    (entry) => new URL(entry.url()).pathname === `/api/sessions/${sessionId}/continuations`,
  );
  await continueButton.click();
  const submission = (await request).postDataJSON() as ContinuationSubmission;
  assert.equal(submission.llmSelection.connection.id, replacement.id);
});
