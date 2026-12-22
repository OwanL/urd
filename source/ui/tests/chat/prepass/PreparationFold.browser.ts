import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("PreparationFoldFixture");

void test("completed preparation belongs to the expanded work fold across split windows", async (t) => {
  const page = await fixture.newPage(t);
  const url = await fixture.url();
  await page.goto(url);
  const work = page.getByRole("button", { name: /Worked for/ });
  await work.waitFor();
  assert.equal(await work.getAttribute("aria-expanded"), "false");
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 0);
  assert.equal(await page.locator(".response-header").count(), 1);
  await work.click();
  await page
    .getByRole("button", { name: /Preparation/ })
    .first()
    .waitFor();
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 2);
  assert.equal(await work.getAttribute("aria-expanded"), "true");
  assert.equal(await work.locator("button").count(), 0);
  await work.click();
  assert.equal(await work.getAttribute("aria-expanded"), "false");
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 0);
  await page.goto(`${url}?mode=boundary`);
  await page.locator('[data-transcript-kind="user"]').waitFor();
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 0);
  assert.equal(await page.locator(".response-header").count(), 1);
  await page.goto(`${url}?mode=fallback`);
  await page
    .getByRole("button", { name: /Preparation/ })
    .first()
    .waitFor();
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 2);
  await page.goto(`${url}?mode=fold`);
  await page.getByRole("button", { name: /Worked for/ }).click();
  await page
    .getByRole("button", { name: /Preparation/ })
    .first()
    .waitFor();
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 2);
});
