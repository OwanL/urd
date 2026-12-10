import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";

let server: ViteDevServer;
let browser: Browser;

before(async () => {
  server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/setup-directory-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/SetupDirectoryFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch();
});

after(async () => {
  await browser?.close();
  await server?.close();
});

async function openSetup(failure?: "save" | "check") {
  const page = await browser.newPage({ viewport: { width: 720, height: 700 } });
  let directory: string | null = null;
  let setupReads = 0;
  const writes: unknown[] = [];
  const reads: (string | null)[] = [];
  const preferences = () => ({
    workingDirectory: directory,
    modelChoices: { small: [], medium: [], large: [] },
    protectedResources: { instructions: [], skills: [] },
    subagentProviderConnectionIds: {},
    modelFavorites: [],
    hiddenModels: [],
    maxSubagentDepth: 3,
    ui: { alwaysAnimate: null, attentionSounds: null },
  });
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    const path = url.pathname;
    let body: unknown;
    let status = 200;
    if (path === "/api/setup") {
      setupReads++;
      if (failure === "check" && setupReads === 2) {
        status = 500;
        body = { error: "Setup check failed" };
      } else {
        body = {
          required: true,
          workingDirectoryConfigured: directory !== null,
          providerConfigured: false,
          bucketsConfigured: false,
        };
      }
    } else if (path === "/api/preferences/working-directory") {
      const write = request.postDataJSON() as { workingDirectory: string };
      writes.push(write);
      if (failure === "save" && writes.length === 1) {
        status = 500;
        body = { error: "Save failed" };
      } else {
        directory = write.workingDirectory;
        body = preferences();
      }
    } else if (path === "/api/preferences") {
      body = preferences();
    } else if (path === "/api/files/directories") {
      const current = url.searchParams.get("path") ?? "/work";
      reads.push(current);
      const entries =
        current === "/work"
          ? [{ name: "project", path: "/work/project" }]
          : [{ name: "src", path: "/work/project/src" }];
      const filter = url.searchParams.get("filter") ?? "";
      body = {
        path: current,
        parentPath: current === "/work" ? "/" : "/work",
        directories: entries.filter(({ name }) => name.includes(filter)),
        truncated: false,
      };
    } else if (path.startsWith("/api/providers")) {
      body = [];
    } else {
      status = 404;
      body = { error: `Unexpected endpoint ${path}` };
    }
    await route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
  });
  await page.goto(`${server.resolvedUrls!.local[0]}setup-directory-test`);
  return { page, writes, reads, setupReads: () => setupReads };
}

async function directoryDialog(page: Page) {
  const dialog = page.getByRole("dialog", { name: "Default working directory" });
  await dialog.getByRole("option", { name: "project" }).waitFor();
  assert.equal(await page.locator("dialog[open]").count(), 1);
  for (const name of ["Choose…", "Next", "Cancel"]) {
    assert.equal(await dialog.getByRole("button", { name, exact: true }).count(), 0);
  }
  return dialog;
}

void test("setup selects a folder inline, browsing without saving before advancing", async (t) => {
  const { page, reads, writes, setupReads } = await openSetup();
  t.after(() => page.close());
  const dialog = await directoryDialog(page);
  const filter = dialog.getByRole("searchbox", { name: "Filter folders" });
  const location = dialog.locator(".folder-picker-location");
  const filterBox = await filter.boundingBox();
  const locationBox = await location.boundingBox();
  assert.ok(filterBox && locationBox);
  assert.ok(
    filterBox.y + filterBox.height <= locationBox.y,
    "folder filter is above location toolbar",
  );

  const folderLocation = dialog.getByRole("navigation", { name: "Folder location" });
  await folderLocation.locator('[aria-current="location"]').click();
  const address = dialog.getByRole("textbox", { name: "Folder address" });
  await address.waitFor();
  assert.equal(await dialog.getByRole("button", { name: "Open folder" }).count(), 0);
  await address.fill("/work/project");
  await address.press("Enter");
  await dialog.getByRole("option", { name: "src" }).waitFor();
  assert.equal(reads.at(-1), "/work/project");
  await dialog.getByRole("button", { name: "Parent folder" }).click();
  await dialog.getByRole("option", { name: "project" }).waitFor();

  const project = dialog.getByRole("option", { name: "project" });
  await project.click();
  assert.equal(await project.getAttribute("aria-selected"), "true");
  assert.deepEqual(reads, ["/work", "/work/project", "/work"]);
  assert.deepEqual(writes, []);
  assert.equal(await dialog.getByRole("button", { name: "Type a folder path" }).count(), 0);
  assert.equal(await dialog.getByRole("button", { name: "Open", exact: true }).count(), 0);

  await project.dblclick();
  await dialog.getByRole("option", { name: "src" }).waitFor();
  assert.equal(reads.at(-1), "/work/project");
  assert.deepEqual(writes, []);
  await dialog.getByRole("button", { name: "Parent folder" }).click();
  await dialog.getByRole("option", { name: "project" }).click();
  const list = dialog.getByRole("listbox");
  await list.focus();
  await list.press("Enter");
  await dialog.getByRole("option", { name: "src" }).waitFor();
  assert.equal(reads.at(-1), "/work/project");
  assert.deepEqual(writes, []);

  await dialog.getByRole("button", { name: "Parent folder" }).click();
  await dialog.getByRole("option", { name: "project" }).click();
  assert.deepEqual(writes, []);
  const selection = dialog.getByRole("contentinfo");
  assert.equal(await selection.getByText("project", { exact: true }).count(), 1);
  assert.equal(await selection.getByText("/work", { exact: true }).count(), 1);
  await selection.getByRole("button", { name: "Select folder" }).click();
  await page.getByRole("dialog", { name: "Set up a provider" }).waitFor();
  assert.deepEqual(writes, [{ workingDirectory: "/work/project" }]);
  assert.equal(setupReads(), 2);
  assert.equal(await page.locator("dialog[open]").count(), 1);
});

void test("setup preserves the listing and selection after a failed save and retries", async (t) => {
  const { page, writes, setupReads } = await openSetup("save");
  t.after(() => page.close());
  const dialog = await directoryDialog(page);
  const project = dialog.getByRole("option", { name: "project" });
  await project.click();
  await dialog.getByRole("button", { name: "Select folder" }).click();
  await dialog.getByRole("alert").waitFor();
  assert.equal(await project.getAttribute("aria-selected"), "true");
  assert.equal(setupReads(), 1);
  assert.deepEqual(writes, [{ workingDirectory: "/work/project" }]);
  await dialog.getByRole("button", { name: "Select folder" }).click();
  await page.getByRole("dialog", { name: "Set up a provider" }).waitFor();
  assert.deepEqual(writes, [
    { workingDirectory: "/work/project" },
    { workingDirectory: "/work/project" },
  ]);
  assert.equal(setupReads(), 2);
});

void test("setup retries its status check without resaving the confirmed folder", async (t) => {
  const { page, writes, setupReads } = await openSetup("check");
  t.after(() => page.close());
  const dialog = await directoryDialog(page);
  await dialog.getByRole("option", { name: "project" }).click();
  const select = dialog.getByRole("button", { name: "Select folder" });
  await select.click();
  await dialog
    .getByRole("alert")
    .filter({ hasText: "Setup status could not be loaded." })
    .waitFor();
  await select.click();
  await page.getByRole("dialog", { name: "Set up a provider" }).waitFor();
  assert.deepEqual(writes, [{ workingDirectory: "/work/project" }]);
  assert.equal(setupReads(), 3);
});
