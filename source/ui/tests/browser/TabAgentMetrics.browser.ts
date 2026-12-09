import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

async function openFixture(t: TestContext, query = "") {
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url?.split("?")[0] !== "/tab-agent-metrics-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/TabAgentMetricsFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage({ viewport: { width: 800, height: 480 } });
  await page.goto(`${server.resolvedUrls!.local[0]}tab-agent-metrics-test${query}`);
  return page;
}

void test("a long Live agents menu keeps its scroll position through a live update", async (t) => {
  const page = await openFixture(t, "?many-agents");
  await page.getByRole("tab", { name: "Parent chat" }).hover();
  const menu = page.getByRole("dialog", { name: "Agents in Parent chat" });
  await menu.hover();
  const first = menu.getByRole("button", { name: /^Agent 0,/ });
  const initialLabel = (await first.getAttribute("aria-label"))!;
  await page.mouse.wheel(0, 270);
  // Wait for the metric to update, not just the first frame of the wheel scroll.
  await menu.getByRole("button", { name: initialLabel, exact: true }).waitFor({ state: "hidden" });
  const offset = await menu.evaluate((element) => element.scrollTop);
  assert.equal(offset, 270, "the menu keeps the wheel offset through a poll");

  await page.setViewportSize({ width: 800, height: 400 });
  await page.waitForFunction(() => {
    const menu = document.querySelector(".tab-subagents-popover");
    return menu && menu.getBoundingClientRect().bottom <= window.innerHeight;
  });
  assert.equal(await menu.evaluate((element) => element.scrollTop), offset, "resize keeps place");
});

void test("live agents show inline own metrics and assigned bucket colors in a navigable tree", async (t) => {
  const page = await openFixture(t);
  const tab = page.getByRole("tab", { name: "Parent chat" });
  await tab.hover();
  const menu = page.getByRole("dialog", { name: "Agents in Parent chat" });
  await menu.getByText("Live agents", { exact: true }).waitFor({ timeout: 5_000 });
  assert.equal(await menu.getByText("Own cost", { exact: true }).count(), 0);

  const child = menu.getByRole("button", { name: /Model: GPT-6-Luna \(small bucket\)/ });
  await child.getByText("Luna", { exact: true }).waitFor();
  await child.getByText("1m 05s", { exact: true }).waitFor();
  await child.getByText("~$0.08", { exact: true }).waitFor();
  const nested = menu.getByRole("button", { name: /Model: GPT-6\.1 Terra \(medium bucket\)/ });
  await nested.getByText("Terra", { exact: true }).waitFor();
  await nested.getByText("12s", { exact: true }).waitFor();
  const high = menu.getByRole("button", { name: /Model: GPT-6\.1 Sol \(large bucket\)/ });
  await high.getByText("Sol", { exact: true }).waitFor();
  await high.getByText("≥42s", { exact: true }).waitFor();

  const warmth = await menu.locator(".tab-subagent-model").evaluateAll((models) => {
    const canvas = document.createElement("canvas");
    const context = canvas.getContext("2d")!;
    return models.map((model) => {
      context.fillStyle = getComputedStyle(model).color;
      context.fillRect(0, 0, 1, 1);
      const [red, , blue] = context.getImageData(0, 0, 1, 1).data;
      return red! - blue!;
    });
  });
  assert.equal(warmth[0], 0, "small models use neutral gray");
  assert.ok(warmth[1]! > 0 && warmth[2]! > warmth[1]!, "warm tint increases by bucket");

  for (const width of [800, 320]) {
    await page.setViewportSize({ width, height: 480 });
    await page.waitForFunction(() => {
      const rect = document.querySelector(".tab-subagents-popover")?.getBoundingClientRect();
      return rect && rect.left >= 0 && rect.right <= window.innerWidth;
    });
    const rows = await menu.locator(".tab-subagent-entry").evaluateAll((entries) =>
      entries.map((row) => {
        const parts = [
          ...row.querySelectorAll(".tab-subagent-title, .tab-subagent-model, .tab-subagent-metric"),
        ];
        const { top, right, height } = row.getBoundingClientRect();
        const metrics = parts.map((part) => part.getBoundingClientRect());
        return {
          height,
          fit: metrics.every(
            (part) => part.top >= top && part.right <= right && part.bottom <= top + height,
          ),
          titleLeft: metrics[0]!.left,
          timeLeft: metrics[2]!.left,
        };
      }),
    );
    assert.ok(
      rows.every(({ height, fit }) => height <= 31 && fit),
      `rows fit in one line at ${width}px`,
    );
    assert.ok(rows[1]!.titleLeft > rows[0]!.titleLeft, "nested agents remain indented");
    assert.notEqual(rows[0]!.timeLeft, rows[2]!.timeLeft, "metrics are not column-aligned");
  }

  await nested.click();
  await page.getByText("nested", { exact: true }).waitFor();
  await menu.waitFor({ state: "hidden" });

  await tab.press("Shift+F10");
  const actions = page.getByRole("menu", { name: "Parent chat actions" });
  await actions.getByRole("menuitem", { name: "Pin tab" }).waitFor();
  assert.equal(await actions.getByRole("menuitem", { name: "Snooze…" }).isDisabled(), true);
  await page.keyboard.press("ArrowDown");
  await page.keyboard.press("ArrowDown");
  assert.equal(
    await actions
      .getByRole("menuitem", { name: "Close chat" })
      .evaluate((item) => item.matches(":focus")),
    true,
  );
  await page.keyboard.press("ArrowUp");
  assert.equal(
    await actions
      .getByRole("menuitem", { name: "Live agents" })
      .evaluate((item) => item.matches(":focus")),
    true,
  );
  await page.keyboard.press("Enter");
  await menu.waitFor({ timeout: 5_000 });
  await page.keyboard.press("Escape");
  await menu.waitFor({ state: "hidden", timeout: 5_000 });
  await tab.press("Shift+F10");
  await actions.getByRole("menuitem", { name: "Pin tab" }).click();
  assert.match((await tab.getAttribute("aria-label"))!, /Pinned.*Running/);
  assert.equal(await tab.locator(".tab-activity-dot").count(), 1);
  await tab.hover();
  await menu.waitFor({ timeout: 5_000 });
  await page.keyboard.press("Escape");
  await menu.waitFor({ state: "hidden" });
  await tab.press("Shift+F10");
  await actions.getByRole("menuitem", { name: "Unpin tab" }).waitFor();
  await actions.getByRole("menuitem", { name: "Live agents" }).click();
  await menu.waitFor({ timeout: 5_000 });
});
