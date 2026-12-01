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
      '<!doctype html><script type="module" src="/tests/browser/RemovedProviderFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  page.setDefaultTimeout(5_000);
  let tabs: string[] = [sessionId];
  let tabRevision = 0;
  let prepared = 0;
  let created = 0;
  let uploaded = 0;
  let submission: UserMessageSubmission | undefined;
  let submittedSession: string | undefined;
  let markSubmitted: (() => void) | undefined;
  const submitted = new Promise<void>((resolve) => {
    markSubmitted = resolve;
  });
  let accept: (() => void) | undefined;
  const pending = new Promise<void>((resolve) => {
    accept = resolve;
  });
  t.after(() => accept?.());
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
        if (method === "PUT") prepared++;
        return route.fulfill({ json: { sessionId: id, status: "prepared" } });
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
      if (operation === "snapshot")
        return route.fulfill({
          json: snapshot({ sessionId: id, title: id === sessionId ? "Existing chat" : null }),
        });
      if (operation === "history")
        return route.fulfill({
          json: {
            sessionId: id,
            historyRevision: 7,
            entries: [],
            toolLabels: {},
            settlements: [],
            hasBefore: false,
            hasAfter: false,
          },
        });
      if (operation === "user-questions" || operation === "subagents/live")
        return route.fulfill({ json: [] });
    }
    return route.fulfill({ status: 404 });
  });
  await page.goto(`${server.resolvedUrls!.local[0]}new-chat-test`);
  const tabsInHeader = page.locator('[role="tablist"][aria-label="Chats"] [role="tab"]');
  const existing = tabsInHeader.first();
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
  assert.equal(prepared, 1);
  assert.equal(submission?.expectedHistoryRevision, 0);
  await existing.click();
  await draft.fill("Existing chat draft");
  accept?.();
  await page.waitForFunction(
    () =>
      document.querySelectorAll('[role="tablist"][aria-label="Chats"] [role="tab"]').length === 2,
  );
  assert.ok(submittedSession);
  assert.equal(
    await existing.getAttribute("aria-selected"),
    "true",
    "background acceptance must not steal selection",
  );
  assert.equal(await draft.inputValue(), "Existing chat draft");
  await tabsInHeader.nth(1).click();
  const acceptedScreenshot = join(tmpdir(), "urd-untabbed-accepted-chat.png");
  await page.screenshot({ path: acceptedScreenshot });
  console.log(`Accepted chat screenshot: ${acceptedScreenshot}`);

  await page.getByRole("button", { name: "New chat", exact: true }).click();
  await draft.fill("Another first message");
  await page.getByRole("button", { name: "Send", exact: true }).click();
  await page.waitForFunction(
    () =>
      document.querySelectorAll('[role="tablist"][aria-label="Chats"] [role="tab"]').length === 3,
  );
  assert.equal(
    await tabsInHeader.nth(2).getAttribute("aria-selected"),
    "true",
    "foreground acceptance selects the new chat",
  );

  await existing.click();
  // An explicit tab selection supersedes a deep link whose snapshot is still pending.
  const delayedSnapshot = page.waitForRequest(`**/api/sessions/${submittedSession}/snapshot`);
  let releaseSnapshot: (() => void) | undefined;
  const snapshotGate = new Promise<void>((resolve) => {
    releaseSnapshot = resolve;
  });
  t.after(() => releaseSnapshot?.());
  await page.route(`**/api/sessions/${submittedSession}/snapshot`, async (route) => {
    await snapshotGate;
    await route.fulfill({ json: snapshot({ sessionId: submittedSession! }) });
  });
  await page.evaluate((id) => {
    window.location.hash = id;
  }, submittedSession!);
  await delayedSnapshot;
  await existing.click();
  assert.equal(new URL(page.url()).hash, `#${sessionId}`);
  releaseSnapshot?.();
  assert.equal(await existing.getAttribute("aria-selected"), "true");
});
