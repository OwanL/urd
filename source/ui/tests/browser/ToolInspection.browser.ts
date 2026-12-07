import assert from "node:assert/strict";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import { startTranscriptHost } from "./TranscriptHost.ts";

async function inspectionFixture(t: TestContext) {
  const cacheDir = await mkdtemp(join(tmpdir(), "urd-tool-inspection-"));
  t.after(() => rm(cacheDir, { recursive: true, force: true }));
  const server = await createServer({
    cacheDir,
    configFile: false,
    optimizeDeps: { noDiscovery: true },
    server: { port: 0 },
    appType: "custom",
  });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url?.split("?", 1)[0] !== "/tool-inspection-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><body><script type="module" src="/tests/browser/ToolInspectionFixture.tsx"></script></body>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  return { browser, url: `${server.resolvedUrls!.local[0]}tool-inspection-test` };
}

void test("tool inspection requests full text only on demand, retries, and aborts on close", async (t) => {
  const { browser, url } = await inspectionFixture(t);
  const page = await browser.newPage();
  const endpoint = "**/api/sessions/session/tool-calls/tool-request/tool-call?**";
  const requests: URL[] = [];
  const full = {
    input: "{}",
    output: "Output prefix and remaining text",
    truncated: false,
    projectionFinal: true,
    inputTokens: 1,
    outputTokens: 6,
  };
  let release!: () => void;
  const pending = new Promise<void>((resolve) => (release = resolve));
  t.after(() => release());
  await page.route(endpoint, async (route) => {
    requests.push(new URL(route.request().url()));
    if (requests.length === 1) await route.fulfill({ status: 500 });
    else if (requests.length === 2) await route.fulfill({ json: full });
    else await pending;
  });
  await page.goto(url);
  const showMore = page.getByRole("button", { name: "Show more" });
  await showMore.waitFor();
  assert.equal(requests.length, 0);
  assert.equal(await page.locator(".tool-inspection-tokens").count(), 1);
  const initialOutput = page.locator(".tool-inspection-section pre").last();
  assert.equal(await initialOutput.textContent(), "Output prefix");
  assert.equal(
    await initialOutput.evaluate((pre) =>
      [...CSS.highlights.values()].some((highlight) =>
        [...highlight].some((range) => pre.contains(range.startContainer)),
      ),
    ),
    false,
    "opening historical output must not animate",
  );

  await showMore.press("Enter");
  await page.getByText("Could not load full tool call.").waitFor();
  await page.getByRole("button", { name: "Retry" }).press("Enter");
  await page.getByText(full.output).waitFor();
  assert.equal(await page.locator(".tool-inspection-tokens").count(), 2);
  assert.deepEqual(
    [...requests[1]!.searchParams],
    [
      ["expectedHistoryRevision", "7"],
      ["returned", "true"],
      ["full", "true"],
    ],
  );

  await page.getByRole("button", { name: "Show less" }).press("Enter");
  await page.getByText(full.output).waitFor({ state: "detached" });
  const started = page.waitForRequest(endpoint);
  await showMore.press("Enter");
  await started;
  await page.getByText("Loading full tool call…").waitFor();
  const aborted = page.waitForEvent("requestfailed", (request) =>
    request.url().includes("/tool-calls/"),
  );
  await page.getByRole("button", { name: "Close inspection" }).click();
  await aborted;
  release();
  await page.getByRole("button", { name: "Open inspection" }).click();
  await showMore.waitFor();
  assert.equal(requests.length, 3);
  assert.equal(await page.getByText(full.output).count(), 0);
});

