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
    if (request.url !== "/simple-path-parity") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><main id="questions"></main><main id="compaction"></main><script type="module" src="/tests/browser/SimplePathParityFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch({ headless: true });
  page = await browser.newPage();
  await page.goto(`${server.resolvedUrls!.local[0]}simple-path-parity`);
  await page.getByRole("region", { name: "Pending questions" }).waitFor();
});

after(async () => {
  await browser?.close();
  await server?.close();
});

void test("simple pending-question choice, custom, keyboard, and draft paths work", async () => {
  await page.getByRole("button", { name: "Next question" }).click();
  await page.getByRole("button", { name: "Other answer" }).click();
  const editor = page.getByRole("textbox", { name: "Custom answer" });
  await editor.fill("preserved draft");
  await page.getByRole("button", { name: "Previous question" }).click();
  await page.getByRole("button", { name: "Next question" }).click();
  assert.equal(
    await page.getByRole("textbox", { name: "Custom answer" }).inputValue(),
    "preserved draft",
  );
  await editor.press("Enter");
  assert.equal(await page.getByLabel("Answers").innerText(), "custom:preserved draft");
  await page.getByRole("button", { name: "Choice A" }).click();
  assert.equal(
    await page.getByLabel("Answers").innerText(),
    "custom:preserved draft|choice:Choice A",
  );
});

void test("compaction disclosure loads and reveals its summary on demand", async () => {
  const disclosure = page.getByRole("button", { name: "History compacted" });
  assert.equal(await disclosure.getAttribute("aria-expanded"), "false");
  assert.equal(
    await page.getByText("Earlier discussion established the required behavior.").count(),
    0,
  );
  await disclosure.click();
  await page.getByText("Earlier discussion established the required behavior.").waitFor();
  assert.equal(await disclosure.getAttribute("aria-expanded"), "true");
  assert.equal(await page.getByText("20,000 → 5,000 tokens · manual").count(), 1);
  await disclosure.click();
  assert.equal(
    await page.getByText("Earlier discussion established the required behavior.").count(),
    0,
  );
});
