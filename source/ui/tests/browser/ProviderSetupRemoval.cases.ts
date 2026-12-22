import assert from "node:assert/strict";
import { test, type TestContext } from "node:test";
import type { ProviderConnection } from "../../providers/ProviderConnection.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("ProviderCatalogFixture");
const unfinished: ProviderConnection = {
  id: "unfinished-openai",
  name: "api.openai.com",
  route: "openAI",
  api: "openAIResponses",
  endpoint: "https://api.openai.com/v1",
  authentication: "apiKey",
};

async function setupPage(t: TestContext, created: boolean) {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(5_000);
  let removals = 0;
  await page.route("**/api/profile-secrets", (route) =>
    route.fulfill({ json: { state: "available", message: null } }),
  );
  await page.route("**/api/providers**", (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/providers/openai" && route.request().method() === "POST") {
      created = true;
      return route.fulfill({ json: unfinished });
    }
    if (path === "/api/providers")
      return route.fulfill({ json: created && !removals ? [unfinished] : [] });
    if (path.endsWith("/credentials"))
      return route.fulfill({
        json: { connectionId: unfinished.id, hasCredentials: false, requiresSignIn: false },
      });
    if (path === `/api/providers/${unfinished.id}/remove` && route.request().method() === "POST") {
      removals++;
      return route.fulfill({ status: 204 });
    }
    if (path.endsWith("/model-reference")) return route.fulfill({ json: { changed: false } });
    return route.fulfill({ json: [] });
  });
  await page.goto(await fixture.url());
  return { page, removals: () => removals };
}

void test("adding a provider while filtering opens its setup even if the name does not match", async (t) => {
  const { page } = await setupPage(t, false);
  await page.getByText("No providers set up.").waitFor();
  const search = page.getByRole("searchbox", { name: "Search providers" });
  await search.fill("local");
  await page.getByRole("button", { name: "Add provider" }).click();
  await page.getByRole("button", { name: "Use an OpenAI API key" }).click();
  await page.getByLabel("API key", { exact: true }).waitFor();
  assert.equal(await search.inputValue(), "");
  assert.equal(
    await page
      .getByRole("heading", { name: "OpenAI" })
      .evaluate((node) => node === document.activeElement),
    true,
  );
});

void test("reopening providers restores the expanded connection or custom draft", async (t) => {
  const { page } = await setupPage(t, true);
  const toggle = page.getByRole("button", { name: "Toggle providers" });
  const provider = page.getByRole("button", { name: "OpenAI", exact: true });
  await provider.click();
  await toggle.click();
  await toggle.click();
  assert.equal(await provider.getAttribute("aria-expanded"), "true");
  await page.getByRole("button", { name: "Add provider" }).click();
  await page.getByRole("button", { name: "Custom endpoint" }).click();
  const endpoint = page.getByLabel("Endpoint", { exact: true });
  await endpoint.fill("https://local.invalid/v1/");
  await toggle.click();
  await toggle.click();
  assert.equal(await endpoint.inputValue(), "https://local.invalid/v1/");
});

void test("removes an unfinished provider setup only after confirmation", async (t) => {
  const { page, removals } = await setupPage(t, true);
  await page.getByRole("button", { name: "OpenAI", exact: true }).click();
  await page.getByText("Advanced", { exact: true }).click();
  const remove = page.getByRole("button", { name: "Remove provider", exact: true });
  await remove.click();
  const confirmation = page.getByRole("group", { name: "Confirm connection change" });
  await confirmation.getByText(/Remove unfinished setup for “OpenAI”/).waitFor();
  assert.equal(removals(), 0);
  await confirmation.getByRole("button", { name: "Confirm setup removal" }).click();
  await remove.waitFor({ state: "detached" });
  assert.equal(removals(), 1);
});
