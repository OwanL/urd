import assert from "node:assert/strict";
import test from "node:test";
import type { Page } from "playwright";
import { afterPaint } from "../../support/AfterPaint.ts";
import { chatId, startMembershipHost } from "../WorkspaceMembershipHost.ts";

// Freeze travel at creation, before the next status event can interrupt it.
async function holdTravel(page: Page, id: string) {
  const tab = page.locator(`[data-tab-id="${id}"]`);
  await tab.waitFor();
  await page.evaluate(async () => {
    await document.fonts.ready;
    const bar = document.querySelector(".chat-tab-bar")!;
    for (const animation of bar.getAnimations({ subtree: true }))
      if (animation.effect?.getComputedTiming().iterations !== Infinity) animation.finish();
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (frames, options) {
      const animation = animate.call(this, frames, options);
      if (this.closest(".chat-tab-bar")) {
        animation.pause();
        animation.currentTime = 0;
      }
      return animation;
    };
  });
  await afterPaint(page);
  return async (time = 0) => {
    const frame = await tab.evaluate((element, time) => {
      const bar = element.closest(".chat-tab-bar")!;
      for (const animation of bar.getAnimations({ subtree: true }))
        if (animation.playState === "paused") animation.currentTime = time;
      const { left, top, width, height } = element.getBoundingClientRect();
      const stack = document
        .elementsFromPoint(left + width / 2, top + height / 2)
        .filter((node) => node.matches(".chat-tab[data-tab-id]"));
      return {
        left,
        width,
        height,
        front: stack[0] === element,
        crossing: stack.length > 1,
        opacity: getComputedStyle(element).opacity,
      };
    }, time);
    assert.ok(frame.front, `tab clipped or covered at ${time} ms`);
    assert.equal(frame.opacity, "1", `tab translucent at ${time} ms`);
    return frame;
  };
}

void test("a tab stays in front and on one line when completion interrupts Working", async (t) => {
  const neighbour = chatId(1);
  const active = chatId(2);
  const host = await startMembershipHost(t, [neighbour, active]);
  host.retitle(neighbour, "Shopping list");
  host.retitle(active, "Weekend trip");
  host.status(active, "waiting", true);
  const { page, url } = await host.view(active);
  await page.goto(url);
  await page.locator(`#tab-${active} .tab-question-marker`).waitFor();
  const frame = await holdTravel(page, active);
  const initial = await frame();
  host.status(active, "running");
  await page.locator(`.working-tab-slot #tab-${active}`).waitFor();
  const joined = await frame();
  assert.ok(Math.abs(joined.left - initial.left) < 1);
  assert.ok(Math.abs(joined.width - initial.width) < 1);
  const interrupted = await frame(90);
  host.status(active, "idle");
  await page.locator(`.chat-tabs #tab-${active}`).waitFor();
  const returned = await frame();
  assert.ok(Math.abs(returned.left - interrupted.left) < 1, "return without jumping");
  assert.ok(Math.abs(returned.width - interrupted.width) < 1);
  assert.ok((await frame(50)).crossing, "exercise the crossing, not just the endpoints");
  const settling = [await frame(200), await frame(225), await frame(275)];
  const settled = await frame(300);
  assert.ok(settled.left > interrupted.left);
  for (const tab of settling) {
    assert.equal(tab.height, settled.height, "the title must not wrap as the spring settles");
    assert.ok(tab.width >= settled.width - 0.01, "only the horizontal position may overshoot");
  }
});

void test("a returning tab stays on one line while growing to fit a status icon", async (t) => {
  const active = chatId(1);
  const host = await startMembershipHost(t, [active]);
  host.retitle(active, "Weekend trip to the seaside");
  host.status(active, "running");
  const { page, url } = await host.view(active);
  await page.goto(url);
  await page.locator(`.working-tab-slot #tab-${active}`).waitFor();
  const frame = await holdTravel(page, active);
  host.status(active, "paused");
  await page.locator(`.chat-tabs #tab-${active} .tab-status`).waitFor();
  const growing = await frame(50);
  const settled = await frame(300);
  assert.ok(growing.width < settled.width);
  assert.equal(growing.height, settled.height);
});

void test("a background question tab reverses from its painted position", async (t) => {
  const first = chatId(1);
  const last = chatId(3);
  const host = await startMembershipHost(t, [first, chatId(2), last]);
  const { page, url } = await host.view(first);
  await page.goto(url);
  const frame = await holdTravel(page, last);
  const question = page.locator(`#tab-${last} .tab-question-marker`);
  const start = await frame();
  host.status(last, "waiting", true);
  await question.waitFor();
  assert.ok(Math.abs(start.left - (await frame()).left) < 1);
  const moving = await frame(50);
  assert.ok(moving.crossing);
  assert.ok(moving.left < start.left - 10);
  host.status(last, "idle");
  await question.waitFor({ state: "detached" });
  assert.ok(Math.abs(moving.left - (await frame()).left) < 1, "reverse without jumping");
  assert.ok(Math.abs(start.left - (await frame(300)).left) < 1);
});

void test("catching a tab over another group cannot save an unintended reorder", async (t) => {
  const [idle, waiting, moving] = [chatId(1), chatId(2), chatId(3)];
  const host = await startMembershipHost(t, [waiting, idle, chatId(4), moving]);
  host.status(waiting, "waiting", true);
  const { page, url } = await host.view(idle);
  await page.goto(url);
  await page.locator(`#tab-${waiting} .tab-question-marker`).waitFor();
  await holdTravel(page, moving);
  const target = page.locator(`#tab-${idle}`);
  const button = page.locator(`#tab-${moving}`);
  host.status(moving, "waiting", true);
  await button.locator(".tab-question-marker").waitFor();
  const start = (await button.boundingBox())!;
  const end = (await target.boundingBox())!;
  const y = start.y + start.height / 2;
  const writes: string[] = [];
  page.on("request", (request) => {
    if (request.method() === "POST" && request.url().endsWith("/api/workspace/tabs"))
      writes.push(request.postData()!);
  });
  await page.mouse.move(start.x + start.width / 2, y);
  await page.mouse.down();
  await page.mouse.move(end.x + end.width / 2, y, { steps: 4 });
  await page.mouse.up();
  await afterPaint(page);
  assert.deepEqual(writes, []);
  assert.equal(await target.getAttribute("aria-selected"), "true");
});

void test("pin and unpin cross visible tabs even when the strip scrolls", async (t) => {
  const first = chatId(1);
  const last = chatId(3);
  const host = await startMembershipHost(
    t,
    Array.from({ length: 12 }, (_, i) => chatId(i + 1)),
  );
  host.status(first, "waiting", true);
  const { page, url } = await host.view(first);
  await page.setViewportSize({ width: 640, height: 360 });
  await page.goto(url);
  await page.locator(`#tab-${first} .tab-question-marker`).waitFor();
  const frame = await holdTravel(page, last);
  const pin = page.locator(`.is-pinned #tab-${last}`);
  const start = await frame();
  host.pin(last);
  await pin.waitFor();
  assert.ok(Math.abs(start.left - (await frame()).left) < 1);
  const pinned = await frame(300);
  assert.ok(pinned.left < start.left);
  host.pin(null);
  await pin.waitFor({ state: "detached" });
  assert.ok(Math.abs(pinned.left - (await frame()).left) < 1);
  await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
  assert.ok((await frame()).left > pinned.left, "reduced motion settles the unpin immediately");
});
