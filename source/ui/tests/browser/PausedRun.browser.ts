import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import { editDraft, newChat } from "../../chat/ChatState.ts";
import type { ContinuationSubmission } from "../../sessions/inputs/Continuation.ts";
import type { UserMessageSubmission } from "../../sessions/inputs/UserMessageSubmission.ts";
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

for (const queueMessages of [false, true]) {
  void test(`interrupted run continues after reload${queueMessages ? " with held messages" : ""}`, async (t) => {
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
    const running = snapshot({ unsettledExecutionId: firstExecutionId, stopAction: "interrupt" });
    const mixed = queueMessages;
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
    const queued: UserMessageSubmission[] = [];
    const queuePath = `/api/sessions/${sessionId}/prompt-queue`;
    let finishUpload!: () => void;
    const upload = new Promise<void>((resolve) => {
      finishUpload = resolve;
    });
    t.after(finishUpload);
    await page.route("**/api/**", async (route) => {
      const path = new URL(route.request().url()).pathname;
      if (
        path.startsWith(`/api/sessions/${sessionId}/user-images/`) &&
        route.request().method() === "PUT"
      ) {
        const imageId = path.split("/").at(-1)!;
        await upload;
        return route.fulfill({ json: { imageId, width: 1, height: 1 } });
      }
      if (path.startsWith(`${queuePath}/`) && route.request().method() === "DELETE") {
        const found = queued.findIndex(({ submissionId }) => path.endsWith(submissionId));
        if (found !== -1) queued.splice(found, 1);
        return route.fulfill({ status: 204 });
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
        case queuePath:
          if (route.request().method() === "POST") {
            const submission = route.request().postDataJSON() as UserMessageSubmission;
            queued.push(submission);
            return route.fulfill({ json: { sessionId, submission, status: "queued" } });
          }
          if (route.request().method() === "DELETE") {
            queued.length = 0;
            return route.fulfill({ status: 204 });
          }
          return route.fulfill({
            json: {
              sessionId,
              entries: queued.map((submission) => ({ submission })),
              held: current.stopAction === "endPaused",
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
          current = running;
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
    const stop = page.getByRole("button", { name: "Stop", exact: true });
    await stop.waitFor();
    await stop.focus();
    await page.keyboard.press("Enter");
    await page.getByRole("button", { name: "Resume", exact: true }).waitFor();
    current = snapshot({
      unsettledExecutionId: firstExecutionId,
      canContinue: true,
      stopAction: "endPaused",
      latestLlmSelection: { ...selection, supportsImages: true },
      interruptId: nextExecutionId,
      pauses: [{ reason: "interrupted", providerId: null, providerName: null, agentCount: 1 }],
    });
    await notify("paused");
    await page.getByText(/Paused: Run interrupted/).waitFor();
    assert.equal(await draft.inputValue(), "Draft to preserve");
    assert.equal(await page.getByRole("button", { name: "End paused run" }).count(), 0);
    await page.reload();
    await page.getByText(/Paused: Run interrupted/).waitFor();
    assert.equal(await draft.inputValue(), "Draft to preserve");
    if (queueMessages) {
      const promptA = page.getByRole("button", { name: "Remove queued input: first held prompt" });
      const promptB = page.getByRole("button", { name: "Remove queued input: second held prompt" });
      await draft.fill("first held prompt");
      const uploading = page.waitForRequest(
        (request) =>
          request.url().includes(`/api/sessions/${sessionId}/user-images/`) &&
          request.method() === "PUT",
      );
      await draft.evaluate((element) => {
        const data = new DataTransfer();
        data.items.add(new File(["mock image"], "image.png", { type: "image/png" }));
        element.dispatchEvent(new ClipboardEvent("paste", { bubbles: true, clipboardData: data }));
      });
      const imageId = new URL((await uploading).url()).pathname.split("/").at(-1);
      await draft.press("Enter");
      await page.getByText("Waiting to queue…", { exact: false }).waitFor();
      assert.equal(queued.length, 0, "an unfinished upload is not yet queued");
      await draft.fill("second held prompt");
      finishUpload();
      await promptA.waitFor();
      assert.deepEqual(queued[0]?.imageIds, [imageId]);
      assert.equal(await draft.inputValue(), "second held prompt");
      await draft.press("Enter");
      await promptB.waitFor();
      await page.getByText("Queue held · 2", { exact: true }).waitFor();
      assert.deepEqual(actions, ["interrupt"], "queueing must not resume or end the run");
      await promptA.click();
      await promptA.waitFor({ state: "detached" });
      assert.deepEqual(
        queued.map(({ text }) => text),
        ["second held prompt"],
      );
      await page.getByRole("button", { name: "Clear queue" }).click();
      await promptB.waitFor({ state: "detached" });
      assert.equal(queued.length, 0);
      await draft.fill("Draft to preserve");
    }
    const button = page.getByRole("button", { name: "Resume", exact: true });
    await button.waitFor({ state: "visible" });
    const continued = page.waitForResponse(
      (response) => new URL(response.url()).pathname === `/api/sessions/${sessionId}/continuations`,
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
    assert.equal(await draft.inputValue(), "Draft to preserve");
    assert.deepEqual(actions, ["interrupt", `continue:true:${firstExecutionId}`]);
  });
}

void test("rapid interrupt and Resume can be interrupted before Continue acknowledges", async (t) => {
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
  let releaseStop!: () => void;
  let releaseContinue!: () => void;
  let continuationReceived!: () => void;
  let secondStopReceived!: () => void;
  const continuationPosted = new Promise<void>((resolve) => {
    continuationReceived = resolve;
  });
  const secondStopPosted = new Promise<void>((resolve) => {
    secondStopReceived = resolve;
  });
  const stopReceipt = new Promise<void>((resolve) => {
    releaseStop = resolve;
  });
  const continueReceipt = new Promise<void>((resolve) => {
    releaseContinue = resolve;
  });
  t.after(() => {
    releaseStop();
    releaseContinue();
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
      secondStopReceived();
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
        await stopReceipt;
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
        continuationReceived();
        await continueReceipt;
        return route.fulfill({
          json: { sessionId, operationId: submission.operationId, executionId: firstExecutionId },
        });
      }
      default:
        return route.fulfill({ status: 404 });
    }
  });
  await page.goto(`${server.resolvedUrls!.local[0]}paused-run`);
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
  const continueRequest = page.waitForRequest(
    (request) => new URL(request.url()).pathname === continuePath,
  );
  releaseStop();
  await continueRequest;
  await continuationPosted;
  assert.equal(continuations.length, 1);
  assert.equal(continuations[0]?.resumePaused, true);
  assert.equal(continuations[0]?.expectedLastExecutionId, firstExecutionId);
  assert.equal(continuations[0]?.expectedInterruptId, nextExecutionId);
  const resumeOperationId = continuations[0]!.operationId;
  assert.ok(resumeOperationId);
  current = snapshot({ ...running, pendingResumeOperationId: resumeOperationId });
  await page.evaluate((id) => window.pausedRunFixture.notify(id, "running"), sessionId);
  await stop.click();
  await secondStopPosted;
  await resume.waitFor();
  assert.equal(
    await resume.isEnabled(),
    true,
    "Resume is usable while the previous Continue acknowledgement is held",
  );
  assert.deepEqual(interrupts, [resumeOperationId]);
  assert.equal(stops.length, 1, "never fall back to stopping the current generation");
  await assertPreserved();
  releaseContinue();
});
