import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("tab strip scrolls without activation or reorder, while mouse dragging still reorders", async (t) => {
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/chat-tabs-scroll-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><meta name="viewport" content="width=device-width, initial-scale=1"><script type="module" src="/tests/browser/ChatTabsScrollFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage({
    viewport: { width: 500, height: 300 },
    hasTouch: true,
    isMobile: true,
  });
  const url = `${server.resolvedUrls!.local[0]}chat-tabs-scroll-test`;
  const strip = page.getByRole("tablist", { name: "Chats" });

  async function checkScrolledWithoutActivation() {
    await page.waitForFunction(() => document.querySelector(".chat-tabs")!.scrollLeft > 0, null, {
      timeout: 2_000,
    });
    assert.equal(await page.getByRole("tab", { selected: true }).getAttribute("id"), "tab-chat-0");
    assert.equal(await page.locator("output").textContent(), "0");
  }

  await t.test("programmatically activated offscreen tab is revealed", async () => {
    await page.goto(url);
    await page.getByRole("button", { name: "Activate last chat" }).click();
    await page.waitForFunction(
      () => {
        const scroller = document.querySelector(".chat-tabs");
        const tab = scroller
          ?.querySelector('#tab-chat-9[aria-selected="true"]')
          ?.closest(".chat-tab");
        if (!scroller || !tab || scroller.scrollLeft <= 0) return false;
        const scrollerBounds = scroller.getBoundingClientRect();
        const tabBounds = tab.getBoundingClientRect();
        // Chromium can round the maximum scroll offset differently from the tab's bounds.
        const tolerance = 1;
        return (
          tabBounds.left >= scrollerBounds.left - tolerance &&
          tabBounds.right <= scrollerBounds.right + tolerance
        );
      },
      null,
      { timeout: 2_000 },
    );
  });

  await t.test("only edges that conceal more tabs fade", async () => {
    await page.goto(url);
    const scroller = page.locator(".chat-tabs");

    async function expectFades(left: boolean, right: boolean) {
      await page.waitForFunction(
        ([left, right]) => {
          const frame = document.querySelector(".chat-tabs-frame");
          return (
            !!frame &&
            (getComputedStyle(frame, "::before").content !== "none") === left &&
            (getComputedStyle(frame, "::after").content !== "none") === right
          );
        },
        [left, right],
        { timeout: 2_000 },
      );
    }

    await expectFades(false, true);
    await scroller.evaluate((element) => (element.scrollLeft = 120));
    await expectFades(true, true);
    await scroller.evaluate((element) => (element.scrollLeft = element.scrollWidth));
    await expectFades(true, false);
    await strip.evaluate((element) => (element.style.minWidth = "2000px"));
    await expectFades(false, false);
  });

  await t.test("vertical wheel scrolls horizontally", async () => {
    await page.goto(url);
    await strip.hover();
    await page.mouse.wheel(0, 220);
    await checkScrolledWithoutActivation();
  });

  await t.test("native touch swipe scrolls horizontally", async () => {
    await page.goto(url);
    const bounds = (await strip.boundingBox())!;
    const session = await page.context().newCDPSession(page);
    const y = bounds.y + bounds.height / 2;
    const x = bounds.x + bounds.width - 45;
    await session.send("Input.dispatchTouchEvent", { type: "touchStart", touchPoints: [{ x, y }] });
    for (let distance = 20; distance <= 180; distance += 20)
      await session.send("Input.dispatchTouchEvent", {
        type: "touchMove",
        touchPoints: [{ x: x - distance, y }],
      });
    await session.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
    await checkScrolledWithoutActivation();
  });

  async function holdTabAnimations() {
    await page.evaluate(() => {
      const animate = Element.prototype.animate;
      Element.prototype.animate = function (frames, options) {
        const animation = animate.call(this, frames, options);
        if (this.classList.contains("chat-tab")) animation.pause();
        return animation;
      };
    });
  }

  const firstTab = page.getByRole("tab", { name: "Chat number 0" });
  const draggedTab = page.locator('[data-tab-id="chat-0"]');

  await t.test(
    "selection motion is interrupted on reselection and respects reduced motion",
    async () => {
      for (const reducedMotion of ["no-preference", "reduce"] as const) {
        await page.emulateMedia({ reducedMotion });
        await page.goto(url);
        await holdTabAnimations();
        const second = page.getByRole("tab", { name: "Chat number 1" });
        const secondContainer = page.locator('[data-tab-id="chat-1"]');
        await second.click();
        assert.equal(
          await secondContainer.evaluate((tab) => tab.getAnimations().length > 0),
          reducedMotion === "no-preference",
        );
        await firstTab.click();
        assert.equal(await firstTab.getAttribute("aria-selected"), "true");
        assert.equal(await secondContainer.evaluate((tab) => tab.getAnimations().length), 0);
      }
      await page.emulateMedia({ reducedMotion: "no-preference" });
    },
  );

  await t.test(
    "mouse drop starts at the held position and springs into the committed order",
    async () => {
      await page.goto(url);
      await holdTabAnimations();
      const first = (await firstTab.boundingBox())!;
      const second = (await page.getByRole("tab", { name: "Chat number 1" }).boundingBox())!;
      const y = first.y + first.height / 2;
      const scrollWidth = await page.locator(".chat-tabs").evaluate((strip) => strip.scrollWidth);
      await page.mouse.move(first.x + first.width / 2, y);
      await page.mouse.down();
      await page.mouse.move(second.x + second.width - 10, y, { steps: 10 });
      const heldLeft = (await draggedTab.boundingBox())!.x;
      const neighbor = page.locator('[data-tab-id="chat-1"]');
      assert.ok(
        (await neighbor.boundingBox())!.x < second.x - first.width + 20,
        "the gap opens immediately, leaving only a few pixels to spring into place",
      );
      const transition = await neighbor.evaluate((tab) => getComputedStyle(tab).transitionProperty);
      assert.equal(transition, "translate", "the main drag transform should not trail the pointer");
      await page.mouse.up();
      await page.waitForFunction(() => document.querySelector("output")!.textContent === "1");
      assert.equal(await page.locator(".chat-tab").first().getAttribute("data-tab-id"), "chat-1");
      assert.ok(Math.abs((await draggedTab.boundingBox())!.x - heldLeft) < 1);
      const motion = await draggedTab.evaluate((tab) =>
        tab.getAnimations().map(({ effect }) => ({
          duration: Number(effect?.getTiming().duration),
          rebound: (effect as KeyframeEffect)
            .getKeyframes()
            .find((frame) => typeof frame.scale === "string" && frame.scale.includes(" "))?.easing,
        })),
      );
      const spring = motion.find(({ rebound }) => rebound)?.rebound;
      assert.ok(
        motion.every(({ duration }) => duration <= 150),
        "the whole drop settles quickly",
      );
      assert.match(spring ?? "", /^linear\(/);
      assert.ok(
        spring!
          .slice(7, -1)
          .split(",")
          .some((point) => parseFloat(point) > 1),
      );
      assert.equal(
        await page.locator(".chat-tabs").evaluate((strip) => strip.scrollWidth),
        scrollWidth,
      );
      await page.waitForFunction(() => document.activeElement?.id === "tab-chat-0");
    },
  );

  await t.test("a drop just below the tab still commits the visible reorder", async () => {
    await page.goto(url);
    const first = (await firstTab.boundingBox())!;
    const second = (await page.getByRole("tab", { name: "Chat number 1" }).boundingBox())!;
    const stripBounds = (await strip.boundingBox())!;
    const y = first.y + first.height / 2;
    await page.mouse.move(first.x + first.width / 2, y);
    await page.mouse.down();
    await page.mouse.move(second.x + second.width - 10, y, { steps: 10 });
    await page.mouse.move(second.x + second.width - 10, stripBounds.y + stripBounds.height + 5);
    await page.mouse.up();
    await page.waitForFunction(() => document.querySelector("output")!.textContent === "1");
    assert.equal(await page.locator(".chat-tab").first().getAttribute("data-tab-id"), "chat-1");
  });

  for (const cancel of ["Escape", "dropping well outside the strip"]) {
    await t.test(`${cancel} cancels the drag without snapping or reordering`, async () => {
      await page.goto(url);
      await holdTabAnimations();
      const first = (await firstTab.boundingBox())!;
      const second = (await page.getByRole("tab", { name: "Chat number 1" }).boundingBox())!;
      const y = first.y + first.height / 2;
      const targetX = second.x + second.width - 10;
      await page.mouse.move(first.x + first.width / 2, y);
      await page.mouse.down();
      await page.mouse.move(targetX, y, { steps: 10 });
      const heldLeft = (await draggedTab.boundingBox())!.x;
      if (cancel === "Escape") await page.keyboard.press("Escape");
      else await page.mouse.move(targetX, y + first.height + 20);
      await page.mouse.up();
      assert.equal(await page.locator("output").textContent(), "0");
      assert.ok(Math.abs((await draggedTab.boundingBox())!.x - heldLeft) < 1);
      assert.equal(await page.locator(".chat-tab").first().getAttribute("data-tab-id"), "chat-0");
    });
  }

  await t.test(
    "edge pressure springs back without changing the order or scroll range",
    async () => {
      await page.goto(url);
      await holdTabAnimations();
      const scroller = page.locator(".chat-tabs");
      const { x: edge } = (await scroller.boundingBox())!;
      const tab = (await firstTab.boundingBox())!;
      const scrollWidth = await scroller.evaluate((strip) => strip.scrollWidth);
      const y = tab.y + tab.height / 2;
      await page.mouse.move(tab.x + tab.width / 2, y);
      await page.mouse.down();
      await page.mouse.move(edge + 3, y);
      const scale = await draggedTab.evaluate((element) => getComputedStyle(element).scale);
      assert.ok(parseFloat(scale) < 1, "the held tab compresses against the edge");
      await page.mouse.up();
      await page.waitForFunction(
        () => document.querySelector('[data-tab-id="chat-0"]')!.getAnimations().length > 0,
      );
      assert.equal(await page.locator("output").textContent(), "0");
      assert.equal(await scroller.evaluate((strip) => strip.scrollWidth), scrollWidth);
      const release = await draggedTab.evaluate((element) =>
        element.getAnimations().flatMap(({ effect }) => (effect as KeyframeEffect).getKeyframes()),
      );
      const edgeFrame = release.find((frame) => frame.scale === scale);
      assert.match(edgeFrame?.easing ?? "", /^linear\(/);
    },
  );

  await t.test("an autoscrolled drop leaves the moved tab focused and visible", async () => {
    await page.goto(url);
    const scroller = page.locator(".chat-tabs");
    const moved = page.getByRole("tab", { name: "Chat number 1" });
    const bounds = (await scroller.boundingBox())!;
    const tab = (await moved.boundingBox())!;
    const y = tab.y + tab.height / 2;
    await page.mouse.move(tab.x + tab.width / 2, y);
    await page.mouse.down();
    await page.mouse.move(bounds.x + bounds.width - 4, y, { steps: 10 });
    await page.waitForFunction(() => document.querySelector(".chat-tabs")!.scrollLeft > 320);
    const held = (await page.locator('[data-tab-id="chat-1"]').boundingBox())!;
    assert.ok(
      Math.abs(held.x + held.width - (bounds.x + bounds.width)) < 1,
      "the pressed tab stays anchored at the right edge while the strip scrolls",
    );
    await page.mouse.up();
    await page.waitForFunction(() => document.querySelector("output")!.textContent === "1");
    await page.waitForFunction(() =>
      [...document.querySelectorAll(".chat-tabs .chat-tab")].every(
        (tab) => tab.getAnimations().length === 0,
      ),
    );
    assert.equal(await moved.evaluate((tab) => tab === document.activeElement), true);
    const revealed = (await moved.boundingBox())!;
    assert.ok(
      revealed.x >= bounds.x - 1 && revealed.x + revealed.width <= bounds.x + bounds.width + 1,
    );
  });

  for (const reducedMotion of ["no-preference", "reduce"] as const) {
    await t.test(`keyboard reorder with ${reducedMotion}`, async () => {
      await page.emulateMedia({ reducedMotion });
      await page.goto(url);
      await holdTabAnimations();
      await firstTab.press("Alt+Shift+ArrowRight");
      await page.waitForFunction(() => document.querySelector("output")!.textContent === "1");
      assert.equal(await page.locator(".chat-tab").first().getAttribute("data-tab-id"), "chat-1");
      const animated = await draggedTab.evaluate((tab) => tab.getAnimations().length > 0);
      assert.equal(animated, reducedMotion === "no-preference");
      await page.waitForFunction(() => document.activeElement?.id === "tab-chat-0");
    });
  }
});
