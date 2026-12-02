import assert from "node:assert/strict";
import { test, type TestContext } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import type { ProviderConnection } from "../../providers/ProviderConnection.ts";
import type { ProviderModelCatalog } from "../../providers/ProviderModels.ts";
import { deferred } from "../providers/settings/ProviderSettingsFixtures.ts";

async function catalogFixture(t: TestContext) {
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
  return { page: await browser.newPage(), url: `${server.resolvedUrls!.local[0]}catalog-test` };
}

void test("provider settings and picker share automatic catalog discovery and allow only failure recovery", async (t) => {
  const { page, url } = await catalogFixture(t);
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
  let observations = 0;
  await page.route("**/api/providers**", async (route) => {
    const path = new URL(route.request().url()).pathname.split("/").slice(3);
    const [id, operation, action] = path;
    if (!id || id === "available") return route.fulfill({ json: connections });
    if (id === "model-reference") {
      observations++;
      return route.fulfill({ status: 404, json: { error: "notFound" } });
    }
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
  await Promise.all([
    page.waitForResponse(
      (response) => new URL(response.url()).pathname === "/api/providers/model-reference",
    ),
    page.goto(url),
  ]);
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
  assert.equal(await pickerFooter.locator(".model-picker-error").count(), 0);
  assert.equal(await pickerFooter.getByRole("button", { name: "Retry loading models" }).count(), 0);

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
  assert.equal(observations, 1);
});

void test("a delayed reference observation updates cached picker metadata without rediscovery", async (t) => {
  const { page, url } = await catalogFixture(t);
  const connection: ProviderConnection = {
    id: "one",
    name: "one",
    route: "custom",
    endpoint: "https://one.invalid/",
    api: "openAIResponses",
    authentication: "none",
  };
  const stamp = "2026-11-01T00:00:00Z";
  const older = { id: "gpt-5.1", name: "GPT-5.1" };
  const newer = { id: "gpt-5.2", name: "GPT-5.2" };
  let catalog: ProviderModelCatalog = {
    connectionId: "one",
    refreshedAt: "2026-11-30T00:00:00Z",
    referenceCapturedAt: stamp,
    models: [older, newer],
  };
  const releaseObservation = deferred<void>();
  let observations = 0;
  let posts = 0;
  await page.route("**/api/providers**", async (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/providers" || path === "/api/providers/available")
      return route.fulfill({ json: [connection] });
    if (path === "/api/providers/model-reference") {
      observations++;
      await releaseObservation.promise;
      return route.fulfill({ json: { changed: true } });
    }
    if (path === "/api/providers/one/credentials")
      return route.fulfill({ json: { connectionId: "one", isDisconnecting: false } });
    if (path === "/api/providers/one/model-settings") return route.fulfill({ json: [] });
    if (path === "/api/providers/one/models") return route.fulfill({ json: catalog });
    assert.equal(path, "/api/providers/one/models/refresh");
    assert.equal(route.request().method(), "POST");
    posts++;
    return route.fulfill({ json: catalog });
  });
  const [observation] = await Promise.all([
    page.waitForRequest(
      (request) => new URL(request.url()).pathname === "/api/providers/model-reference",
    ),
    page.waitForResponse(
      (response) => new URL(response.url()).pathname === "/api/providers/one/models/refresh",
    ),
    page.goto(url),
  ]);
  assert.equal(new URL(observation.url()).searchParams.get("since"), stamp);
  await page.getByRole("button", { name: "Choose model" }).click();
  await page.getByText("Refreshing models…", { exact: true }).waitFor({ state: "hidden" });
  const newerRow = page.getByRole("option", { name: /^GPT-5\.2,/ });
  const olderRow = page.getByRole("option", { name: /^GPT-5\.1,/ });
  await olderRow.waitFor();
  await newerRow.click();
  const selected = page.getByLabel("Selected model");
  assert.equal(await selected.textContent(), "one/gpt-5.2");
  const trigger = page.getByRole("button", { name: "Model: GPT-5.2" });
  await trigger.click();
  const search = page.getByRole("combobox", { name: "Search models" });
  await search.fill("gpt-5");
  await search.press("End");
  const details = page.getByRole("dialog", { name: "GPT-5.2 details" });
  await details.getByText("Unknown", { exact: true }).waitFor();
  catalog = {
    ...catalog,
    referenceCapturedAt: "2026-12-01T00:00:00Z",
    models: [
      {
        ...older,
        releaseDate: "2025-11-13",
        modelSeries: "GPT-5",
        canonicalModelId: "openai/gpt-5.1",
      },
      {
        ...newer,
        releaseDate: "2025-12-11",
        modelSeries: "GPT-5",
        canonicalModelId: "openai/gpt-5.2",
        supportsImages: true,
      },
    ],
  };
  releaseObservation.resolve();
  await details.getByText("Yes", { exact: true }).waitFor();
  assert.equal(await search.inputValue(), "gpt-5");
  assert.equal(await search.evaluate((element) => element === document.activeElement), true);
  assert.equal(
    await search.getAttribute("aria-activedescendant"),
    await newerRow.getAttribute("id"),
  );
  assert.equal(await newerRow.getAttribute("aria-selected"), "true");
  assert.equal(await selected.textContent(), "one/gpt-5.2");
  await search.press("Enter");
  assert.equal(await selected.textContent(), "one/gpt-5.2");
  await trigger.click();
  const options = page.getByRole("option");
  assert.equal(await options.count(), 2);
  const labels = await options.evaluateAll((rows) =>
    rows.map((row) => row.getAttribute("aria-label")),
  );
  assert.match(labels[0] ?? "", /^GPT-5\.2,/);
  assert.match(labels[1] ?? "", /^GPT-5\.1,/);
  assert.equal(await newerRow.getAttribute("aria-selected"), "true");
  assert.equal(await olderRow.getAttribute("aria-selected"), "false");
  assert.equal(posts, 1);
  assert.equal(observations, 1);
});
