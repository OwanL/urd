import assert from "node:assert/strict";
import { after, before, test, type TestContext } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";
import type { ProviderConnection } from "../../providers/ProviderConnection.ts";
import { deferred } from "../providers/settings/ProviderSettingsFixtures.ts";

const setupCommand = [
  "#!/bin/sh",
  "# Synthetic fixture: <tag> & 'quoted' \"text\"",
  ...Array.from({ length: 35 }, (_, i) => `echo fixture-line-${i}`),
  `echo ${"x".repeat(400)}`,
  "sudo urd-test-setup --fixture-only",
].join("\n");
const repairable = { state: "unavailable", message: null, setupCommand };
const available = { state: "available", message: null };
const keyProvider = "Use an OpenAI API key";
const chatGpt = "Sign in with ChatGPT";
const copyLabel = "Copy";
const noAuthLabel = "Continue without secure storage";
const storageHeading = "Set up credential storage";
const chooserHeading = "How do you want to connect?";
let server: ViteDevServer;
let browser: Browser;

before(async () => {
  server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  server.middlewares.use((request, response, next) => {
    const fixture =
      request.url === "/settings"
        ? "ProviderCatalogFixture"
        : request.url === "/setup"
          ? "SetupDirectoryFixture"
          : null;
    if (!fixture) return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      `<!doctype html><script type="module" src="/tests/browser/${fixture}.tsx"></script>`,
    );
  });
  await server.listen();
  browser = await chromium.launch();
});

after(async () => {
  await browser?.close();
  await server?.close();
});

async function fixturePage(t: TestContext, permissions: string[] = []) {
  const page = await browser.newPage({ viewport: { width: 420, height: 700 }, permissions });
  t.after(() => page.close());
  await page.route("**/api/providers**", (route) =>
    new URL(route.request().url()).pathname.endsWith("/model-reference")
      ? route.fulfill({ status: 404 })
      : route.fulfill({ json: [] }),
  );
  return page;
}

