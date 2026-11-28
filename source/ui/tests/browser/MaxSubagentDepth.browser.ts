import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer } from "vite";

void test("depth commits on Enter or blur, and protects invalid and stale edits", async (t) => {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  let browser: Browser | undefined;
  t.after(async () => {
    await browser?.close();
    await server.close();
  });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/depth-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/MaxSubagentDepthFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch();
  const page = await browser.newPage();
  await page.goto(`${server.resolvedUrls!.local[0]}depth-test`);
  const input = page.getByRole("textbox", { name: "Max subagent depth" });
  const commits = page.getByLabel("Committed values");
  await input.waitFor();
  assert.equal(await page.getByRole("button", { name: "Save", exact: true }).count(), 0);
  assert.match((await input.getAttribute("aria-description")) ?? "", /0 disables delegation/);
  await input.fill("0");
  await input.press("Enter");
  await page.locator("form[aria-busy=true]").waitFor();
  assert.equal(await input.evaluate((field) => document.activeElement === field), true);
  await input.blur();
  await page.locator("form[aria-busy=false]").waitFor();
  assert.equal(await commits.textContent(), "0");
  assert.equal(await input.inputValue(), "0");
  await input.fill("4");
  await input.blur();
  await page.locator("form[aria-busy=false]").waitFor();
  assert.equal(await commits.textContent(), "0,4");
  await input.fill("-1");
  await input.press("Enter");
  assert.match((await page.getByRole("alert").textContent()) ?? "", /whole number/);
  await input.press("Escape");
  await input.blur();
  assert.equal(await input.inputValue(), "4");
  assert.equal(await commits.textContent(), "0,4");
  await page.getByRole("button", { name: "External change" }).click();
  assert.equal(await input.inputValue(), "9");
  await input.fill("6");
  await input.press("Enter");
  await page.locator("form[aria-busy=false]").waitFor();
  await input.fill("7");
  await page
    .getByRole("button", { name: "External change" })
    .evaluate((button) => (button as HTMLButtonElement).click());
  await page.getByText("Saved depth changed.", { exact: false }).waitFor();
  await input.press("Enter");
  assert.equal(await commits.textContent(), "0,4,6");
  assert.equal(await input.inputValue(), "7");
  await page.getByRole("button", { name: "Use saved value" }).click();
  assert.equal(await input.inputValue(), "9");
  await page.getByRole("button", { name: "Toggle failure" }).click();
  await input.fill("2");
  await input.press("Enter");
  await page.getByText("Save failed.").waitFor();
  assert.equal(await input.inputValue(), "2");
});
