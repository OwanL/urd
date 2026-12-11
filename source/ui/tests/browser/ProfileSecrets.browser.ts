import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import { deferred } from "../providers/settings/ProviderSettingsFixtures.ts";

void test("retry acknowledges immediately and refreshes providers after vault becomes available", async (t) => {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/profile-secrets-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/ProviderCatalogFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage({ viewport: { width: 720, height: 700 } });
  const gate = deferred<void>();
  let availableReads = 0;
  let reads = 0;
  await page.route("**/api/profile-secrets**", async (route) => {
    if (route.request().method() === "POST") {
      await gate.promise;
      return route.fulfill({ json: { state: "available", message: null } });
    }
    reads++;
    return route.fulfill({ json: { state: "unavailable", message: null } });
  });
  await page.route("**/api/providers**", async (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("/available")) availableReads++;
    if (path.endsWith("/model-reference")) return route.fulfill({ status: 404 });
    return route.fulfill({ json: [] });
  });
  await page.goto(`${server.resolvedUrls!.local[0]}profile-secrets-test`);
  await page
    .getByText("Credential storage is unavailable. Unlock the OS vault and retry in Settings.")
    .waitFor();
  await page.screenshot({ path: "/tmp/urd-profile-secrets-unavailable.png" });
  const before = availableReads;
  await page.getByRole("button", { name: "Retry", exact: true }).click();
  await page.getByText("Retrying credential storage…").waitFor();
  assert.equal(reads, 1);
  gate.resolve();
  await page.getByText("Retrying credential storage…").waitFor({ state: "detached" });
  await page.waitForTimeout(100);
  assert.ok(availableReads > before, "available provider list should refresh after recovery");
});

void test("initialization polls, but an unavailable vault does not", async (t) => {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/profile-secrets-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/ProviderCatalogFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  let reads = 0;
  await page.route("**/api/profile-secrets**", (route) => {
    reads++;
    return route.fulfill({
      json: { state: reads === 1 ? "initializing" : "unavailable", message: null },
    });
  });
  await page.route("**/api/providers**", (route) => route.fulfill({ json: [] }));
  await page.goto(`${server.resolvedUrls!.local[0]}profile-secrets-test`);
  await page.getByText("Checking credential storage…").waitFor();
  await page
    .getByText("Credential storage is unavailable. Unlock the OS vault and retry in Settings.")
    .waitFor();
  assert.equal(reads, 2);
  await page.waitForTimeout(2200);
  assert.equal(reads, 2);
});
