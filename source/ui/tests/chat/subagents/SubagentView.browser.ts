import assert from "node:assert/strict";
import test from "node:test";
import type { Page } from "playwright";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("SubagentViewFixture");
const child = "00000000-0000-4000-8000-000000000002";
const modelId = "gpt-6-astra";
const wide = { width: 660, height: 600 };

async function openChild(page: Page) {
  const state = { live: true };
  await page.route(`**/api/sessions/${child}/subagent-view`, (route) =>
    route.fulfill({
      json: {
        parentId: "parent",
        title: "Child",
        historyRevision: 0,
        live: state.live,
        modelId,
        reasoningEffort: state.live ? "high" : null,
        contextWindow: 128_000,
        contextUsage: { usedTokens: state.live ? 4_000 : 8_000, source: "measured" },
        workingTime: {
          completedMilliseconds: state.live ? 12_000 : (13 * 60 + 57) * 60_000,
          startedAt: null,
          hasUnknownDuration: !state.live,
        },
        admissionFenced: false,
      },
    }),
  );
  await page.route("**/api/sessions/parent/user-questions", (route) => route.fulfill({ json: [] }));
  const usageReads: (string | null)[] = [];
  await page.route("**/api/usage?*", (route) => {
    usageReads.push(new URL(route.request().url()).searchParams.get("sessionId"));
    return route.fulfill({
      json: {
        totals: {
          costUsd: 0.42,
          requests: 1,
          estimatedRequests: 0,
          unknownRequests: 0,
          activeRequests: 0,
        },
        breakdown: [],
        history: [],
        recent: [],
      },
    });
  });
  const cacheReads: (string | null)[] = [];
  await page.route("**/api/usage/prompt-cache?*", (route) => {
    cacheReads.push(new URL(route.request().url()).searchParams.get("sessionId"));
    const lastTurn = {
      inputTokens: 4_000,
      cachedInputTokens: 2_000,
      reportedRequests: 1,
      totalRequests: 1,
    };
    return route.fulfill({
      json: {
        lastTurn,
        session: { ...lastTurn, inputTokens: 10_000, cachedInputTokens: 4_000 },
        warning: { ...lastTurn, inputTokens: 8_000, reportedRequests: 2, totalRequests: 2 },
      },
    });
  });

  await page.goto(await fixture.url());
  await page.getByRole("button", { name: "Open child" }).click();
  return { state, usageReads, cacheReads };
}

void test("the read-only subagent view follows child metrics and keeps focus through overflow", async (t) => {
  const page = await fixture.newPage(t, { viewport: wide });
  page.setDefaultTimeout(5_000);
  await page.clock.install();
  const { state, usageReads, cacheReads } = await openChild(page);
  const composer = page.getByRole("textbox", { name: "Message", exact: true });
  assert.ok(await composer.isDisabled());
  assert.ok(await page.getByRole("button", { name: "Send", exact: true }).isDisabled());
  await page.getByText(modelId, { exact: true }).waitFor();
  await page.getByRole("button", { name: "Agent working time: 12s" }).waitFor();
  await page.getByRole("button", { name: "Session API-equivalent cost: $0.42" }).waitFor();
  const context = page.getByRole("button", { name: "Context window: 4k/128k", exact: true });
  await page.getByRole("button", { name: "Low prompt cache reuse" }).click();
  await page
    .getByRole("dialog", { name: "Low prompt cache reuse" })
    .getByText("25.0% cached after the first request")
    .waitFor();
  await page.keyboard.press("Escape");
  await context.hover();
  await page.clock.fastForward(350);
  await page
    .getByRole("tooltip")
    .getByText("50.0% cached · 2,000 uncached", { exact: true })
    .waitFor();
  assert.deepEqual(
    cacheReads,
    [child],
    "warning and context details reuse the child cache summary",
  );

  await context.focus();
  await page.setViewportSize({ ...wide, width: 180 });
  const more = page.getByRole("button", { name: "More options" });
  assert.ok(await more.evaluate((button) => button.matches(":focus")));
  await more.click();
  const details = page.getByRole("dialog", { name: "Session details" });
  await details.getByRole("button", { name: "Context window: 4k/128k", exact: true }).focus();
  await page.setViewportSize(wide);
  await details.waitFor({ state: "detached" });
  assert.ok(await context.evaluate((button) => button.matches(":focus")));

  state.live = false;
  await page.clock.fastForward(1_000);
  await page.getByRole("button", { name: "Context window: 8k/128k", exact: true }).waitFor();
  assert.equal(await page.locator(".composer-effort-label").count(), 0);
  assert.equal(await page.locator(".composer-selection-separator").count(), 0);
  const incomplete = page.getByRole("button", { name: "Agent working time: 13h 57m, incomplete" });
  assert.equal(await incomplete.textContent(), "≥13h 57m");
  await incomplete.hover();
  await page.clock.fastForward(300);
  await page
    .getByRole("dialog", { name: "Working time breakdown" })
    .getByText("Interrupted work has unknown duration.")
    .waitFor();

  await page.getByRole("button", { name: "Parent chat" }).click();
  await composer.waitFor({ state: "detached" });
  assert.ok(usageReads.length > 0 && usageReads.every((id) => id === child));
});
