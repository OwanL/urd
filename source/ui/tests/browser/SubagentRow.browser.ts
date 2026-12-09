import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("subagent row shows zero cost before live metadata and live duration after", async (t) => {
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/subagent-row-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/SubagentRowFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  const now = Date.parse("2026-01-01T00:00:12Z");
  await page.clock.setFixedTime(now);
  let releaseMetadata!: () => void;
  const metadata = new Promise<void>((resolve) => {
    releaseMetadata = resolve;
  });
  await page.route("**/api/sessions/parent/subagents/by-call/request/call", async (route) => {
    await metadata;
    await route.fulfill({
      json: {
        id: "child",
        parentId: "parent",
        title: "Live child",
        titlePending: false,
        live: true,
        modelId: "fixture-model",
        startedAt: new Date(now - 12_000).toISOString(),
        elapsedMilliseconds: null,
        durationIncomplete: false,
        cost: {
          own: { usd: 0.001, partial: false },
          descendants: { usd: 0.003, partial: false },
          total: { usd: 0.004, partial: false },
          hasDescendants: true,
        },
      },
    });
  });
  const surface = page.locator(".subagent-surface");
  const cost = surface.locator(".subagent-cost");
  try {
    await page.goto(`${server.resolvedUrls!.local[0]}subagent-row-test`);
    await surface.getByRole("button", { name: "Projected title", exact: true }).waitFor();
    assert.equal(await cost.innerText(), "$0.00");
  } finally {
    releaseMetadata();
  }

  await surface.getByRole("button", { name: "Live child", exact: true }).waitFor();
  assert.equal(await surface.getAttribute("data-subagent-state"), "running");
  assert.equal(await surface.locator(".subagent-running").count(), 0);
  await surface.locator(".subagent-elapsed").getByText("12s", { exact: true }).waitFor();
  const breakdownButton = cost.getByRole("button", {
    name: "Subagent cost: $0.00, includes descendants",
  });
  assert.equal(await breakdownButton.innerText(), "$0.00");
  await breakdownButton.click();
  const breakdown = page.getByRole("dialog", { name: "Subagent cost breakdown" });
  await breakdown.waitFor();
  assert.equal(await breakdown.getByText("Nested subagents").count(), 1);
});
