import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { deferred } from "../../../../support/Deferred.ts";
import { viteBrowserFixture } from "../../../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("SubagentReportFixture");
const childUrl = "**/api/sessions/parent/subagents/by-call/request/call";
const reportUrl = "**/api/sessions/parent/tool-calls/request/call?**";
const activity = "Checking the final result";
const report = "The completed report is ready.";
const receipt = "subagent#2 completed:\n";

function childDetails() {
  return {
    id: "child",
    parentId: "parent",
    title: "Reviewer",
    titlePending: false,
    live: false,
    modelId: "fixture-model",
    startedAt: null,
    elapsedMilliseconds: 12_345,
    durationIncomplete: false,
    cost: {
      own: { usd: null, partial: false },
      descendants: { usd: null, partial: false },
      total: { usd: null, partial: false },
      hasDescendants: false,
    },
    activity: { kind: "reasoning", text: activity },
  };
}

function completedReport(output: string | null) {
  return {
    input: "{}",
    output,
    truncated: false,
    projectionFinal: true,
    inputTokens: null,
    outputTokens: null,
  };
}

async function open(t: TestContext) {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(5_000);
  await page.route(childUrl, (route) => route.fulfill({ json: childDetails() }));
  return { page, url: await fixture.url() };
}

void test("completed report loads on its first read and retains activity until resolved", async (t) => {
  const { page, url } = await open(t);
  const pending = deferred<void>();
  t.after(() => pending.resolve());
  let reads = 0;
  await page.route(reportUrl, async (route) => {
    reads++;
    await pending.promise;
    await route.fulfill({ json: completedReport(`${receipt}${report}`) });
  });

  const request = page.waitForRequest(reportUrl);
  await page.goto(url);
  const preview = page.locator(".subagent-preview");
  await preview.getByText(activity, { exact: true }).waitFor();
  const query = new URL((await request).url()).searchParams;
  assert.equal(query.get("returned"), "true");
  assert.equal(query.get("full"), "false");
  assert.equal(reads, 1);
  assert.equal(await preview.getByText(report, { exact: true }).count(), 0);

  pending.resolve();
  await preview.getByText(report, { exact: true }).waitFor();
  assert.equal(await preview.getByText(activity, { exact: true }).count(), 0);
  assert.equal(reads, 1, "the completed result is returned by the first transcript read");
});

void test("missing report data keeps activity without timed retries", async (t) => {
  const { page, url } = await open(t);
  await page.clock.install();
  let reads = 0;
  await page.route(reportUrl, (route) => {
    reads++;
    return route.fulfill({ json: completedReport(null) });
  });

  const response = page.waitForResponse(reportUrl);
  await page.goto(url);
  const preview = page.locator(".subagent-preview");
  await preview.getByText(activity, { exact: true }).waitFor();
  await response;
  await page.clock.runFor(6_000);

  assert.equal(reads, 1);
  assert.equal(await preview.getByText(activity, { exact: true }).count(), 1);
  assert.equal(await preview.getByRole("alert").count(), 0);
  assert.equal(await preview.getByRole("button", { name: "Retry" }).count(), 0);
});

void test("a failed report read replaces activity with an accessible, styled Retry", async (t) => {
  const { page, url } = await open(t);
  let reads = 0;
  await page.route(reportUrl, (route) => {
    reads++;
    return reads === 1
      ? route.fulfill({ status: 500 })
      : route.fulfill({ json: completedReport(`${receipt}${report}`) });
  });

  await page.goto(url);
  const preview = page.locator(".subagent-preview");
  const error = preview.getByRole("alert");
  await error.getByText("Could not load report.", { exact: true }).waitFor();
  assert.equal(await preview.getByText(activity, { exact: true }).count(), 0);
  const retry = page.getByRole("button", { name: "Retry", exact: true });
  await retry.waitFor();
  assert.ok((await retry.getAttribute("class"))?.includes("subagent-report-action"));
  await retry.hover();
  const hoveredStyle = await retry.evaluate((button) => {
    const style = getComputedStyle(button);
    return {
      backgroundColor: style.backgroundColor,
      textDecorationLine: style.textDecorationLine,
    };
  });
  assert.notEqual(hoveredStyle.backgroundColor, "rgba(0, 0, 0, 0)");
  assert.ok(hoveredStyle.textDecorationLine.includes("underline"));

  await retry.press("Enter");
  await preview.getByText(report, { exact: true }).waitFor();
  assert.equal(await preview.getByRole("alert").count(), 0);
  assert.equal(reads, 2);
});
