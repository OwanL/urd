import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer, type ViteDevServer } from "vite";

let server: ViteDevServer;
let browser: Browser;

before(async () => {
  server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/folder-picker-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><meta name="viewport" content="width=device-width, initial-scale=1"><script type="module" src="/tests/browser/FolderPickerFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch();
});

after(async () => {
  await browser?.close();
  await server?.close();
});

const url = () => `${server.resolvedUrls!.local[0]}folder-picker-test`;
const work = "C:\\work";
const root = "C:\\";
const empty = { path: work, parentPath: root, directories: [], truncated: false };

void test("working directory reset is available in the picker and can recover from failure", async (t) => {
  const page = await browser.newPage({ viewport: { width: 720, height: 500 } });
  t.after(() => page.close());
  await page.route("**/api/files/directories**", (route) => route.fulfill({ json: empty }));
  await page.goto(url());
  const general = page.getByRole("region", { name: "General" });
  const edit = general.getByRole("button", { name: "Edit…" });
  assert.equal(await general.getByRole("button", { name: "Reset to root" }).count(), 0);
  await edit.click();
  const picker = page.getByRole("dialog", { name: "Default working directory" });
  const reset = picker.getByRole("button", { name: "Reset to root" });
  await picker.getByText("No subfolders.").waitFor();
  await reset.click();
  const resetting = picker.getByRole("button", { name: "Resetting…" });
  await resetting.waitFor();
  const save = picker.getByRole("button", { name: "Select folder" });
  await save.focus();
  await page.keyboard.press("Tab");
  assert.equal(await picker.evaluate((element) => element.contains(document.activeElement)), true);
  await resetting.focus();
  await picker.getByRole("alert").filter({ hasText: "Save failed." }).waitFor();
  assert.equal(await reset.evaluate((element) => element === document.activeElement), true);
  await reset.click();
  await picker.waitFor({ state: "detached" });
  const choose = general.getByRole("button", { name: "Choose…" });
  assert.equal(await choose.evaluate((element) => element === document.activeElement), true);
  assert.equal(await page.getByLabel("Save attempts").textContent(), "2");
  await choose.click();
  assert.equal(await picker.getByRole("button", { name: "Reset to root" }).count(), 0);
  await picker.getByRole("button", { name: "Cancel" }).click();
});

void test("settings and chat pickers trap Tab and return focus on Escape or Cancel", async (t) => {
  const page = await browser.newPage({ viewport: { width: 320, height: 400 } });
  t.after(() => page.close());
  let releaseRead!: () => void;
  const readBlocked = new Promise<void>((resolve) => (releaseRead = resolve));
  await page.route("**/api/files/directories**", async (route) => {
    await readBlocked;
    await route.fulfill({ json: empty });
  });
  await page.goto(url());
  const general = page.getByRole("region", { name: "General" });
  const settingsTrigger = general.getByRole("button", { name: "Edit…" });
  const chatTrigger = page.getByRole("button", { name: "Edit chat directory" });
  await settingsTrigger.click();
  const settings = page.getByRole("dialog", { name: "Default working directory" });
  await settings.getByRole("status").waitFor();
  await page.keyboard.press("Shift+Tab");
  assert.equal(
    await settings
      .getByRole("button", { name: "Select folder" })
      .evaluate((el) => el === document.activeElement),
    true,
  );
  releaseRead();
  await settings.getByText("No subfolders.").waitFor();
  await settings.getByRole("button", { name: "Cancel" }).click();
  assert.equal(await settingsTrigger.evaluate((el) => el === document.activeElement), true);

  for (const [trigger, title] of [
    [settingsTrigger, "Default working directory"],
    [chatTrigger, "Chat working directory"],
  ] as const) {
    await trigger.click();
    const picker = page.getByRole("dialog", { name: title });
    await picker.getByText("No subfolders.").waitFor();
    const selected = picker.getByRole("treeitem", { name: "work" });
    assert.equal(await selected.evaluate((el) => el === document.activeElement), true);
    const first = picker.getByRole("textbox", { name: "Folder path" });
    const last = picker.getByRole("button", { name: "Select folder" });
    await last.focus();
    await page.keyboard.press("Tab");
    assert.equal(await first.evaluate((el) => el === document.activeElement), true);
    await page.keyboard.press("Shift+Tab");
    assert.equal(await last.evaluate((el) => el === document.activeElement), true);
    await page.keyboard.press("ArrowRight");
    assert.equal(await general.getByLabel("Compaction").inputValue(), "5");
    await page.keyboard.press("Escape");
    await picker.waitFor({ state: "detached" });
    assert.equal(await trigger.evaluate((el) => el === document.activeElement), true);
  }
});

