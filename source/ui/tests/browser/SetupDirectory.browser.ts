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

async function openSetup(failure?: "save" | "check" | "initial", configured = false) {
  const page = await browser.newPage({ viewport: { width: 720, height: 700 } });
  let directory: string | null = configured ? "/work" : null;
  let setupReads = 0;
  const writes: unknown[] = [];
  const reads: (string | null)[] = [];
  const preferences = () => ({
    workingDirectory: directory,
    modelChoices: { small: [], medium: [], large: [] },
    protectedResources: { instructions: [], skills: [] },
    sourceIgnores: { instructions: [], skills: [], filenames: [] },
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
      if (
        (failure === "check" && setupReads === 2) ||
        (failure === "initial" && setupReads === 1)
      ) {
        status = 500;
        body = { error: "Setup check failed" };
      } else {
        body = {
          required: true,
          workingDirectoryConfigured: directory !== null,
          providerConfigured: configured,
          bucketsConfigured: configured,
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
    } else if (path === "/api/setup/complete") {
      body = { required: false };
    } else if (path === "/api/preferences/sources") {
      const preview = { paths: [], eligibleCount: 0, estimatedTokens: 0, partial: false };
      body = {
        workingDirectory: "/work",
        rules: {
          instructions: [],
          skills: [],
          instructionIncludes: [],
          skillIncludes: [],
          filenames: [],
        },
        instructions: preview,
        skills: preview,
        filenames: [],
      };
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
    } else if (path === "/api/profile-secrets") {
      body = { state: "available", message: null };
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

async function assertProgress(page: Page, current: number) {
  const progress = page.getByRole("progressbar", { name: "Setup progress" });
  await progress.waitFor();
  assert.equal(await progress.getAttribute("aria-valuemin"), "1");
  assert.equal(await progress.getAttribute("aria-valuemax"), "4");
  assert.equal(await progress.getAttribute("aria-valuenow"), String(current));
  assert.equal(await progress.getAttribute("aria-valuetext"), `Step ${current} of 4`);
  const footer = page.locator("dialog[open] .setup-actions, dialog[open] .folder-picker-actions");
  assert.equal(await footer.locator(".setup-progress-count").textContent(), `${current} of 4`);
  assert.equal(await page.locator(".setup-header .setup-progress").count(), 0);
  const segments = progress.locator(".setup-progress-segments > span");
  assert.equal(await segments.count(), 4);
  const progressBox = await progress.boundingBox();
  const footerBox = await footer.boundingBox();
  assert.ok(progressBox && footerBox);
  assert.ok(progressBox.x >= footerBox.x);
  assert.ok(progressBox.y >= footerBox.y);
  const segmentsBox = await progress.locator(".setup-progress-segments").boundingBox();
  assert.ok(segmentsBox && segmentsBox.width >= 72);
  for (let index = 0; index < 4; index++) {
    const segment = await segments.nth(index).boundingBox();
    assert.ok(
      segment && segment.width >= 10,
      `progress segment is too narrow: ${segment?.width}px`,
    );
  }
  assert.equal(
    await progress.locator(".setup-progress-segments").getAttribute("aria-hidden"),
    "true",
  );
  for (let index = 0; index < 4; index++) {
    assert.equal(
      (await segments.nth(index).getAttribute("class")) ?? "",
      index + 1 === current ? "current" : index + 1 < current ? "previous" : "",
    );
  }
}

async function directoryDialog(page: Page) {
  const dialog = page.getByRole("dialog", { name: "Default working directory" });
  await dialog.getByRole("treeitem", { name: "project", exact: true }).waitFor();
  assert.equal(await page.locator("dialog[open]").count(), 1);
  for (const name of ["Choose…", "Next", "Cancel"]) {
    assert.equal(await dialog.getByRole("button", { name, exact: true }).count(), 0);
  }
  return dialog;
}

void test("setup selects a folder inline, browsing without saving before advancing", async (t) => {
  const { page, reads, writes, setupReads } = await openSetup();
  t.after(() => page.close());
  await page.setViewportSize({ width: 320, height: 700 });
  const dialog = await directoryDialog(page);
  await assertProgress(page, 1);
  const pickerFooter = page.locator("dialog[open] .folder-picker-actions");
  const pickerProgress = await pickerFooter.locator(".setup-progress").boundingBox();
  const selectButton = await pickerFooter
    .getByRole("button", { name: "Select folder" })
    .boundingBox();
  assert.ok(pickerProgress && selectButton);
  assert.ok(
    Math.abs(pickerProgress.y - selectButton.y) <= 1,
    "directory progress and Select must share one row",
  );
  assert.ok(pickerProgress.x + pickerProgress.width <= selectButton.x);
  const path = dialog.getByRole("textbox", { name: "Folder path" });
  const work = dialog.getByRole("treeitem", { name: "work", exact: true });
  const project = dialog.getByRole("treeitem", { name: "project", exact: true });
  const src = dialog.getByRole("treeitem", { name: "src", exact: true });
  assert.equal(await work.evaluate((element) => element === document.activeElement), true);
  await page.keyboard.press("ArrowDown");
  assert.equal(await project.evaluate((element) => element === document.activeElement), true);
  await page.keyboard.press("Space");
  assert.equal(await path.inputValue(), "/work/project");
  assert.deepEqual(reads, ["/work"]);
  await page.keyboard.press("ArrowRight");
  await src.waitFor();
  await page.keyboard.press("ArrowRight");
  assert.equal(await src.evaluate((element) => element === document.activeElement), true);
  await page.keyboard.press("ArrowLeft");
  await page.keyboard.press("ArrowLeft");
  await src.waitFor({ state: "detached" });
  await project.locator(".file-tree-name").first().dblclick();
  await src.waitFor();
  assert.deepEqual(reads, ["/work", "/work/project", "/work/project"]);
  assert.deepEqual(writes, []);
  await dialog.getByRole("button", { name: "Select folder" }).click();
  await page.getByRole("dialog", { name: "Set up a provider" }).waitFor();
  await assertProgress(page, 2);
  const provider = page.getByRole("dialog", { name: "Set up a provider" });
  assert.equal(await provider.locator(".setup-header").count(), 0);
  await provider.getByText("How do you want to connect?").waitFor();
  assert.equal(
    await provider
      .locator(".provider-settings")
      .evaluate((element) => element.contains(document.activeElement)),
    true,
  );
  assert.deepEqual(writes, [{ workingDirectory: "/work/project" }]);
  assert.equal(setupReads(), 2);
  assert.equal(await page.locator("dialog[open]").count(), 1);
});

void test("setup preserves the listing and selection after a failed save and retries", async (t) => {
  const { page, writes, setupReads } = await openSetup("save");
  t.after(() => page.close());
  const dialog = await directoryDialog(page);
  const project = dialog.getByRole("treeitem", { name: "project", exact: true });
  await project.locator(".file-tree-name").click();
  await dialog.getByRole("button", { name: "Select folder" }).click();
  await dialog.getByRole("alert").waitFor();
  await assertProgress(page, 1);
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
  await dialog
    .getByRole("treeitem", { name: "project", exact: true })
    .locator(".file-tree-name")
    .click();
  const select = dialog.getByRole("button", { name: "Select folder" });
  await select.click();
  await dialog
    .getByRole("alert")
    .filter({ hasText: "Setup status could not be loaded." })
    .waitFor();
  await assertProgress(page, 1);
  await select.click();
  await page.getByRole("dialog", { name: "Set up a provider" }).waitFor();
  assert.deepEqual(writes, [{ workingDirectory: "/work/project" }]);
  assert.equal(setupReads(), 3);
});

void test("setup status failure before a known step has no progress", async (t) => {
  const { page } = await openSetup("initial");
  t.after(() => page.close());
  await page.getByRole("alert").waitFor();
  assert.equal(await page.getByRole("progressbar").count(), 0);
});

async function assertNavigationLayout(page: Page) {
  const footer = page.locator("dialog[open] .setup-actions");
  const progress = await footer.locator(".setup-progress").boundingBox();
  const navigation = footer.locator(".setup-navigation");
  const navigationBox = await navigation.boundingBox();
  const footerBox = await footer.boundingBox();
  assert.ok(progress && navigationBox && footerBox);
  assert.ok(navigationBox.x >= footerBox.x);
  assert.ok(navigationBox.x + navigationBox.width <= footerBox.x + footerBox.width);
  assert.ok(progress.x + progress.width <= footerBox.x + footerBox.width);
  assert.ok(
    progress.y + progress.height <= navigationBox.y + 1,
    "progress must sit above navigation at narrow widths",
  );
  const buttons = navigation.locator("button");
  for (let index = 0; index < (await buttons.count()); index++) {
    const box = await buttons.nth(index).boundingBox();
    assert.ok(box && box.width >= 72);
    assert.ok(
      box.x >= navigationBox.x && box.x + box.width <= navigationBox.x + navigationBox.width,
    );
    if (index > 0) {
      const previous = await buttons.nth(index - 1).boundingBox();
      assert.ok(previous && previous.x + previous.width <= box.x);
    }
  }
}

void test("setup sources progress and navigation fit narrow viewports", async (t) => {
  for (const width of [320, 360]) {
    const { page } = await openSetup(undefined, true);
    t.after(() => page.close());
    await page.setViewportSize({ width, height: 700 });
    const sources = page.getByRole("dialog", { name: "Sources" });
    await sources.waitFor();
    await assertProgress(page, 4);
    await assertNavigationLayout(page);
    await sources.getByRole("button", { name: "Back" }).click();
    await page.getByRole("dialog", { name: "Assign models" }).waitFor();
    await assertProgress(page, 3);
  }
});

void test("skipping sources completes setup", async (t) => {
  const { page } = await openSetup(undefined, true);
  t.after(() => page.close());
  const sources = page.getByRole("dialog", { name: "Sources" });
  await sources.getByRole("button", { name: "Skip" }).click();
  await sources.waitFor({ state: "detached" });
});
