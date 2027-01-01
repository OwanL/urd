import assert from "node:assert/strict";
import test from "node:test";
import type { Page } from "playwright";
import { deferred } from "../../../support/Deferred.ts";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const browser = viteBrowserFixture("ToolHandoffFixture");

void test("a promoted question keeps the preview's space until its answer tray arrives", async (t) => {
  const page = await browser.newPage(t);
  page.setDefaultTimeout(5000);
  const show = deferred<void>();
  t.after(() => show.resolve());
  const question = {
    id: "test",
    askingSessionId: "session",
    question: "Which route? ".repeat(50),
    context: null,
    answers: ["West", "East"],
    sourceTitle: null,
    background: false,
  };
  let incoming = false;
  await page.route("**/api/sessions/session/user-questions", async (route) => {
    if (!incoming) return route.fulfill({ json: [] });
    await show.promise;
    return route.fulfill({ json: [question] });
  });
  await page.goto(await browser.url("?question"));
  const draft = page.locator("[data-streaming-draft]");
  await draft.waitFor();
  await draft.evaluate(async (node) => Promise.all(node.getAnimations().map((a) => a.finished)));
  const before = (await draft.boundingBox())!;
  const tool = page.locator('[data-transcript-row="entry"]');
  incoming = true;
  await recordHandoffs(page);
  await page.getByRole("button", { name: "Promote", exact: true }).click();
  await tool.waitFor();
  await tool.evaluate(async (node) =>
    Promise.all(
      node
        .getAnimations()
        .filter((a) => a.playState !== "paused")
        .map((a) => a.finished),
    ),
  );
  assert.ok(
    (await tool.boundingBox())!.height >= before.height - 1,
    "preview collapsed before the tray was ready",
  );
  assert.equal(await tool.locator(".tool-row-draft-preview").count(), 1);
  assert.equal(await handoffsSeen(page), false, "no duplicate preview above the held question");
  show.resolve();
  await page.getByRole("button", { name: "West" }).waitFor();
  assert.ok((await tool.boundingBox())!.height < before.height - 1);
});

void test("a delayed reply uses the closing preview's space without pushing history back", async (t) => {
  const page = await browser.newPage(t, { reducedMotion: "no-preference" });
  await page.goto(await browser.url("?command"));
  const draft = page.locator("[data-streaming-draft]");
  await draft.waitFor();
  await draft.evaluate(async (node) => Promise.all(node.getAnimations().map((a) => a.finished)));
  const initial = (await draft.boundingBox())!.height;
  await page.evaluate(() => {
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (frames, options) {
      const animation = animate.call(this, frames, options);
      if (this.matches("[data-transcript-row]")) {
        animation.pause();
        animation.currentTime = 0;
      }
      return animation;
    };
  });
  await page.getByRole("button", { name: "Promote", exact: true }).click();
  // The candidate surface can mount before its height animation has started.
  const animatedRow = async (id: string) => {
    const selector = `[data-transcript-row="${id}"]`;
    await page.waitForFunction((s) => document.querySelector(s)?.getAnimations().length, selector);
    return page.locator(selector);
  };
  const tool = await animatedRow("entry");
  const waiting = await tool.evaluate((row) => {
    row.getAnimations()[0]!.currentTime = 400;
    return row.getBoundingClientRect().height;
  });
  assert.ok(waiting < initial, "excess preview lines should retract promptly");
  await page.getByRole("button", { name: "Reply" }).click();
  const reply = await animatedRow("row-2");
  const heights = await reply.evaluate((node) => {
    const tool = document.querySelector('[data-transcript-row="entry"]')!;
    const clocks = [...tool.getAnimations(), ...node.getAnimations()].map((animation) => ({
      animation,
      start: Number(animation.currentTime),
    }));
    return [0, 60, 180, 400].map((time) => {
      for (const { animation, start } of clocks) animation.currentTime = start + time;
      return node.getBoundingClientRect().bottom - tool.getBoundingClientRect().top;
    });
  });
  for (const height of heights)
    assert.ok(Math.abs(height - waiting) <= 1, `handoff moved from ${waiting} to ${height}`);
});

