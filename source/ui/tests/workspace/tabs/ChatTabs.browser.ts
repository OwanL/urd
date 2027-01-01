import assert from "node:assert/strict";
import { describe, test } from "node:test";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";
import { focused } from "../../support/ChromeControlsSupport.ts";
import { chatId, startMembershipHost } from "../WorkspaceMembershipHost.ts";

const optimisticClose = viteBrowserFixture("OptimisticCloseFixture");

void describe("Chat tabs", { concurrency: 3 }, () => {
  void test("a pinned question at fractional zoom keeps the tab strip horizontal", async (t) => {
    const pinned = chatId(1);
    const host = await startMembershipHost(t, [pinned, chatId(2), chatId(3)]);
    host.pin(pinned);
    host.status(pinned, "waiting", true);
    const { page, url } = await host.view(pinned);
    await page.goto(url);
    const strip = page.locator(".chat-tabs");
    await strip.locator(".is-pinned .tab-question-marker").waitFor();
    const overflow = await strip.evaluate(async (element) => {
      document.documentElement.style.zoom = "1.25";
      await document.fonts.ready;
      return element.scrollHeight - element.clientHeight;
    });
    assert.equal(overflow, 0);
  });

  void test("closing a chat moves focus immediately, restores drafts on rejection, and only announces confirmed closes", async (t) => {
    const page = await optimisticClose.newPage(t, { reducedMotion: "reduce" });
    await page.goto(await optimisticClose.url());
    const tabs = page.getByRole("tablist", { name: "Chats" });
    const first = page.getByRole("tab", { name: "First chat" });
    const second = page.getByRole("tab", { name: "Second chat" });
    const draft = page.getByRole("textbox", { name: "Message" });
    const announcement = page.locator('.tab-announcement[aria-live="polite"][aria-atomic="true"]');
    const settle = (status: 204 | 409, count?: number, id?: string) =>
      page.evaluate(
        ({ status, count, id }) => window.optimisticClose.settleClose(status, count, id),
        {
          status,
          count,
          id,
        },
      );
    await first.click();
    await draft.fill("Restore this draft");
    await second.press("Shift+F10");
    const menu = page.getByRole("menu", { name: "Second chat actions" });
    await menu.waitFor();
    assert.match(await tabs.ariaSnapshot(), /^- tablist "Chats":\n  - tab [^\n]+\n  - tab [^\n]+$/);
    await menu.getByRole("menuitem", { name: "Pin tab", exact: true }).click();
    await page.locator(".is-pinned").getByRole("tab", { name: "Second chat" }).waitFor();
    assert.equal(await first.getAttribute("aria-selected"), "true");
    assert.equal(await page.getByRole("button", { name: "Close Second chat" }).count(), 0);
    await second.press("Shift+F10");
    await menu.getByRole("menuitem", { name: "Unpin tab", exact: true }).click();
    await menu.waitFor({ state: "hidden" });
    await page.waitForFunction(() => document.activeElement?.getAttribute("role") === "tab");
    await first.press("Delete");
    assert.equal(await page.evaluate(() => window.optimisticClose.closePending), 0);
    assert.equal(await first.count(), 1);
    await page.getByRole("button", { name: "Close First chat" }).click();
    await page.waitForFunction(() => window.optimisticClose.closePending === 1);
    await first.waitFor({ state: "detached" });
    await page.evaluate(() => new Promise(requestAnimationFrame));
    assert.equal(await focused(second), true, "focus the surviving tab while its pane is loading");
    await page.evaluate(() => window.optimisticClose.releaseSecondTranscript());
    await page.waitForFunction(
      () => document.activeElement?.getAttribute("aria-selected") === "true",
    );
    assert.equal(await focused(second), true);
    assert.equal(await announcement.textContent(), "Second chat unpinned");

    await draft.fill("Keep working here");
    await settle(409);
    await first.waitFor();
    assert.equal(await second.getAttribute("aria-selected"), "true");
    assert.equal(await focused(draft), true);
    assert.equal(await draft.inputValue(), "Keep working here");
    await first.click();
    assert.equal(await draft.inputValue(), "Restore this draft");
    const firstId = (await first.getAttribute("id"))!.slice("tab-".length);
    const secondId = (await second.getAttribute("id"))!.slice("tab-".length);
    await page.getByRole("button", { name: "Close First chat" }).click();
    await second.and(page.locator('[aria-selected="true"]')).waitFor();
    await page.getByRole("button", { name: "Close Second chat" }).click();
    await page.waitForFunction(() => window.optimisticClose.closePending === 2);
    // Receipts belong to the current header, even if the strip that issued them is gone.
    const liveRegion = await announcement.elementHandle();
    await page.setViewportSize({ width: 390, height: 844 });
    await page.getByRole("button", { name: "Open sessions" }).waitFor();
    assert.ok(await liveRegion.evaluate((region) => region.isConnected));
    await settle(204, 7, secondId);
    await page.locator(".tally-chip").waitFor();
    assert.equal(await page.locator(".compact-tally .tally-number").count(), 1);
    assert.equal(await announcement.textContent(), "7 closed today");
    await settle(204, 6, firstId);
    await page.waitForFunction(
      (id) => !sessionStorage.getItem("urd.workspace.v1")?.includes(id),
      firstId,
    );
    // The close handler consumes the receipt after the workspace update.
    await page.evaluate(() => new Promise(requestAnimationFrame));
    assert.equal(await announcement.textContent(), "7 closed today");
    assert.equal(await first.count(), 0);
  });
});
