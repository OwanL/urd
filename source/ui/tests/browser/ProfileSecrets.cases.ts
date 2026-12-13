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

async function onboardingPage(t: TestContext) {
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
  return page;
}

void test("onboarding can continue without secure storage only to credential-free options", async (t) => {
  const page = await onboardingPage(t);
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

async function pendingVault(t: TestContext) {
  const page = await fixturePage(t);
  page.setDefaultTimeout(4_000);
  await page.clock.install();
  const methods: string[] = [];
  let refreshes = 0;
  let outcome: "pending" | "success" | "failure" = "pending";
  page.on("request", (request) => {
    if (new URL(request.url()).pathname === "/api/providers/available") refreshes++;
  });
  await page.route("**/api/profile-secrets**", (route) => {
    methods.push(route.request().method());
    const pending = outcome === "pending";
    const message = pending ? `Waiting ${methods.length}` : "Locked";
    return route.fulfill({
      json: outcome === "success" ? available : { state: "unavailable", pending, message },
    });
  });
  await open(page);
  await page.getByText("Waiting 1").waitFor();
  const initial = refreshes;
  return {
    page,
    methods,
    refreshes: () => refreshes - initial,
    finish(result: "success" | "failure") {
      outcome = result;
    },
  };
}

void test("late vault success refreshes provider choices once without focus or Retry", async (t) => {
  const vault = await pendingVault(t);
  vault.finish("success");
  const refreshed = vault.page.waitForRequest("**/api/providers/available");
  await vault.page.clock.fastForward(2_000);
  await refreshed;
  await button(vault.page, "Retry").waitFor({ state: "detached" });
  await vault.page.clock.fastForward(5_000);
  assert.equal(vault.refreshes(), 1);
  assert.deepEqual(vault.methods, ["GET", "GET"]);
});

void test("a transient vault status error does not end pending observation", async (t) => {
  const vault = await pendingVault(t);
  const { page } = vault;
  await page.route("**/api/profile-secrets", (route) => route.fulfill({ status: 503 }), {
    times: 1,
  });
  const failed = page.waitForResponse((response) => response.status() === 503);
  await page.clock.fastForward(2_000);
  await failed;
  vault.finish("success");
  const refreshed = page.waitForRequest("**/api/providers/available");
  await page.clock.runFor(4_000);
  await refreshed;
  assert.deepEqual(vault.methods, ["GET", "GET"]);
});

void test("a completed vault failure ends observation", async (t) => {
  const vault = await pendingVault(t);
  vault.finish("failure");
  await vault.page.clock.fastForward(2_000);
  await vault.page.getByText("Locked").waitFor();
  await vault.page.clock.fastForward(5_000);
  assert.equal(vault.refreshes(), 0);
  assert.deepEqual(vault.methods, ["GET", "GET"]);
});

void test("pending vault reads do not extend the deadline, but focus still checks", async (t) => {
  const { page, methods } = await pendingVault(t);
  await page.clock.fastForward(40_000);
  await page.getByText("Waiting 2").waitFor();
  await page.clock.fastForward(30_000);
  assert.deepEqual(methods, ["GET", "GET"]);
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await page.getByText("Waiting 3").waitFor();
  await page.clock.fastForward(5_000);
  assert.deepEqual(methods, ["GET", "GET", "GET"]);
});

void test("manual Retry can start a new vault attempt after observation expired", async (t) => {
  const vault = await pendingVault(t);
  const { page } = vault;
  await page.clock.fastForward(70_000);
  await page.route("**/api/profile-secrets/retry", (route) =>
    route.fulfill({ json: { state: "initializing", pending: true } }),
  );
  await button(page, "Retry").click();
  await page.getByText("Checking credential storage…").waitFor();
  vault.finish("success");
  const refreshed = page.waitForRequest("**/api/providers/available");
  await page.clock.fastForward(2_000);
  await refreshed;
  assert.deepEqual(vault.methods, ["GET", "GET"]);
});

void test("pending vault observation pauses when hidden and stops on disposal", async (t) => {
  const { page, methods } = await pendingVault(t);
  const visibility = (state: DocumentVisibilityState) =>
    page.evaluate((value) => {
      Object.defineProperty(document, "visibilityState", { configurable: true, value });
      document.dispatchEvent(new Event("visibilitychange"));
    }, state);
  await visibility("hidden");
  await page.clock.fastForward(5_000);
  assert.deepEqual(methods, ["GET"]);
  await visibility("visible");
  await page.getByText("Waiting 2").waitFor();
  await button(page, "Unmount settings").click();
  await page.getByText("Waiting 2").waitFor({ state: "detached" });
  // Run passive cleanup after paint before advancing past the next poll.
  await page.clock.runFor(5_000);
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  assert.deepEqual(methods, ["GET", "GET"]);
});

for (const failure of ["repeated errors", "hanging focus read"]) {
  void test(`initializing vault recovers onboarding at expiry after ${failure}`, async (t) => {
    const page = await onboardingPage(t);
    await page.clock.install({ time: new Date(0) });
    const methods: string[] = [];
    let recovered = false;
    await page.route("**/api/profile-secrets**", async (route) => {
      methods.push(route.request().method());
      if (methods.length === 1) {
        // Let setup mount, then stop real time before the pending deadline starts.
        await page.clock.pauseAt(new Date(60_000));
        return route.fulfill({ json: { state: "initializing", pending: true } });
      }
      if (recovered) return route.fulfill({ json: available });
      if (failure === "hanging focus read" && methods.length === 3) return;
      return route.fulfill({ status: 503 });
    });
    const initial = page.waitForResponse("**/api/profile-secrets");
    await open(page, "setup");
    await (await initial).finished();
    page.setDefaultTimeout(3_000);
    const failPoll = async (ms: number) => {
      const failed = page.waitForResponse((response) => response.status() === 503);
      await page.clock.fastForward(ms);
      await (await failed).finished();
      await page.getByText("Checking credential storage…").waitFor();
    };
    await failPoll(57_000);
    if (failure === "hanging focus read") {
      const started = page.waitForRequest("**/api/profile-secrets");
      await page.evaluate(() => window.dispatchEvent(new Event("focus")));
      await started;
    } else await failPoll(2_000);
    await page.clock.runFor(4_000);
    await page.getByText("Could not check credential storage.").waitFor();
    assert.ok(await button(page, "Retry").isEnabled());
    assert.ok(await button(page, noAuthLabel).isEnabled());
    await page.clock.fastForward(3_000);
    assert.deepEqual(methods, ["GET", "GET", "GET"]);
    let refreshes = 0;
    page.on("request", (request) => {
      if (new URL(request.url()).pathname === "/api/providers/available") refreshes++;
    });
    recovered = true;
    await page.evaluate(() => window.dispatchEvent(new Event("focus")));
    await choice(page, keyProvider).waitFor();
    assert.equal(refreshes, 1);
    assert.deepEqual(methods, ["GET", "GET", "GET", "GET"]);
  });
}
