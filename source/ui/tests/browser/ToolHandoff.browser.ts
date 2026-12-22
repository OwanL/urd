import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const browser = viteBrowserFixture("ToolHandoffFixture");

void test("tool promotion immediately replaces each draft with one full-size call", async (t) => {
  const page = await browser.newPage(t, { reducedMotion: "no-preference" });
  await page.goto(await browser.url());
  const draft = page.locator('[data-tool-row-kind="draft"]');
  const calls = page.locator('[data-tool-row-kind="call"]');
  const final = calls.and(page.locator('[data-tool-call-id="call"]'));
  const reset = page.getByRole("button", { name: "Reset" });
  await draft.waitFor();
  await page.evaluate(() => {
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (frames, options) {
      const animation = animate.call(this, frames, options);
      if (this.matches("[data-transcript-row]")) animation.pause();
      return animation;
    };
  });
  await page.getByRole("button", { name: "Promote", exact: true }).click();
  await final.waitFor();
  assert.equal(await draft.count(), 0);
  const entry = page.locator('[data-transcript-row="entry"]');
  await page.waitForFunction(
    () => document.querySelector('[data-transcript-row="entry"]')?.getAnimations().length,
  );
  const box = await final.boundingBox();
  await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
  assert.equal(await entry.evaluate((row) => getComputedStyle(row).opacity), "1");
  assert.deepEqual(await final.boundingBox(), box, "animation never controls layout");

  await reset.click();
  await draft.waitFor();
  await page.getByRole("button", { name: "Move and promote" }).click();
  await final.waitFor();
  assert.equal(await draft.count(), 0);
  assert.equal(await calls.count(), 2);
  assert.equal(await entry.evaluate((row) => row.getAnimations().length), 0);

  await reset.click();
  await draft.waitFor();
  await page.getByRole("button", { name: "Prepare simultaneous" }).click();
  await draft.nth(1).waitFor();
  await page.getByRole("button", { name: "Promote simultaneously" }).click();
  await final.waitFor();
  assert.equal(await draft.count(), 0);
  assert.deepEqual(
    await calls.evaluateAll((nodes) => nodes.map((node) => node.getAttribute("data-tool-call-id"))),
    ["call", "entry2-call"],
  );
});
