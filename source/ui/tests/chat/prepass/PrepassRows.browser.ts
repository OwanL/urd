import assert from "node:assert/strict";
import test from "node:test";
import type { Page } from "playwright";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("PrepassRowsFixture");

function showPrepass(page: Page, state: string, key: string, length = 0) {
  return page.evaluate(
    ([state, length, key]) => {
      (
        window as unknown as { showPrepass: (state: string, length: number, key: string) => void }
      ).showPrepass(state, length, key);
    },
    [state, length, key] as const,
  );
}

void test("preparation closes without moving the reading anchor and inspects details on demand", async (t) => {
  const page = await fixture.newPage(t, { reducedMotion: "no-preference" });
  await page.goto(await fixture.url());
  await showPrepass(page, "running", "live", 100);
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
  await showPrepass(page, "completed", "live", 100);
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
  const details = page.getByRole("tooltip");
  const pending = details.getByRole("status", { name: "Loading preparation details" });
  await pending.locator("span").first().waitFor();
  await page.evaluate(() =>
    (window as unknown as { finishPrepassDetails(): void }).finishPrepassDetails(),
  );
  await details.getByText("Fixture detail unavailable").waitFor();
  assert.equal(await pending.count(), 0);
  await toggle.evaluate((element: HTMLButtonElement) => element.click());
  assert.equal(await details.count(), 0);
});

void test("preparation mood icons preserve their geometry and reduced-motion behavior", async (t) => {
  const page = await fixture.newPage(t, { reducedMotion: "no-preference" });
  await page.goto(await fixture.url());
  const shapes = {
    completed: ["m3 8.2 3.1 3.1L13 4.6"],
    fallback: ["M8 3.3 14 12.9H2Z", "M8 7.4v2.6m0 1.6v.01"],
    running: ["22 12"],
    pending: ["0 34"],
    cancelled: ["M6 6l4 4m0-4-4 4"],
  };
  const icon = page.locator(".response-status-icon").first();
  for (const [state, shape] of Object.entries(shapes)) {
    await showPrepass(page, state, state);
    assert.deepEqual(
      await icon.evaluate((svg) => ({
        viewBox: svg.getAttribute("viewBox"),
        hidden: svg.getAttribute("aria-hidden"),
        stroke: Number.parseFloat(getComputedStyle(svg).strokeWidth),
        shape: [...svg.children].map(
          (item) => item.getAttribute("d") ?? item.getAttribute("stroke-dasharray"),
        ),
        animation: getComputedStyle(svg).animationName,
      })),
      {
        viewBox: "0 0 16 16",
        hidden: "true",
        stroke: state === "fallback" ? 1.7 : 1.8,
        shape,
        animation: state === "running" ? "response-status-spin" : "none",
      },
      state,
    );
  }
  await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
  await showPrepass(page, "running", "reduced-motion");
  assert.equal(await icon.evaluate((svg) => getComputedStyle(svg).animationName), "none");
});
