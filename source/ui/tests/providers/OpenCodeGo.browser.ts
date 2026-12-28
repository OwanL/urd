import assert from "node:assert/strict";
import { test } from "node:test";
import { openCodeGoPreset } from "../../src/providers/OpenCodeGo.ts";
import type { ProviderSignIn } from "../../src/providers/ProviderSignIn.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("ProviderCatalogFixture");

void test("OpenCode Go setup shows every discovered chat model in the picker", async (t) => {
  for (const onboarding of [false, true]) {
    const page = await fixture.newPage(t);
    page.setDefaultTimeout(5_000);
    const connection = { id: "go", route: "custom", ...openCodeGoPreset };
    const models = Array.from({ length: 65 }, (_, i) => ({
      id: `future-${i}`,
      name: `New model ${i % 10}`,
    }));
    let created = false;
    let connected = false;
    let refreshedAt: string | null = null;
    await page.route("**/api/profile-secrets", (route) =>
      route.fulfill({ json: { state: "available", message: null } }),
    );
    await page.route("**/api/providers**", (route) => {
      const request = route.request();
      const path = new URL(request.url()).pathname;
      if (path === "/api/providers") return route.fulfill({ json: created ? [connection] : [] });
      if (path.endsWith("/available"))
        return route.fulfill({ json: connected ? [connection] : [] });
      if (path.endsWith("/custom")) {
        assert.deepEqual(request.postDataJSON(), openCodeGoPreset);
        created = true;
        return route.fulfill({ json: connection });
      }
      if (path.endsWith("/api-key")) {
        assert.deepEqual(request.postDataJSON(), { connection, apiKey: "synthetic-key" });
        connected = true;
      }
      if (path.endsWith("/credentials") || path.endsWith("/api-key"))
        return route.fulfill({ json: { connectionId: "go", hasCredentials: connected } });
      if (path.endsWith("/models/refresh")) refreshedAt = new Date().toISOString();
      if (path.endsWith("/models") || path.endsWith("/models/refresh"))
        return route.fulfill({
          json: { connectionId: "go", refreshedAt, models: refreshedAt ? models : [] },
        });
      if (path.endsWith("/model-settings")) return route.fulfill({ json: [] });
      return route.fulfill({ status: 404, json: { error: "notFound" } });
    });
    await page.goto(await fixture.url(onboarding ? "?onboarding" : ""));
    if (!onboarding) await page.getByRole("button", { name: "Add provider" }).click();
    await page.getByRole("button", { name: "Use an OpenCode Go API key" }).click();
    const link = page.getByRole("link", { name: /OpenCode Console/ });
    assert.equal(await link.getAttribute("href"), "https://opencode.ai/console");
    await page.locator('input[type="password"]').fill("synthetic-key");
    await page.getByRole("button", { name: "Save key" }).click();
    await page.getByText(`${models.length} saved`, { exact: true }).waitFor();
    await page.getByRole("button", { name: "Choose model" }).click();
    const options = page.getByRole("option");
    await options.first().waitFor();
    assert.deepEqual(
      (
        await options.evaluateAll((rows) => rows.map((row) => row.getAttribute("aria-label")))
      ).sort(),
      models.map(({ id, name }) => `${name}, OpenCode Go/${id}`).sort(),
    );
    await options.last().click();
    await page
      .getByLabel("Selected model")
      .getByText(/go\/future-/)
      .waitFor();
  }
});

