import assert from "node:assert/strict";
import test from "node:test";
import { deferred } from "../support/Deferred.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("ToolInspectionFixture");
const endpoint = "**/api/sessions/session/tool-calls/tool-request/tool-call?**";
const preview = {
  input: "{}",
  output: "Output prefix",
  truncated: true,
  projectionFinal: true,
  inputTokens: 1,
  outputTokens: null,
};

void test("tool inspection retries a failed initial preview read", async (t) => {
  const page = await fixture.newPage(t);
  let requests = 0;
  await page.route(endpoint, (route) => {
    assert.equal(new URL(route.request().url()).searchParams.get("full"), "false");
    return route.fulfill(++requests === 1 ? { status: 500 } : { json: preview });
  });
  await page.goto(await fixture.url());
  await page.getByText("Could not load tool call.").waitFor();
  await page.getByRole("button", { name: "Retry", exact: true }).press("Enter");
  await page.getByText("Output prefix", { exact: true }).waitFor();
});

void test("tool inspection requests full text only on demand, retries, and aborts on close", async (t) => {
  const page = await fixture.newPage(t);
  const requests: URL[] = [];
  const full = {
    input: "{}",
    output: "Output prefix and remaining text",
    truncated: false,
    projectionFinal: true,
    inputTokens: 1,
    outputTokens: 6,
  };
  const pending = deferred<void>();
  t.after(() => pending.resolve());
  await page.route(endpoint, async (route) => {
    const url = new URL(route.request().url());
    if (url.searchParams.get("full") === "false") return route.fulfill({ json: preview });
    requests.push(url);
    if (requests.length === 1) await route.fulfill({ status: 500 });
    else if (requests.length === 2) await route.fulfill({ json: full });
    else await pending.promise;
  });
  await page.goto(await fixture.url());
  const raw = page.getByRole("button", { name: "Raw" });
  await raw.waitFor();
  const initialOutput = page.locator(".tool-inspection-output pre");
  assert.equal(await initialOutput.textContent(), "Output prefix");
  await raw.press("Enter");
  await page.getByText("Original call input").waitFor();
  assert.equal(requests.length, 0, "Raw does not request full text");
  const showMore = page.getByRole("button", { name: "Show more" });
  await showMore.press("Enter");
  await page.getByText("Could not load full tool call.").waitFor();
  await page.getByRole("button", { name: "Retry" }).press("Enter");
  await initialOutput.filter({ hasText: full.output }).waitFor();
  assert.match(
    (await page.locator(".tool-inspection-tokens").allTextContents()).join(" "),
    /1 in.*6 out/,
  );
  assert.deepEqual(
    [...requests[1]!.searchParams],
    [
      ["expectedHistoryRevision", "7"],
      ["returned", "true"],
      ["full", "true"],
    ],
  );

  await page.getByRole("button", { name: "Show less" }).press("Enter");
  await initialOutput.filter({ hasText: full.output }).waitFor({ state: "detached" });
  const started = page.waitForRequest(endpoint);
  await showMore.press("Enter");
  await started;
  await page.getByText("Loading full tool call…").waitFor();
  const aborted = page.waitForEvent("requestfailed", (request) =>
    request.url().includes("/tool-calls/"),
  );
  await page.getByRole("button", { name: "Close inspection" }).click();
  await aborted;
  pending.resolve();
  await page.getByRole("button", { name: "Open inspection" }).click();
  await raw.click();
  await showMore.waitFor();
  assert.equal(requests.length, 3);
  assert.equal(await page.getByText(full.output).count(), 0);
});
