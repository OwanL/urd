import assert from "node:assert/strict";
import test from "node:test";
import type { TestContext } from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const browser = viteBrowserFixture("SessionIndicatorsFixture");
const noCache = { lastTurn: null, session: null, warning: null };

async function withoutWarning(t: TestContext, hasTouch = false) {
  const page = await browser.newPage(t, { hasTouch });
  await page.clock.install();
  await page.route("**/api/usage/prompt-cache*", (route) => route.fulfill({ json: noCache }));
  await page.goto(await browser.url());
  return page;
}

void test("compaction states keep check and cancel on the indicator", async (t) => {
  const page = await withoutWarning(t);
  const context = page.getByRole("button", { name: /^Context window: 1k\/128k/ });
  const state = page.getByLabel("Compaction state");
  const output = page.locator("output");
  await state.selectOption("check");
  await page.keyboard.press("Tab");
  await context.focus();
  assert.equal(await context.innerText(), "Check");
  assert.match((await context.getAttribute("aria-label")) ?? "", /Check compaction/);
  await page.keyboard.press("Enter");
  assert.equal(await output.innerText(), "Compactions: 1");

  await state.selectOption("queued");
  await state.focus();
  assert.match(await context.innerText(), /Queued/);
  await context.hover();
  assert.equal(await context.innerText(), "Cancel");
  await context.click();
  assert.equal(await output.innerText(), "Compactions: 2");

  await state.selectOption("running");
  assert.match(await context.innerText(), /Compacting…/);
  assert.equal(await context.isDisabled(), true);

  await state.selectOption("unavailable");
  await state.focus();
  await state.hover();
  await context.hover();
  await page.clock.fastForward(350);
  await page.getByRole("tooltip").getByText("No history to compact").waitFor();
  assert.equal(await context.isDisabled(), true);
  assert.equal(await output.innerText(), "Compactions: 2");
});

void test("hover reveals Compact without moving the context count", async (t) => {
  const page = await withoutWarning(t);
  const context = page.getByRole("button", {
    name: "Context window: 1k/128k, Compact",
    exact: true,
  });
  assert.equal(await context.innerText(), "1k/128k");
  const bounds = await context.boundingBox();
  await context.hover();
  assert.equal(await context.innerText(), "Compact");
  assert.deepEqual(await context.boundingBox(), bounds);
});

void test("touch shows the Compact action without hiding the context count", async (t) => {
  const page = await withoutWarning(t, true);
  const context = page.getByRole("button", {
    name: "Context window: 1k/128k, Compact",
    exact: true,
  });
  assert.match(await context.innerText(), /^1k\/128k\s+Compact$/);
  await context.tap();
  assert.equal(await page.locator("output").innerText(), "Compactions: 1");
});
