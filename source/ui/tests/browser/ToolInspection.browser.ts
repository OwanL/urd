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
  const raw = page.getByRole("button", { name: "Raw" });
  await raw.waitFor();
  assert.equal(await raw.getAttribute("aria-expanded"), "false");
  assert.equal(await page.getByRole("button", { name: /Copy/ }).count(), 0);
  assert.equal(await page.locator(".tool-inspection-header").getByText("Completed").count(), 0);
  assert.equal(await page.getByText("Original call input").count(), 0);
  assert.equal(requests.length, 0);
  const initialOutput = page.locator(".tool-inspection-output[data-live-height-output] pre");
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

  const outputElement = (await initialOutput.elementHandle())!;
  await raw.press("Enter");
  assert.equal(
    await initialOutput.evaluate((node, original) => node === original, outputElement),
    true,
  );
  assert.equal(
    await initialOutput.evaluate((pre) =>
      [...CSS.highlights.values()].some((highlight) =>
        [...highlight].some((range) => pre.contains(range.startContainer)),
      ),
    ),
    false,
    "opening Raw must not replay historical output",
  );
  assert.equal(await raw.getAttribute("aria-expanded"), "true");
  await page.getByText("Original call input").waitFor();
  await page.getByText("Shown for reference; not resent to the model.").waitFor();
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
  release();
  await page.getByRole("button", { name: "Open inspection" }).click();
  await raw.click();
  await showMore.waitFor();
  assert.equal(requests.length, 3);
  assert.equal(await page.getByText(full.output).count(), 0);
});

void test("inspection follows a hovered call through staged surface replacement", async (t) => {
  const { browser, url } = await inspectionFixture(t);
  const page = await browser.newPage({ viewport: { width: 1040, height: 740 } });
  page.setDefaultTimeout(5_000);
  const requests: URL[] = [];
  let completed = false;
  const output = "Terminal inspection fixture result";
  await page.route(
    "**/api/sessions/session/tool-calls/tool-request/tool-call?**",
    async (route) => {
      requests.push(new URL(route.request().url()));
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
  const row = page.locator(".transcript-surface:not([inert]) .tool-row-icon");
  const card = page.locator(".tool-inspection-popover");
  const advance = (change: Parameters<typeof window.setInspectionLifecycle>[0]) =>
    page.evaluate((change) => window.setInspectionLifecycle(change), change);
  const port = page.getByRole("region", { name: "Conversation" });
  await port.focus();
  await row.hover();
  await card.getByText("Running…").waitFor();
  const border = await card.evaluate((node) => getComputedStyle(node).borderColor);
  await card.hover();
  await page.waitForTimeout(300);
  assert.equal(await card.count(), 1, "hovering the card retains its border/card attachment");
  assert.equal(await card.evaluate((node) => getComputedStyle(node).borderColor), border);
  assert.equal(
    await port.evaluate((node) => node === document.activeElement),
    true,
    "hover must not steal focus",
  );
  assert.equal(await row.getAttribute("aria-expanded"), "true");
  assert.equal(
    await row.evaluate((node) => node.closest(".tool-row")?.getAttribute("data-inspection-open")),
    "true",
  );
  const initialRow = (await row.elementHandle())!;
  const initialCard = (await card.elementHandle())!;
  const raw = card.getByRole("button", { name: "Raw" });
  await raw.click();
  await advance({ status: "running", formatterVersion: 11 });
  await page.locator('.tool-row[data-tool-status="running"] .tool-row-icon').waitFor();
  assert.equal(await initialRow.evaluate((node) => node.isConnected), false);
  assert.equal(await initialCard.evaluate((node) => node.matches(":popover-open")), true);
  assert.equal(
    await raw.getAttribute("aria-expanded"),
    "true",
    "Raw state survives forced replacement",
  );
  assert.equal(requests.length, 1, "anchor replacement must not reload the preview");
  completed = true;
  await advance({ status: "completed" });
  await card.locator(".tool-inspection-output").getByText(output).waitFor();
  assert.equal(await initialCard.evaluate((node) => node.matches(":popover-open")), true);
  assert.equal(await raw.evaluate((node) => node === document.activeElement), true);
  assert.equal(requests.length, 2, "completion refreshes once");
  await page.keyboard.press("Escape");
  await card.waitFor({ state: "detached" });
  assert.equal(await row.evaluate((node) => node === document.activeElement), true);
  await row.press("Enter");
  await card.waitFor();
  await page.keyboard.press("Escape");
  await card.waitFor({ state: "detached" });
  await row.press("Space");
  await card.waitFor();
  await page.keyboard.press("Escape");
  await card.waitFor({ state: "detached" });
  await page.waitForTimeout(300);
  assert.equal(await card.count(), 0, "Escape must not reopen under a resting pointer");
  await page.mouse.move(850, 300);
  await row.hover();
  await card.waitFor();
  await page.mouse.move(850, 300);
  await card.waitFor({ state: "detached" });
  await row.hover();
  await card.waitFor();
  await advance({ folded: true });
  await card.waitFor({ state: "detached" });
  await advance({ folded: false });
  await page.mouse.move(850, 300);
  await row.hover();
  await card.waitFor();
  await advance({ historyRevision: 8 });
  await card.waitFor({ state: "detached" });
  await advance({ active: false });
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
    const inspect = page.locator(
      '.transcript-surface:not([inert]) .tool-row-icon[aria-label^="Inspect Terminal"]',
    );
    await inspect.hover();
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
    assert.equal(await initialCard.evaluate((card) => card.matches(":popover-open")), true);

    const work = page.getByRole("button", { name: /Worked for|Finished work/ });
    await inspect.waitFor({ state: "hidden" });
    assert.equal(await work.getAttribute("aria-expanded"), "false");
    await work.click();
    await inspect.hover();
    await card.getByText(output, { exact: true }).waitFor();
  },
);
