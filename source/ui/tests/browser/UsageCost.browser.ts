import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";
import { afterPaint } from "./TranscriptFrames.ts";

const usage = viteBrowserFixture("UsageCostFixture");
const sessionId = "00000000-0000-0000-0000-000000000001";
const summary = {
  totals: {
    costUsd: 0.21,
    requests: 3,
    estimatedRequests: 0,
    unknownRequests: 0,
    activeRequests: 0,
  },
  breakdown: [
    {
      provider: "Provider A",
      model: "Model A",
      purpose: "conversation",
      totals: {
        costUsd: 0.09,
        requests: 2,
        estimatedRequests: 0,
        unknownRequests: 0,
        activeRequests: 0,
      },
    },
    {
      provider: "Provider B",
      model: "Model B",
      purpose: "conversation",
      totals: {
        costUsd: 0.12,
        requests: 1,
        estimatedRequests: 0,
        unknownRequests: 0,
        activeRequests: 0,
      },
    },
  ],
  history: [
    historyPoint("2026-12-22T10:00:00Z", 0.01, 0.02),
    historyPoint("2026-12-22T11:00:00Z", 0.02, 0.04),
    historyPoint("2026-12-22T12:00:00Z", 0.06, 0.06),
  ],
  recent: [],
};

function historyPoint(at: string, firstCost: number, secondCost: number) {
  const totals = (costUsd: number) => ({
    costUsd,
    requests: 1,
    estimatedRequests: 0,
    unknownRequests: 0,
    activeRequests: 0,
  });
  return {
    at,
    totals: totals(firstCost + secondCost),
    breakdown: [
      {
        provider: "Provider A",
        model: "Model A",
        purpose: "conversation",
        totals: totals(firstCost),
      },
      {
        provider: "Provider B",
        model: "Model B",
        purpose: "conversation",
        totals: totals(secondCost),
      },
    ],
  };
}

void test("usage details load on demand and keep history, provider models and keyboard access", async (t) => {
  const page = await usage.newPage(t);
  const reads: URL[] = [];
  await page.route("**/api/usage?*", async (route) => {
    reads.push(new URL(route.request().url()));
    await route.fulfill({ json: summary });
  });
  const initialRead = page.waitForResponse((response) => response.url().includes("/api/usage?"));
  await page.goto(await usage.url());
  await initialRead;

  assert.equal(reads.length, 1);
  assert.equal(reads[0]!.searchParams.get("sessionId"), sessionId);
  assert.equal(reads[0]!.searchParams.get("detail"), "false");
  const trigger = page.getByRole("button", { name: /Session API-equivalent cost: \$0\.21/ });
  const detailedRead = page.waitForRequest((request) => {
    const url = new URL(request.url());
    return url.pathname === "/api/usage" && url.searchParams.get("detail") === null;
  });
  await trigger.click();
  await detailedRead;
  const details = page.getByRole("dialog", { name: "Usage details: this session" });
  await details.getByRole("heading", { name: "Session cost" }).waitFor();

  const select = details.getByRole("combobox", { name: "Cost scope" });
  const globalRead = page.waitForRequest((request) => {
    const url = new URL(request.url());
    return url.pathname === "/api/usage" && url.searchParams.has("from");
  });
  await select.selectOption("day");
  await globalRead;
  await details.getByRole("heading", { name: "24h API cost" }).waitFor();

  const provider = details.locator(".usage-provider-trigger").filter({ hasText: "Provider A" });
  assert.match((await provider.getAttribute("aria-label"))!, /Provider A .*model breakdown/);
  await provider.click();
  assert.equal(
    await provider.locator("xpath=..").evaluate((element) => (element as HTMLDetailsElement).open),
    true,
  );
  await details.getByText("Model A", { exact: true }).waitFor();

  const chart = details.getByRole("slider", { name: "Cumulative cost history" });
  await page.waitForFunction(() =>
    document.querySelector(".usage-chart canvas")?.getAttribute("style"),
  );
  await afterPaint(page);
  const bounds = (await chart.boundingBox())!;
  await chart.hover({ position: { x: bounds.width / 2, y: bounds.height / 2 } });
  await details.locator(".usage-history-point").waitFor();
  await afterPaint(page);
  assert.equal(await chart.getAttribute("aria-valuenow"), "1");
  assert.equal(
    (await chart.boundingBox())!.y,
    bounds.y,
    "reading a sample must not move the chart",
  );
  await chart.click({ position: { x: bounds.width / 8, y: bounds.height / 2 } });
  await page.waitForFunction(
    () => document.querySelector(".usage-chart canvas")?.getAttribute("aria-valuenow") === "0",
  );
  await chart.press("End");
  const initialPoint = await chart.getAttribute("aria-valuetext");
  await chart.press("ArrowLeft");
  await page.waitForFunction(
    (previous) =>
      document.querySelector(".usage-chart canvas")?.getAttribute("aria-valuetext") !== previous,
    initialPoint,
  );
  await details.locator(".usage-history-point").waitFor();
});
