import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import { editDraft, newChat } from "../../chat/ChatState.ts";
import type { ContinuationSubmission } from "../../sessions/inputs/Continuation.ts";
import {
  decodeWorkspace,
  emptyWorkspace,
  encodeWorkspace,
} from "../../workspace/WorkspaceState.ts";
import {
  firstExecutionId,
  nextExecutionId,
  selection,
  sessionId,
  snapshot,
} from "../workspace/WorkspaceCommandsFixture.ts";

for (const ending of ["continue", "stop"] as const) {
  void test(`interrupted run drains and ${ending === "stop" ? "ends" : "continues"} after reload`, async (t) => {
    const server = await createServer({ server: { port: 0 }, appType: "custom" });
    t.after(() => server.close());
    server.middlewares.use((request, response, next) => {
      if (request.url !== "/paused-run") return next();
      response.setHeader("Content-Type", "text/html");
      response.end(
        '<!doctype html><script type="module" src="/tests/browser/PausedRunFixture.tsx"></script>',
      );
    });
    await server.listen();
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await browser.newPage();
    page.setDefaultTimeout(8_000);
    const workspace = emptyWorkspace();
    workspace.tabs = [sessionId];
    workspace.activeId = sessionId;
    workspace.lastSelection = selection;
    workspace.chats[sessionId] = {
      ...editDraft(newChat(selection), "Draft to preserve"),
      knownExecutionId: firstExecutionId,
    };
    await page.addInitScript((json) => {
      if (!sessionStorage.getItem("urd.workspace.v1"))
        sessionStorage.setItem("urd.workspace.v1", json);
    }, encodeWorkspace(workspace));
    const running = snapshot({ unsettledExecutionId: firstExecutionId });
    const mixed = ending === "stop";
    let current = mixed
      ? {
          ...running,
          canContinue: true,
          pauses: [
            {
              reason: "quota" as const,
              providerId: selection.connection.id,
              providerName: selection.connection.name,
              agentCount: 1,
            },
          ],
        }
      : running;
    let recovering = false;
    const actions: string[] = [];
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
          return route.fulfill({ json: [selection.connection] });
        case "/api/providers/health":
          return route.fulfill({
            json: [
              {
                id: "98989898-9898-4898-8989-989898989898",
                name: "Sibling inference",
                state: recovering ? "recovering" : "down",
                downSince: "2026-11-01T00:00:00Z",
                downForMs: 60_000,
                nextProbeAt: null,
                probeEligible: !recovering,
                reason: null,
                httpStatus: 503,
                waitingCount: recovering ? 0 : 1,
                queuedRetryAt: null,
                outagePauseAt: "2026-11-01T00:10:00Z",
                affectedSessions: recovering
                  ? []
                  : [
                      {
                        id: sessionId,
                        title: null,
                        agentCount: 1,
                        retrying: false,
                        retryAttempt: null,
                      },
                    ],
              },
            ],
          });
        case `/api/providers/${selection.connection.id}/models`:
        case `/api/providers/${selection.connection.id}/models/refresh`:
          return route.fulfill({
            json: {
              connectionId: selection.connection.id,
              refreshedAt: "2026-11-01T00:00:00Z",
              models: [{ id: selection.modelId, name: selection.modelId, api: "openAIResponses" }],
            },
          });
        case `/api/providers/${selection.connection.id}/model-settings`:
          return route.fulfill({ json: [] });
        case "/api/preferences":
          return route.fulfill({
            json: { modelChoices: { small: [], medium: [], large: [] }, modelFavorites: [] },
          });
        case `/api/sessions/${sessionId}/snapshot`:
          return route.fulfill({ json: current });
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
        case `/api/sessions/${sessionId}/subagents/live`:
          return route.fulfill({ json: [] });
        case `/api/sessions/${sessionId}/executions/${firstExecutionId}/stop`: {
          const { expectedAction } = route.request().postDataJSON() as { expectedAction: string };
          actions.push(expectedAction);
          return route.fulfill({
            json: {
              executionId: firstExecutionId,
              status: "requested",
              outcome: null,
              action: expectedAction,
              interruptId: expectedAction === "interrupt" ? nextExecutionId : null,
            },
          });
        }
        case `/api/sessions/${sessionId}/continuations`: {
          const submission = route.request().postDataJSON() as ContinuationSubmission;
          actions.push(`continue:${submission.resumePaused}:${submission.expectedLastExecutionId}`);
          current = snapshot({ unsettledExecutionId: firstExecutionId });
          return route.fulfill({
            json: {
              sessionId,
              operationId: submission.operationId,
              executionId: firstExecutionId,
            },
          });
        }
        default:
          return route.fulfill({ status: 404 });
      }
    });
    await page.goto(`${server.resolvedUrls!.local[0]}paused-run`);
    const draft = page.getByRole("textbox", { name: "Message" });
    const notify = (status: string) =>
      page.evaluate(([id, status]) => window.pausedRunFixture.notify(id, status), [
        sessionId,
        status,
      ] as const);
    if (mixed) {
      await page.getByText(/Paused: .* quota or billing limit reached/).waitFor();
      await page.getByText(/Waiting on Sibling inference/).waitFor();
      await page.getByText(/Will pause at \d{2}:\d{2} if it doesn’t recover/).waitFor();
    }
    const warning = page.getByRole("button", { name: "Provider health" });
    await warning.waitFor();
    await warning.focus();
    await page.keyboard.press("Enter");
    const details = page.getByRole("dialog", { name: "Provider health" });
    await details.waitFor();
    assert.match((await details.locator("time").textContent()) ?? "", /^\d{2}:\d{2}$/);
    await page.keyboard.press("Escape");
    assert.equal(await warning.evaluate((element) => element === document.activeElement), true);
    await warning.press("Enter");
    await details.waitFor();
    recovering = true;
    await warning.waitFor({ state: "detached" });
    assert.equal(
      await page
        .getByRole("button", { name: "Settings" })
        .evaluate((element) => element === document.activeElement),
      true,
    );
    if (mixed) {
      // Another window resumes the quota-paused agent before this window interrupts the run.
      current = running;
      await notify("running");
    }
    const stop = page.getByRole("button", { name: "Stop", exact: true });
    await stop.waitFor();
    await stop.focus();
    await page.keyboard.press("Enter");
    await page.waitForFunction(() => document.querySelector('[aria-label="Stopping…"]'));
    current = snapshot({
      unsettledExecutionId: firstExecutionId,
      canContinue: true,
      interruptId: nextExecutionId,
      pauses: [{ reason: "interrupted", providerId: null, providerName: null, agentCount: 1 }],
    });
    await notify("paused");
    await page.getByText(/Paused: Run interrupted/).waitFor();
    assert.equal(await draft.inputValue(), "Draft to preserve");
    await page.reload();
    await page.getByText(/Paused: Run interrupted/).waitFor();
    assert.equal(await draft.inputValue(), "Draft to preserve");
    if (ending === "stop") {
      const button = page.getByRole("button", { name: "Stop paused run" });
      await button.focus();
      await page.keyboard.press("Enter");
      await page.waitForFunction(() => document.querySelector('[aria-label="Stopping…"]'));
      current = snapshot({
        canContinue: true,
        lastSettlement: { executionId: firstExecutionId, outcome: "cancelled" },
      });
      await notify("idle");
      await page.getByText("Cancelled.", { exact: true }).waitFor();
      assert.equal(await draft.inputValue(), "Draft to preserve");
      assert.equal(await draft.evaluate((element) => element === document.activeElement), true);
      assert.deepEqual(actions, ["interrupt", "endPaused"]);
    } else {
      await draft.fill("");
      const button = page.getByRole("button", { name: "Continue" });
      await button.waitFor({ state: "visible" });
      const continued = page.waitForResponse(
        (response) =>
          new URL(response.url()).pathname === `/api/sessions/${sessionId}/continuations`,
      );
      await button.focus();
      await page.keyboard.press("Enter");
      await continued;
      await notify("running");
      await stop.waitFor();
      const saved = decodeWorkspace(
        await page.evaluate(() => sessionStorage.getItem("urd.workspace.v1")!),
      );
      assert.equal(saved.chats[sessionId]?.pendingContinuation, null);
      assert.equal(saved.chats[sessionId]?.knownExecutionId, firstExecutionId);
      assert.deepEqual(actions, ["interrupt", `continue:true:${firstExecutionId}`]);
    }
  });
}
