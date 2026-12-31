import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const browser = viteBrowserFixture("SessionIndicatorsFixture");

void test("warning is separate from Compact and a failed refresh removes it", async (t) => {
  const page = await browser.newPage(t);
  await page.clock.install();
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
  await page.goto(await browser.url());
  const warning = page.getByRole("button", { name: "Low prompt cache reuse" });
  await warning.click();
  await page.getByRole("dialog", { name: "Low prompt cache reuse" }).waitFor();
  assert.equal(await page.locator("output").innerText(), "Compactions: 0");
  await page.keyboard.press("Escape");

  const context = page.getByRole("button", { name: "Context window: 1k/128k, Compact" });
  await context.hover();
  await page.clock.fastForward(350);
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
