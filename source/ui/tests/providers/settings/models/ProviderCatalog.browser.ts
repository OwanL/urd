import assert from "node:assert/strict";
import { test } from "node:test";
import type { ProviderConnection } from "../../../../src/providers/ProviderConnection.ts";
import type { ProviderModelCatalog } from "../../../../src/providers/ProviderModels.ts";
import { deferred } from "../ProviderSettingsFixtures.ts";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";
const fixture = viteBrowserFixture("ProviderCatalogFixture");
void test("provider settings and picker share automatic catalog discovery and allow only failure recovery", async (t) => {
  const page = await fixture.newPage(t);
  const url = await fixture.url();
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

void test("saving a context window does not turn a provider image ban into a user preference", async (t) => {
  const page = await fixture.newPage(t);
  const connection: ProviderConnection = {
    id: "local",
    name: "Local",
    route: "custom",
    endpoint: "https://local.invalid/v1/",
    api: "openAIChatCompletions",
    authentication: "none",
  };
  const catalog: ProviderModelCatalog = {
    connectionId: connection.id,
    refreshedAt: "2026-11-30T00:00:00Z",
    models: [{ id: "small", name: "Small", supportsImages: false, imagesProhibited: true }],
  };
  await page.route("**/api/providers**", (route) => {
    const request = route.request();
    const [id, operation] = new URL(request.url()).pathname.split("/").slice(3);
    if (!id || id === "available") return route.fulfill({ json: [connection] });
    if (operation === "credentials") return route.fulfill({ json: { connectionId: id } });
    if (operation === "models") return route.fulfill({ json: catalog });
    if (operation === "model-settings")
      return route.fulfill({ json: request.method() === "POST" ? request.postDataJSON() : [] });
    return route.fulfill({ status: 404, json: { error: "notFound" } });
  });
  await page.goto(await fixture.url());
  await page.getByRole("button", { name: "Local", exact: true }).click();
  await page.getByText("Advanced", { exact: true }).click();
  await page.getByText("1 saved model").click();
  const images = page.getByRole("checkbox", { name: /Small images unavailable/ });
  assert.equal(await images.isDisabled(), true);
  assert.equal(await images.isChecked(), false);
  const context = page.getByLabel(/Small context window/);
  await context.fill("4096");
  await context.press("Tab");
  const saved = page.waitForRequest(
    (request) => request.method() === "POST" && request.url().endsWith("/model-settings"),
  );
  await page.getByRole("button", { name: "Save Small settings" }).click();
  const settings = (await saved).postDataJSON() as {
    contextWindow: number;
    supportsImages: boolean;
  };
  assert.equal(settings.contextWindow, 4096);
  assert.equal(settings.supportsImages, true);
});