void test("tool promotion cross-fades in place, with accessible and bounded overlay", async (t) => {
  const page = await browser.newPage(t);
  const outgoing = page.locator("[data-tool-handoff-outgoing]");
  const incoming = page.locator("[data-tool-handoff-incoming]");
  const draft = page.locator('[data-tool-row-kind="draft"]');
  const final = page.locator('[data-tool-row-kind="call"][data-tool-call-id="call"]');
  await page.goto(await browser.url());
  await draft.waitFor();
  // Hold the handoff at its midpoint, then finish it without waiting for wall-clock animation.
  await page.evaluate(() => {
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (keyframes, options) {
      const animation = animate.call(this, keyframes, options);
      if (this.matches("[data-tool-handoff-outgoing], [data-tool-handoff-incoming]")) {
        animation.pause();
        animation.currentTime = Number(animation.effect?.getTiming().duration ?? 0) / 2;
      }
      return animation;
    };
  });
  await page.getByRole("button", { name: "Promote", exact: true }).click();
  await outgoing.waitFor();
  await incoming.waitFor();
  const [oldBox, newBox] = await Promise.all([outgoing.boundingBox(), incoming.boundingBox()]);
  assert.ok(oldBox && newBox);
  assert.ok(
    Math.abs(oldBox.x - newBox.x) < 2 && Math.abs(oldBox.y - newBox.y) < 2,
    "rows overlap instead of moving",
  );
  assert.equal(
    await outgoing.evaluate((node) => node.closest('[aria-hidden="true"]') !== null),
    true,
  );
  assert.equal(
    await outgoing.evaluate(
      (node) => node.closest("[inert]") !== null || (node as HTMLElement).inert,
    ),
    true,
  );
  assert.equal(await final.count(), 1);
  assert.equal(await draft.count(), 1, "outgoing visual remains during handoff");
  await page.waitForFunction(() => {
    const old = document.querySelector("[data-tool-handoff-outgoing]");
    const current = document.querySelector("[data-tool-handoff-incoming]");
    if (!old || !current) return false;
    const a = Number(getComputedStyle(old).opacity);
    const b = Number(getComputedStyle(current).opacity);
    return a > 0 && a < 1 && b > 0 && b < 1;
  });
  await page.evaluate(() => {
    for (const node of document.querySelectorAll(
      "[data-tool-handoff-outgoing], [data-tool-handoff-incoming]",
    ))
      for (const animation of node.getAnimations()) animation.finish();
  });
  await outgoing.waitFor({ state: "detached" });
  assert.equal(await incoming.count(), 0);
  assert.equal(await draft.count(), 0);
  assert.equal(await final.count(), 1);

  await page.getByRole("button", { name: "Reset" }).click();
  await draft.waitFor();
  await page.getByRole("button", { name: "Promote", exact: true }).click();
  await outgoing.waitFor();
  await page.getByRole("button", { name: "Reset" }).click();
  await outgoing.waitFor({ state: "detached" });

  await page.emulateMedia({ reducedMotion: "reduce" });
  await draft.waitFor();
  await recordHandoffs(page);
  await page.getByRole("button", { name: "Promote", exact: true }).click();
  await final.waitFor();
  assert.equal(await handoffsSeen(page), false, "reduced motion skips the overlay");

  await page.emulateMedia({ reducedMotion: "no-preference" });
  await page.getByRole("button", { name: "Reset" }).click();
  await draft.waitFor();
  await recordHandoffs(page);
  await page.getByRole("button", { name: "Move and promote" }).click();
  await final.waitFor();
  assert.equal(
    await handoffsSeen(page),
    false,
    "a moved row must not cross-fade at its old position",
  );

  await page.getByRole("button", { name: "Reset" }).click();
  await page.getByRole("button", { name: "Prepare simultaneous" }).click();
  await page.getByRole("button", { name: "Promote simultaneously" }).waitFor();
  await recordHandoffs(page);
  await page.getByRole("button", { name: "Promote simultaneously" }).click();
  await page.waitForFunction(
    () =>
      document.querySelectorAll("[data-tool-handoff-outgoing]").length === 2 &&
      document.querySelectorAll("[data-tool-handoff-incoming]").length === 2,
    undefined,
    { timeout: 3000 },
  );
  const boxes = await page.evaluate(() =>
    [...document.querySelectorAll<HTMLElement>("[data-tool-handoff-outgoing]")].map((old) => {
      const id = old.closest("[data-transcript-row]")?.getAttribute("data-transcript-row");
      const current = id
        ? document.querySelector<HTMLElement>(
            `[data-transcript-row="${CSS.escape(id)}"] [data-tool-handoff-incoming]`,
          )
        : null;
      const a = old.getBoundingClientRect();
      const b = current?.getBoundingClientRect();
      return b ? [a.left, a.top, a.width, b.left, b.top, b.width] : null;
    }),
  );
  assert.equal(boxes.length, 2);
  for (const box of boxes) {
    assert.ok(box);
    assert.ok(
      Math.abs(box[0]! - box[3]!) < 2 &&
        Math.abs(box[1]! - box[4]!) < 2 &&
        Math.abs(box[2]! - box[5]!) < 2,
      "each outgoing row overlaps its own incoming row",
    );
  }
});

async function recordHandoffs(page: Page) {
  await page.evaluate(() => {
    document.documentElement.removeAttribute("data-handoff-seen");
    new MutationObserver(() => {
      if (document.querySelector("[data-tool-handoff-outgoing], [data-tool-handoff-incoming]"))
        document.documentElement.setAttribute("data-handoff-seen", "true");
    }).observe(document.body, { childList: true, subtree: true, attributes: true });
  });
}
async function handoffsSeen(page: Page) {
  return page.evaluate(() => document.documentElement.hasAttribute("data-handoff-seen"));
}
