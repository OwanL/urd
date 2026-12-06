import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer } from "vite";

void test("working directory reset is available in the picker and can recover from failure", async (t) => {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  let browser: Browser | undefined;
  t.after(async () => {
    await browser?.close();
    await server.close();
  });
  server.middlewares.use((request, response, next) => {
    if (request.url?.startsWith("/api/files/directories")) {
      response.setHeader("Content-Type", "application/json");
      response.end(
        JSON.stringify({ path: "C:\\work", parentPath: "C:\\", directories: [], truncated: false }),
      );
      return;
    }
    if (request.url !== "/folder-picker-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/FolderPickerFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch();
  const page = await browser.newPage({ viewport: { width: 720, height: 500 } });
  await page.goto(`${server.resolvedUrls!.local[0]}folder-picker-test`);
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
  await page
    .getByRole("region", { name: "Setup" })
    .getByRole("button", { name: "Choose…" })
    .click();
  assert.equal(await picker.getByRole("button", { name: "Reset to root" }).count(), 0);
});

void test("folder pickers contain keyboard focus and dismiss predictably", async (t) => {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  let browser: Browser | undefined;
  t.after(async () => {
    await browser?.close();
    await server.close();
  });
  server.middlewares.use((request, response, next) => {
    if (request.url?.startsWith("/api/files/directories")) {
      response.setHeader("Content-Type", "application/json");
      response.end(
        JSON.stringify({ path: "C:\\work", parentPath: "C:\\", directories: [], truncated: false }),
      );
      return;
    }
    if (request.url !== "/folder-picker-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/FolderPickerFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch();
  const page = await browser.newPage({ viewport: { width: 480, height: 500 } });
  await page.goto(`${server.resolvedUrls!.local[0]}folder-picker-test`);
  const general = page.getByRole("region", { name: "General" });
  const settingsTrigger = general.getByRole("button", { name: "Edit…" });
  const setupTrigger = page
    .getByRole("region", { name: "Setup" })
    .getByRole("button", { name: "Choose…" });
  const chatTrigger = page.getByRole("button", { name: "Edit chat directory" });

  let releaseRead = () => {};
  const readBlocked = new Promise<void>((resolve) => {
    releaseRead = resolve;
  });
  await page.route(
    "**/api/files/directories**",
    async (route) => {
      await readBlocked;
      await route.continue();
    },
    { times: 1 },
  );
  await settingsTrigger.click();
  const loadingPicker = page.getByRole("dialog", { name: "Default working directory" });
  await loadingPicker.getByRole("status").waitFor();
  await page.keyboard.press("Shift+Tab");
  assert.equal(
    await loadingPicker
      .getByRole("button", { name: "Select folder" })
      .evaluate((element) => element === document.activeElement),
    true,
  );
  await page.keyboard.press("Tab");
  assert.equal(
    await loadingPicker
      .getByRole("button", { name: "Reset to root" })
      .evaluate((element) => element === document.activeElement),
    true,
  );
  releaseRead();
  await loadingPicker.getByText("No subfolders.").waitFor();
  await page.keyboard.press("Escape");
  await loadingPicker.waitFor({ state: "detached" });
  assert.equal(
    await settingsTrigger.evaluate((element) => element === document.activeElement),
    true,
  );

  for (const [trigger, title] of [
    [settingsTrigger, "Default working directory"],
    [setupTrigger, "Default working directory"],
    [chatTrigger, "Chat working directory"],
  ] as const) {
    await trigger.click();
    const picker = page.getByRole("dialog", { name: title });
    await picker.getByText("No subfolders.").waitFor();
    const first = picker.getByRole("button", { name: "Parent folder" });
    const last = picker.getByRole("button", { name: "Select folder" });
    await last.focus();
    await page.keyboard.press("Tab");
    assert.equal(await picker.count(), 1, "Tab must not dismiss the picker");
    assert.equal(await first.evaluate((element) => element === document.activeElement), true);
    await page.keyboard.press("Shift+Tab");
    assert.equal(await last.evaluate((element) => element === document.activeElement), true);
    await page.keyboard.press("ArrowRight");
    assert.equal(await general.getByLabel("Compaction").inputValue(), "5");
    await page.keyboard.press("Escape");
    await picker.waitFor({ state: "detached" });
    assert.equal(await trigger.evaluate((element) => element === document.activeElement), true);
  }
  await settingsTrigger.click();
  const picker = page.getByRole("dialog", { name: "Default working directory" });
  await picker.getByText("No subfolders.").waitFor();
  let releaseParentRead!: () => void;
  const parentRead = new Promise<void>((resolve) => (releaseParentRead = resolve));
  t.after(releaseParentRead);
  await page.route(
    "**/api/files/directories**",
    async (route) => {
      await parentRead;
      await route.continue().catch(() => {});
    },
    { times: 1 },
  );
  await picker.getByRole("button", { name: "Parent folder" }).click();
  await picker.getByRole("status").waitFor();
  await page.waitForFunction(() => document.activeElement === document.body);
  await page.keyboard.press("Shift+Tab");
  assert.equal(await picker.count(), 1, "Shift+Tab during a read must not dismiss the picker");
  assert.equal(
    await picker.evaluate((element) => element.contains(document.activeElement)),
    true,
    "focus must remain inside after the focused Parent button is disabled",
  );
  releaseParentRead();
  await page.mouse.click(479, 1);
  await picker.waitFor({ state: "detached" });
  assert.equal(
    await settingsTrigger.evaluate((element) => element === document.activeElement),
    false,
  );
});
