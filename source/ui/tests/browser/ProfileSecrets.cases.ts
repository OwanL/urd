import assert from "node:assert/strict";
import { test, type TestContext } from "node:test";
import type { Page } from "playwright";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";
import { deferred } from "../providers/settings/ProviderSettingsFixtures.ts";
const settings = viteBrowserFixture("ProviderCatalogFixture");
const setup = viteBrowserFixture("SetupDirectoryFixture");
const available = { state: "available", message: null };
const repairable = { state: "unavailable", message: null, setupCommand: "echo fixture" };
const keyProvider = "Use an OpenAI API key";
const chatGpt = "Sign in with ChatGPT";
const copyLabel = "Copy";
const noAuthLabel = "Continue without secure storage";
const chooserHeading = "How do you want to connect?";
async function fixturePage(t: TestContext) {
  const page = await settings.newPage(t, { viewport: { width: 420, height: 700 } });
  await page.route("**/api/providers**", (route) =>
    new URL(route.request().url()).pathname.endsWith("/model-reference")
      ? route.fulfill({ status: 404 })
      : route.fulfill({ json: [] }),
  );
  return page;
}
async function open(page: Page, path: "settings" | "setup" = "settings") {
  return page.goto(await (path === "settings" ? settings : setup).url());
}
function button(page: Page, name: string) {
  return page.getByRole("button", { name, exact: true });
}
function choice(page: Page, name: string) {
  return page.getByRole("list", { name: "Choose a provider" }).getByRole("button", { name });
}
void test("ordinary vault issues show the server message and retry refreshes Settings", async (t) => {
  const page = await fixturePage(t);
  const gate = deferred<void>();
  t.after(() => gate.resolve());
  let reads = 0;
  await page.route("**/api/profile-secrets**", async (route) => {
    if (route.request().method() === "POST") {
      await gate.promise;
      return route.fulfill({
        json: { ...available, message: "Credential storage: systemd service credential." },
      });
    }
    reads++;
    return route.fulfill({
      json: { state: "keyUnavailable", message: "Restore the original key." },
    });
  });
  await open(page);
  await page.getByText("Restore the original key.").waitFor();
  assert.equal(await button(page, copyLabel).count(), 0);
  await button(page, "Retry").click();
  await page.getByText("Retrying credential storage…").waitFor();
  assert.equal(reads, 1);
  const refreshed = page.waitForRequest(
    (request) => new URL(request.url()).pathname === "/api/providers/available",
  );
  gate.resolve();
  await refreshed;
  await page.getByText("Retrying credential storage…").waitFor({ state: "detached" });
  await page.getByText("Credential storage: systemd service credential.").waitFor();
});

void test("onboarding can continue without secure storage only to credential-free options", async (t) => {
  const page = await fixturePage(t);
  await page.route("**/api/setup", (route) =>
    route.fulfill({
      json: {
        required: true,
        workingDirectoryConfigured: true,
        providerConfigured: false,
        bucketsConfigured: false,
      },
    }),
  );
  await page.route("**/api/preferences", (route) =>
    route.fulfill({ json: { workingDirectory: "/work" } }),
  );
  await page.route("**/api/profile-secrets**", (route) => route.fulfill({ json: repairable }));
  await open(page, "setup");
  const dialog = page.getByRole("dialog", { name: "Set up a provider" });
  const footer = dialog.locator(".setup-actions");
  const skip = button(page, noAuthLabel);
  await skip.waitFor();
  assert.equal(await skip.count(), 1);
  assert.equal(await footer.getByRole("button", { name: noAuthLabel }).count(), 1);
  assert.equal(await footer.getByRole("button", { name: "Next", exact: true }).count(), 0);
  assert.ok((await skip.getAttribute("class"))?.includes("setup-primary"));
  for (const width of [420, 320, 280]) {
    await page.setViewportSize({ width, height: 700 });
    const footerBox = await footer.boundingBox();
    const backBox = await footer.getByRole("button", { name: "Back" }).boundingBox();
    const skipBox = await skip.boundingBox();
    assert.ok(footerBox && backBox && skipBox);
    for (const box of [backBox, skipBox]) {
      assert.ok(box.x >= footerBox.x && box.x + box.width <= footerBox.x + footerBox.width);
      assert.ok(box.y >= footerBox.y && box.y + box.height <= footerBox.y + footerBox.height);
    }
    assert.ok(backBox.x + backBox.width <= skipBox.x || backBox.y + backBox.height <= skipBox.y);
    assert.equal(await footer.evaluate((el) => el.scrollWidth <= el.clientWidth), true);
    assert.equal(await skip.evaluate((el) => el.scrollWidth <= el.clientWidth), true);
  }
  await skip.click();
  assert.equal(await dialog.getByRole("progressbar").getAttribute("aria-valuetext"), "Step 2 of 4");
  assert.equal(await button(page, "Next").count(), 1);
  assert.equal(await skip.count(), 0);
  assert.equal(
    await dialog
      .getByRole("heading", { name: chooserHeading })
      .evaluate((el) => el === document.activeElement),
    true,
  );
  assert.equal(await choice(page, keyProvider).count(), 0);
  assert.equal(await choice(page, chatGpt).count(), 0);
  assert.ok(await choice(page, "Ollama").isEnabled());
  await choice(page, "Custom endpoint").click();
  await page.locator("summary", { hasText: "Advanced" }).click();
  await page.getByText("Authentication: None", { exact: true }).waitFor();
  assert.equal(await page.getByRole("radio", { name: "API key" }).count(), 0);
  assert.equal(await page.locator('input[type="password"]').count(), 0);
});

void test("profile secrets deny foreign-origin access in Chromium", async (t) => {
  const { ServerProcess } = await import("../support/ServerProcess.ts");
  const host = await ServerProcess.start();
  t.after(() => host.stop());
  const page = await settings.newPage(t);
  const target = new URL("/api/profile-secrets", host.origin).href;
  await page.goto(host.origin.href);
  assert.equal(
    await page.evaluate(async (url) => {
      const response = await fetch(url, { headers: { "X-Urd-Client": "browser" } });
      return response.status;
    }, target),
    200,
  );
  await page.goto(await settings.url());
  const rejected = await page.request.post(`${target}/retry`, {
    headers: { Origin: new URL(page.url()).origin },
  });
  const foreign = await page.evaluate(async (url) => {
    const attempts = [
      () => fetch(url),
      () => fetch(url, { headers: { "X-Urd-Client": "browser" } }),
      () => fetch(`${url}/retry`, { method: "POST" }),
      () =>
        fetch(`${url}/retry`, {
          method: "POST",
          headers: { "X-Urd-Client": "browser", "Content-Type": "application/json" },
          body: "{}",
        }),
    ];
    return Promise.all(
      attempts.map(async (attempt) => {
        try {
          await attempt();
          return "readable";
        } catch {
          return "blocked";
        }
      }),
    );
  }, target);
  assert.deepEqual(foreign, ["blocked", "blocked", "blocked", "blocked"]);
  assert.equal(rejected.status(), 403);
  assert.equal(rejected.headers()["access-control-allow-origin"], undefined);
});
