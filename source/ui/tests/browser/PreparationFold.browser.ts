import assert from "node:assert/strict";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("completed preparation belongs to the expanded work fold across split windows", async (t) => {
  const cacheDir = await mkdtemp(join(tmpdir(), "urd-preparation-fold-"));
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
    if (request.url?.split("?", 1)[0] !== "/preparation-fold") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><body><script type="module" src="/tests/browser/PreparationFoldFixture.tsx"></script></body>',
    );
  });
  await server.listen();
  const browser = await chromium.launch({ channel: "chromium" });
  t.after(() => browser.close());
  const page = await browser.newPage();
  const url = `${server.resolvedUrls!.local[0]}preparation-fold`;
  await page.goto(url);
  const work = page.getByRole("button", { name: /Worked for/ });
  await work.waitFor();
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 0);
  assert.equal(await page.locator(".response-header").count(), 1);
  await work.click();
  await page
    .getByRole("button", { name: /Preparation/ })
    .first()
    .waitFor();
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 2);
  assert.equal(await work.locator("button").count(), 0);
  await work.click();
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 0);
  await page.goto(`${url}?mode=boundary`);
  await page.locator('[data-transcript-kind="user"]').waitFor();
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 0);
  assert.equal(await page.locator(".response-header").count(), 1);
  await page.goto(`${url}?mode=fallback`);
  await page
    .getByRole("button", { name: /Preparation/ })
    .first()
    .waitFor();
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 2);
  await page.goto(`${url}?mode=fold`);
  await page.getByRole("button", { name: /Worked for/ }).click();
  await page
    .getByRole("button", { name: /Preparation/ })
    .first()
    .waitFor();
  assert.equal(await page.getByRole("button", { name: /Preparation/ }).count(), 2);
});
