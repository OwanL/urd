import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import type { SubagentCall } from "../../sessions/SubagentCall.ts";

const subagentCall = (values: { title: string; titlePending: boolean; live: boolean }) => ({
  id: "child",
  parentId: "parent",
  title: values.title,
  titlePending: values.titlePending,
  live: values.live,
  modelId: "fixture-model",
  startedAt: values.live ? new Date(Date.now() - 12_000).toISOString() : null,
  elapsedMilliseconds: values.live ? null : 12_345,
  durationIncomplete: false,
  cost: {
    own: { usd: 0.1, partial: false },
    descendants: { usd: 0.2, partial: false },
    total: { usd: 0.3, partial: false },
    hasDescendants: true,
  },
});

async function setup(t: TestContext, width = 800) {
  const server = await createServer({ server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url?.split("?", 1)[0] !== "/subagent-title-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/SubagentTitleFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage({ viewport: { width, height: 480 } });
  await page.clock.install();
  return { page, url: `${server.resolvedUrls!.local[0]}subagent-title-test` };
}

void test("pending title resolves in place without losing focus and live metadata stops polling", async (t) => {
  const { page, url } = await setup(t);
  let title = "Subagent";
  let titlePending = true;
  let live = true;
  let reads = 0;
  await page.route("**/api/sessions/parent/subagents/by-call/request/call", async (route) => {
    reads++;
    await route.fulfill({ json: subagentCall({ title, titlePending, live }) });
  });
  await page.goto(url);
  const surface = page.locator(".subagent-surface");
  const starting = page.getByRole("button", { name: "Starting subagent…", exact: true });
  await starting.waitFor();
  assert.equal(await surface.getAttribute("data-subagent-state"), "naming");
  await starting.focus();
  const nextRead = () =>
    page.waitForResponse("**/api/sessions/parent/subagents/by-call/request/call");
  await Promise.all([nextRead(), page.clock.runFor(1_000)]);
  assert.ok(reads > 1, "pending title is retried");
  title = "Fixture child";
  titlePending = false;
  const renamed = page.getByRole("button", { name: title, exact: true });
  await Promise.all([nextRead(), page.clock.runFor(2_000)]);
  await renamed.waitFor();
  assert.equal(await renamed.evaluate((button) => document.activeElement === button), true);
  assert.equal(await surface.getAttribute("data-subagent-state"), "running");
  assert.equal(await page.locator(".subagent-running").count(), 0);
  live = false;
  await Promise.all([nextRead(), page.clock.runFor(3_000)]);
  await page.locator(".subagent-elapsed").getByText("12s", { exact: true }).waitFor();
  const settledReads = reads;
  await page.clock.runFor(5_000);
  assert.equal(reads, settledReads, "polling stops after the call is no longer live");
});

void test("collapsed surface stays stable across widths and completion, with navigable report and cost", async (t) => {
  const { page, url } = await setup(t);
  const title = "A long subagent title to truncate on a narrow pane";
  let reports = 0;
  await page.route("**/api/sessions/parent/subagents/by-call/request/call", async (route) => {
    await route.fulfill({ json: subagentCall({ title, titlePending: false, live: true }) });
  });
  await page.route("**/api/sessions/parent/tool-calls/request/call?**", async (route) => {
    reports++;
    await route.fulfill({
      json: {
        output: "First line of the child report.\nSecond line of the child report.",
        truncated: false,
      },
    });
  });
  await page.goto(`${url}?projected`);
  const titleButton = page.getByRole("button", { name: title });
  await titleButton.waitFor();
  const surface = page.locator(".subagent-surface");
  const line = page.locator(".subagent-line");
  const preview = page.locator(".subagent-preview");
  await preview.waitFor();
  const height = (await surface.boundingBox())!.height;
  for (const width of [360, 245, 160, 800]) {
    await page.setViewportSize({ width, height: 480 });
    assert.equal(
      (await surface.boundingBox())!.height,
      height,
      `collapsed surface height at ${width}px`,
    );
    assert.equal(await line.count(), 1);
    assert.ok(
      await line.evaluate((element) => element.scrollWidth <= element.clientWidth),
      `header fits at ${width}px`,
    );
    assert.ok(
      await preview.evaluate((element) => element.getBoundingClientRect().height <= 30),
      `preview remains one line at ${width}px`,
    );
    if (width === 160) assert.equal(await page.locator(".subagent-model").isVisible(), false);
  }
  assert.equal(reports, 0, "active calls do not fetch reports");
  await page.getByRole("button", { name: "Complete fixture" }).click();
  const toggle = page.locator(".subagent-preview");
  await toggle.getByText("First line of the child report.", { exact: false }).waitFor();
  assert.equal(await surface.getAttribute("data-subagent-state"), "completed");
  assert.equal(
    (await surface.boundingBox())!.height,
    height,
    "completion does not resize collapsed surface",
  );
  assert.ok(reports >= 1, "visible settled navigable call fetches report without interaction");
  assert.equal(await page.locator(".subagent-report").count(), 0);
  assert.equal(await toggle.getAttribute("aria-expanded"), null);
  assert.equal((await surface.boundingBox())!.height, height);

  const cost = page.locator(".subagent-cost").getByRole("button");
  assert.match((await cost.getAttribute("aria-label")) ?? "", /\$0\.30/);
  await cost.click();
  const breakdown = page.getByRole("dialog", { name: "Subagent cost breakdown" });
  await breakdown.waitFor();
  for (const label of ["This subagent", "Nested subagents", "Total"]) {
    assert.ok(await breakdown.getByText(label, { exact: true }).count());
  }
  await page.keyboard.press("Escape");
  await breakdown.waitFor({ state: "hidden" });
  await titleButton.click();
  await page.locator("output").getByText("child", { exact: true }).waitFor();
});

void test("failed settled call loads a one-line preview", async (t) => {
  const { page, url } = await setup(t, 360);
  let reports = 0;
  await page.route("**/api/sessions/parent/subagents/by-call/request/call", (route) =>
    route.fulfill({ status: 404 }),
  );
  await page.route("**/api/sessions/parent/tool-calls/request/call?**", (route) => {
    reports++;
    return route.fulfill({ json: { output: "No eligible model", truncated: false } });
  });
  await page.goto(`${url}?failed`);
  const surface = page.locator(".subagent-surface");
  const toggle = page.locator(".subagent-preview");
  await toggle.getByText("No eligible model", { exact: false }).waitFor();
  assert.equal(await surface.getAttribute("data-subagent-state"), "failed");
  assert.ok(reports > 0, "report is fetched while visible, before opening");
  assert.equal(await page.locator(".subagent-report").count(), 0);
  assert.match(await toggle.innerText(), /^Failed:/);
});

void test("pending and waiting background calls expose truthful state and the standard icon", async (t) => {
  const { page, url } = await setup(t);
  await page.goto(`${url}?pending&background`);
  const surface = page.locator(".subagent-surface");
  await surface.waitFor();
  assert.equal(await surface.getAttribute("data-subagent-state"), "pending");
  await surface.locator(".subagent-preview").getByText("Queued", { exact: true }).waitFor();
  await surface.getByRole("img", { name: "Background call" }).waitFor();

  await page.route("**/api/sessions/parent/subagents/by-call/request/call", (route) =>
    route.fulfill({
      json: {
        ...subagentCall({ title: "Waiting child", titlePending: false, live: true }),
        waitingForBackgroundTools: true,
        backgroundTools: { names: ["bash", "browser"], additionalCount: 1 },
      },
    }),
  );
  await page.goto(`${url}?background`);
  await page.getByRole("button", { name: "Waiting child" }).waitFor();
  assert.equal(await surface.getAttribute("data-subagent-state"), "waiting");
  await surface
    .locator(".subagent-preview")
    .getByText("Waiting on bash, browser…", { exact: true })
    .waitFor();
  assert.equal(
    await surface.locator(".subagent-preview").evaluate((el) => getComputedStyle(el).color),
    await surface.locator(".subagent-elapsed").evaluate((el) => getComputedStyle(el).color),
  );
  await surface.getByRole("img", { name: "Background call" }).waitFor();
});

void test("live tool activity shows muted labels and fits on one line in a narrow pane", async (t) => {
  const { page, url } = await setup(t, 245);
  let activity: SubagentCall["activity"];
  await page.route("**/api/sessions/parent/subagents/by-call/request/call", (route) =>
    route.fulfill({
      json: { ...subagentCall({ title: "Child", titlePending: false, live: true }), activity },
    }),
  );
  const preview = page.locator(".subagent-preview");
  const title = page.getByRole("button", { name: "Child", exact: true });
  const plainTextCases = [
    [null, ""],
    [{ kind: "reasoning", text: "   Considering\n\toptions  " }, "Considering options"],
    [{ kind: "text", text: "Progress\n\n  update\t" }, "Progress update"],
  ] as const;
  for (const [value, expected] of plainTextCases) {
    activity = value;
    await page.goto(url);
    await title.waitFor();
    assert.equal(await preview.textContent(), expected);
    assert.equal(await preview.locator("svg").count(), 0);
  }
  const plainHeight = (await preview.boundingBox())!.height;
  assert.ok(plainHeight > 0 && plainHeight <= 30, "plain activity uses one line");
  const toolCases = [
    {
      kind: "runningTool",
      text: "bash",
      toolName: "bash",
      toolLabel: { icon: "terminal", title: "git status", detail: "-sb", path: null },
    },
    {
      kind: "lastTool",
      text: "read",
      toolName: "read",
      toolLabel: { icon: "read", title: "SubagentRow.tsx", detail: "lines 1–80", path: null },
    },
    { kind: "runningTool", text: "fixture_tool", toolName: "fixture_tool", toolLabel: null },
  ] as const;
  for (const value of toolCases) {
    activity = value;
    await page.goto(url);
    await title.waitFor();
    const activityTitle = preview.locator(".subagent-activity-title");
    assert.equal(await activityTitle.textContent(), value.toolLabel?.title ?? value.toolName);
    const icon = preview.locator('svg[aria-hidden="true"]');
    assert.equal(await icon.isVisible(), true);
    const iconColor = await icon.evaluate((el) => getComputedStyle(el).color);
    const previewColor = await preview.evaluate((el) => getComputedStyle(el).color);
    const detail = preview.locator(".subagent-activity-detail");
    if (value.toolLabel) {
      assert.equal(await detail.textContent(), value.toolLabel.detail);
      assert.equal(await detail.evaluate((el) => getComputedStyle(el).color), iconColor);
    } else assert.equal(await detail.count(), 0);
    assert.notEqual(iconColor, previewColor, "the glyph is dimmer than the activity title");
    assert.equal(await activityTitle.evaluate((el) => getComputedStyle(el).color), previewColor);
    assert.notEqual(await title.evaluate((el) => getComputedStyle(el).color), previewColor);
    const prefix = value.kind === "lastTool" ? "Last tool:" : "Running tool:";
    assert.ok((await preview.ariaSnapshot()).includes(prefix));
    assert.ok(
      await preview.getByText(prefix, { exact: true }).evaluate((el) => {
        const bounds = el.getBoundingClientRect();
        return bounds.width <= 1 && bounds.height <= 1;
      }),
      "activity prefix is exposed to assistive technology without taking visual space",
    );
    assert.equal((await preview.boundingBox())!.height, plainHeight);
  }
});

void test("header inspection coexists with navigation and metric controls", async (t) => {
  const { page, url } = await setup(t);
  await page.route("**/api/sessions/parent/subagents/by-call/request/call", (route) =>
    route.fulfill({ json: subagentCall({ title: "Child", titlePending: false, live: true }) }),
  );
  await page.route("**/api/sessions/parent/tool-calls/request/call?**", (route) =>
    route.fulfill({ json: { input: '{"task":"Find files"}', output: null, truncated: false } }),
  );
  await page.goto(url);
  const title = page.getByRole("button", { name: "Child" });
  const inspect = page.getByRole("button", { name: "Inspect subagent call" });
  await title.waitFor();
  await title.hover();
  await page.clock.runFor(400);
  const inspector = page.getByRole("dialog", { name: "Tool call details" });
  assert.equal(await inspector.count(), 0, "hovering the title does not open inspection");
  await inspect.hover();
  await page.clock.runFor(400);
  await inspector.waitFor();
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
