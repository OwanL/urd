import assert from "node:assert/strict";
import test, { describe, type TestContext } from "node:test";
import type { SubagentCall } from "../../../../../src/sessions/SubagentCall.ts";
import { deferred } from "../../../../support/Deferred.ts";
import { viteBrowserFixture } from "../../../../support/ViteBrowserFixture.ts";
import { afterPaint } from "../../../../support/AfterPaint.ts";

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

  void test("scrolling keeps recent activity and revalidates older phases on return", async (t) => {
    const { page, url } = await setup(t);
    page.setDefaultTimeout(3_000);
    const refresh = deferred<void>();
    const slowPoll = deferred<void>();
    t.after(() => {
      refresh.resolve();
      slowPoll.resolve();
    });
    let reads = 0;
    await page.route(callUrl, async (route) => {
      const first = ++reads === 1;
      if (reads === 2) await refresh.promise;
      if (reads > 2) await slowPoll.promise;
      await route.fulfill({
        json: {
          ...subagentCall("Child"),
          startedAt: null,
          phaseLabel: first ? "Reasoning" : "Writing response",
        },
      });
    });
    await page.goto(url);
    const preview = page.locator(".subagent-preview");
    const end = page.getByText("End of transcript");
    await preview.getByText("Reasoning").waitFor();
    await end.scrollIntoViewIfNeeded();
    await afterPaint(page);
    await preview.scrollIntoViewIfNeeded();
    await afterPaint(page);
    assert.equal(await preview.innerText(), "Reasoning");
    assert.equal(reads, 1, "a quick return keeps the current poll interval");
    await end.scrollIntoViewIfNeeded();
    await afterPaint(page);
    await page.clock.runFor(5_000);
    assert.equal(reads, 1, "no extra poll on a quick return or while out of view");
    const issued = page.waitForRequest(callUrl);
    await preview.scrollIntoViewIfNeeded();
    await issued;
    assert.equal(await preview.innerText(), "Last activity: Reasoning");
    assert.equal(await preview.getByRole("status").count(), 0);
    refresh.resolve();
    await preview.getByText("Writing response").waitFor();
    const poll = page.waitForRequest(callUrl);
    await page.clock.runFor(5_000);
    await poll;
    assert.equal(await preview.innerText(), "Last activity: Writing response");
    slowPoll.resolve();
    await preview.getByRole("status").getByText("Writing response").waitFor();
  });

  void test("child context warns at the same levels as the open meter", async (t) => {
    const { page, url } = await setup(t);
    page.setDefaultTimeout(3_000);
    let contextUsage = { usedTokens: 72, source: "estimated" };
    await page.route(callUrl, (route) =>
      route.fulfill({ json: { ...subagentCall("Child"), contextUsage, contextWindow: 100 } }),
    );
    await page.goto(url);
    const context = page.locator(".subagent-context");
    await context.getByText("~72/100").waitFor();
    assert.equal(await context.getAttribute("data-context-level"), "warning");
    await context
      .getByRole("button", { name: "Context window: ~72/100, estimated usage, warning" })
      .waitFor();
    contextUsage = { usedTokens: 90, source: "lastMeasured" };
    await page.clock.runFor(2_000);
    await context
      .getByRole("button", { name: "Context window: 90/100, last measured usage, critical" })
      .waitFor();
    assert.equal(await context.getAttribute("data-context-level"), "critical");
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

  void test("loading details keeps the model aligned with reserved metric widths", async (t) => {
    const { page, url } = await setup(t, 360);
    const details = deferred<void>();
    t.after(() => details.resolve());
    const response = {
      ...subagentCall("Fixture child", false),
      elapsedMilliseconds: 0,
      cost: {
        own: { usd: 0.1, partial: false },
        descendants: { usd: 0, partial: false },
        total: { usd: 0.1, partial: false },
        hasDescendants: false,
      },
    };
    await page.route(callUrl, async (route) => {
      await details.promise;
      return route.fulfill({ json: response });
    });
    await page.goto(url);
    const model = page.locator(".subagent-model"),
      line = page.locator(".subagent-line"),
      title = page.getByRole("button", { name: "Starting subagent…", exact: true });
    await title.waitFor();
    const before = await model.evaluate((element) => element.getBoundingClientRect().x);
    for (const width of [245, 160]) {
      await page.setViewportSize({ width, height: 480 });
      assert.ok(
        await line.evaluate((element) => element.scrollWidth <= element.clientWidth),
        `pending header fits at ${width}px`,
      );
      assert.equal(await title.isVisible(), true, `pending title remains visible at ${width}px`);
      assert.equal(await page.locator(".subagent-cost").isVisible(), true);
      assert.equal(await page.locator(".subagent-elapsed").isVisible(), true);
      if (width === 160) assert.equal(await model.isVisible(), false);
    }
    await page.setViewportSize({ width: 360, height: 480 });
    details.resolve();
    await page.getByRole("button", { name: "Fixture child", exact: true }).waitFor();
    await page.locator(".subagent-cost").getByRole("button").waitFor();
    await page.locator(".subagent-elapsed").getByText("0s", { exact: true }).waitFor();
    const after = await model.evaluate((element) => element.getBoundingClientRect().x);
    assert.ok(Math.abs(after - before) <= 4, `model shifted ${before}px → ${after}px`);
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

  void test("a missing linked child drops cached activity without timed retries", async (t) => {
    const { page, url } = await setup(t);
    let reads = 0;
    await page.route(callUrl, (route) => {
      if (++reads > 1) return route.fulfill({ status: 404 });
      return route.fulfill({
        json: { ...subagentCall("Child"), startedAt: null, phaseLabel: "Reasoning" },
      });
    });
    await page.goto(`${url}?projected`);
    const preview = page.locator(".subagent-preview");
    await preview.getByText("Reasoning").waitFor();
    await page.getByText("End of transcript").scrollIntoViewIfNeeded();
    await afterPaint(page);
    await page.clock.runFor(3_000);
    const response = page.waitForResponse(callUrl);
    await preview.scrollIntoViewIfNeeded();
    await response;
    await preview.getByText(/Reasoning/).waitFor({ state: "detached" });
    assert.equal(await preview.innerText(), "");
    await page.clock.runFor(6_000);
    assert.equal(reads, 2);
  });

  void test("failed call shows its report without looking up a child, even after scrolling", async (t) => {
    const { page, url } = await setup(t, 360);
    let reports = 0;
    let reads = 0;
    await page.route(callUrl, (route) => {
      reads++;
      return route.fulfill({ status: 404 });
    });
    await page.route(reportUrl, (route) => {
      reports++;
      return route.fulfill({ json: { output: "No eligible model", truncated: false } });
    });
    await page.goto(`${url}?failed`);
    const surface = page.locator(".subagent-surface"),
      preview = page.locator(".subagent-preview");
    await preview.getByText("No eligible model", { exact: false }).waitFor();
    assert.equal(await surface.getAttribute("data-subagent-state"), "failed");
    assert.ok(reports > 0);
    assert.equal(await page.locator(".subagent-report").count(), 0);
    assert.match(await preview.innerText(), /^Failed:/);
    await page.getByText("End of transcript").scrollIntoViewIfNeeded();
    await page.clock.runFor(500);
    await surface.scrollIntoViewIfNeeded();
    await page.clock.runFor(6_000);
    assert.equal(reads, 0);
  });

  void test("pending and waiting background calls expose truthful state and the standard icon", async (t) => {
    const { page, url } = await setup(t);
    await page.goto(`${url}?pending&background`);
    const surface = page.locator(".subagent-surface");
    await surface.locator(".subagent-preview").getByText("Queued", { exact: true }).waitFor();
    assert.equal(await surface.getAttribute("data-subagent-state"), "pending");
    await surface.getByRole("img", { name: "Background call" }).waitFor();
    await page.route(callUrl, (route) =>
      route.fulfill({
        json: {
          ...subagentCall("Waiting child"),
          phaseLabel: "Waiting for tools",
          activity: { kind: "lastTool", text: "bash" },
          waitingForBackgroundTools: true,
          backgroundTools: { names: ["bash", "browser"], additionalCount: 1 },
        },
      }),
    );
    await page.goto(`${url}?background`);
    await page.getByRole("button", { name: "Waiting child" }).waitFor();
    assert.equal(await surface.getAttribute("data-subagent-state"), "waiting");
    const preview = surface.getByRole("status");
    await preview.getByText("Waiting on bash, browser…", { exact: true }).waitFor();
    assert.equal(await surface.locator(".tool-row").count(), 0);
    assert.equal(
      await preview.evaluate((el) => getComputedStyle(el).color),
      await surface.locator(".subagent-elapsed").evaluate((el) => getComputedStyle(el).color),
    );
    await surface.getByRole("img", { name: "Background call" }).waitFor();
  });

  void test("live work replaces the phase with text or a muted tool row in a narrow pane", async (t) => {
    const { page, url } = await setup(t, 245);
    let activity: SubagentCall["activity"] = {
      kind: "reasoning",
      text: "   Considering\n\toptions  ",
    };
    await page.route(callUrl, (route) =>
      route.fulfill({
        json: { ...subagentCall("Child"), activity, phaseLabel: "Preparing context" },
      }),
    );
    const preview = page.locator(".subagent-preview"),
      title = page.getByRole("button", { name: "Child", exact: true });
    await page.goto(url);
    await title.waitFor();
    assert.equal(await preview.textContent(), "Considering options");
    assert.equal(await preview.locator("svg").count(), 0);
    const height = (await preview.boundingBox())!.height;
    assert.ok(height > 0 && height <= 30);
    for (const value of [
      {
        kind: "runningTool",
        text: "bash",
        toolName: "bash",
        toolLabel: { icon: "terminal", title: "git status", detail: "-sb", path: null },
      },
      { kind: "lastTool", text: "fixture_tool", toolName: "fixture_tool", toolLabel: null },
    ] as const) {
      activity = value;
      // Exercise live replacements on the same call, including removal of old details.
      await page.clock.runFor(2_500);
      const prefix = value.kind === "lastTool" ? "Last tool:" : "Running tool:";
      const icon = preview.getByRole("img", { name: prefix });
      await icon.waitFor();
      const state = await icon.evaluate((icon) => {
        const row = icon.closest(".tool-row")!;
        const preview = row.closest<HTMLElement>(".subagent-preview")!;
        const label = row.querySelector(".tool-row-title")!;
        const detail = row.querySelector(".tool-row-detail");
        return {
          text: preview.innerText,
          height: preview.getBoundingClientRect().height,
          interactive: !!row.querySelector("button, [data-streaming-field]"),
          title: label.textContent,
          detail: detail?.textContent,
          iconColor: getComputedStyle(icon).color,
          detailColor: detail && getComputedStyle(detail).color,
          textColor: getComputedStyle(label).color,
          previewColor: getComputedStyle(preview).color,
        };
      });
      assert.doesNotMatch(state.text, /Preparing context/);
      assert.ok(!state.text.includes(prefix));
      assert.equal(state.interactive, false);
      assert.equal(state.title, value.toolLabel?.title ?? value.toolName);
      assert.equal(state.detail, value.toolLabel?.detail);
      assert.equal(state.detailColor, value.toolLabel ? state.iconColor : null);
      assert.notEqual(state.iconColor, state.previewColor);
      assert.equal(state.textColor, state.previewColor);
      assert.notEqual(await title.evaluate((el) => getComputedStyle(el).color), state.previewColor);
      assert.equal(state.height, height);
    }

    activity = null;
    await page.clock.runFor(2_500);
    const caption = preview.getByRole("status").getByText("Preparing context");
    await caption.waitFor();
    assert.equal((await caption.boundingBox())!.x, (await title.boundingBox())!.x);
    assert.equal((await preview.boundingBox())!.height, height);
  });

  void test("header inspection coexists with navigation and metric controls", async (t) => {
    const { page, url } = await setup(t);
    await page.route(callUrl, (route) => route.fulfill({ json: subagentCall("Child") }));
    await page.route(reportUrl, (route) =>
      route.fulfill({ json: { input: '{"task":"Find files"}', output: null, truncated: false } }),
    );
    await page.goto(url);
    const title = page.getByRole("button", { name: "Child" }),
      inspect = page.getByRole("button", { name: "Inspect subagent call" });
    await title.waitFor();
    await title.hover();
    await page.clock.runFor(400);
    const inspector = page.getByRole("dialog", { name: "Tool call details" });
    assert.equal(await inspector.count(), 0);
    await inspect.hover();
    await page.clock.runFor(400);
    await inspector.getByRole("button", { name: "Raw" }).click();
    await inspector.getByText("Find files", { exact: true }).waitFor();
    await page.keyboard.press("Escape");
    await title.click();
    await page.locator("output").getByText("child", { exact: true }).waitFor();
    await page.locator(".subagent-cost button").click();
    await page.getByRole("dialog", { name: "Subagent cost breakdown" }).waitFor();
    await page.keyboard.press("Escape");
    await inspect.focus();
    await page.keyboard.press("Enter");
    await inspector.waitFor();
    await page.keyboard.press("Tab");
    assert.equal(
      await inspector
        .getByRole("button", { name: "Raw" })
        .evaluate((node) => document.activeElement === node),
      true,
    );
    await page.keyboard.press("Escape");
    assert.equal(await inspect.evaluate((node) => document.activeElement === node), true);
  });
});
