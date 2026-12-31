import assert from "node:assert/strict";
import test from "node:test";
import type { UsageBreakdown, UsageSummary, UsageTotals } from "../../src/usage/Usage.ts";
import { afterPaint } from "../support/AfterPaint.ts";
import { deferred } from "../support/Deferred.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("UsageDetailsFixture");

function totals(costUsd: number, requests = 1): UsageTotals {
  return { costUsd, requests, estimatedRequests: 0, unknownRequests: 0, activeRequests: 0 };
}

function summary(provider: string): UsageSummary {
  const breakdown: UsageBreakdown[] = [
    {
      provider,
      model: "fixture-a",
      purpose: "conversation",
      totals: totals(0.12),
    },
    { provider, model: "fixture-b", purpose: "pruning", totals: totals(0.08) },
    { provider, model: "fixture-c", purpose: "title", totals: totals(0.04) },
  ];
  const total = totals(0.24, 3);
  return {
    totals: total,
    breakdown,
    history: [{ at: "2026-12-28T00:00:00.000Z", totals: total, breakdown }],
    recent: [],
  };
}

void test("cost hover shows missing details immediately without animating under reduced motion", async (t) => {
  const page = await fixture.newPage(t, {
    reducedMotion: "reduce",
    viewport: { width: 320, height: 480 },
  });
  page.setDefaultTimeout(4_000);
  await page.clock.install({ time: new Date(0) });
  const finish = deferred<void>();
  await page.route("**/api/usage?*", async (route) => {
    const query = new URL(route.request().url()).searchParams;
    if (!query.has("detail")) await finish.promise;
    await route.fulfill({ json: summary("Overview fixture") });
  });
  try {
    await page.goto(await fixture.url("?overview"));
    const chip = page.getByRole("button", { name: "24h API-equivalent cost: $0.24" });
    await chip.waitFor();
    await page.clock.pauseAt(new Date(10_000));
    await chip.hover();
    await page.clock.runFor(350);
    const dialog = page.getByRole("dialog");
    const status = dialog.getByRole("status", { name: "Loading cost details" });
    await status.waitFor({ state: "attached" });
    assert.equal(await dialog.getByText("$0.24", { exact: true }).count(), 1);
    const initial = await dialog.boundingBox();
    assert.ok(initial && initial.height > 140 && initial.width <= 304);
    assert.ok(await status.locator("span").first().isVisible());
    assert.equal(await status.evaluate((el) => el.getAnimations({ subtree: true }).length), 0);
    finish.resolve();
    await dialog.getByText("Overview fixture", { exact: true }).waitFor();
    assert.deepEqual(await dialog.boundingBox(), initial);
    assert.equal(await status.count(), 0);
  } finally {
    finish.resolve();
  }
});

void test("a failed cost refresh keeps the matching total marked stale, even if details fail", async (t) => {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(4_000);
  await page.clock.install();
  const finish = deferred<void>();
  let first = true;
  await page.route("**/api/usage?*", async (route) => {
    if (first) {
      first = false;
      return route.fulfill({ json: summary("Session fixture") });
    }
    if (!new URL(route.request().url()).searchParams.has("detail")) await finish.promise;
    await route.fulfill({ status: 503 });
  });
  try {
    await page.goto(await fixture.url());
    await page.getByRole("button", { name: "Session API-equivalent cost: $0.24" }).waitFor();
    await page.clock.fastForward(15_100);
    await page.getByRole("button", { name: "Session API-equivalent cost: $0.24, stale" }).click();
    const panel = page.getByRole("tabpanel");
    const status = panel.getByRole("status", { name: "Loading cost details" });
    await status.waitFor({ state: "attached" });
    const total = panel.getByText("$0.24 · stale", { exact: true });
    assert.ok(await total.isVisible());
    finish.resolve();
    await panel.getByText("Cost details unavailable").waitFor();
    assert.equal(await status.count(), 0);
    assert.ok(await total.isVisible());
  } finally {
    finish.resolve();
  }
});

