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
  await picker.getByRole("button", { name: "Resetting…" }).waitFor();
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
