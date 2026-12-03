import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("transcript tool rows retain drafts, inspection and file actions", async (t) => {
  const server = await createServer({
    configFile: false,
    optimizeDeps: { noDiscovery: true },
    server: { port: 0 },
    appType: "custom",
  });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/transcript-tool-rows") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/TranscriptToolRowsFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  const requests: URL[] = [];
  await page.route("**/api/sessions/session/tool-calls/request/call?**", async (route) => {
    const url = new URL(route.request().url());
    requests.push(url);
    const full = url.searchParams.get("full") === "true";
    await route.fulfill({
      json: {
        input: '{"path":"file.txt"}',
        output: full ? "Complete output" : "Output prefix",
        truncated: !full,
        projectionFinal: true,
        inputTokens: 3,
        outputTokens: 4,
      },
    });
  });
  await page.goto(`${server.resolvedUrls!.local[0]}transcript-tool-rows`);
  const drafts = page.locator('[data-tool-row-kind="draft"]');
  assert.equal(await drafts.count(), 3);
  assert.deepEqual(
    await drafts.evaluateAll((rows) =>
      rows.map((row) => [
        row.getAttribute("data-batched-with-previous"),
        row.getAttribute("data-batched-with-next"),
      ]),
    ),
    [
      ["false", "true"],
      ["true", "false"],
      ["false", "false"],
    ],
  );
  assert.match(await drafts.nth(0).innerText(), /Drafting/);
  await page.getByText("Draft preview text").waitFor();
  const subagents = page.getByRole("region", { name: "Subagent grouping" });
  assert.equal(await subagents.locator("[data-subagent-row]").count(), 3);
  assert.deepEqual(await subagents.locator(".subagent-heading").allTextContents(), [
    "Subagents",
    "Subagent",
  ]);
  assert.equal(await subagents.locator('[data-tool-call-id="first-call"]').count(), 1);
  assert.equal(await subagents.locator('[data-tool-call-id="orphan-call"]').count(), 1);
  assert.match(await drafts.nth(1).innerText(), /Drafted/);
  assert.equal(requests.length, 0);
  await page.getByRole("button", { name: /Inspect Read file/ }).click();
  await page.getByText("Output prefix").waitFor();
  assert.equal(requests[0]?.searchParams.get("expectedHistoryRevision"), "7");
  assert.notEqual(requests[0]?.searchParams.get("full"), "true");
  await page.getByRole("button", { name: "Show more" }).click();
  await page.getByText("Complete output").waitFor();
  assert.equal(requests[1]?.searchParams.get("full"), "true");
  await page.keyboard.press("Escape");
  await page.getByRole("button", { name: "File actions: file.txt" }).press("Shift+F10");
  await page.getByRole("menuitem", { name: "Copy path" }).waitFor();
  await page.keyboard.press("ArrowDown");
  assert.equal(
    await page
      .getByRole("menuitem", { name: "Reveal in Explorer" })
      .evaluate((node) => node === document.activeElement),
    true,
  );
  await page.keyboard.press("Escape");
});
