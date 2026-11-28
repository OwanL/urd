import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer } from "vite";

void test("a compaction drag previews values but commits only on release", async (t) => {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  let browser: Browser | undefined;
  t.after(async () => {
    await browser?.close();
    await server.close();
  });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/compaction-slider-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/CompactionSliderFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch();
  const page = await browser.newPage({ viewport: { width: 720, height: 500 } });
  await page.goto(`${server.resolvedUrls!.local[0]}compaction-slider-test`);
  const slider = page.getByRole("slider", { name: "Compaction trigger" });
  await slider.waitFor();
  const commits = page.getByRole("status", { name: "Committed values" });
  const bounds = await slider.boundingBox();
  assert.ok(bounds);
  const y = bounds.y + bounds.height / 2;
  await page.mouse.move(bounds.x + bounds.width * 0.42, y);
  await page.mouse.down();
  await page.mouse.move(bounds.x + bounds.width * 0.75, y, { steps: 6 });
  const value = Number(await slider.inputValue());
  assert.ok(value > 200_000 && value < 300_000);
  assert.equal(await commits.textContent(), "");
  await page.mouse.up();
  await commits.filter({ hasText: String(value) }).waitFor();
  assert.equal(await commits.textContent(), String(value));

  await slider.press("ArrowLeft");
  const expected = `${value},${value - 5_000}`;
  await commits.filter({ hasText: expected }).waitFor();
  assert.equal(await commits.textContent(), expected);
});
