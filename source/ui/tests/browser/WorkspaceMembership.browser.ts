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
