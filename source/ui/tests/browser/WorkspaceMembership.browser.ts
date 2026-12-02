import assert from "node:assert/strict";
import test from "node:test";
import type { Page } from "playwright";
import { chatId, registrationLimit, startMembershipHost } from "./WorkspaceMembershipHost.ts";

const readingId = chatId(1);
const tab = (page: Page, id: string) => page.locator(`#tab-${id}`);
const draft = (page: Page) => page.getByRole("textbox", { name: "Message" });

function waitForRegistration(page: Page, selected: string) {
  return page.waitForResponse(
    (response) =>
      response.status() === 204 &&
      new URL(response.url()).pathname.startsWith("/api/events/") &&
      (response.request().postDataJSON() as { watched: string[] }).watched.includes(selected),
  );
}

void test(
  "an unregistered chat closes across views without disrupting the reading view",
  { timeout: 20_000 },
  async (t) => {
    const ids = Array.from({ length: registrationLimit + 1 }, (_, index) => chatId(index + 1));
    const closingId = ids.at(-1)!;
    const host = await startMembershipHost(t, ids);
    const left = await host.view(closingId);
    const right = await host.view(readingId);
    await Promise.all([
      waitForRegistration(left.page, closingId),
      waitForRegistration(right.page, readingId),
      left.page.goto(left.url),
      right.page.goto(right.url),
    ]);

    const closingTab = tab(right.page, closingId);
    await closingTab.waitFor({ state: "attached" });
    assert.equal(right.view.open.length, registrationLimit);
    assert.ok(
      !right.view.open.includes(closingId),
      "the right view cannot get a targeted status for this chat",
    );
    await left.page
      .getByRole("button", { name: `Close Chat ${ids.length}` })
      .waitFor({ state: "attached" });

    await draft(right.page).fill("Keep this draft while another view closes a chat");
    const conversation = right.page.getByRole("region", { name: "Conversation" });
    await conversation.getByRole("button", { name: "History compacted" }).last().waitFor();
    await conversation.evaluate((element) => {
      element.scrollTop = Math.round((element.scrollHeight - element.clientHeight) / 2);
    });
    await right.page.getByRole("button", { name: "Jump to latest" }).waitFor();
    const anchor = await conversation.evaluate((element) => {
      const top = element.getBoundingClientRect().top;
      const row = [...element.querySelectorAll("[data-message]")].find(
        (candidate) => candidate.getBoundingClientRect().top >= top,
      )!;
      return { key: row.getAttribute("data-message")!, top: row.getBoundingClientRect().top };
    });

    const before = right.view.listReads;
    host.pin(readingId);
    await right.page.locator(`.is-pinned #tab-${readingId}`).waitFor();
    assert.equal(right.view.listReads, before, "tab layout invalidation only reads order and pins");
    assert.equal(await closingTab.count(), 1);

    const firstRead = host.holdNextList(right.view);
    await tab(left.page, closingId).press("Delete");
    await firstRead.started;
    assert.deepEqual(host.closed, [closingId]);
    assert.equal(
      await closingTab.count(),
      1,
      "membership is unchanged until the list read completes",
    );

    const layoutBarrier = right.page.waitForResponse("**/api/workspace/tabs");
    const burst = Array.from({ length: 12 }, () => "sessions-changed" as const);
    host.emit(right.view, [...burst, "workspace-tabs-changed"]);
    await layoutBarrier;
    assert.equal(
      right.view.listReads,
      before + 1,
      "an invalidation burst does not overlap list reads",
    );

    const trailingRead = host.holdNextList(right.view);
    firstRead.release();
    await trailingRead.started;
    assert.equal(await closingTab.count(), 1, "an invalidated enumeration does not reconcile tabs");
    trailingRead.release();
    await closingTab.waitFor({ state: "detached" });
    assert.equal(right.view.listReads, before + 2, "the burst coalesces to one trailing list read");
    assert.equal(await tab(right.page, readingId).getAttribute("aria-selected"), "true");
    assert.equal(
      await draft(right.page).inputValue(),
      "Keep this draft while another view closes a chat",
    );
    assert.equal(
      await draft(right.page).evaluate((element) => element === document.activeElement),
      true,
    );
    // Dropping to 128 tabs removes the limit warning above the transcript. The same
    // line should stay in place on screen even if the scroll container itself moves.
    const top = await conversation
      .locator(`[data-message="${anchor.key}"]`)
      .evaluate((element) => element.getBoundingClientRect().top);
    assert.ok(Math.abs(top - anchor.top) <= 1, `reading anchor moved from ${anchor.top} to ${top}`);
  },
);

