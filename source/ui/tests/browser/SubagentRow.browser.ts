import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("subagent row shows live duration and descendant cost details", async (t) => {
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
  await page.route("**/api/sessions/parent/subagents/by-call/request/call", async (route) => {
    await route.fulfill({
      json: {
        id: "child",
        parentId: "parent",
        title: "Live child",
        titlePending: false,
        live: true,
        modelId: "fixture-model",
        startedAt: new Date(Date.now() - 12_000).toISOString(),
        elapsedMilliseconds: null,
        durationIncomplete: false,
        cost: {
          own: { usd: 0.1, partial: false },
          descendants: { usd: 0.2, partial: false },
          total: { usd: 0.3, partial: false },
          hasDescendants: true,
        },
      },
    });
  });
  await page.goto(`${server.resolvedUrls!.local[0]}subagent-row-test`);
  await page.getByRole("button", { name: "Live child" }).waitFor();
  const surface = page.locator(".subagent-surface");
  assert.equal(await surface.getAttribute("data-subagent-state"), "running");
  assert.equal(await page.locator(".subagent-running").count(), 0);
  assert.match(await page.locator(".subagent-elapsed").innerText(), /^0:\d\d$/);
  await page.locator(".subagent-cost").getByRole("button").click();
  const breakdown = page.getByRole("dialog", { name: "Subagent cost breakdown" });
  await breakdown.waitFor();
  assert.equal(await breakdown.getByText("Nested subagents").count(), 1);
});
