import assert from "node:assert/strict";
import { test } from "node:test";
import { editDraft, newChat } from "../../src/chat/ChatState.ts";
import type { ContinuationSubmission } from "../../src/sessions/inputs/Continuation.ts";
import { emptyWorkspace, encodeWorkspace } from "../../src/workspace/WorkspaceState.ts";
import { deferred } from "../support/Deferred.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";
import {
  firstExecutionId,
  nextExecutionId,
  selection,
  sessionId,
  snapshot,
} from "../support/fixtures/SessionSnapshots.ts";

const fixture = viteBrowserFixture("WorkspaceSessionFixture");

void test("rapid interrupt and Resume can be interrupted before Continue acknowledges", async (t) => {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(8_000);
  const workspace = emptyWorkspace();
  workspace.tabs = [sessionId];
  workspace.activeId = sessionId;
  workspace.lastSelection = selection;
  workspace.chats[sessionId] = {
    ...editDraft(newChat(selection), "Draft to preserve"),
    knownExecutionId: firstExecutionId,
  };
  const pageErrors: string[] = [];
  page.on("pageerror", (error) => pageErrors.push(error.message));
  await page.addInitScript(
    (json) => sessionStorage.setItem("urd.workspace.v1", json),
    encodeWorkspace(workspace),
  );

  const running = snapshot({ unsettledExecutionId: firstExecutionId, stopAction: "interrupt" });
  // The accepted execution is known locally before its first active snapshot arrives.
  let current = snapshot({ queuedInputExecutionId: firstExecutionId });
  const stops: Array<{ expectedAction: string; expectedResumeOperationId?: string | null }> = [];
  const interrupts: string[] = [];
  const continuations: ContinuationSubmission[] = [];
  const stopReceipt = deferred<void>();
  const continueReceipt = deferred<void>();
  const continuationPosted = deferred<void>();
  const resumeInterrupted = deferred<void>();
  t.after(() => {
    stopReceipt.resolve();
    continueReceipt.resolve();
  });
  const stopPath = `/api/sessions/${sessionId}/executions/${firstExecutionId}/stop`;
  const continuePath = `/api/sessions/${sessionId}/continuations`;
  await page.route("**/api/**", async (route) => {
    const path = new URL(route.request().url()).pathname;
    const resumeInterrupt = /^(.+\/continuations)\/([^/]+)\/interrupt$/.exec(path);
    if (resumeInterrupt?.[1] === continuePath) {
      assert.deepEqual(route.request().postDataJSON(), {});
      const operationId = resumeInterrupt[2]!;
      interrupts.push(operationId);
      current = snapshot({
        unsettledExecutionId: firstExecutionId,
        canContinue: true,
        stopAction: "endPaused",
        interruptId: "20000000-0000-0000-0000-000000000004",
        pauses: [{ reason: "interrupted", providerId: null, providerName: null, agentCount: 1 }],
      });
      resumeInterrupted.resolve();
      return route.fulfill({
        json: {
          operationId,
          status: "requested",
          executionId: firstExecutionId,
          interruptId: current.interruptId,
        },
      });
    }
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
        return route.fulfill({ json: [] });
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
      case `/api/sessions/${sessionId}/prompt-queue`:
        return route.fulfill({ json: { sessionId, entries: [], held: false } });
      case `/api/sessions/${sessionId}/user-questions`:
      case `/api/sessions/${sessionId}/subagents/live`:
        return route.fulfill({ json: [] });
      case stopPath: {
        stops.push(route.request().postDataJSON());
        await stopReceipt.promise;
        return route.fulfill({
          json: {
            executionId: firstExecutionId,
            status: "requested",
            outcome: null,
            action: "interrupt",
            interruptId: nextExecutionId,
          },
        });
      }
      case continuePath: {
        const submission = route.request().postDataJSON() as ContinuationSubmission;
        continuations.push(submission);
        continuationPosted.resolve();
        await continueReceipt.promise;
        return route.fulfill({
          json: { sessionId, operationId: submission.operationId, executionId: firstExecutionId },
        });
      }
      default:
        return route.fulfill({ status: 404 });
    }
  });
  await page.goto(await fixture.url("?running"));
  const draft = page.getByRole("textbox", { name: "Message" });
  const stop = page.getByRole("button", { name: "Stop", exact: true });
  const resume = page.getByRole("button", { name: "Resume", exact: true });
  const assertPreserved = async () => {
    assert.equal(await draft.inputValue(), "Draft to preserve");
    assert.equal(await page.getByRole("button", { name: "End paused run" }).count(), 0);
  };
  await stop.click().catch(async (error: Error) => {
    throw new Error(
      `${error.message}\nPage: ${await page.locator("body").innerText()}\nErrors: ${pageErrors.join(", ")}`,
    );
  });
  await page.waitForFunction(() => document.querySelector('[aria-label="Resume"]'));
  await resume.click();
  await page.waitForFunction(() => document.querySelector('[aria-label="Stop"]'));
  assert.equal(stops.length, 1);
  assert.equal(stops[0]?.expectedAction, "interrupt");
  assert.equal(continuations.length, 0, "Continue must wait for the interrupt receipt");
  await assertPreserved();

  current = snapshot({
    unsettledExecutionId: firstExecutionId,
    canContinue: true,
    stopAction: "endPaused",
    interruptId: nextExecutionId,
    pauses: [{ reason: "interrupted", providerId: null, providerName: null, agentCount: 1 }],
  });
  stopReceipt.resolve();
  await continuationPosted.promise;
  assert.equal(continuations.length, 1);
  assert.equal(continuations[0]?.resumePaused, true);
  assert.equal(continuations[0]?.expectedLastExecutionId, firstExecutionId);
  assert.equal(continuations[0]?.expectedInterruptId, nextExecutionId);
  const resumeOperationId = continuations[0]!.operationId;
  assert.ok(resumeOperationId);
  current = snapshot({ ...running, pendingResumeOperationId: resumeOperationId });
  await page.evaluate((id) => window.workspaceSessionFixture.notify(id, "running"), sessionId);
  await stop.click();
  await resumeInterrupted.promise;
  await resume.waitFor();
  assert.equal(await page.locator(".run-activity").count(), 0);
  assert.equal(
    await resume.isEnabled(),
    true,
    "Resume is usable while the previous Continue acknowledgement is held",
  );
  assert.deepEqual(interrupts, [resumeOperationId]);
  assert.equal(stops.length, 1, "never fall back to stopping the current generation");
  await assertPreserved();
  continueReceipt.resolve();
});
