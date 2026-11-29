import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("tab hover shows child-owned agent metrics and keeps nested navigation keyboard-dismissible", async (t) => {
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/tab-agent-metrics-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/TabAgentMetricsFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage({ viewport: { width: 800, height: 480 } });
  await page.goto(`${server.resolvedUrls!.local[0]}tab-agent-metrics-test`);

  const tab = page.getByRole("tab", { name: "Parent chat" });
  await tab.hover();
  const menu = page.getByRole("dialog", { name: "Agents in Parent chat" });
  await menu.waitFor({ timeout: 5_000 });
  for (const label of ["Live agents", "Elapsed", "Own cost"]) {
    await menu.getByText(label, { exact: true }).waitFor();
  }

  const child = menu.getByRole("button", { name: /^Child agent/ });
  await child.getByText("Claude Sonnet 4.6", { exact: true }).waitFor();
  await child.getByText("1:05", { exact: true }).waitFor();
  await child.getByText("~$0.08", { exact: true }).waitFor();
  const nested = menu.getByRole("button", { name: /^Nested agent/ });
  await nested.getByText("0:12", { exact: true }).waitFor();

  for (const width of [800, 320]) {
    await page.setViewportSize({ width, height: 480 });
    const bounds = await menu.evaluate((element) => {
      const rows = Array.from(element.querySelectorAll<HTMLElement>(".tab-subagent-entry"));
      const cells = rows.map((row) =>
        Array.from(row.querySelectorAll<HTMLElement>(".tab-subagent-metric")).map((cell) => {
          const { left, right } = cell.getBoundingClientRect();
          return { left, right };
        }),
      );
      const rect = element.getBoundingClientRect();
      return { cells, left: rect.left, right: rect.right };
    });
    assert.equal(bounds.cells.length, 2);
    for (let column = 0; column < 2; column++) {
      assert.ok(
        Math.abs(bounds.cells[0]![column]!.left - bounds.cells[1]![column]!.left) <= 1 &&
          Math.abs(bounds.cells[0]![column]!.right - bounds.cells[1]![column]!.right) <= 1,
        `metric column ${column + 1} aligns across agent buttons at ${width}px`,
      );
    }
    assert.ok(bounds.left >= 0 && bounds.right <= width, `popover fits at ${width}px`);
  }

  await nested.click();
  await page.getByText("nested", { exact: true }).waitFor();
  await menu.waitFor({ state: "hidden" });

  await tab.hover();
  await menu.waitFor({ timeout: 5_000 });
  await page.keyboard.press("Escape");
  await menu.waitFor({ state: "hidden", timeout: 5_000 });
});
