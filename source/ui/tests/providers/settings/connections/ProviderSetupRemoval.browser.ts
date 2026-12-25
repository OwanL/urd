import assert from "node:assert/strict";
import { test } from "node:test";
import type { ProviderConnection } from "../../../../src/providers/ProviderConnection.ts";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("ProviderCatalogFixture");
const keyProvider: ProviderConnection = {
  id: "openai",
  name: "api.openai.com",
  route: "openAI",
  api: "openAIResponses",
  endpoint: "https://api.openai.com/v1",
  authentication: "apiKey",
};

void test("removes an unfinished provider setup only after confirmation", async (t) => {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(5_000);
  let removals = 0;
  await page.route("**/api/profile-secrets", (route) =>
    route.fulfill({ json: { state: "available", message: null } }),
  );
  await page.route("**/api/providers**", (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/providers") return route.fulfill({ json: removals ? [] : [keyProvider] });
    if (path.endsWith("/credentials"))
      return route.fulfill({
        json: { connectionId: keyProvider.id, hasCredentials: false, requiresSignIn: false },
      });
    if (path === `/api/providers/${keyProvider.id}/remove` && route.request().method() === "POST") {
      removals++;
      return route.fulfill({ status: 204 });
    }
    if (path.endsWith("/model-reference")) return route.fulfill({ json: { changed: false } });
    return route.fulfill({ json: [] });
  });
  await page.goto(await fixture.url());
  await page.getByRole("button", { name: "Add provider" }).click();
  await page
    .getByRole("region", { name: "Finish setup" })
    .getByRole("button", { name: /^OpenAI/ })
    .click();
  await page.getByLabel("API key", { exact: true }).waitFor();
  await page.getByRole("button", { name: "Back to add provider" }).click();
  const remove = page.getByRole("button", { name: "Remove saved setup for OpenAI" });
  await remove.click();
  const confirmation = page.getByRole("group", { name: "Confirm connection change" });
  await confirmation.getByText(/Remove unfinished setup for “OpenAI”/).waitFor();
  assert.equal(removals, 0);
  await confirmation.getByRole("button", { name: "Confirm setup removal" }).click();
  await remove.waitFor({ state: "detached" });
  assert.equal(removals, 1);
});

void test("saved keys have no replacement form and provider actions require confirmation", async (t) => {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(5_000);
  await page.route("**/api/profile-secrets", (route) =>
    route.fulfill({ json: { state: "available", message: null } }),
  );
  await page.route("**/api/providers**", (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/providers") return route.fulfill({ json: [keyProvider] });
    if (path.endsWith("/credentials"))
      return route.fulfill({ json: { connectionId: keyProvider.id, hasCredentials: true } });
    if (path.endsWith("/models") || path.endsWith("/models/refresh"))
      return route.fulfill({
        json: { connectionId: keyProvider.id, refreshedAt: null, models: [] },
      });
    if (path.endsWith("/model-reference")) return route.fulfill({ json: { changed: false } });
    return route.fulfill({ json: [] });
  });
  await page.goto(await fixture.url());
  await page.getByRole("button", { name: "OpenAI", exact: true }).click();
  await page.getByText("Connected · API key").waitFor();
  assert.equal(await page.locator('input[type="password"]').count(), 0);
  assert.equal(await page.getByText("Change API key").count(), 0);
  const actions = page.getByRole("button", { name: "Provider actions" });
  await actions.press("Enter");
  const menu = page.getByRole("menu", { name: "Provider actions" });
  await menu.getByRole("menuitem", { name: "Disconnect" }).waitFor();
  await page.keyboard.press("Escape");
  await menu.waitFor({ state: "detached" });
  assert.ok(await actions.evaluate((button) => button === document.activeElement));
  await actions.press("Enter");
  await menu.waitFor();
  await page.keyboard.press("ArrowDown");
  await page.keyboard.press("Enter");
  await page.getByRole("button", { name: "Confirm local removal" }).waitFor();
  const keep = page.getByRole("button", { name: "Keep connection" });
  assert.ok(await keep.evaluate((button) => button === document.activeElement));
  await keep.click();
  await keep.waitFor({ state: "detached" });
  assert.ok(await actions.evaluate((button) => button === document.activeElement));
});
