import assert from "node:assert/strict";
import { test } from "node:test";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { chromium } from "playwright";
import { createServer } from "vite";
import type { UserMessageSubmission } from "../../sessions/inputs/UserMessageSubmission.ts";
import { selection, sessionId, snapshot } from "../workspace/WorkspaceCommandsFixture.ts";

void test("new chat stays local until an accepted first message, including while navigating", async (t) => {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/new-chat-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/IdleWorkspaceFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  page.setDefaultTimeout(5_000);
  let tabs: string[] = [sessionId];
  let tabRevision = 0;
  let heldQueue: string | null = null;
  let prepared = 0;
  let preparationRequested: (() => void) | undefined;
  const preparationHeld = new Promise<void>((resolve) => {
    preparationRequested = resolve;
  });
  let releasePreparation: (() => void) | undefined;
  const latePreparation = new Promise<void>((resolve) => {
    releasePreparation = resolve;
  });
  t.after(() => releasePreparation?.());
  let created = 0;
  let uploaded = 0;
  let submission: UserMessageSubmission | undefined;
  const submittedMessage = () => {
    assert.ok(submission);
    return submission;
  };
  let submittedSession: string | undefined;
  let markSubmitted: (() => void) | undefined;
  const submitted = new Promise<void>((resolve) => {
    markSubmitted = resolve;
  });
  let accept: (() => void) | undefined;
  let pending = new Promise<void>((resolve) => {
    accept = resolve;
  });
  t.after(() => accept?.());
  let interruptNextSubmission = false;
  let failNextSubmissionInterrupt = false;
  let holdPromotedSnapshot = false;
  let snapshotRequested!: () => void;
  const promotedSnapshotRequested = new Promise<void>((resolve) => {
    snapshotRequested = resolve;
  });
  let releasePromotedSnapshot!: () => void;
  const promotedSnapshotGate = new Promise<void>((resolve) => {
    releasePromotedSnapshot = resolve;
  });
  t.after(releasePromotedSnapshot);
  let submissionInterruptRequested: (() => void) | undefined;
  const submissionInterrupt = new Promise<void>((resolve) => {
    submissionInterruptRequested = resolve;
  });
  const connection = selection.connection;
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    const method = request.method();
    if (path === "/api/workspace/tabs")
      return route.fulfill({ json: { revision: tabRevision, tabs, pinnedCount: 0 } });
    if (path === "/api/sessions") {
      if (method === "POST") created++;
      return route.fulfill({ json: { sessionIds: tabs, nextCursor: null } });
    }
    if (path === "/api/sessions/snoozed")
      return route.fulfill({ json: { now: new Date().toISOString(), sessions: [] } });
    if (path === "/api/providers/model-reference")
      return route.fulfill({ json: { changed: false } });
    if (path === "/api/providers" || path === "/api/providers/available")
      return route.fulfill({ json: [connection] });
    if (path === `/api/providers/${connection.id}/model-settings`)
      return route.fulfill({ json: [] });
    if (path.startsWith(`/api/providers/${connection.id}/models`))
      return route.fulfill({
        json: {
          connectionId: connection.id,
          refreshedAt: "2026-11-01T00:00:00Z",
          models: [{ id: selection.modelId, name: selection.modelId }],
        },
      });
    if (path === "/api/preferences")
      return route.fulfill({
        json: { modelChoices: { small: [], medium: [], large: [] }, modelFavorites: [] },
      });
    const match = /^\/api\/sessions\/([^/]+)\/(.*)$/.exec(path);
    if (match) {
      const id = match[1]!;
      const operation = match[2]!;
      if (operation === "preparation") {
        if (method === "PUT") {
          prepared++;
          if (prepared === 1) {
            preparationRequested?.();
            await latePreparation;
          }
        }
        return route.fulfill({ json: { sessionId: id, status: "prepared" } });
      }
      const submissionInterruptMatch = /^message-submissions\/([^/]+)\/interrupt$/.exec(operation);
      if (submissionInterruptMatch && method === "POST") {
        assert.deepEqual(request.postDataJSON(), {});
        submissionInterruptRequested?.();
        if (failNextSubmissionInterrupt) {
          failNextSubmissionInterrupt = false;
          return route.fulfill({ status: 503, body: "Unavailable" });
        }
        return route.fulfill({
          json: { operationId: submissionInterruptMatch[1], status: "prevented" },
        });
      }
      if (operation.startsWith("user-images/")) {
        uploaded++;
        return route.fulfill({ status: 204 });
      }
      if (operation === "message-submissions" && method === "POST") {
        submission = request.postDataJSON() as UserMessageSubmission;
        submittedSession = id;
        markSubmitted?.();
        await pending;
        if (interruptNextSubmission) {
          interruptNextSubmission = false;
          return route.fulfill({
            json: {
              sessionId: id,
              submission,
              acceptance: "refused",
              refusalReason: "stopping",
              executionId: null,
            },
          });
        }
        tabs = [...tabs, id];
        tabRevision++;
        return route.fulfill({
          json: {
            sessionId: id,
            submission,
            acceptance: "accepted",
            refusalReason: null,
            executionId: submission.submissionId,
          },
        });
      }
      if (operation === "snapshot") {
        if (holdPromotedSnapshot && id !== sessionId) {
          snapshotRequested();
          await promotedSnapshotGate;
        }
        return route.fulfill({
          json: snapshot({
            sessionId: id,
            title: id === sessionId ? "Existing chat" : null,
            promptQueueInterruptId: id === sessionId ? heldQueue : null,
          }),
        });
      }
      if (operation === "user-questions" || operation === "subagents/live")
        return route.fulfill({ json: [] });
    }
    return route.fulfill({ status: 404 });
  });
  await page.goto(`${server.resolvedUrls!.local[0]}new-chat-test`);
  const tabsInHeader = page.locator('.chat-tab-list [role="tab"]');
  const existing = page.locator(`#tab-${sessionId}`);
  await existing.waitFor();
  await page.getByRole("button", { name: "New chat", exact: true }).click();
  const draft = page.getByRole("textbox", { name: "Message" });
  await draft.fill("First message");
  await draft.evaluate((element) => {
    const data = new DataTransfer();
    const bytes = Uint8Array.from(
      atob(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X2ioAAAAASUVORK5CYII=",
      ),
      (character) => character.charCodeAt(0),
    );
    data.items.add(new File([bytes], "image.png", { type: "image/png" }));
    element.dispatchEvent(new ClipboardEvent("paste", { bubbles: true, clipboardData: data }));
  });
  await page.getByRole("list", { name: "Pasted images" }).waitFor();
  assert.deepEqual([created, prepared, uploaded], [0, 0, 0]);
  await page.getByRole("button", { name: "Settings", exact: true }).click();
  await page.getByRole("button", { name: "Close settings" }).click();
  await existing.click();
  await page.getByRole("button", { name: "New chat", exact: true }).click();
  assert.equal(await draft.inputValue(), "First message");
  await page.getByRole("list", { name: "Pasted images" }).waitFor();
  await page.reload();
  await page.getByRole("button", { name: "New chat", exact: true }).click();
  assert.equal(await draft.inputValue(), "First message");
  await page.getByRole("list", { name: "Pasted images" }).waitFor();
  assert.equal(await page.getByRole("button", { name: "Remove image 1" }).count(), 1);
  assert.equal(await tabsInHeader.count(), 1);
  assert.deepEqual([created, prepared, uploaded], [0, 0, 0]);
  const freshScreenshot = join(tmpdir(), "urd-untabbed-fresh-draft.png");
  await page.screenshot({ path: freshScreenshot });
  console.log(`Fresh draft screenshot: ${freshScreenshot}`);
  await page.getByRole("button", { name: "Send", exact: true }).click();
  await preparationHeld;
  const stop = page.getByRole("button", { name: "Stop", exact: true });
  await stop.waitFor();
  assert.equal(await stop.isEnabled(), true, "first Send exposes enabled Stop during preparation");
  await stop.click();
  assert.equal(await draft.inputValue(), "First message", "interrupt preserves the text draft");
  await page.getByRole("list", { name: "Pasted images" }).waitFor();
  assert.equal(await page.getByRole("button", { name: "Remove image 1" }).count(), 1);
  releasePreparation?.();
  await page.getByRole("button", { name: "Send", exact: true }).waitFor();
  assert.equal(submission, undefined, "late preparation must not dispatch a submission POST");
  assert.equal(await draft.inputValue(), "First message");
  await page.getByRole("list", { name: "Pasted images" }).waitFor();
  assert.equal(await page.getByRole("button", { name: "Remove image 1" }).count(), 1);
  // The shared provider fixture does not support images; retain the image through reload,
  // then remove it to submit a valid first message with that provider.
  await page.getByRole("button", { name: "Remove image 1" }).click();
  await page.getByRole("button", { name: "Send", exact: true }).click();
  await draft.waitFor();
  await page.waitForFunction(() =>
    document.querySelector('[aria-label="Message"]')?.hasAttribute("readonly"),
  );
  assert.equal(await draft.isDisabled(), false);
  await draft.press("End");
  await draft.press("X");
  assert.equal(await draft.inputValue(), "First message");
  await Promise.race([
    submitted,
    new Promise<never>((_, reject) => {
      setTimeout(() => reject(new Error("First message was not submitted")), 5_000).unref();
    }),
  ]);
  assert.equal(await tabsInHeader.count(), 1, "pending submission must not create a tab");
  assert.equal(prepared, 2);
  assert.equal(submittedMessage().expectedHistoryRevision, 0);
  await existing.click();
  await draft.fill("Existing chat draft");
  accept?.();
  await page.waitForFunction(
    () => document.querySelectorAll('.chat-tab-list [role="tab"]').length === 2,
  );
  assert.ok(submittedSession);
  assert.equal(
    await existing.getAttribute("aria-selected"),
    "true",
    "background acceptance must not steal selection",
  );
  assert.equal(await draft.inputValue(), "Existing chat draft");
  await page.locator(`#tab-${submittedSession}`).click();
  const acceptedScreenshot = join(tmpdir(), "urd-untabbed-accepted-chat.png");
  await page.screenshot({ path: acceptedScreenshot });
  console.log(`Accepted chat screenshot: ${acceptedScreenshot}`);

  await page.getByRole("button", { name: "New chat", exact: true }).click();
  await draft.fill("Another first message");
  holdPromotedSnapshot = true;
  await page.getByRole("button", { name: "Send", exact: true }).click();
  await promotedSnapshotRequested;
  failNextSubmissionInterrupt = true;
  await page.getByRole("button", { name: "Stop", exact: true }).click();
  await page.getByText(/Interrupt acknowledgement uncertain/).waitFor();
  assert.equal(await page.getByRole("button", { name: "Check", exact: true }).count(), 0);
  holdPromotedSnapshot = false;
  releasePromotedSnapshot();
  await page.waitForFunction(
    () => document.querySelectorAll('.chat-tab-list [role="tab"]').length === 3,
  );
  const acceptedSession = submittedSession!;
  await page.locator(`.chat-tabs #tab-${acceptedSession}[aria-selected="true"]`).waitFor();

  await page.getByRole("button", { name: "New chat", exact: true }).click();
  await draft.fill("Interrupted pending submission");
  pending = new Promise<void>((resolve) => {
    accept = resolve;
  });
  interruptNextSubmission = true;
  const pendingPost = page.waitForRequest((request) =>
    /\/api\/sessions\/[^/]+\/message-submissions$/.test(new URL(request.url()).pathname),
  );
  await page.getByRole("button", { name: "Send", exact: true }).click();
  const post = await pendingPost;
  const activeStop = page.getByRole("button", { name: "Stop", exact: true });
  await activeStop.waitFor();
  assert.equal(
    await activeStop.isEnabled(),
    true,
    "Stop remains enabled while admission is pending",
  );
  const interruptedSubmission = submittedMessage();
  const interruptRequestPromise = page.waitForRequest((request) =>
    new URL(request.url()).pathname.endsWith(
      `/message-submissions/${interruptedSubmission.submissionId}/interrupt`,
    ),
  );
  failNextSubmissionInterrupt = true;
  await activeStop.click();
  await page.getByText("Interrupt could not be confirmed.", { exact: true }).waitFor();
  assert.equal(await draft.inputValue(), "Interrupted pending submission");
  assert.equal(await activeStop.getAttribute("aria-disabled"), "false");
  await activeStop.click();
  await submissionInterrupt;
  const interruptRequest = await interruptRequestPromise;
  assert.equal(interruptRequest.method(), "POST");
  assert.deepEqual(interruptRequest.postDataJSON(), {});
  assert.equal(
    new URL(interruptRequest.url()).pathname,
    `/api/sessions/${submittedSession}/message-submissions/${interruptedSubmission.submissionId}/interrupt`,
  );
  assert.equal(post.method(), "POST");
  assert.equal(await draft.inputValue(), "Interrupted pending submission");
  await page.getByText("Start interrupted.", { exact: true }).waitFor();
  assert.equal(await draft.isEditable(), true, "the original HTTP acknowledgement is still held");
  accept?.();
  const refusal = (await (await post.response())?.json()) as { refusalReason: string };
  assert.equal(refusal.refusalReason, "stopping");
  assert.equal(await draft.inputValue(), "Interrupted pending submission");
  assert.equal(await page.getByRole("button", { name: "Resume", exact: true }).count(), 0);

  await existing.click();
  // An explicit tab selection supersedes a deep link whose snapshot is still pending.
  const delayedSnapshot = page.waitForRequest(`**/api/sessions/${acceptedSession}/snapshot`);
  let releaseSnapshot: (() => void) | undefined;
  const snapshotGate = new Promise<void>((resolve) => {
    releaseSnapshot = resolve;
  });
  t.after(() => releaseSnapshot?.());
  await page.route(`**/api/sessions/${acceptedSession}/snapshot`, async (route) => {
    await snapshotGate;
    await route.fulfill({ json: snapshot({ sessionId: acceptedSession }) });
  });
  await page.evaluate((id) => {
    window.location.hash = id;
  }, acceptedSession);
  await delayedSnapshot;
  await existing.click();
  assert.equal(new URL(page.url()).hash, `#${sessionId}`);
  releaseSnapshot?.();
  assert.equal(await existing.getAttribute("aria-selected"), "true");

  const queuePath = `/api/sessions/${sessionId}/prompt-queue`;
  let releaseQueue!: () => void;
  const queueGate = new Promise<void>((resolve) => {
    releaseQueue = resolve;
  });
  t.after(releaseQueue);
  const queuePost = page.waitForRequest(
    (request) => request.method() === "POST" && new URL(request.url()).pathname === queuePath,
  );
  await page.route(`**${queuePath}`, async (route) => {
    if (route.request().method() !== "POST") return route.fallback();
    const queued = route.request().postDataJSON() as UserMessageSubmission;
    await queueGate;
    return route.fulfill({ json: { sessionId, submission: queued, status: "queued" } });
  });
  await draft.fill("Queue before any run exists");
  await draft.press("Enter");
  const queued = (await queuePost).postDataJSON() as UserMessageSubmission;
  releaseQueue();
  await page.waitForFunction(
    () => document.querySelector<HTMLTextAreaElement>('[aria-label="Message"]')?.value === "",
  );
  const queueInterruptPath = `${queuePath}/${queued.submissionId}/interrupt`;
  await page.route(`**${queueInterruptPath}`, (route) => {
    heldQueue = sessionId;
    return route.fulfill({
      json: { operationId: queued.submissionId, status: "requested", interruptId: heldQueue },
    });
  });
  const queueInterruptRequest = page.waitForRequest(`**${queueInterruptPath}`);
  await draft.fill("A newer draft to preserve");
  await page.evaluate(() => window.setIdleFixtureStreamAvailable(false));
  const disconnected = page.getByText("Disconnected from", { exact: false });
  await disconnected.waitFor();
  await stop.click();
  assert.deepEqual((await queueInterruptRequest).postDataJSON(), {});
  await page.evaluate(() => window.setIdleFixtureStreamAvailable(true));
  await disconnected.waitFor({ state: "hidden" });
  const queueResume = page.getByRole("button", { name: "Resume", exact: true });
  await queueResume.and(page.locator('[aria-disabled="false"]')).waitFor();
  assert.equal(await draft.inputValue(), "A newer draft to preserve");

  // The user removed the held prompt elsewhere, leaving an empty checkpoint.
  // Resume is still a real operation, but there is no execution to interrupt after release.
  const resumePath = `${queuePath}/interrupts/${heldQueue}/resume/`;
  let finishResume!: () => void;
  const resumeGate = new Promise<void>((resolve) => {
    finishResume = resolve;
  });
  t.after(finishResume);
  await page.route(`**${resumePath}*`, async (route) => {
    const operationId = new URL(route.request().url()).pathname.slice(resumePath.length);
    await resumeGate;
    const interruptId = heldQueue;
    heldQueue = null;
    return route.fulfill({ json: { operationId, interruptId, status: "released" } });
  });
  const resumeRequest = page.waitForRequest(`**${resumePath}*`);
  await queueResume.click();
  assert.deepEqual((await resumeRequest).postDataJSON(), {});
  await stop.and(page.locator('[aria-disabled="false"]')).waitFor();
  finishResume();
  await stop.waitFor({ state: "hidden" });
  assert.equal(await draft.inputValue(), "A newer draft to preserve");
});
