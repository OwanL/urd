import assert from "node:assert/strict";
import test from "node:test";
import type { TestContext } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

async function fixture(t: TestContext) {
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/cache-indicators") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/PromptCacheIndicatorsFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  return { page, url: `${server.resolvedUrls!.local[0]}cache-indicators` };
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
  await page.getByRole("button", { name: "Context window: 1k/128k" }).click();
  await page
    .getByRole("dialog", { name: "Context details" })
    .getByRole("button", { name: "Compact", exact: true })
    .click();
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

void test("context details expose compaction states without changing indicator width", async (t) => {
  const { page, url } = await fixture(t);
  await page.route("**/api/usage/prompt-cache*", (route) =>
    route.fulfill({ json: { lastTurn: null, session: null, warning: null } }),
  );
  await page.goto(url);
  const context = page.getByRole("button", { name: new RegExp("^Context window: 1k/128k") });
  const state = page.getByLabel("Compaction state");
  const width = await context.evaluate((element) => element.getBoundingClientRect().width);
  await state.selectOption("check");
  assert.equal(await context.evaluate((element) => element.getBoundingClientRect().width), width);
  await context.focus();
  const details = page.getByRole("dialog", { name: "Context details" });
  await details.getByRole("button", { name: "Check compaction" }).waitFor();
  await page.keyboard.press("Enter");
  await page.keyboard.press("Tab");
  assert.equal(
    await details
      .getByRole("button", { name: "Check compaction" })
      .evaluate((element) => element === document.activeElement),
    true,
  );
  await page.keyboard.press("Enter");
  assert.equal(await page.locator("output").innerText(), "Compactions: 1");
  await state.selectOption("queued");
  await context.click();
  await details.getByText("Queued", { exact: true }).waitFor();
  await details.getByRole("button", { name: "Cancel compaction" }).click();
  assert.equal(await page.locator("output").innerText(), "Compactions: 2");
  await state.selectOption("running");
  await context.click();
  await details.getByText("Compacting…").waitFor();
  assert.equal(await details.getByRole("button").count(), 0);
  await state.selectOption("unavailable");
  await context.click();
  await details.getByText("No history to compact").waitFor();
  assert.equal(await details.getByRole("button").count(), 0);
});
