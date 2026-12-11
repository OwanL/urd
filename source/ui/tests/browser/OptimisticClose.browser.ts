import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

async function launchFixture(t: TestContext) {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/optimistic-close-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/OptimisticCloseFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  return { browser, url: `${server.resolvedUrls!.local[0]}optimistic-close-test` };
}

void test("Chats contains only tabs in the accessibility tree, even with a menu open", async (t) => {
  const { browser, url } = await launchFixture(t);
  const page = await browser.newPage();
  await page.goto(url);

  const bar = page.locator(".chat-tab-bar");
  const tablist = page.getByRole("tablist", { name: "Chats" });
  const first = page.getByRole("tab", { name: "First chat" });
  const close = page.getByRole("button", { name: "Close First chat" });
  await first.waitFor();

  async function tabNames() {
    const [heading, ...children] = (await tablist.ariaSnapshot()).split("\n");
    assert.equal(heading, '- tablist "Chats":');
    return children.map((child) => child.match(/^  - tab "([^,]+),/)?.[1] ?? child);
  }

  assert.deepEqual(await tabNames(), ["First chat", "Second chat"]);
  assert.match(await bar.ariaSnapshot(), /^- button "Close First chat"$/m);
  await first.press("Shift+F10");
  const menu = page.getByRole("menu", { name: "First chat actions" });
  await menu.waitFor();
  assert.deepEqual(await tabNames(), ["First chat", "Second chat"]);
  assert.match(await bar.ariaSnapshot(), /^- menu "First chat actions":$/m);
  await page.keyboard.press("Escape");
  await menu.waitFor({ state: "hidden" });

  await close.click();
  await first.waitFor({ state: "detached" });
  assert.deepEqual(await tabNames(), ["Second chat"]);
});

void test("closing a chat hides its tab and moves focus before the server responds", async (t) => {
  const { browser, url } = await launchFixture(t);
  const page = await browser.newPage();
  await page.goto(url);

  const first = page.getByRole("tab", { name: "First chat" });
  const second = page.getByRole("tab", { name: "Second chat" });
  const close = page.getByRole("button", { name: "Close First chat" });
  const draft = page.getByRole("textbox", { name: "Message" });
  await first.click();
  await draft.fill("Keep this draft if the close fails");
  const announcement = page.locator(
    '.chat-tab-bar > .tab-announcement[aria-live="polite"][aria-atomic="true"]',
  );
  assert.equal(await announcement.count(), 1, "the live region sits outside the tablist");
  assert.equal(await announcement.textContent(), "");
  await first.focus();
  await close.waitFor();
  const firstTabId = await first.getAttribute("id");
  assert.ok(firstTabId);
  // Hold the departure and neighbor travel so their state can be inspected without a race
  // against the animation clock. Selection's scale animation is deliberately left alone.
  await page.evaluate(() => {
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (frames, options) {
      const animation = animate.call(this, frames, options);
      if (
        this.classList.contains("chat-tab-departure") ||
        (this.classList.contains("chat-tab") &&
          Array.isArray(frames) &&
          "translate" in (frames[0] ?? {}))
      ) {
        animation.pause();
      }
      return animation;
    };
  });
  await page.keyboard.press("Delete");
  await page.waitForFunction(() => window.optimisticClose.closePending);
  await first.waitFor({ state: "detached" });
  const secondId = await second.getAttribute("id");
  await page.waitForFunction((id) => document.activeElement?.id === id, secondId);
  assert.equal(await second.getAttribute("aria-selected"), "true");
  const departure = page.locator(".chat-tab-departure");
  assert.equal(await departure.count(), 1);
  assert.equal(await page.locator(".tab-close-tally").count(), 0, "no reward before confirmation");
  assert.equal(await departure.getAttribute("aria-hidden"), "true");
  assert.equal(await departure.evaluate((element) => (element as HTMLElement).inert), true);
  assert.equal(await departure.locator("[id]").count(), 0);
  assert.equal(await departure.evaluate((element) => element.getAnimations().length), 1);
  const neighborEasing = await second.evaluate((element) => {
    const animations = element.closest(".chat-tab")?.getAnimations() ?? [];
    const travel = animations.find((animation) =>
      (animation.effect as KeyframeEffect).getKeyframes().some((frame) => frame.translate),
    );
    return travel?.effect?.getTiming().easing;
  });
  assert.match(neighborEasing ?? "", /^linear\(/, "the neighboring tab travels with a spring");
  assert.ok(
    neighborEasing!
      .slice(7, -1)
      .split(",")
      .some((point) => parseFloat(point) > 1),
  );
  await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
  await page.waitForFunction(() => {
    const neighbor = document.querySelector('[aria-label^="Second chat"]')?.closest(".chat-tab");
    return !document.querySelector(".chat-tab-departure") && neighbor?.getAnimations().length === 0;
  });
  await page.evaluate(() => document.documentElement.removeAttribute("data-reduced-motion"));

  await draft.fill("Keep working in the next chat");
  await page.evaluate(() => window.optimisticClose.settleClose(409));
  await first.waitFor();
  assert.equal(await page.locator(".tab-close-tally").count(), 0, "a rejection does not tally");
  assert.equal(await second.getAttribute("aria-selected"), "true");
  assert.equal(await draft.evaluate((element) => element === document.activeElement), true);
  assert.equal(await draft.inputValue(), "Keep working in the next chat");
  await first.click();
  assert.equal(await draft.inputValue(), "Keep this draft if the close fails");

  await first.hover();
  await close.click();
  await page.waitForFunction(() => window.optimisticClose.closePending);
  await first.waitFor({ state: "detached" });
  await page.evaluate(() => window.optimisticClose.settleClose(204, 6));
  const tally = page.locator(".tab-close-tally");
  await tally.waitFor();
  assert.match((await tally.locator(".tally-number").textContent())!, /6$/);
  assert.match((await tally.textContent())!, /closed today/);
  assert.equal(await tally.getAttribute("aria-hidden"), "true");
  assert.equal(await announcement.textContent(), "6 closed today");
  await page.waitForFunction(
    (id) => !sessionStorage.getItem("urd.workspace.v1")?.includes(id),
    firstTabId.slice("tab-".length),
  );
  assert.equal(await first.count(), 0);

  await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
  await tally.waitFor({ state: "detached" });
  await second.press("Delete");
  await page.waitForFunction(() => window.optimisticClose.closePending);
  await second.waitFor({ state: "detached" });
  await page.evaluate(() => window.optimisticClose.settleClose(204, 7));
  await tally.waitFor();
  assert.equal(await tally.locator(".tally-number").textContent(), "7");
  assert.equal(await tally.evaluate((node) => node.getAnimations({ subtree: true }).length), 0);
});

void test("a partially scrolled tab still squashes and launches the close dot", async (t) => {
  const { browser, url } = await launchFixture(t);
  const page = await browser.newPage();
  await page.goto(url);
  const first = page.getByRole("tab", { name: "First chat" });
  await first.evaluate((button) => {
    const strip = button.closest<HTMLElement>(".chat-tabs")!;
    strip.style.width = `${button.closest(".chat-tab")!.getBoundingClientRect().width + 10}px`;
  });
  await first.click();
  const close = page.getByRole("button", { name: "Close First chat" });
  const { left, right, tabLeft, tabRight } = await close.evaluate((button) => {
    const strip = button.closest(".chat-tabs")!;
    const tab = button.closest(".chat-tab")!;
    strip.scrollLeft = 40;
    const { left, right } = strip.getBoundingClientRect();
    const { left: tabLeft, right: tabRight } = tab.getBoundingClientRect();
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (frames, options) {
      const animation = animate.call(this, frames, options);
      if (this.matches(".chat-tab-departure, .tally-dot")) animation.pause();
      return animation;
    };
    // Clicking through Playwright can scroll the tab before dispatching the click.
    (button as HTMLButtonElement).click();
    return { left, right, tabLeft, tabRight };
  });
  assert.ok(tabLeft < left && tabRight > left && tabRight <= right, "the left edge is clipped");
  await first.waitFor({ state: "detached" });
  await page.waitForFunction(() => window.optimisticClose.closePending === 1);
  const departure = page.locator(".chat-tab-departure");
  assert.equal(await departure.count(), 1, "the visible part squashes instead of vanishing");
  const hitTests = await departure.evaluate(
    (element, { left, tabRight }) => {
      const tab = element as HTMLElement;
      const { top, height } = tab.getBoundingClientRect();
      const y = top + height / 2;
      // Temporarily opt into hit-testing to inspect the inert preview's paint order and crop.
      tab.inert = false;
      tab.style.pointerEvents = "auto";
      const visible = tab.contains(document.elementFromPoint((left + tabRight) / 2, y));
      const clipped = !tab.contains(document.elementFromPoint(left - 1, y));
      tab.style.removeProperty("pointer-events");
      tab.inert = true;
      return { visible, clipped };
    },
    { left, tabRight },
  );
  assert.deepEqual(
    hitTests,
    { visible: true, clipped: true },
    "the squash paints above the next tab without leaking past the strip edge",
  );
  assert.equal(await page.locator(".tally-dot").count(), 0, "no dot before confirmation");
  await page.evaluate(() => window.optimisticClose.settleClose(204, 6));
  const dot = page.locator(".tally-dot");
  await dot.waitFor();
  assert.ok(
    Math.abs(
      (await dot.evaluate((el) => parseFloat(getComputedStyle(el).left))) - (left + tabRight) / 2,
    ) < 1,
    "the dot starts in the center of the visible part of the tab",
  );
});

void test("a slow close receipt still launches the dot, but only on confirmation", async (t) => {
  const { browser, url } = await launchFixture(t);
  const page = await browser.newPage();
  await page.clock.install();
  await page.goto(url);
  const first = page.getByRole("tab", { name: "First chat" });
  await first.click();
  await first.press("Delete");
  await page.waitForFunction(() => window.optimisticClose.closePending === 1);
  await page.clock.fastForward(600);
  const tally = page.locator(".tab-close-tally");
  assert.equal(await tally.count(), 0);
  await page.evaluate(() => window.optimisticClose.settleClose(204, 6));
  await tally.waitFor();
  assert.equal(await tally.locator(".tally-dot").count(), 1);
});

void test("an out-of-order close receipt does not roll the tally back", async (t) => {
  const { browser, url } = await launchFixture(t);
  const page = await browser.newPage();
  await page.goto(url);
  await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
  const first = page.getByRole("tab", { name: "First chat" });
  const second = page.getByRole("tab", { name: "Second chat" });
  await first.click();
  await first.and(page.locator('[aria-selected="true"]')).waitFor();
  const firstId = (await first.getAttribute("id"))!.slice("tab-".length);
  const secondId = (await second.getAttribute("id"))!.slice("tab-".length);
  await first.press("Delete");
  await second.and(page.locator('[aria-selected="true"]')).waitFor();
  await second.press("Delete");
  await page.waitForFunction(() => window.optimisticClose.closePending === 2);
  await page.evaluate((id) => window.optimisticClose.settleClose(204, 8, id), secondId);
  const tally = page.locator(".tally-number");
  await tally.waitFor();
  await page.evaluate((id) => window.optimisticClose.settleClose(204, 7, id), firstId);
  await page.waitForFunction(
    (id) => !sessionStorage.getItem("urd.workspace.v1")?.includes(id),
    firstId,
  );
  // Let the close handler consume the stale receipt after the workspace update.
  await page.evaluate(() => new Promise<void>((resolve) => requestAnimationFrame(() => resolve())));
  assert.equal(await tally.textContent(), "8");
  assert.equal(await page.locator(".tab-announcement").textContent(), "8 closed today");
});

void test("pinning keeps selection and restores compact ordered tabs on reload", async (t) => {
  const { browser, url } = await launchFixture(t);
  const page = await browser.newPage();
  await page.goto(url);
  const first = page.getByRole("tab", { name: "First chat" });
  const second = page.getByRole("tab", { name: "Second chat" });
  await first.click();
  async function action(tab: typeof first, name: string) {
    await tab.press("Shift+F10");
    await page.getByRole("menuitem", { name, exact: true }).click();
  }
  async function order() {
    return page
      .locator('.chat-tab-list [role="tab"]')
      .evaluateAll((tabs) => tabs.map((tab) => tab.getAttribute("aria-label")?.split(",")[0]));
  }
  await first.and(page.locator('[aria-selected="true"]')).waitFor();
  await action(second, "Pin tab");
  assert.deepEqual(await order(), ["Second chat", "First chat"]);
  assert.equal(await first.getAttribute("aria-selected"), "true");
  assert.equal(
    await second.evaluate((element) =>
      element.closest(".chat-tab")?.classList.contains("is-pinned"),
    ),
    true,
  );
  assert.equal(await page.getByRole("button", { name: "Close Second chat" }).count(), 0);
  await second.press("Shift+F10");
  assert.equal(await page.getByRole("menuitem", { name: "Snooze…" }).isEnabled(), true);
  assert.equal(await page.getByRole("menuitem", { name: "Close chat" }).isEnabled(), true);
  await page.keyboard.press("Escape");
  await first.focus();
  await second.focus();
  await page.getByRole("tooltip").getByText("Second chat", { exact: true }).waitFor();

  await action(first, "Pin tab");
  await first.press("Alt+Shift+ArrowLeft");
  assert.deepEqual(await order(), ["First chat", "Second chat"]);
  // Use the settled slots as mouse targets after the keyboard reorder.
  await page.waitForFunction(() =>
    [...document.querySelectorAll(".chat-tabs .chat-tab")].every(
      (tab) => tab.getAnimations().length === 0,
    ),
  );
  const firstBox = (await first.boundingBox())!;
  const secondBox = (await second.boundingBox())!;
  await page.mouse.move(firstBox.x + firstBox.width / 2, firstBox.y + firstBox.height / 2);
  await page.mouse.down();
  await page.mouse.move(secondBox.x + secondBox.width - 2, secondBox.y + secondBox.height / 2, {
    steps: 8,
  });
  await page.mouse.up();
  assert.deepEqual(await order(), ["Second chat", "First chat"]);
  // The strip is optimistic; reload only once both reorders have reached durable layout.
  const secondId = (await second.getAttribute("id"))!.slice("tab-".length);
  await page.waitForFunction((id) => window.optimisticClose.savedTabIds[0] === id, secondId);
  await first.press("Alt+Shift+ArrowLeft");
  assert.deepEqual(await order(), ["First chat", "Second chat"]);
  const firstId = (await first.getAttribute("id"))!.slice("tab-".length);
  await page.waitForFunction((id) => window.optimisticClose.savedTabIds[0] === id, firstId);
  await page.reload();
  await first.and(page.locator('[aria-selected="true"]')).waitFor();
  await second.waitFor();
  assert.deepEqual(await order(), ["First chat", "Second chat"]);
  assert.equal(await first.getAttribute("aria-selected"), "true");
  assert.equal(
    await second.evaluate((element) =>
      element.closest(".chat-tab")?.classList.contains("is-pinned"),
    ),
    true,
  );
  await action(first, "Unpin tab");
  assert.deepEqual(await order(), ["Second chat", "First chat"]);
  await first.press("Alt+Shift+ArrowLeft");
  assert.deepEqual(
    await order(),
    ["Second chat", "First chat"],
    "keyboard reorder stays within its group",
  );
  await action(second, "Unpin tab");
  assert.equal(await first.getAttribute("aria-selected"), "true");
});

void test("tab order and pins are shared without sharing selection or drafts", async (t) => {
  const { browser, url } = await launchFixture(t);
  const context = await browser.newContext();
  const left = await context.newPage();
  const right = await context.newPage();
  await Promise.all([left.goto(url), right.goto(url)]);
  const leftFirst = left.getByRole("tab", { name: "First chat" });
  const leftSecond = left.getByRole("tab", { name: "Second chat" });
  const rightFirst = right.getByRole("tab", { name: "First chat" });
  const rightSecond = right.getByRole("tab", { name: "Second chat" });
  await leftFirst.click();
  await left.getByRole("textbox", { name: "Message" }).fill("Left draft");
  await rightSecond.click();
  await right.getByRole("textbox", { name: "Message" }).fill("Right draft");
  await Promise.all([
    left.waitForFunction(() => window.optimisticClose.tabReads > 0),
    right.waitForFunction(() => window.optimisticClose.tabReads > 0),
  ]);
  await leftSecond.press("Shift+F10");
  await left.getByRole("menuitem", { name: "Pin tab", exact: true }).click();
  await right.waitForFunction(() => {
    const tabs = document.querySelectorAll('.chat-tab-list [role="tab"]');
    return (
      tabs[0]?.getAttribute("aria-label")?.startsWith("Second chat") &&
      tabs[0]?.closest(".chat-tab")?.classList.contains("is-pinned")
    );
  });
  assert.equal(await leftFirst.getAttribute("aria-selected"), "true");
  assert.equal(await rightSecond.getAttribute("aria-selected"), "true");
  assert.equal(await left.getByRole("textbox", { name: "Message" }).inputValue(), "Left draft");
  assert.equal(await right.getByRole("textbox", { name: "Message" }).inputValue(), "Right draft");

  // Miss the event while hidden; visibility recovery must read the authoritative order.
  const reads = await right.evaluate(() => window.optimisticClose.tabReads);
  await right.evaluate(() => window.optimisticClose.setHidden(true));
  await leftFirst.press("Shift+F10");
  await left.getByRole("menuitem", { name: "Pin tab", exact: true }).click();
  await left.waitForFunction(
    () => JSON.parse(localStorage.getItem("fixture.workspace.tabs")!).revision >= 2,
  );
  await leftFirst.press("Alt+Shift+ArrowLeft");
  await left.waitForFunction(
    () => JSON.parse(localStorage.getItem("fixture.workspace.tabs")!).revision >= 3,
  );
  await left.waitForFunction(() => {
    const tabs = document.querySelectorAll('.chat-tab-list [role="tab"]');
    return tabs[0]?.getAttribute("aria-label")?.startsWith("First chat");
  });
  await right.evaluate(() => window.optimisticClose.setHidden(false));
  await right.waitForFunction((previous) => window.optimisticClose.tabReads > previous, reads);
  await right.waitForFunction(() => {
    const tabs = document.querySelectorAll('.chat-tab-list [role="tab"]');
    return (
      tabs[0]?.getAttribute("aria-label")?.startsWith("First chat") &&
      tabs[0]?.closest(".chat-tab")?.classList.contains("is-pinned")
    );
  });
  assert.equal(await rightSecond.getAttribute("aria-selected"), "true");
  assert.equal(await right.getByRole("textbox", { name: "Message" }).inputValue(), "Right draft");
  await right.reload();
  await rightFirst.waitFor();
  await right.waitForFunction(() => window.optimisticClose.tabReads > 0);
  await right.waitForFunction(() => {
    const tabs = document.querySelectorAll('.chat-tab-list [role="tab"]');
    return (
      tabs[0]?.getAttribute("aria-label")?.startsWith("First chat") &&
      tabs[0]?.closest(".chat-tab")?.classList.contains("is-pinned")
    );
  });
  assert.equal(await rightSecond.getAttribute("aria-selected"), "true");
  assert.equal(await right.getByRole("textbox", { name: "Message" }).inputValue(), "Right draft");
});
