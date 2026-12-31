import assert from "node:assert/strict";
import { describe, test } from "node:test";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";
import { focused } from "../../support/ChromeControlsSupport.ts";
import { afterPaint } from "../../support/AfterPaint.ts";

const tabScroll = viteBrowserFixture("ChatTabsScrollFixture", { mobileViewport: true });
const optimisticClose = viteBrowserFixture("OptimisticCloseFixture");

void describe("Chat tabs", { concurrency: 3 }, () => {
  void test("touch and wheel scrolling preserve selection; drag cancellation and modifier shortcuts do not disrupt tabs", async (t) => {
    const page = await tabScroll.newPage(t, {
      viewport: { width: 768, height: 300 },
      hasTouch: true,
      isMobile: true,
      reducedMotion: "reduce",
    });
    await page.goto(await tabScroll.url());
    const strip = page.locator(".chat-tabs");
    const first = page.getByRole("tab", { name: "Chat number 0" });
    const second = page.getByRole("tab", { name: "Chat number 1" });
    const reorders = page.locator("output");
    const bounds = (await strip.boundingBox())!;
    const y = bounds.y + bounds.height / 2;
    const x = bounds.x + bounds.width - 45;
    const cdp = await page.context().newCDPSession(page);

    async function assertScrolled() {
      await page.waitForFunction(() => document.querySelector(".chat-tabs")!.scrollLeft > 0);
      assert.equal(await first.getAttribute("aria-selected"), "true");
      assert.equal(await reorders.textContent(), "0");
    }

    await page.mouse.move(x, y);
    await page.mouse.wheel(0, 220);
    await assertScrolled();
    await strip.evaluate((element) => (element.scrollLeft = 0));
    await cdp.send("Input.dispatchTouchEvent", { type: "touchStart", touchPoints: [{ x, y }] });
    for (const distance of [35, 80, 135, 185]) {
      await cdp.send("Input.dispatchTouchEvent", {
        type: "touchMove",
        touchPoints: [{ x: x - distance, y }],
      });
    }
    await cdp.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
    await assertScrolled();
    await page.getByRole("button", { name: "Activate last chat" }).click();
    const last = page.getByRole("tab", { name: "Chat number 9", selected: true });
    await last.waitFor();
    await page.waitForFunction(() => {
      const tab = document.getElementById("tab-chat-9")!.getBoundingClientRect();
      const frame = document.querySelector(".chat-tabs")!.getBoundingClientRect();
      return tab.left >= frame.left - 1 && tab.right <= frame.right + 1;
    });

    await first.click();
    await strip.evaluate((element) => (element.scrollLeft = 0));
    const order = () =>
      strip.getByRole("tab").evaluateAll((tabs) => tabs.slice(0, 2).map(({ id }) => id));
    async function drag() {
      await first.hover();
      const target = (await second.boundingBox())!;
      await page.mouse.down();
      await page.mouse.move(target.x + target.width / 2, y);
      await strip.locator('.is-dragging[data-tab-id="chat-0"]').waitFor();
    }
    await drag();
    await page.keyboard.press("Escape");
    await page.mouse.up();
    assert.deepEqual(await order(), ["tab-chat-0", "tab-chat-1"]);
    assert.equal(await reorders.textContent(), "0");
    await drag();
    await page.mouse.up();
    assert.deepEqual(await order(), ["tab-chat-1", "tab-chat-0"]);
    assert.equal(await reorders.textContent(), "1");
    assert.equal(await first.getAttribute("aria-keyshortcuts"), null);

    await first.press("Alt+Shift+ArrowLeft");
    await first.press("Alt+Shift+ArrowRight");
    assert.deepEqual(await order(), ["tab-chat-1", "tab-chat-0"]);
    assert.equal(await first.getAttribute("aria-selected"), "true");
    assert.equal(await focused(first), true);

    await first.press("ArrowLeft");
    await afterPaint(page); // Tab focus follows selection on the next animation frame.
    assert.deepEqual(await order(), ["tab-chat-1", "tab-chat-0"]);
    assert.equal(await second.getAttribute("aria-selected"), "true");
    assert.equal(await focused(second), true);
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
