import assert from "node:assert/strict";
import test, { describe, type TestContext } from "node:test";
import { viteBrowserFixture } from "../../../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("SubagentTitleFixture");
const callUrl = "**/api/sessions/parent/subagents/by-call/request/call";
const reportUrl = "**/api/sessions/parent/tool-calls/request/call?**";

const subagentCall = (title: string, live = true, titlePending = false) => ({
  id: "child",
  parentId: "parent",
  title,
  titlePending,
  live,
  modelId: "fixture-model",
  startedAt: live ? new Date(Date.now() - 12_000).toISOString() : null,
  elapsedMilliseconds: live ? null : 12_345,
  durationIncomplete: false,
  cost: {
    own: { usd: 0.1, partial: false },
    descendants: { usd: 0.2, partial: false },
    total: { usd: 0.3, partial: false },
    hasDescendants: true,
  },
});

async function setup(t: TestContext, width = 800) {
  const page = await fixture.newPage(t, { viewport: { width, height: 480 } });
  await page.clock.install();
  return { page, url: await fixture.url() };
}

void describe("subagent title", { concurrency: 2 }, () => {
  void test("pending title resolves in place without losing focus and live metadata stops polling", async (t) => {
    const { page, url } = await setup(t);
    let title = "Subagent",
      pending = true,
      live = true,
      unavailable = false,
      reads = 0;
    await page.route(callUrl, (route) => {
      reads++;
      if (unavailable) return route.fulfill({ status: 503 });
      return route.fulfill({
        json: {
          ...subagentCall(title, live, pending),
          phaseLabel: live ? "Waiting for model" : null,
        },
      });
    });
    await page.goto(url);
    const surface = page.locator(".subagent-surface");
    const starting = page.getByRole("button", { name: "Starting subagent…", exact: true });
    await starting.waitFor();
    assert.equal(await surface.getAttribute("data-subagent-state"), "naming");
    await starting.focus();
    // The placeholder appears before the first response schedules its title retry.
    const phase = surface.getByRole("status");
    await phase.getByText("Waiting for model", { exact: true }).waitFor();
    const poll = (duration: number) =>
      Promise.all([page.waitForResponse(callUrl), page.clock.runFor(duration)]);
    await poll(1_000);
    assert.ok(reads > 1, "pending title is retried");
    title = "Fixture child";
    pending = false;
    await poll(2_000);
    const renamed = page.getByRole("button", { name: title, exact: true });
    await renamed.waitFor();
    assert.equal(await renamed.evaluate((button) => document.activeElement === button), true);
    assert.equal(await surface.getAttribute("data-subagent-state"), "running");
    await phase.locator(".run-activity-sweep").waitFor({ state: "attached" });
    unavailable = true;
    await poll(3_000);
    await phase.waitFor({ state: "detached" });
    unavailable = false;
    live = false;
    await poll(3_000);
    await page.locator(".subagent-elapsed").getByText("12s", { exact: true }).waitFor();
    assert.equal(await phase.count(), 0);
    const settledReads = reads;
    await page.clock.runFor(5_000);
    assert.equal(reads, settledReads, "polling stops after the call is no longer live");
  });

  void test("collapsed surface stays stable across widths and completion, with navigable report and cost", async (t) => {
    const { page, url } = await setup(t);
    const title = "A long subagent title to truncate on a narrow pane";
    let reports = 0;
    await page.route(callUrl, (route) => route.fulfill({ json: subagentCall(title) }));
    await page.route(reportUrl, (route) => {
      reports++;
      return route.fulfill({
        json: {
          output: "First line of the child report.\nSecond line of the child report.",
          truncated: false,
        },
      });
    });
    await page.goto(`${url}?projected`);
    const titleButton = page.getByRole("button", { name: title });
    await titleButton.waitFor();
    const surface = page.locator(".subagent-surface"),
      preview = page.locator(".subagent-preview");
    await preview.waitFor();
    const height = (await surface.boundingBox())!.height;
    for (const width of [360, 160, 800]) {
      await page.setViewportSize({ width, height: 480 });
      const layout = await surface.evaluate((node) => {
        const line = node.querySelector(".subagent-line")!;
        return {
          height: node.getBoundingClientRect().height,
          fits: line.scrollWidth <= line.clientWidth,
          preview: node.querySelector(".subagent-preview")!.getBoundingClientRect().height,
        };
      });
      assert.equal(layout.height, height, `collapsed height at ${width}px`);
      assert.ok(layout.fits, `header fits at ${width}px`);
      assert.ok(layout.preview > 0 && layout.preview <= 30, `one preview line at ${width}px`);
      if (width === 160) assert.equal(await page.locator(".subagent-model").isVisible(), false);
    }
    assert.equal(reports, 0, "active calls do not fetch reports");
    await page.getByRole("button", { name: "Complete fixture" }).click();
    await preview.getByText("First line of the child report.", { exact: false }).waitFor();
    assert.equal(await surface.getAttribute("data-subagent-state"), "completed");
    assert.equal((await surface.boundingBox())!.height, height);
    assert.ok(reports > 0, "visible settled call fetches report without interaction");
    assert.equal(await page.locator(".subagent-report").count(), 0);
    assert.equal(await preview.getAttribute("aria-expanded"), null);
    const cost = page.locator(".subagent-cost").getByRole("button");
    assert.match((await cost.getAttribute("aria-label")) ?? "", /\$0\.30/);
    await cost.click();
    const breakdown = page.getByRole("dialog", { name: "Subagent cost breakdown" });
    for (const label of ["This subagent", "Nested subagents", "Total"])
      await breakdown.getByText(label, { exact: true }).waitFor();
    await page.keyboard.press("Escape");
    await breakdown.waitFor({ state: "hidden" });
    await titleButton.click();
    await page.locator("output").getByText("child", { exact: true }).waitFor();
  });

  void test("a visible call waits for its child before loading details", async (t) => {
    const { page, url } = await setup(t);
    let reads = 0;
    await page.route(callUrl, (route) => {
      reads++;
      return route.fulfill({ json: subagentCall("Late child", false) });
    });
    await page.goto(`${url}?starting`);
    await page.getByText("Starting subagent…", { exact: true }).waitFor();
    await page.clock.runFor(6_000);
    assert.equal(reads, 0);
    await page.getByRole("button", { name: "Create child" }).click();
    await page.getByRole("button", { name: "Late child" }).waitFor();
    assert.equal(reads, 1);
  });
});
