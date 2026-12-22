import assert from "node:assert/strict";
import test from "node:test";
import type { Page } from "playwright";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const browser = viteBrowserFixture("ToolHandoffFixture");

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
