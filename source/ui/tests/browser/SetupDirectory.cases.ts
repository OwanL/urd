import assert from "node:assert/strict";
import { test, type TestContext } from "node:test";
import type { Page } from "playwright";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("SetupDirectoryFixture");

async function openSetup(t: TestContext, failure?: "save" | "check", configured = false) {
  const page = await fixture.newPage(t, { viewport: { width: 720, height: 700 } });
  let directory: string | null = configured ? "/work" : null;
  let setupReads = 0;
  let externallyCompleted = false;
  const writes: unknown[] = [];
  const reads: (string | null)[] = [];
  const preferences = () => ({
    workingDirectory: directory,
    savedWorkingDirectory: directory,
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
      if (failure === "check" && setupReads === 2) {
        status = 500;
        body = { error: "Setup check failed" };
      } else {
        body = {
          required: !externallyCompleted,
          workingDirectoryConfigured: directory !== null,
          providerConfigured: configured,
          bucketsConfigured: configured,
        };
      }
    } else if (path === "/api/preferences/working-directory") {
      const write = request.postDataJSON() as {
        workingDirectory: string;
        expected: string | null;
      };
      writes.push(write);
      if (write.expected !== directory) {
        status = 409;
        body = { error: "Working directory changed elsewhere." };
      } else if (failure === "save" && writes.length === 1) {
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
  await page.goto(await fixture.url());
  return {
    page,
    writes,
    reads,
    setupReads: () => setupReads,
    completeSetupExternally: () => {
      externallyCompleted = true;
    },
    changeDirectoryExternally: (path: string) => {
      directory = path;
    },
  };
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

void test("setup closes after another client completes the profile", async (t) => {
  const { page, setupReads, completeSetupExternally } = await openSetup(t);
  const dialog = await directoryDialog(page);
  completeSetupExternally();
  await page.evaluate(() => window.dispatchEvent(new Event("test-profile-configuration-changed")));

  await dialog.waitFor({ state: "detached" });
  assert.equal(setupReads(), 2);
});

void test("setup keeps a folder draft's original expected path across CLI refresh", async (t) => {
  const { page, writes, changeDirectoryExternally } = await openSetup(t);
  const dialog = await directoryDialog(page);
  const project = dialog.getByRole("treeitem", { name: "project", exact: true });
  await project.locator(".file-tree-name").click();
  const preferencesRead = page.waitForResponse((response) => {
    const request = response.request();
    return (
      new URL(response.url()).pathname === "/api/preferences" &&
      request.method() === "GET" &&
      response.status() === 200
    );
  });
  changeDirectoryExternally("/cli");
  await page.evaluate(() => window.dispatchEvent(new Event("test-profile-configuration-changed")));
  await preferencesRead;
  await page.waitForFunction(
    () => document.querySelector(".folder-picker-save")?.getAttribute("aria-disabled") === "false",
  );
  await dialog.getByRole("button", { name: "Select folder" }).click();
  await dialog
    .getByRole("alert")
    .filter({ hasText: "Working directory changed elsewhere" })
    .waitFor();
  assert.equal(
    await dialog.getByRole("textbox", { name: "Folder path" }).inputValue(),
    "/work/project",
  );
  await dialog.getByText("Current saved directory: /cli").waitFor();
  assert.deepEqual(writes, [{ workingDirectory: "/work/project", expected: null }]);
  await dialog.getByRole("button", { name: "Review current setting" }).click();
  await dialog.getByRole("button", { name: "Select folder" }).click();
  await page.getByRole("dialog", { name: "Set up a provider" }).waitFor();
  assert.deepEqual(writes, [
    { workingDirectory: "/work/project", expected: null },
    { workingDirectory: "/work/project", expected: "/cli" },
  ]);
});

void test("setup selects a folder inline, browsing without saving before advancing", async (t) => {
  const { page, reads, writes, setupReads } = await openSetup(t);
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
  assert.deepEqual(writes, [{ workingDirectory: "/work/project", expected: null }]);
  assert.equal(setupReads(), 2);
  assert.equal(await page.locator("dialog[open]").count(), 1);
});

void test("setup preserves the listing and selection after a failed save and retries", async (t) => {
  const { page, writes, setupReads } = await openSetup(t, "save");
  const dialog = await directoryDialog(page);
  const project = dialog.getByRole("treeitem", { name: "project", exact: true });
  await project.locator(".file-tree-name").click();
  await dialog.getByRole("button", { name: "Select folder" }).click();
  await dialog.getByRole("alert").waitFor();
  await assertProgress(page, 1);
  assert.equal(await project.getAttribute("aria-selected"), "true");
  assert.equal(setupReads(), 1);
  assert.deepEqual(writes, [{ workingDirectory: "/work/project", expected: null }]);
  await dialog.getByRole("button", { name: "Select folder" }).click();
  await page.getByRole("dialog", { name: "Set up a provider" }).waitFor();
  assert.deepEqual(writes, [
    { workingDirectory: "/work/project", expected: null },
    { workingDirectory: "/work/project", expected: null },
  ]);
  assert.equal(setupReads(), 2);
});

void test("setup retries its status check without resaving the confirmed folder", async (t) => {
  const { page, writes, setupReads } = await openSetup(t, "check");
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
  assert.deepEqual(writes, [{ workingDirectory: "/work/project", expected: null }]);
  assert.equal(setupReads(), 3);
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
  const { page } = await openSetup(t, undefined, true);
  await page.setViewportSize({ width: 320, height: 700 });
  const sources = page.getByRole("dialog", { name: "Sources" });
  await sources.waitFor();
  await assertProgress(page, 4);
  await assertNavigationLayout(page);
  await sources.getByRole("button", { name: "Back" }).click();
  await page.getByRole("dialog", { name: "Assign models" }).waitFor();
  await assertProgress(page, 3);
});