void test("OpenCode Go OAuth shows device confirmation and can be retried", async (t) => {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(5_000);
  const connection = {
    id: "go-oauth",
    name: "OpenCode Go",
    route: "openCodeGo",
    api: "openAIChatCompletions",
    endpoint: "https://opencode.ai/inference/go/openai/v1/",
    authentication: "oAuth",
  };
  const credentials = {
    connectionId: connection.id,
    hasCredentials: false,
    requiresSignIn: true,
    accountLabel: null,
    expiresAt: null,
    planAccessGranted: null,
    isDisconnecting: false,
  };
  let created = false;
  let starts = 0;
  const pending: ProviderSignIn = {
    id: "go-device-attempt",
    connectionId: connection.id,
    status: "pending",
    authorizationUrl: "https://opencode.ai/console/device?user_code=ABCD-EFGH&client_id=urd",
    userCode: "ABCD-EFGH",
    expiresAt: "2026-12-29T01:00:00Z",
    error: null,
  };
  let signIn = pending;
  await page.addInitScript(() => {
    window.open = () => {
      sessionStorage.setItem("openCodeWindowOpened", "yes");
      return null;
    };
  });
  await page.route("**/api/profile-secrets", (route) =>
    route.fulfill({ json: { state: "available", message: null } }),
  );
  await page.route("**/api/providers**", (route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (path === "/api/providers") return route.fulfill({ json: created ? [connection] : [] });
    if (path.endsWith("/available")) return route.fulfill({ json: [] });
    if (path.endsWith("/opencode-go")) {
      assert.equal(request.method(), "POST");
      assert.deepEqual(request.postDataJSON(), { name: "OpenCode Go" });
      created = true;
      return route.fulfill({ status: 201, json: connection });
    }
    if (path.endsWith("/credentials")) return route.fulfill({ json: credentials });
    if (path.endsWith("/sign-in")) {
      starts++;
      signIn =
        starts === 2
          ? {
              ...signIn,
              status: "failed",
              authorizationUrl: null,
              userCode: null,
              error: "SignInRejected",
            }
          : pending;
      return route.fulfill({ json: signIn });
    }
    if (path.endsWith("/sign-ins/go-device-attempt/cancel")) {
      signIn = {
        ...signIn,
        status: "cancelled",
        authorizationUrl: null,
        userCode: null,
      };
      return route.fulfill({ json: signIn });
    }
    if (path.endsWith("/sign-ins/go-device-attempt")) return route.fulfill({ json: signIn });
    if (path.endsWith("/models"))
      return route.fulfill({
        json: { connectionId: connection.id, refreshedAt: null, models: [] },
      });
    if (path.endsWith("/model-settings")) return route.fulfill({ json: [] });
    return route.fulfill({ status: 404, json: { error: "notFound" } });
  });
  await page.goto(await fixture.url());
  await page.getByRole("button", { name: "Add provider" }).click();
  await page.getByRole("button", { name: "Sign in with GitHub Copilot" }).waitFor();
  await page.getByRole("button", { name: "Use an OpenCode Go API key" }).waitFor();
  await page.getByRole("button", { name: "Sign in with OpenCode Go" }).click();
  await page.getByLabel("Code to confirm on OpenCode Console").waitFor();
  assert.equal(
    await page.getByLabel("Code to confirm on OpenCode Console").inputValue(),
    "ABCD-EFGH",
  );
  await page.getByText(/Only approve if the code matches/).waitFor();
  const continueLink = page.getByRole("link", { name: "Continue in browser ↗" });
  assert.equal(await continueLink.getAttribute("href"), pending.authorizationUrl);
  await page.getByRole("button", { name: "Cancel" }).click();
  await page.getByText("Sign-in cancelled.").waitFor();
  await page.getByRole("button", { name: "Sign in with OpenCode Go" }).click();
  await page
    .getByText("Sign-in rejected. Check the OpenCode account and workspace, then try again.")
    .waitFor();
  assert.equal(await page.getByText("Sign-in failed.").count(), 0);
  assert.equal(await page.getByText("SignInRejected").count(), 0);
  await page.getByRole("button", { name: "Sign in with OpenCode Go" }).click();
  await page.getByLabel("Code to confirm on OpenCode Console").waitFor();
  assert.equal(await continueLink.getAttribute("href"), pending.authorizationUrl);
  assert.equal(starts, 3);
  assert.equal(await page.evaluate(() => sessionStorage.getItem("openCodeWindowOpened")), null);
});

void test("OpenCode Go is unavailable in the credential-free provider chooser", async (t) => {
  const page = await fixture.newPage(t);
  await page.route("**/api/profile-secrets", (route) =>
    route.fulfill({ json: { state: "unavailable", message: null } }),
  );
  await page.route("**/api/providers**", (route) => route.fulfill({ json: [] }));
  await page.goto(await fixture.url());
  await page.getByRole("button", { name: "Add provider" }).click();
  await page.getByRole("button", { name: "Continue without secure storage" }).click();
  await page.getByRole("button", { name: "Custom endpoint" }).waitFor();
  assert.equal(await page.getByRole("button", { name: /OpenCode Go/ }).count(), 0);
});