void test("folder reads stay branch-local, can retry, and reveal truncated entries by filter or path", async (t) => {
  const page = await browser.newPage({ viewport: { width: 420, height: 400 } });
  t.after(() => page.close());
  const archive = `${work}\\archive`;
  const share = "\\\\host\\share\\";
  const missing = `${work}\\missing`;
  const reads: string[] = [];
  let releaseRead!: () => void;
  const heldRead = new Promise<void>((resolve) => (releaseRead = resolve));
  t.after(releaseRead);
  await page.route("**/api/files/directories**", async (route) => {
    const query = new URL(route.request().url()).searchParams;
    const path = query.get("path");
    const filter = query.get("filter");
    reads.push(`${path ?? "locations"}${filter ? `?${filter}` : ""}`);
    if (path === work) {
      await route.fulfill({
        json: { ...empty, directories: [{ path: archive, name: "archive" }] },
      });
    } else if (path === archive && reads.filter((item) => item === archive).length === 1) {
      await heldRead;
      await route.fulfill({ json: empty }).catch(() => {});
    } else if (path === archive && reads.filter((item) => item === archive).length === 2) {
      await route.fulfill({ status: 403, json: { error: "Access denied." } });
    } else if (path === archive) {
      const name = filter ? "omitted" : "listed";
      await route.fulfill({
        json: {
          path,
          parentPath: work,
          directories: [{ name, path: `${path}\\${name}` }],
          truncated: !filter,
        },
      });
    } else if (path === missing) {
      await route.fulfill({ status: 404, json: { error: "Directory was not found." } });
    } else {
      await route.fulfill({
        json: {
          path,
          parentPath: null,
          directories: path === null ? [{ name: root, path: root }] : [],
          truncated: false,
        },
      });
    }
  });
  await page.goto(url());
  await page.getByRole("button", { name: "Edit chat directory" }).click();
  const picker = page.getByRole("dialog", { name: "Chat working directory" });
  const branch = picker.getByRole("treeitem", { name: "archive" });
  await branch.waitFor();
  assert.deepEqual(reads, [work]);
  assert.equal(await picker.getByText("More folders · Filter").count(), 0);
  const requestStarted = page.waitForRequest(
    (request) => new URL(request.url()).searchParams.get("path") === archive,
  );
  await branch.getByRole("button", { name: "Expand archive" }).click();
  await requestStarted;
  await branch.getByRole("status").getByText("Loading folders…").waitFor();
  const requestCanceled = page.waitForEvent(
    "requestfailed",
    (request) => new URL(request.url()).searchParams.get("path") === archive,
  );
  await branch.getByRole("button", { name: "Collapse archive" }).click();
  await requestCanceled;
  releaseRead();
  await branch.getByRole("button", { name: "Expand archive" }).click();
  await branch.getByRole("alert").getByText("Access denied.").waitFor();
  await branch.getByRole("button", { name: "Retry" }).click();
  assert.equal(await branch.evaluate((el) => el === document.activeElement), true);
  await branch.getByText("More folders · Filter").click();
  const filter = branch.getByRole("searchbox", { name: `Filter folders in ${archive}` });
  await filter.fill("omit");
  await filter.press("Enter");
  await branch.getByRole("treeitem", { name: "omitted" }).waitFor();
  assert.deepEqual(reads, [work, archive, archive, archive, `${archive}?omit`]);

  const path = picker.getByRole("textbox", { name: "Folder path" });
  await path.fill(missing);
  await path.press("Enter");
  await picker.getByRole("alert").getByText("Directory was not found.").waitFor();
  await picker
    .getByRole("treeitem", { name: "work", exact: true })
    .locator(".file-tree-name")
    .first()
    .click();
  assert.equal(await path.inputValue(), work);
  assert.equal(await picker.getByRole("alert").count(), 0);

  await path.fill(share);
  await path.press("Enter");
  const selected = picker.getByRole("treeitem", { name: "\\\\host\\share", exact: true });
  await selected.waitFor();
  assert.equal(await selected.getAttribute("aria-selected"), "true");
  assert.equal(await path.inputValue(), share);
  await picker.getByRole("button", { name: "Drive locations" }).click();
  await picker.getByRole("treeitem", { name: root, exact: true }).waitFor();
  assert.equal(
    await picker.getByRole("button", { name: "Select folder" }).getAttribute("aria-disabled"),
    "true",
  );
});
