import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("closing a chat hides its tab and moves focus before the server responds", async (t) => {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/optimistic-close-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/OptimisticCloseFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  await page.goto(`${server.resolvedUrls!.local[0]}optimistic-close-test`);

  const first = page.getByRole("tab", { name: "First chat" });
  const second = page.getByRole("tab", { name: "Second chat" });
  const close = page.getByRole("button", { name: "Close First chat" });
  const draft = page.getByRole("textbox", { name: "Message" });
  await first.click();
  await draft.fill("Keep this draft if the close fails");
  await first.focus();
  await close.waitFor();
  const firstTabId = await first.getAttribute("id");
  assert.ok(firstTabId);
  await page.keyboard.press("Delete");
  await page.waitForFunction(() => window.optimisticClose.closePending);
  await first.waitFor({ state: "detached" });
  const secondId = await second.getAttribute("id");
  await page.waitForFunction((id) => document.activeElement?.id === id, secondId);
  assert.equal(await second.getAttribute("aria-selected"), "true");

  await draft.fill("Keep working in the next chat");
  await page.evaluate(() => window.optimisticClose.settleClose(409));
  await first.waitFor();
  assert.equal(await second.getAttribute("aria-selected"), "true");
  assert.equal(await draft.evaluate((element) => element === document.activeElement), true);
  assert.equal(await draft.inputValue(), "Keep working in the next chat");
  await first.click();
  assert.equal(await draft.inputValue(), "Keep this draft if the close fails");

  await first.hover();
  await close.click();
  await page.waitForFunction(() => window.optimisticClose.closePending);
  await first.waitFor({ state: "detached" });
  await page.evaluate(() => window.optimisticClose.settleClose(204));
  await page.waitForFunction(
    (id) => !sessionStorage.getItem("urd.workspace.v1")?.includes(id),
    firstTabId.slice("tab-".length),
  );
  assert.equal(await first.count(), 0);
});