void test("pinned inspection follows the same visible call through staged surface replacement", async (t) => {
  const { browser, url } = await inspectionFixture(t);
  const page = await browser.newPage({ viewport: { width: 1040, height: 740 } });
  page.setDefaultTimeout(5_000);
  const requests: URL[] = [];
  let completed = false;
  const output = "Terminal inspection fixture result";
  await page.route(
    "**/api/sessions/session/tool-calls/tool-request/tool-call?**",
    async (route) => {
      const request = new URL(route.request().url());
      requests.push(request);
      await route.fulfill({
        json: {
          input: '{"command":"printf ready"}',
          output: completed ? output : null,
          truncated: false,
          projectionFinal: completed,
          inputTokens: 6,
          outputTokens: completed ? 3 : null,
        },
      });
    },
  );
  await page.goto(`${url}?lifecycle`);
  const inspect = page.locator(".transcript-surface:not([inert]) .tool-row-icon");
  const card = page.locator(".tool-inspection-popover");
  const advance = (change: Parameters<typeof window.setInspectionLifecycle>[0]) =>
    page.evaluate((change) => window.setInspectionLifecycle(change), change);
  await inspect.click();
  await card.getByText("Running…").waitFor();
  const initialButton = (await inspect.elementHandle())!;
  const initialCard = (await card.elementHandle())!;
  const pendingTop = (await inspect.boundingBox())!.y;
  const copy = card.getByRole("button", { name: "Copy full tool input and output" });
  await copy.focus();

  await advance({ status: "running" });
  await page.getByRole("button", { name: /Inspect Terminal.*Running/ }).waitFor();
  assert.equal(
    await initialButton.evaluate((button) => button.isConnected),
    false,
    "must replace the original DOM anchor",
  );
  assert.ok(
    Math.abs((await inspect.boundingBox())!.y - pendingTop) <= 1,
    "the visible row stayed in place",
  );
  assert.equal(
    await card.count(),
    1,
    "the pinned inspection disappeared when the visible call started",
  );
  assert.equal(await initialCard.evaluate((card) => card.matches(":popover-open")), true);
  assert.equal(await copy.evaluate((button) => button === document.activeElement), true);
  assert.equal(await inspect.getAttribute("aria-expanded"), "true");
  assert.equal(requests.length, 1, "replacing the anchor alone must not reload the preview");

  completed = true;
  await advance({ status: "completed" });
  await card.getByText(output).waitFor();
  assert.equal(await initialCard.evaluate((card) => card.matches(":popover-open")), true);
  assert.equal(await copy.evaluate((button) => button === document.activeElement), true);
  assert.equal(requests.length, 2, "completion refreshes the result once");
  await page.keyboard.press("Escape");
  await card.waitFor({ state: "detached" });
  assert.ok(
    await inspect.evaluate((button) => button === document.activeElement),
    "Escape returns focus to the replacement",
  );

  const port = page.getByRole("region", { name: "Conversation" });
  await port.focus();
  await page.mouse.move(850, 300);
  await inspect.hover();
  await card.waitFor();
  assert.ok(
    await port.evaluate((node) => node === document.activeElement),
    "hover does not steal focus",
  );
  await page.mouse.move(850, 300);
  await card.waitFor({ state: "detached" });
  await inspect.hover();
  await card.waitFor();
  await advance({ status: "running" });
  await card.waitFor({ state: "detached" });
  await page.getByRole("button", { name: /Inspect Terminal.*Running/ }).waitFor();
  await page.mouse.move(850, 300);
  await inspect.hover();
  await card.waitFor();
  await inspect.click();
  await page.mouse.move(850, 300);
  // Let a hover-only surface's close delay elapse; a pinned one must stay open.
  await page.waitForTimeout(250);
  assert.equal(await card.count(), 1, "a deliberate click pins a hover-opened card");
  await advance({ folded: true });
  await card.waitFor({ state: "detached" });
  await inspect.waitFor({ state: "detached" });

  await advance({ folded: false });
  await inspect.click();
  await card.waitFor();
  await advance({ historyRevision: 8 });
  await card.waitFor({ state: "detached" });
  await page.waitForFunction(() =>
    document.querySelector('[data-transcript-position-version="2"] .tool-row-icon'),
  );
  await inspect.click();
  await card.waitFor();
  await page.setViewportSize({ width: 1040, height: 500 });
  await card.waitFor({ state: "detached" });
  assert.equal(
    await inspect.evaluate((button) => button === document.activeElement),
    false,
    "dismissal never focuses a clipped row",
  );
  await page.setViewportSize({ width: 1040, height: 740 });
  await inspect.click();
  await card.waitFor();
  await advance({ active: false });
  await card.waitFor({ state: "detached" });
});

void test(
  "live terminal inspection refreshes with the real fixture result",
  { timeout: 45_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const session = await host.create();
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await host.browserPage(
      await browser.newContext({ viewport: { width: 1040, height: 740 } }),
      session,
    );
    await page.getByRole("region", { name: "Conversation" }).waitFor();
    const output = ["Terminal inspection fixture result", "Second line", "Third line"].join("\n");
    const callId = "inspection-lifecycle";
    host.model.enqueue({
      text: "",
      toolCall: {
        id: callId,
        name: "bash",
        arguments: { command: `sleep 2; printf '%s\\n' '${output}'` },
      },
    });
    host.model.enqueue({ text: "Tool finished.", delayMs: 600, chunkSize: 1 });
    await host.run(session, "Run the terminal fixture.");
    const inspect = page.getByRole("button", { name: /Inspect Terminal.*(?:Pending|Running)$/ });
    await inspect.click();
    const card = page.getByRole("dialog", { name: "Tool call details" });
    await card.getByText("Running…").waitFor();
    const initialCard = (await card.elementHandle())!;
    const result = card.locator("pre").last();
    assert.equal(await result.textContent(), "Running…");
    const initialHeight = await result.evaluate((node) => node.getBoundingClientRect().height);
    await page.waitForFunction(
      ({ output, initialHeight }) => {
        const row = document.querySelector(".tool-inspection-popover [data-live-height-output]");
        const pre = row?.firstElementChild;
        if (!row || !pre?.textContent?.includes(output)) return false;
        const height = row.getBoundingClientRect().height;
        if (height <= initialHeight + 1 || height >= pre.getBoundingClientRect().height - 1)
          return false;
        return [...CSS.highlights.values()].some((highlight) =>
          [...highlight].some((range) => pre.contains(range.startContainer)),
        );
      },
      { output, initialHeight },
    );
    assert.equal((await result.textContent())?.trim(), output, "reveal must not change DOM text");
    assert.ok(await result.isVisible());
    assert.equal(
      await initialCard.evaluate(
        (card) => card.matches(":popover-open") && card.contains(document.activeElement),
      ),
      true,
    );
  },
);
