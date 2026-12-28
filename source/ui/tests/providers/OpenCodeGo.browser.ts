import assert from "node:assert/strict";
import { test } from "node:test";
import { openCodeGoPreset } from "../../src/providers/OpenCodeGo.ts";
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
    await page.getByRole("button", { name: /^OpenCode Go/ }).click();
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
  assert.equal(await page.getByRole("button", { name: /^OpenCode Go/ }).count(), 0);
});
