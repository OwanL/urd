import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";

let server: ViteDevServer;
let browser: Browser;
let page: Page;

before(async () => {
  server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/feedback-rows-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/FeedbackRowsFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch({ headless: true });
  page = await browser.newPage();
});

after(async () => {
  await browser?.close();
  await server?.close();
});

void test("uncertain provider operations use warnings; rejected operations use alerts", async () => {
  await page.goto(`${server.resolvedUrls!.local[0]}feedback-rows-test`);
  const feedback = page.locator(".provider-settings-feedback");
  assert.match((await feedback.locator(".warning-row").textContent()) ?? "", /outcome uncertain/);
  assert.equal(await feedback.getByRole("alert").count(), 0);
  await feedback.getByRole("button", { name: /I reviewed the state/ }).click();
  assert.match((await feedback.getByRole("alert").textContent()) ?? "", /Add connection rejected/);
  assert.equal(await feedback.locator(".warning-row").count(), 0);
  const handoff = page.locator(".workspace-error[role=alert]");
  assert.match((await handoff.textContent()) ?? "", /Open failed/);
  assert.equal(await handoff.getByRole("button", { name: "Retry" }).count(), 1);
});
