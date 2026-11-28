import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Page } from "playwright";
import { createServer } from "vite";

async function positionPrompt(page: Page, edge: "bottom" | "top", distance: number) {
  return page.evaluate(
    ({ edge, distance }) => {
      const port = document.querySelector<HTMLElement>("[data-scrollport]")!;
      const prompt = document.querySelector<HTMLElement>("[data-prompt]")!;
      const portRect = port.getBoundingClientRect();
      const promptRect = prompt.getBoundingClientRect();
      const delta =
        edge === "bottom"
          ? promptRect.top - portRect.bottom - distance
          : promptRect.bottom - portRect.top + distance;
      port.scrollTop += delta;
      const after = prompt.getBoundingClientRect();
      return edge === "bottom" ? after.top - portRect.bottom : portRect.top - after.bottom;
    },
    { edge, distance },
  );
}

void test(
  "user prompt loads and remains within the bounded viewport buffer",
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
      if (request.url !== "/transcript-visibility-test") return next();
      response.setHeader("Content-Type", "text/html");
      response.end(
        '<!doctype html><script type="module" src="/tests/browser/TranscriptVisibilityFixture.tsx"></script>',
      );
    });
    await server.listen();
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await browser.newPage({ viewport: { width: 800, height: 600 } });
    await page.goto(`${server.resolvedUrls!.local[0]}transcript-visibility-test`);
    await page.locator("[data-prompt]").waitFor();

    const bottomDistance = await positionPrompt(page, "bottom", 40);
    assert.ok(Math.abs(bottomDistance - 40) < 1, `bottom distance: ${bottomDistance}`);
    const prompt = page.getByText("Example user prompt");
    await prompt.waitFor({ state: "attached", timeout: 3000 });
    assert.equal(await page.locator("body").getAttribute("data-opens"), "1");

    assert.ok(Math.abs((await positionPrompt(page, "top", 40)) - 40) < 1);
    // Wait for intersection delivery and the scheduled refresh after crossing the edge.
    await page.evaluate(
      () =>
        new Promise<void>((resolve) => {
          const port = document.querySelector<HTMLElement>("[data-scrollport]")!;
          const prompt = document.querySelector<HTMLElement>("[data-prompt]")!;
          const observer = new IntersectionObserver(
            () => {
              observer.disconnect();
              requestAnimationFrame(() => requestAnimationFrame(() => resolve()));
            },
            { root: port },
          );
          observer.observe(prompt);
        }),
    );
    assert.equal(await page.locator("body").getAttribute("data-disposals"), null);
    assert.equal(await prompt.count(), 1);

    assert.ok(Math.abs((await positionPrompt(page, "top", 200)) - 200) < 1);
    await page.waitForFunction(() => document.body.dataset.disposals === "1", undefined, {
      timeout: 3000,
    });
    await prompt.waitFor({ state: "detached", timeout: 3000 });

    assert.ok(Math.abs((await positionPrompt(page, "top", 40)) - 40) < 1);
    await prompt.waitFor({ state: "attached", timeout: 3000 });
    assert.equal(await page.locator("body").getAttribute("data-opens"), "2");
  },
);
