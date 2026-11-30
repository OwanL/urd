import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

declare global {
  interface Window {
    positionFixture: {
      requests: { fraction: number; aborted: boolean; resolve: () => void }[];
      published: number[];
      seek: (fraction: number, covered: boolean) => void;
    };
  }
}

void test(
  "continuous seeks make progress without cancelling a delayed read and settle on the latest target",
  { timeout: 15000 },
  async (t) => {
    const server = await createServer({
      configFile: false,
      optimizeDeps: { noDiscovery: true },
      server: { port: 0 },
      appType: "custom",
    });
    t.after(() => server.close());
    server.middlewares.use((request, response, next) => {
      if (request.url !== "/position-window-test") return next();
      response.setHeader("Content-Type", "text/html");
      response.end(
        '<!doctype html><script type="module" src="/tests/browser/PositionWindowFixture.tsx"></script>',
      );
    });
    await server.listen();
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await browser.newPage();
    await page.goto(`${server.resolvedUrls!.local[0]}position-window-test`);
    await page.waitForFunction(() => window.positionFixture?.requests.length === 1);
    await page.evaluate(() => window.positionFixture.requests[0]!.resolve());
    await page.waitForFunction(() => window.positionFixture.published.length === 1);

    const immediate = await page.evaluate(() => {
      window.positionFixture.seek(0.05, false);
      return window.positionFixture.requests.length;
    });
    assert.equal(immediate, 2, "an uncovered seek starts without a debounce delay");

    // Updates continue longer than the scheduler interval; a trailing-only debounce starves.
    await page.evaluate(async () => {
      for (let i = 2; i <= 8; i++) {
        window.positionFixture.seek(i / 20, false);
        await new Promise((resolve) => setTimeout(resolve, 30));
      }
    });
    const during = await page.evaluate(() => ({
      requests: window.positionFixture.requests.map(({ fraction, aborted }) => ({
        fraction,
        aborted,
      })),
      published: [...window.positionFixture.published],
    }));
    assert.equal(
      during.requests.length,
      2,
      "one seek starts while scrolling, with no concurrent reads",
    );
    assert.equal(
      during.requests[1]!.aborted,
      false,
      "scrolling does not abort the in-flight request",
    );
    assert.deepEqual(during.published, [1]);

    // Even a covered update supersedes the delayed target while it is in flight.
    await page.evaluate(() => {
      window.positionFixture.seek(0.45, true);
      window.positionFixture.requests[1]!.resolve();
    });
    await page.waitForFunction(() => window.positionFixture.requests.length === 3);
    assert.deepEqual(
      await page.evaluate(() => window.positionFixture.published),
      [1],
      "stale window is not published",
    );
    assert.equal(await page.evaluate(() => window.positionFixture.requests[2]!.fraction), 0.45);
    await page.evaluate(() => window.positionFixture.requests[2]!.resolve());
    await page.waitForFunction(() => window.positionFixture.published.includes(0.45));
    assert.deepEqual(await page.evaluate(() => window.positionFixture.published), [1, 0.45]);
  },
);
