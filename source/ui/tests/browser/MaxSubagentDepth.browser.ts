import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer } from "vite";

void test("max subagent depth autosaves native slider positions", async (t) => {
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
  const slider = page.getByRole("slider", { name: "Max subagent depth" });
  const saved = page.getByRole("status", { name: "Saved value" });
  const commits = page.getByRole("status", { name: "Committed values" });
  await slider.waitFor();
  assert.equal(await slider.inputValue(), "8");
  assert.equal(await slider.getAttribute("aria-valuetext"), "12");
  assert.equal(await saved.textContent(), "12");
  assert.match((await slider.getAttribute("aria-description")) ?? "", /main agent is not counted/i);

  await slider.press("ArrowLeft");
  await page.waitForFunction(
    () => document.querySelector('[aria-label="Saved value"]')?.textContent === "7",
  );
  assert.equal(await slider.inputValue(), "7");
  assert.equal(await slider.getAttribute("aria-valuetext"), "7");
  assert.equal(await commits.textContent(), "7");

  await slider.press("End");
  await page.waitForFunction(
    () => document.querySelector('[aria-label="Saved value"]')?.textContent === "2147483647",
  );
  assert.equal(await slider.inputValue(), "9");
  assert.equal(await slider.getAttribute("aria-valuetext"), "Unlimited");
  assert.equal(await commits.textContent(), "7,2147483647");

  await slider.press("Home");
  await page.waitForFunction(
    () => document.querySelector('[aria-label="Saved value"]')?.textContent === "0",
  );
  assert.equal(await slider.inputValue(), "0");
  assert.equal(await slider.getAttribute("aria-valuetext"), "Off");
  assert.equal(await commits.textContent(), "7,2147483647,0");

  await page.getByRole("button", { name: "Toggle failure" }).click();
  await slider.press("ArrowRight");
  await page.getByText("Save failed.", { exact: true }).waitFor();
  assert.equal(await saved.textContent(), "0");
  assert.equal(await slider.inputValue(), "0");
  assert.equal(await slider.getAttribute("aria-valuetext"), "Off");
  assert.equal(await commits.textContent(), "7,2147483647,0,1");
});