void test(
  "a transient first session-list failure recovers without reloading",
  { timeout: 15_000 },
  async (t) => {
    const host = await startMembershipHost(t, [readingId]);
    const { page, url, view } = await host.view(readingId, true);
    let pageLoads = 0;
    page.on("domcontentloaded", () => pageLoads++);
    const failure = page.waitForResponse(
      (response) =>
        new URL(response.url()).pathname === "/api/sessions" && response.status() === 503,
    );
    await Promise.all([page.goto(url), failure]);
    await page.locator(`#tab-${readingId}[aria-selected=true]`).waitFor();
    await page.getByRole("button", { name: "Retry loading chats" }).waitFor({ state: "detached" });
    assert.ok(view.listReads >= 2);
    assert.equal(pageLoads, 1);
  },
);

void test(
  "focus and SSE reconnect recover missed membership changes",
  { timeout: 15_000 },
  async (t) => {
    const addedBeforeFocus = chatId(2);
    const addedBeforeReconnect = chatId(3);
    const host = await startMembershipHost(t, [readingId]);
    const { page, url, view } = await host.view(readingId);
    await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
    await draft(page).fill("Keep this draft through both catch-ups");

    host.sessions.add(addedBeforeFocus);
    assert.equal(await tab(page, addedBeforeFocus).count(), 0);
    assert.equal(await page.evaluate(() => document.visibilityState), "visible");
    await page.evaluate(() => window.dispatchEvent(new Event("focus")));
    await tab(page, addedBeforeFocus).waitFor({ state: "attached" });

    host.sessions.add(addedBeforeReconnect);
    assert.equal(await tab(page, addedBeforeReconnect).count(), 0);
    const connected = view.connections;
    view.stream!.end();
    await tab(page, addedBeforeReconnect).waitFor({ state: "attached" });
    assert.ok(view.connections > connected);
    assert.equal(await tab(page, readingId).getAttribute("aria-selected"), "true");
    assert.equal(await draft(page).inputValue(), "Keep this draft through both catch-ups");
  },
);

const workingId = chatId(3);
const rightId = chatId(4);

async function assertSelection(page: Page, expected: string | null) {
  const selected = page.getByRole("tab", { selected: true });
  if (expected === null) {
    assert.equal(await selected.count(), 0, "New chat has no selected tab");
    await page.locator('#chat-view[aria-label="New chat"]').waitFor();
  } else {
    assert.deepEqual(await selected.evaluateAll((tabs) => tabs.map((tab) => tab.id)), [
      `tab-${expected}`,
    ]);
    await page.locator(`#chat-view[aria-labelledby="tab-${expected}"]`).waitFor();
  }
  await page.waitForFunction(
    (hash) => window.location.hash === hash,
    expected ? `#${expected}` : "",
  );
}

for (const { name, ids, active, expected, removal } of [
  {
    name: "closing the last visible tab opens New chat before acknowledgement",
    ids: [readingId, workingId],
    active: readingId,
    expected: null,
    removal: "local",
  },
  {
    name: "closing the active tab skips hidden work to select the visible right neighbour",
    ids: [readingId, chatId(2), workingId, rightId],
    active: chatId(2),
    expected: rightId,
    removal: "local",
  },
  {
    name: "membership refresh selects the nearest visible left neighbour if no right tab survives",
    ids: [readingId, chatId(2), rightId, workingId],
    active: rightId,
    expected: chatId(2),
    removal: "membership",
  },
  {
    name: "remote removal of the active tab leaves background work in the menu",
    ids: [readingId, workingId],
    active: readingId,
    expected: null,
    removal: "remote",
  },
  {
    name: "reloading after the saved active chat disappears does not select background work",
    ids: [readingId, workingId],
    active: readingId,
    expected: null,
    removal: "reload",
  },
]) {
  void test(name, { timeout: 20_000 }, async (t) => {
    const host = await startMembershipHost(t, ids);
    host.status(workingId, "running");
    const { page, url, view } = await host.view(active);
    await Promise.all([page.goto(url), waitForRegistration(page, active)]);
    const working = page.getByRole("button", { name: "Working sessions" });
    const removed = tab(page, active);
    await working.waitFor();
    await tab(page, workingId).waitFor({ state: "detached" });
    await assertSelection(page, active);

    const verifyFallback = async () => {
      await removed.waitFor({ state: "detached" });
      await assertSelection(page, expected);
      await working.waitFor();
      assert.equal(await tab(page, workingId).count(), 0);
    };
    if (removal === "local") {
      let release!: () => void;
      const held = new Promise<void>((resolve) => {
        release = resolve;
      });
      const closeUrl = `**/api/sessions/${active}/close`;
      await page.route(closeUrl, async (route) => {
        await held;
        await route.continue();
      });
      try {
        const closeStarted = page.waitForRequest(closeUrl);
        await removed.press("Delete");
        await closeStarted;
        await verifyFallback();
        assert.deepEqual(host.closed, [], "the server has not acknowledged the close yet");
      } finally {
        release();
      }
    } else if (removal === "membership") {
      host.sessions.delete(active);
      host.emit(view, ["sessions-changed"]);
      await verifyFallback();
    } else if (removal === "remote") {
      const other = await host.view(active);
      await Promise.all([other.page.goto(other.url), waitForRegistration(other.page, active)]);
      await tab(other.page, active).press("Delete");
      await verifyFallback();
    } else {
      host.sessions.delete(active);
      await page.reload();
      await working.or(tab(page, workingId)).waitFor();
      await verifyFallback();
    }
  });
}

