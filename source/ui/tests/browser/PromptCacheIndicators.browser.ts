import assert from "node:assert/strict";
import test from "node:test";
import type { TestContext } from "node:test";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const browser = viteBrowserFixture("PromptCacheIndicatorsFixture");

async function fixture(t: TestContext, hasTouch = false) {
  const page = await browser.newPage(t, { hasTouch });
  return { page, url: await browser.url() };
}

void test("warning is separate from Compact and a failed refresh removes it", async (t) => {
  const { page, url } = await fixture(t);
  let reads = 0;
  await page.route("**/api/usage/prompt-cache*", (route) => {
    reads++;
    if (reads === 2) return route.fulfill({ status: 500, body: "error" });
    const totals = {
      inputTokens: 10000,
      cachedInputTokens: 2000,
      reportedRequests: 2,
      totalRequests: 2,
    };
    return route.fulfill({ json: { lastTurn: totals, session: totals, warning: totals } });
  });
  await page.goto(url);
  const warning = page.getByRole("button", { name: "Low prompt cache reuse" });
  await warning.click();
  await page.getByRole("dialog", { name: "Low prompt cache reuse" }).waitFor();
  assert.equal(await page.locator("output").innerText(), "Compactions: 0");
  await page.keyboard.press("Escape");
  const context = page.getByRole("button", {
    name: "Context window: 1k/128k, Compact",
    exact: true,
  });
  assert.equal(await context.innerText(), "1k/128k");
  const bounds = await context.boundingBox();
  await context.hover();
  assert.equal(await context.innerText(), "Compact");
  assert.deepEqual(await context.boundingBox(), bounds);
  const tooltip = page.getByRole("tooltip");
  await tooltip.getByText("Last turn", { exact: true }).waitFor();
  assert.equal(await tooltip.getByRole("button").count(), 0);
  await context.click();
  assert.equal(await page.locator("output").innerText(), "Compactions: 1");
  await warning.click();
  const failedRefresh = page.waitForResponse(
    (response) => response.url().includes("/api/usage/prompt-cache") && response.status() === 500,
  );
  await page.getByRole("button", { name: "Refresh" }).click();
  await failedRefresh;
  await warning.waitFor({ state: "detached" });
  await page.getByRole("button", { name: "Refresh" }).click();
  await warning.waitFor();
  assert.equal(await page.getByRole("dialog", { name: "Low prompt cache reuse" }).count(), 0);
  assert.equal(reads, 3);
});

void test("compaction states keep check and cancel on the indicator", async (t) => {
  const { page, url } = await fixture(t);
  await page.route("**/api/usage/prompt-cache*", (route) =>
    route.fulfill({ json: { lastTurn: null, session: null, warning: null } }),
  );
  await page.goto(url);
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
  await page.getByRole("tooltip").getByText("No history to compact").waitFor();
  assert.equal(await context.isDisabled(), true);
  assert.equal(await output.innerText(), "Compactions: 2");
});

void test("touch shows the Compact action without hiding the context count", async (t) => {
  const { page, url } = await fixture(t, true);
  await page.route("**/api/usage/prompt-cache*", (route) =>
    route.fulfill({ json: { lastTurn: null, session: null, warning: null } }),
  );
  await page.goto(url);
  const context = page.getByRole("button", {
    name: "Context window: 1k/128k, Compact",
    exact: true,
  });
  assert.match(await context.innerText(), /^1k\/128k\s+Compact$/);
  await context.tap();
  assert.equal(await page.locator("output").innerText(), "Compactions: 1");
});
