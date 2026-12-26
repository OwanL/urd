import assert from "node:assert/strict";
import { test, type TestContext } from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";
import { connection, credential, emptyCatalog, pending } from "../ProviderSettingsFixtures.ts";

const fixture = viteBrowserFixture("ProviderCatalogFixture");
const warning = "This sign-in did not grant Codex access.";

async function openChatGpt(t: TestContext, status: typeof credential) {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(5_000);
  await page.clock.install();
  await page.addInitScript(() => {
    window.open = () => null;
  });
  await page.route("**/api/profile-secrets", (route) =>
    route.fulfill({ json: { state: "available", message: null } }),
  );
  await page.route("**/api/providers**", (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/providers") return route.fulfill({ json: [connection] });
    if (path.endsWith("/credentials")) return route.fulfill({ json: status });
    if (path.endsWith("/sign-in") || path.endsWith(`/sign-ins/${pending.id}`))
      return route.fulfill({ json: pending });
    if (path.endsWith("/models")) return route.fulfill({ json: emptyCatalog });
    if (path.endsWith("/model-reference")) return route.fulfill({ json: { changed: false } });
    return route.fulfill({ json: [] });
  });
  await page.goto(await fixture.url());
  if (!status.hasCredentials) await page.getByRole("button", { name: "Add provider" }).click();
  await page.getByRole("button", { name: /^OpenAI/ }).click();
  await page.getByRole("button", { name: "Sign in with ChatGPT" }).waitFor();
  return page;
}

void test("unfinished ChatGPT setup shows no Codex warning before sign-in or after expiry", async (t) => {
  const page = await openChatGpt(t, { ...credential, planAccessGranted: false });
  await page.getByText("Not connected · ChatGPT").waitFor();
  assert.equal(await page.getByText(warning).count(), 0);

  await page.route(`**/api/providers/sign-ins/${pending.id}`, (route) =>
    route.fulfill({ json: { ...pending, status: "expired" } }),
  );
  await page.getByRole("button", { name: "Sign in with ChatGPT" }).click();
  await page.getByText("Signing in… · ChatGPT").waitFor();
  await page.clock.fastForward(2_000);
  await page.getByText("Sign-in expired.").waitFor();
  assert.equal(await page.getByText(warning).count(), 0);
});

void test("ChatGPT prompts for reauthentication before judging Codex access", async (t) => {
  const page = await openChatGpt(t, {
    ...credential,
    hasCredentials: true,
    planAccessGranted: false,
  });
  await page.getByText("Sign-in required · ChatGPT").waitFor();
  assert.equal(await page.getByText(warning).count(), 0);
});

void test("ChatGPT warns about a missing grant but hides the warning during sign-in", async (t) => {
  const page = await openChatGpt(t, {
    ...credential,
    hasCredentials: true,
    requiresSignIn: false,
    planAccessGranted: false,
  });
  await page.getByText("Plan access missing · ChatGPT").waitFor();
  await page.getByText(warning).waitFor();

  await page.getByRole("button", { name: "Sign in with ChatGPT" }).click();
  await page.getByText("Signing in… · ChatGPT").waitFor();
  assert.equal(await page.getByText(warning).count(), 0);
});
