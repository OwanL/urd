import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("ActivityRowsFixture");

void test("nested activity rows keep the accessible background indicator", async (t) => {
  const page = await fixture.newPage(t, { viewport: { width: 700, height: 480 } });
  await page.goto(await fixture.url());
  const indicator = page.getByRole("img", { name: "Background call" });
  await indicator.waitFor();
  assert.equal(await indicator.count(), 1);
  assert.equal(await indicator.getAttribute("title"), "Background call");
  assert.equal(await indicator.getAttribute("class"), "activity-background");
  const glyph = indicator.locator("svg.icon");
  await glyph.waitFor();
  assert.deepEqual(
    await glyph.evaluate((svg) => ({
      width: getComputedStyle(svg).width,
      height: getComputedStyle(svg).height,
      hidden: svg.getAttribute("aria-hidden"),
    })),
    { width: "13px", height: "13px", hidden: "true" },
  );
});