void test(
  "working sessions move between the strip and a keyboard-accessible menu without stealing focus",
  { timeout: 20_000 },
  async (t) => {
    const ids = Array.from({ length: 5 }, (_, index) => chatId(index + 1));
    const host = await startMembershipHost(t, ids);
    host.pin(ids[4]!);
    const { page, url, view } = await host.view(readingId);
    await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
    await tab(page, ids[4]!).waitFor();
    await draft(page).fill("Keep focus during status changes");

    host.status(ids[0]!, "running");
    host.status(ids[1]!, "running");
    host.status(ids[2]!, "waiting");
    host.status(ids[3]!, "compacting");
    host.status(ids[4]!, "running");
    const trigger = page.getByRole("button", { name: "Working sessions" });
    await trigger.waitFor();
    await tab(page, ids[1]!).waitFor({ state: "detached" });
    await tab(page, ids[2]!).waitFor({ state: "detached" });
    await tab(page, ids[3]!).waitFor({ state: "detached" });
    assert.equal(await tab(page, ids[0]!).count(), 1, "active work stays in the strip");
    assert.equal(await tab(page, ids[4]!).count(), 1, "pinned work stays in the strip");
    assert.equal(await draft(page).evaluate((element) => element === document.activeElement), true);
    assert.ok(!view.usageReads.some((id) => ids.slice(1, 4).includes(id)));

    await trigger.focus();
    await page.keyboard.press("Enter");
    const dialog = page.getByRole("dialog", { name: "Working sessions" });
    await dialog.waitFor();
    for (const number of [2, 3, 4])
      await dialog.getByRole("button", { name: new RegExp(`Chat ${number}`) }).waitFor();
    assert.equal(await dialog.getByRole("button").count(), 3);
    await page.waitForFunction(() => {
      const metrics = [...document.querySelectorAll(".working-session-metrics")];
      return (
        metrics.length === 3 && metrics.every((element) => element.textContent?.includes("$1.23"))
      );
    });
    assert.ok(ids.slice(1, 4).every((id) => view.usageReads.includes(id)));
    assert.match(await dialog.innerText(), /\$1\.23/);
    await page.keyboard.press("Escape");
    await dialog.waitFor({ state: "hidden" });
    assert.equal(await trigger.evaluate((element) => element === document.activeElement), true);

    await trigger.press("Enter");
    await dialog.getByRole("button", { name: /Chat 2/ }).waitFor();
    await page.keyboard.press("ArrowDown");
    assert.equal(
      await dialog
        .getByRole("button", { name: /Chat 3/ })
        .evaluate((element) => element === document.activeElement),
      true,
    );
    await page.keyboard.press("Enter");
    await tab(page, ids[2]!).waitFor();
    assert.equal(await tab(page, ids[2]!).getAttribute("aria-selected"), "true");
    host.status(readingId, "idle");
    await tab(page, readingId).waitFor();
    await tab(page, readingId).click();
    await draft(page).focus();
    await tab(page, ids[2]!).waitFor({ state: "detached" });

    host.status(ids[1]!, "idle");
    host.status(ids[2]!, "waiting", true);
    await tab(page, ids[1]!).waitFor();
    await tab(page, ids[2]!).waitFor();
    assert.equal(await draft(page).evaluate((element) => element === document.activeElement), true);

    await page.evaluate((id) => (window.location.hash = id), ids[3]!);
    await page.locator(`#tab-${ids[3]}[aria-selected=true]`).waitFor();
    await assertSelection(page, ids[3]!);
    await tab(page, readingId).click();
    await draft(page).focus();
    await tab(page, ids[3]!).waitFor({ state: "detached" });
    host.disconnect(view);
    await tab(page, ids[3]!).waitFor();
    await trigger.waitFor({ state: "detached" });
    assert.equal(await draft(page).evaluate((element) => element === document.activeElement), true);
    assert.deepEqual(
      await page
        .locator(".chat-tab")
        .evaluateAll((tabs) => tabs.map((element) => element.getAttribute("data-tab-id"))),
      [ids[4], ids[0], ids[1], ids[2], ids[3]],
    );
    const bounds = await tab(page, ids[4]!).evaluate((element) => {
      const tabBounds = element.getBoundingClientRect();
      const avatarBounds = element.querySelector(".tab-pin-avatar")!.getBoundingClientRect();
      return {
        tab: { width: tabBounds.width, height: tabBounds.height },
        avatar: { width: avatarBounds.width, height: avatarBounds.height },
      };
    });
    assert.ok(Math.abs(bounds.tab.width - bounds.avatar.width) <= 1);
    assert.ok(Math.abs(bounds.tab.height - bounds.avatar.height) <= 1);
  },
);
