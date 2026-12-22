import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import type { Page } from "playwright";
import { deferred } from "../support/Deferred.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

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
    activity: { kind: "text", text: activity },
  };
}

function completedReport(output: string | null) {
  return {
    input: '{"task":"Review changes"}',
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

async function inspect(page: Page, url: string) {
  await page.goto(url);
  await page.locator(".subagent-preview").getByText("Completed", { exact: true }).waitFor();
  await page.getByRole("button", { name: "Inspect subagent call" }).press("Enter");
  return page.getByRole("dialog", { name: "Tool call details" });
}

void test("inspection reads a completed background report once, not its start acknowledgement", async (t) => {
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
  const card = await inspect(page, url);
  const query = new URL((await request).url()).searchParams;
  assert.equal(query.get("returned"), "true");
  assert.equal(query.get("full"), "false");
  assert.equal(await card.getByText(report, { exact: false }).count(), 0);
  pending.resolve();
  await card.getByText(report, { exact: false }).waitFor();
  assert.equal(await card.getByText(activity).count(), 0);
  await card.getByRole("button", { name: "Raw" }).click();
  assert.equal(
    await card.locator(".tool-inspection-raw pre").last().textContent(),
    `${receipt}${report}`,
  );
  assert.equal(reads, 1);
});

void test("missing report data labels last activity and never passes it off as raw output", async (t) => {
  const { page, url } = await open(t);
  await page.clock.install();
  let reads = 0;
  await page.route(reportUrl, (route) => {
    reads++;
    return route.fulfill({ json: completedReport(null) });
  });
  const card = await inspect(page, url);
  await card.getByText("Last known activity").waitFor();
  await card.getByText(activity, { exact: true }).waitFor();
  await card.getByRole("button", { name: "Raw" }).click();
  assert.ok(!(await card.locator(".tool-inspection-raw").innerText()).includes(activity));
  await page.clock.runFor(6_000);
  assert.equal(reads, 1);
  assert.equal(await card.getByRole("button", { name: "Retry" }).count(), 0);
});

void test("a failed report read can be retried from the keyboard", async (t) => {
  const { page, url } = await open(t);
  let reads = 0;
  await page.route(reportUrl, (route) => {
    reads++;
    return reads === 1
      ? route.fulfill({ status: 500 })
      : route.fulfill({ json: completedReport(`${receipt}${report}`) });
  });
  const card = await inspect(page, url);
  await card.getByText(/Could not load tool call/).waitFor();
  const retry = card.getByRole("button", { name: "Retry", exact: true });
  await retry.press("Enter");
  await card.getByText(report, { exact: false }).waitFor();
  assert.equal(await retry.count(), 0);
  assert.equal(reads, 2);
});