function open(page: Page, path: "settings" | "setup" = "settings") {
  return page.goto(new URL(path, server.resolvedUrls!.local[0]).href);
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

void test("Settings Add provider holds choices during Retry, then opens the chooser in place", async (t) => {
  const page = await fixturePage(t);
  const retry = deferred<void>();
  t.after(() => retry.resolve());
  await page.route("**/api/profile-secrets**", async (route) => {
    if (route.request().method() === "POST") {
      await retry.promise;
      return route.fulfill({ json: available });
    }
    return route.fulfill({ status: 500 });
  });
  await open(page);
  await button(page, "Add provider").click();
  await page.getByRole("heading", { name: storageHeading }).waitFor();
  await page.getByText("Could not check credential storage.").waitFor();
  await button(page, "Retry").click();
  await page.getByText("Retrying credential storage…").waitFor();
  assert.equal(await page.getByRole("list", { name: "Choose a provider" }).count(), 0);
  assert.equal(await button(page, noAuthLabel).count(), 0);
  retry.resolve();
  await choice(page, keyProvider).waitFor();
  const heading = page.getByRole("heading", { name: chooserHeading });
  assert.equal(await heading.evaluate((el) => el === document.activeElement), true);
});

void test("initializing polls, but a non-repairable unavailable vault does not", async (t) => {
  const page = await fixturePage(t);
  await page.clock.install();
  let reads = 0;
  await page.route("**/api/profile-secrets", (route) =>
    route.fulfill({
      json: { state: ++reads === 1 ? "initializing" : "unavailable", message: null },
    }),
  );
  await open(page);
  await page.getByText("Checking credential storage…").waitFor();
  await page.clock.fastForward(2200);
  await button(page, "Retry").waitFor();
  assert.equal(reads, 2);
  await page.clock.fastForward(4400);
  assert.equal(reads, 2);
});

void test("onboarding copies one setup command, observes the restart, and waits for an explicit OAuth click", async (t) => {
  const page = await fixturePage(t, ["clipboard-read", "clipboard-write"]);
  await page.setViewportSize({ width: 320, height: 700 });
  const initial = deferred<void>();
  t.after(() => initial.resolve());
  let ready = false;
  let reads = 0;
  const writes: string[] = [];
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
  await page.route("**/api/profile-secrets**", async (route) => {
    assert.equal(route.request().method(), "GET");
    const attempt = ++reads;
    if (attempt === 1) await initial.promise;
    if (attempt === 2) return route.abort("connectionrefused");
    return route.fulfill({
      json: ready
        ? available
        : attempt === 3
          ? { state: "initializing", message: null }
          : repairable,
    });
  });
  const connection: ProviderConnection = {
    id: "chatgpt-fixture",
    name: "api.openai.com",
    route: "chatGpt",
    api: "openAIResponses",
    endpoint: "https://chatgpt.com/backend-api/codex",
    authentication: "oAuth",
  };
  await page.route("**/api/providers**", async (route) => {
    const path = new URL(route.request().url()).pathname;
    if (route.request().method() !== "POST") {
      if (path.endsWith("/credentials"))
        return route.fulfill({ json: { connectionId: connection.id, hasCredentials: false } });
      return route.fallback();
    }
    writes.push(path);
    if (path.endsWith("/chatgpt")) return route.fulfill({ json: connection });
    assert.equal(path, `/api/providers/${connection.id}/sign-in`);
    return route.fulfill({
      json: {
        id: "sign-in-fixture",
        connectionId: connection.id,
        status: "pending",
        authorizationUrl: "https://auth.urd-test.invalid/",
      },
    });
  });
  await page
    .context()
    .route("https://auth.urd-test.invalid/", (route) =>
      route.fulfill({ body: "Synthetic authorization page" }),
    );
  await open(page, "setup");
  const dialog = page.getByRole("dialog", { name: "Set up a provider" });
  const progress = dialog.getByRole("progressbar", { name: "Setup progress" });
  const setupHeading = dialog.getByRole("heading", { name: storageHeading });
  await setupHeading.waitFor({ timeout: 3000 });
  await dialog.getByText("Checking credential storage…").waitFor();
  assert.equal(await progress.getAttribute("aria-valuetext"), "Step 2 of 4");
  assert.equal(await dialog.getByRole("list", { name: "Choose a provider" }).count(), 0);
  assert.equal(await button(page, noAuthLabel).count(), 0);
  initial.resolve();
  await button(page, copyLabel).waitFor();
  assert.equal(await dialog.getByRole("list", { name: "Choose a provider" }).count(), 0);
  assert.ok(await button(page, noAuthLabel).isEnabled());
  assert.equal(await button(page, "Retry").count(), 0);
  assert.equal(await page.locator('input[type="password"]').count(), 0);
  await page.getByText("Run on the Urd host. Restarts Urd.", { exact: true }).waitFor();
  const command = dialog.locator("pre[aria-label='Setup command']");
  assert.equal(await command.locator("code").textContent(), setupCommand);
  assert.ok(await command.isVisible());
  const commandBounds = await command.boundingBox();
  const copyBounds = await button(page, copyLabel).boundingBox();
  const dialogBounds = await dialog.boundingBox();
  assert.ok(commandBounds && copyBounds && dialogBounds);
  assert.ok(commandBounds.x + commandBounds.width <= copyBounds.x);
  assert.ok(Math.abs(commandBounds.y - copyBounds.y) <= 2);
  assert.ok(dialogBounds.x >= 0 && dialogBounds.x + dialogBounds.width <= 320);
  assert.equal(
    await command.evaluate(
      (el) => el.scrollHeight > el.clientHeight && el.scrollWidth === el.clientWidth,
    ),
    true,
  );
  const initialized = page.waitForResponse("**/api/profile-secrets");
  await button(page, copyLabel).click();
  await button(page, "Copied").waitFor();
  assert.equal(await button(page, "Copied").getAttribute("aria-live"), "polite");
  assert.equal(await page.evaluate(() => navigator.clipboard.readText()), setupCommand);
  await initialized;
  assert.ok(await button(page, "Copied").isVisible());
  assert.equal(await dialog.getByRole("list", { name: "Choose a provider" }).count(), 0);
  const setupBounds = await dialog.boundingBox();
  await button(page, noAuthLabel).focus();
  ready = true;
  await choice(page, chatGpt).waitFor();
  assert.equal(await setupHeading.count(), 0);
  assert.equal(await button(page, copyLabel).count(), 0);
  assert.equal(await button(page, noAuthLabel).count(), 0);
  assert.equal(await progress.getAttribute("aria-valuetext"), "Step 2 of 4");
  const chooserBounds = await dialog.boundingBox();
  assert.ok(setupBounds && chooserBounds);
  assert.equal(chooserBounds.y, setupBounds.y);
  assert.ok(chooserBounds.height > setupBounds.height);
  assert.equal(
    await dialog
      .getByRole("heading", { name: chooserHeading })
      .evaluate((el) => el === document.activeElement),
    true,
  );
  assert.deepEqual(writes, []);
  assert.equal(page.context().pages().length, 1);
  const popup = page.waitForEvent("popup");
  await choice(page, chatGpt).click();
  await (await popup).getByText("Synthetic authorization page").waitFor();
  assert.deepEqual(writes, ["/api/providers/chatgpt", `/api/providers/${connection.id}/sign-in`]);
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

void test("onboarding hides the skip action while checking and retrying", async (t) => {
  const page = await fixturePage(t);
  const initial = deferred<void>();
  const retry = deferred<void>();
  t.after(() => {
    initial.resolve();
    retry.resolve();
  });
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
  await page.route("**/api/profile-secrets**", async (route) => {
    if (route.request().method() === "POST") {
      await retry.promise;
      return route.fulfill({ json: available });
    }
    await initial.promise;
    return route.fulfill({ status: 500 });
  });
  await open(page, "setup");
  await page.getByText("Checking credential storage…").waitFor();
  assert.equal(await button(page, noAuthLabel).count(), 0);
  initial.resolve();
  await button(page, noAuthLabel).waitFor();
  await button(page, "Retry").click();
  await page.getByText("Retrying credential storage…").waitFor();
  assert.equal(await button(page, noAuthLabel).count(), 0);
  await button(page, "Next").focus();
  retry.resolve();
  await choice(page, keyProvider).waitFor();
  assert.equal(
    await page
      .getByRole("heading", { name: chooserHeading })
      .evaluate((el) => el === document.activeElement),
    true,
  );
});

void test("Settings add keeps no-auth usable while the vault is unavailable, including after polling ends", async (t) => {
  const page = await fixturePage(t, ["clipboard-write"]);
  await page.clock.install();
  let reads = 0;
  let ready = false;
  await page.route("**/api/profile-secrets", (route) => {
    reads++;
    return route.fulfill({ json: ready ? available : repairable });
  });
  let saved: ProviderConnection | undefined;
  await page.route("**/api/providers", (route) => route.fulfill({ json: saved ? [saved] : [] }));
  await page.route("**/api/providers/custom", (route) => {
    saved = { ...route.request().postDataJSON(), id: "custom-no-auth", route: "custom" };
    return route.fulfill({ json: saved });
  });
  await page.route("**/api/providers/custom-no-auth/credentials", (route) =>
    route.fulfill({ json: { connectionId: "custom-no-auth", hasCredentials: false } }),
  );
  await open(page);
  await button(page, "Add provider").click();
  await page.getByRole("heading", { name: storageHeading }).waitFor();
  assert.equal(await page.getByRole("list", { name: "Choose a provider" }).count(), 0);
  await page.evaluate(() => {
    const writeText = navigator.clipboard.writeText.bind(navigator.clipboard);
    let fail = true;
    navigator.clipboard.writeText = async (text) => {
      if (fail) {
        fail = false;
        throw new Error("Synthetic clipboard failure");
      }
      return writeText(text);
    };
  });
  await button(page, copyLabel).click();
  await button(page, "Copy failed").waitFor();
  assert.equal(await button(page, "Copy failed").getAttribute("aria-live"), "polite");
  const copied = page.waitForResponse("**/api/profile-secrets");
  await button(page, "Copy failed").click();
  await copied;
  await button(page, "Copied").waitFor();
  const beforeExpiry = reads;
  await page.clock.fastForward(181_000);
  await page.clock.fastForward(2200);
  assert.equal(reads, beforeExpiry);
  await button(page, noAuthLabel).click();
  const options = page.getByRole("list", { name: "Choose a provider" }).getByRole("button");
  assert.equal(await options.count(), 2);
  assert.ok(await choice(page, "Ollama").isEnabled());
  assert.ok(await choice(page, "Custom endpoint").isEnabled());
  await button(page, storageHeading).click();
  await button(page, copyLabel).waitFor();
  assert.equal(await options.count(), 0);
  await button(page, noAuthLabel).click();
  await choice(page, "Custom endpoint").click();
  await page.getByRole("textbox", { name: "Endpoint" }).fill("https://models.urd-test.invalid/v1");
  await page.locator("summary", { hasText: "Advanced" }).click();
  await page.getByText("Authentication: None", { exact: true }).waitFor();
  assert.equal(await page.getByRole("radio", { name: "API key" }).count(), 0);
  ready = true;
  const recovered = page.waitForResponse("**/api/profile-secrets");
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await recovered;
  assert.equal(await page.getByRole("radio", { name: "API key" }).count(), 0);
  assert.equal(await button(page, copyLabel).count(), 0);
  const create = page.waitForRequest("**/api/providers/custom");
  await button(page, "Add provider").click();
  assert.equal((await create).postDataJSON().authentication, "none");
  await page.getByRole("heading", { name: "models.urd-test.invalid" }).waitFor();
});

void test("an existing key form appears only when credential storage is available", async (t) => {
  const page = await fixturePage(t);
  let ready = true;
  const connection: ProviderConnection = {
    id: "openai-fixture",
    name: "api.openai.com",
    route: "openAI",
    api: "openAIResponses",
    endpoint: "https://api.openai.com/v1",
    authentication: "apiKey",
  };
  await page.route("**/api/providers", (route) => route.fulfill({ json: [connection] }));
  await page.route("**/api/providers/openai-fixture/credentials", (route) =>
    route.fulfill({ json: { connectionId: connection.id, hasCredentials: false } }),
  );
  await page.route("**/api/profile-secrets**", (route) => {
    if (route.request().method() === "POST") ready = true;
    return route.fulfill({
      json: ready ? available : { state: "unavailable", message: "Unlock the vault." },
    });
  });
  await open(page);
  await button(page, "Add provider").click();
  await page
    .getByRole("region", { name: "Finish setup" })
    .getByRole("button", { name: /OpenAI/ })
    .first()
    .click();
  await page.getByLabel("API key", { exact: true }).waitFor();
  ready = false;
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await page.getByText("Unlock the vault.").waitFor();
  assert.equal(await page.locator('input[type="password"]').count(), 0);
  await button(page, "Retry").click();
  await page.getByLabel("API key", { exact: true }).waitFor();
  assert.equal(await page.getByText(/credential storage/i).count(), 0);
  assert.equal(await page.getByText(/without encryption/i).count(), 0);
});

for (const [status, message] of [
  [403, "Manage credential storage on the Urd host."],
  [404, "This host cannot report credential storage readiness. Update Urd on the host."],
] as const) {
  void test(`Settings distinguishes status ${status} without allowing credential entry`, async (t) => {
    const page = await fixturePage(t);
    await page.route("**/api/profile-secrets", (route) => route.fulfill({ status }));
    await open(page);
    await button(page, "Add provider").click();
    await page.getByText(message).waitFor();
    assert.equal(await button(page, copyLabel).count(), 0);
    assert.equal(await button(page, "Retry").count(), 0);
    assert.equal(await page.getByRole("list", { name: "Choose a provider" }).count(), 0);
    await button(page, noAuthLabel).click();
    assert.equal(await choice(page, keyProvider).count(), 0);
    assert.ok(await choice(page, "Ollama").isEnabled());
  });
}
