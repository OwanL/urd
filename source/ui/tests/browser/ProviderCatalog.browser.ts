import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import type { ProviderConnection } from "../../providers/ProviderConnection.ts";
import type { ProviderModelCatalog } from "../../providers/ProviderModels.ts";
import { deferred } from "../providers/settings/ProviderSettingsFixtures.ts";

void test("provider settings and picker share automatic catalog discovery and allow only failure recovery", async (t) => {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/catalog-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/ProviderCatalogFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  const connections = ["one", "two"].map((id): ProviderConnection => ({
    id,
    name: id,
    route: "custom",
    endpoint: `https://${id}.invalid/`,
    api: "openAIResponses",
    authentication: "none",
  }));
  const catalogs: Record<string, ProviderModelCatalog> = {
    one: {
      connectionId: "one",
      refreshedAt: "2026-11-01T00:00:00Z",
      models: [{ id: "cached", name: "Saved Model" }],
    },
    two: { connectionId: "two", refreshedAt: null, models: [] },
  };
  const oneStarted = deferred<void>();
  const twoStarted = deferred<void>();
  const retryStarted = deferred<void>();
  const initialOne = deferred<void>();
  const initialTwo = deferred<void>();
  const retry = deferred<void>();
  const posts: string[] = [];
  await page.route("**/api/providers**", async (route) => {
    const path = new URL(route.request().url()).pathname.split("/").slice(3);
    const [id, operation, action] = path;
    if (!id || id === "available") return route.fulfill({ json: connections });
    if (operation === "credentials")
      return route.fulfill({ json: { connectionId: id, isDisconnecting: false } });
    if (operation === "model-settings") return route.fulfill({ json: [] });
    if (operation === "models" && !action) return route.fulfill({ json: catalogs[id] });
    assert.equal(route.request().method(), "POST");
    assert.equal(action, "refresh");
    posts.push(id);
    if (id === "two") {
      twoStarted.resolve();
      await initialTwo.promise;
      catalogs.two = { ...catalogs.two!, refreshedAt: "2026-11-30T00:00:00Z" };
    } else if (posts.filter((item) => item === id).length === 1) {
      oneStarted.resolve();
      await initialOne.promise;
      return route.fulfill({ status: 502, json: { error: "providerUnavailable" } });
    } else {
      retryStarted.resolve();
      await retry.promise;
      catalogs.one = {
        connectionId: "one",
        refreshedAt: "2026-11-30T00:00:00Z",
        models: [{ id: "new", name: "New Model" }],
      };
    }
    return route.fulfill({ json: catalogs[id] });
  });
  await page.goto(`${server.resolvedUrls!.local[0]}catalog-test`);
  await page.getByRole("button", { name: "one", exact: true }).click();
  const settings = page.getByRole("region", { name: "Providers" });
  const settingsRefreshing = settings.getByText("Refreshing models…", { exact: true });
  const pickerFooter = page.locator(".model-picker-footer");
  await settingsRefreshing.waitFor({ timeout: 5000 });
  await Promise.all([oneStarted.promise, twoStarted.promise]);
  await page.getByRole("button", { name: "Notify metadata change" }).click();
  await settingsRefreshing.waitFor();
  await page.getByRole("button", { name: "Choose model" }).click();
  await page.getByText("Saved Model", { exact: true }).waitFor();
  await pickerFooter.getByText("Refreshing models…", { exact: true }).waitFor();

  // One fails while the other is still pending. Both surfaces can request recovery,
  // but they must not send two POSTs, even before either rerenders.
  initialOne.resolve();
  const retryButton = page.getByRole("button", { name: "Retry models" });
  const retryFromPicker = page.getByRole("button", { name: "Retry loading models" });
  await retryFromPicker.waitFor();
  await pickerFooter.getByText("Refreshing models…", { exact: true }).waitFor();
  await retryButton.evaluate((button) => {
    const picker = document.querySelector<HTMLButtonElement>(
      '[aria-label="Retry loading models"]',
    )!;
    (button as HTMLButtonElement).click();
    picker.click();
  });
  await retryStarted.promise;
  await settingsRefreshing.waitFor();
  await page.getByText("Saved Model", { exact: true }).waitFor();
  initialTwo.resolve();
  retry.resolve();
  await page.getByText("New Model", { exact: true }).waitFor();
  await page.keyboard.press("Escape");
  await page.getByRole("button", { name: "Back to providers" }).click();
  await page.getByRole("button", { name: "two", exact: true }).click();
  await page.getByText("Advanced", { exact: true }).click();
  await settings.getByText("No models available.", { exact: true }).waitFor();
  assert.equal(await retryButton.count(), 0);
  assert.equal(await page.getByRole("button", { name: /load models|refresh models/i }).count(), 0);
  assert.deepEqual(posts.toSorted(), ["one", "one", "two"]);
});
