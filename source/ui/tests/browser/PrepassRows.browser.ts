import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("PrepassRowsFixture");

void test("preparation closes without moving the reading anchor and inspects details on demand", async (t) => {
  const page = await fixture.newPage(t, { reducedMotion: "no-preference" });
  await page.goto(await fixture.url());
  const show = (state: string, key: string) =>
    page.evaluate(
      ([state, key]) => {
        (
          window as unknown as { showPrepass: (state: string, length: number, key: string) => void }
        ).showPrepass(state, 100, key);
      },
      [state, key] as const,
    );
  await show("running", "live");
  const toggle = page.locator(".response-status-toggle");
  const disclosure = page.locator(".response-status-disclosure");
  assert.equal(await toggle.getAttribute("aria-expanded"), "true");
  const following = page.locator("#following");
  const before = await following.evaluate((element) => {
    const spacer = document.createElement("div");
    spacer.style.height = "2000px";
    element.after(spacer);
    element.scrollIntoView();
    return element.getBoundingClientRect().top;
  });
  await disclosure.evaluate((element) =>
    element.addEventListener("transitionend", (event) => {
      if ((event as TransitionEvent).propertyName === "grid-template-rows")
        element.setAttribute("data-test-closed", "");
    }),
  );
  await show("completed", "live");
  await disclosure.and(page.locator("[data-test-closed]")).waitFor({ state: "attached" });
  assert.equal(await toggle.getAttribute("aria-expanded"), "false");
  const offset = await following.evaluate((element) => element.getBoundingClientRect().top);
  assert.ok(Math.abs(offset - before) <= 1, `anchor moved from ${before} to ${offset}`);
  assert.equal(
    await page.evaluate(() =>
      (window as unknown as { prepassDetailReads: () => number }).prepassDetailReads(),
    ),
    0,
  );

  await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
  await toggle.click();
  assert.equal(await toggle.getAttribute("aria-expanded"), "true");
  assert.equal(await disclosure.evaluate((element) => element.getAnimations().length), 0);
  await page.locator(".response-status-row").first().hover();
  const details = page.locator(".prepass-details");
  await details.waitFor();
  await toggle.evaluate((element: HTMLButtonElement) => element.click());
  assert.equal(await details.count(), 0);
});