void test("cost tabs stay stationary as session and range details load", async (t) => {
  const page = await fixture.newPage(t, { viewport: { width: 320, height: 480 } });
  page.setDefaultTimeout(4_000);
  const finishSession = deferred<void>();
  const finishDay = deferred<void>();
  const finishWeek = deferred<void>();
  const rangeRequests: number[] = [];

  await page.route("**/api/usage?*", async (route) => {
    const query = new URL(route.request().url()).searchParams;
    if (query.has("sessionId")) {
      if (query.get("detail") !== "false") await finishSession.promise;
      return route.fulfill({ json: summary("Session fixture") });
    }

    const from = Date.parse(query.get("from") ?? "");
    const to = Date.parse(query.get("to") ?? "");
    const range = to - from;
    rangeRequests.push(range);
    const week = range > 2 * 24 * 60 * 60 * 1_000;
    await (week ? finishWeek : finishDay).promise;
    await route.fulfill({ json: summary(week ? "7d fixture" : "24h fixture") });
  });

  try {
    await page.goto(await fixture.url());
    await page.getByRole("button", { name: /Session API-equivalent cost/ }).click();
    const panel = page.getByRole("tabpanel");
    const dialog = page.getByRole("dialog");
    const status = page.getByRole("status", { name: "Loading cost details" });
    await status.waitFor({ state: "attached" });
    const tablist = dialog.getByRole("tablist", { name: "Cost scope" });
    const dayTab = page.getByRole("tab", { name: "24h" });
    const target = await dayTab.boundingBox();
    const tabs = await tablist.boundingBox();
    assert.ok(target && tabs);
    await page.mouse.move(target.x + target.width / 2, target.y + target.height / 2);
    finishSession.resolve();
    await page.getByText("Cost sources").waitFor();
    await afterPaint(page);
    assert.deepEqual(await dayTab.boundingBox(), target);
    assert.deepEqual(await tablist.boundingBox(), tabs);
    assert.equal(await dayTab.evaluate((element) => element.matches(":hover")), true);
    // ResizeObserver sees the first paint of the new content, before deferred repositioning.
    await dialog.evaluate((el) => {
      const bottom = el.getBoundingClientRect().bottom;
      new ResizeObserver(() => {
        if (Math.abs(el.getBoundingClientRect().bottom - bottom) > 1)
          el.setAttribute("data-detached", "");
      }).observe(el);
    });
    const session = await panel.boundingBox();
    assert.ok(session);
    await dayTab.click();
    await status.waitFor({ state: "attached" });
    assert.deepEqual(await panel.boundingBox(), session);
    assert.deepEqual(await dayTab.boundingBox(), target);
    finishDay.resolve();
    await page.getByRole("slider", { name: "Cumulative cost history" }).waitFor();
    await page.getByText("24h fixture", { exact: true }).waitFor();
    assert.equal(rangeRequests.length, 1, "only the selected 24h scope is fetched");
    assert.ok(rangeRequests[0]! <= 2 * 24 * 60 * 60 * 1_000);

    await afterPaint(page);
    assert.equal(await dialog.getAttribute("data-detached"), null);
    const loaded = await panel.boundingBox();
    assert.ok(loaded);
    const weekTab = page.getByRole("tab", { name: "7d" });
    const weekTarget = await weekTab.boundingBox();
    await weekTab.click();
    await page.getByRole("heading", { name: "7d API cost" }).waitFor();
    await status.waitFor({ state: "attached" });
    assert.deepEqual(await dayTab.boundingBox(), target);
    assert.deepEqual(await weekTab.boundingBox(), weekTarget);
    assert.equal(await page.getByRole("heading", { name: "24h API cost" }).count(), 0);
    assert.equal(await page.getByText("24h fixture", { exact: true }).count(), 0);
    assert.equal(await page.getByText("Session fixture", { exact: true }).count(), 0);
    assert.equal(await panel.getByText("$0.24", { exact: true }).count(), 0);
    assert.deepEqual(
      await status.evaluate((el) => {
        const style = getComputedStyle(el);
        return [style.animationDelay, style.animationDuration];
      }),
      ["0s", "0.05s"],
    );
    await afterPaint(page);
    assert.equal(rangeRequests.length, 2, "the 7d scope is fetched only after selection");
    assert.deepEqual(await panel.boundingBox(), loaded);
    assert.ok(await status.evaluate((el) => el.getAnimations({ subtree: true }).length > 0));

    finishWeek.resolve();
    await page.getByRole("slider", { name: "Cumulative cost history" }).waitFor();
    await page.getByText("7d fixture", { exact: true }).waitFor();
    assert.equal(await status.count(), 0);
    assert.deepEqual(await panel.boundingBox(), loaded);
    assert.deepEqual(await dayTab.boundingBox(), target);
    assert.deepEqual(await weekTab.boundingBox(), weekTarget);
    assert.equal(await page.getByRole("heading", { name: "7d API cost" }).count(), 1);
  } finally {
    finishSession.resolve();
    finishDay.resolve();
    finishWeek.resolve();
  }
});
