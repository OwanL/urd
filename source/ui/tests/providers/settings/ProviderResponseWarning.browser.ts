import assert from "node:assert/strict";
import { test } from "node:test";
import { newChat } from "../../../src/chat/ChatState.ts";
import { emptyWorkspace, encodeWorkspace } from "../../../src/workspace/WorkspaceState.ts";
import {
  selection,
  sessionId,
  snapshot,
} from "../../workspace/commands/WorkspaceCommandsFixture.ts";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("WorkspaceSessionFixture");

void test("provider response warning follows the session snapshot without blocking chat", async (t) => {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(8_000);
  const workspace = emptyWorkspace();
  workspace.tabs = [sessionId];
  workspace.activeId = sessionId;
  workspace.lastSelection = selection;
  workspace.chats[sessionId] = newChat(selection);
  await page.addInitScript(
    (json) => sessionStorage.setItem("urd.workspace.v1", json),
    encodeWorkspace(workspace),
  );
  let current = snapshot({
    providerResponseWarning: { api: "openAIChatCompletions", location: "chatChoiceDelta" },
  });
  await page.route("**/api/**", (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/workspace/tabs")
      return route.fulfill({ json: { revision: 0, tabs: [sessionId], pinnedCount: 0 } });
    if (path === "/api/sessions")
      return route.fulfill({ json: { sessionIds: [sessionId], nextCursor: null } });
    if (path === "/api/sessions/snoozed")
      return route.fulfill({ json: { now: "2026-11-01T00:00:00Z", sessions: [] } });
    if (path === "/api/providers/model-reference")
      return route.fulfill({ json: { changed: false } });
    if (path === "/api/providers" || path === "/api/providers/available")
      return route.fulfill({ json: [selection.connection] });
    if (
      path === "/api/providers/health" ||
      path.endsWith("/model-settings") ||
      path.endsWith("/user-questions") ||
      path.endsWith("/subagents/live")
    )
      return route.fulfill({ json: [] });
    if (path.endsWith("/models") || path.endsWith("/models/refresh"))
      return route.fulfill({
        json: {
          connectionId: selection.connection.id,
          refreshedAt: "2026-11-01T00:00:00Z",
          models: [{ id: selection.modelId, name: selection.modelId, api: "openAIResponses" }],
        },
      });
    if (path === "/api/preferences")
      return route.fulfill({
        json: { modelChoices: { small: [], medium: [], large: [] }, modelFavorites: [] },
      });
    if (path === `/api/sessions/${sessionId}/snapshot`) return route.fulfill({ json: current });
    if (path.endsWith("/prompt-queue"))
      return route.fulfill({ json: { sessionId, entries: [], held: false } });
    return route.fulfill({ status: 404 });
  });
  await page.goto(await fixture.url("?running"));
  const warning = page.getByText(
    "Urd did not keep all provider response data. Parts of the response or follow-up context may be missing.",
  );
  await warning.waitFor();
  assert.equal(await warning.count(), 1);
  assert.equal(
    await warning.locator("xpath=ancestor::div[contains(@class,'warning-row')]").count(),
    1,
  );
  assert.equal(await warning.locator("xpath=ancestor::div[@aria-live='polite']").count(), 1);
  assert.equal(await page.getByRole("textbox", { name: "Message" }).isEnabled(), true);
  current = snapshot({ providerResponseWarning: null });
  await page.evaluate((id) => window.workspaceSessionFixture.notify(id, "idle"), sessionId);
  await warning.waitFor({ state: "detached" });
});
