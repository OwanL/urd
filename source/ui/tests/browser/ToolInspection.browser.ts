import assert from "node:assert/strict";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("tool inspection requests full text only on demand, retries, and aborts on close", async (t) => {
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
    if (request.url !== "/tool-inspection-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><body><script type="module" src="/tests/browser/ToolInspectionFixture.tsx"></script></body>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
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
  await page.goto(`${server.resolvedUrls!.local[0]}tool-inspection-test`);
  const showMore = page.getByRole("button", { name: "Show more" });
  await showMore.waitFor();
  assert.equal(requests.length, 0);
  assert.equal(await page.locator(".tool-inspection-tokens").count(), 1);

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
