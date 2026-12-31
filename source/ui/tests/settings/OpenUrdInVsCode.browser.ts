import assert from "node:assert/strict";
import test from "node:test";
import { afterPaint } from "../support/AfterPaint.ts";
import { deferred } from "../support/Deferred.ts";
import { chatId, startMembershipHost } from "../workspace/WorkspaceMembershipHost.ts";

const endpoint = "**/api/hosting/vscode";

void test("Open in VS Code checks availability on each visit and retries on failure", async (t) => {
  const host = await startMembershipHost(t, [chatId(1)]);
  const { page, url } = await host.view(chatId(1));
  const methods: string[] = [];
  const postBodies: string[] = [];
  const firstPostStarted = deferred<void>();
  const releaseFirstPost = deferred<void>();
  t.after(() => releaseFirstPost.resolve());

  await page.route("**/api/hosting/lan", (route) =>
    route.fulfill({
      json: { enabled: false, remembered: false, origins: [], startupError: null },
    }),
  );
  await page.route(endpoint, async (route) => {
    const request = route.request();
    methods.push(request.method());
    if (request.method() === "GET") return route.fulfill({ json: { available: true } });

    postBodies.push(request.postData() ?? "");
    if (postBodies.length === 1) {
      firstPostStarted.resolve();
      await releaseFirstPost.promise;
      return route.fulfill({ status: 503, json: { error: "Check that VS Code is installed." } });
    }
    return route.fulfill({ status: 204 });
  });

  await page.goto(url);
  const settingsButton = page.getByRole("button", { name: "Settings", exact: true });
  await settingsButton.waitFor();
  assert.deepEqual(methods, []);

  const firstRead = page.waitForResponse(
    (response) =>
      response.url().endsWith("/api/hosting/vscode") && response.request().method() === "GET",
  );
  await settingsButton.click();
  await firstRead;

  const general = page.getByRole("region", { name: "General" });
  const open = page.getByRole("button", { name: "Open in VS Code", exact: true });
  const openRow = general.getByRole("button").first();
  await open.waitFor();
  await open.locator("img").evaluate((icon: HTMLImageElement) => icon.decode());
  assert.equal(
    await open.evaluate(
      (button) => button.closest(".general-settings")?.firstElementChild === button,
    ),
    true,
  );

  await page.getByRole("tab", { name: "Providers" }).click();
  const secondRead = page.waitForResponse(
    (response) =>
      response.url().endsWith("/api/hosting/vscode") && response.request().method() === "GET",
  );
  await page.getByRole("tab", { name: "General" }).click();
  await secondRead;
  await open.waitFor();
  assert.equal(methods.filter((method) => method === "GET").length, 2);

  await open.click();
  await firstPostStarted.promise;
  await page.getByRole("button", { name: "Sending…", exact: true }).waitFor();
  assert.equal(await openRow.isDisabled(), true);
  await openRow.evaluate((button) => {
    button.dispatchEvent(new MouseEvent("click", { bubbles: true }));
    button.dispatchEvent(new MouseEvent("click", { bubbles: true }));
  });
  assert.equal(postBodies.length, 1);

  releaseFirstPost.resolve();
  await page
    .getByRole("alert")
    .getByText("Check that VS Code is installed.", { exact: true })
    .waitFor();
  const retryResponse = page.waitForResponse(
    (response) =>
      response.url().endsWith("/api/hosting/vscode") && response.request().method() === "POST",
  );
  await page.getByRole("button", { name: "Retry", exact: true }).click();
  await retryResponse;
  await open.waitFor();
  assert.equal(await openRow.isDisabled(), false);
  assert.deepEqual(methods, ["GET", "GET", "POST", "POST"]);
  assert.deepEqual(postBodies, ["{}", "{}"]);
});

void test("unavailable and failed VS Code capability reads stay hidden", async (t) => {
  const host = await startMembershipHost(t, []);

  const { page, url } = await host.view("");
  await page.goto(url);
  const open = page.getByRole("button", { name: "Open in VS Code" });
  for (const [name, response] of [
    ["available", { status: 200, json: { available: true } }],
    ["unavailable", { status: 200, json: { available: false } }],
    ["failed", { status: 503, json: { error: "Not supported here." } }],
  ] as const) {
    await page.route(endpoint, (route) => route.fulfill(response), { times: 1 });
    const read = page.waitForResponse(
      (candidate) =>
        candidate.url().endsWith("/api/hosting/vscode") && candidate.request().method() === "GET",
    );
    if (name === "available")
      await page.getByRole("button", { name: "Settings", exact: true }).click();
    else {
      await page.getByRole("tab", { name: "Providers" }).click();
      await page.getByRole("tab", { name: "General" }).click();
    }
    await (await read).finished();
    if (name === "available") await open.waitFor();
    else {
      await afterPaint(page);
      assert.equal(await open.count(), 0, name);
    }
  }
});

void test("VS Code availability is not queried from an iframe or LAN origin", async (t) => {
  const host = await startMembershipHost(t, []);
  const { page, url } = await host.view("");
  const reads: string[] = [];
  const alias = new URL(url);
  alias.hostname = "192.168.1.42";
  await page.route("**/*", async (route) => {
    const forwarded = new URL(route.request().url());
    if (forwarded.hostname !== alias.hostname) return route.continue();
    if (forwarded.pathname.startsWith("/api/events")) return route.fulfill({ status: 204 });
    forwarded.hostname = "127.0.0.1";
    return route.fulfill({ response: await route.fetch({ url: forwarded.href }) });
  });
  await page.route(endpoint, async (route) => {
    reads.push(route.request().method());
    return route.fulfill({ json: { available: true } });
  });

  // The parent must have the same loopback origin, but needs no workspace of its own.
  const parent = new URL("/embed", url).href;
  await page.route(parent, (route) =>
    route.fulfill({
      contentType: "text/html",
      body: `<iframe title="Urd" src="${url}"></iframe>`,
    }),
  );
  await page.goto(parent);
  const embedded = page.frameLocator("iframe");
  await embedded.getByRole("button", { name: "Settings", exact: true }).click();
  await embedded.getByRole("tab", { name: "General", selected: true }).waitFor();
  await afterPaint(page);
  assert.equal(await embedded.getByRole("button", { name: "Open in VS Code" }).count(), 0);
  assert.deepEqual(reads, []);

  await page.goto(alias.href);
  await page.getByRole("button", { name: "Settings", exact: true }).click();
  await page.getByRole("tab", { name: "General", selected: true }).waitFor();
  await afterPaint(page);
  assert.equal(await page.getByRole("button", { name: "Open in VS Code" }).count(), 0);
  assert.deepEqual(reads, []);
});
