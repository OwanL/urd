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

async function settleLayout(page: Page) {
  await page.evaluate(
    () =>
      new Promise<void>((resolve) => {
        requestAnimationFrame(() =>
          requestAnimationFrame(() => requestAnimationFrame(() => resolve())),
        );
      }),
  );
}

void test(
  "prompt and user image warm ahead, survive short reversals and panel suspension",
  { timeout: 15000 },
  async (t) => {
    const server = await createServer({
      configFile: false,
      optimizeDeps: { noDiscovery: true },
      server: { port: 0 },
      appType: "custom",
    });
    t.after(() => server.close());
    let imageRequests = 0;
    server.middlewares.use((request, response, next) => {
      if (request.url === "/api/sessions/session/user-images/image") {
        imageRequests++;
        response.setHeader("Content-Type", "image/svg+xml");
        response.end('<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24"/>');
        return;
      }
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

    const bottomDistance = await positionPrompt(page, "bottom", 220);
    assert.ok(Math.abs(bottomDistance - 220) < 1, `bottom distance: ${bottomDistance}`);
    const prompt = page.getByText("Example user prompt");
    const image = page.getByRole("img", { name: "Attached image" });
    await prompt.waitFor({ state: "attached", timeout: 3000 });
    await image.waitFor({ state: "attached", timeout: 3000 });
    const originalImage = await image.getAttribute("src");
    assert.equal(await page.locator("body").getAttribute("data-opens"), "1");
    assert.equal(imageRequests, 1);

    assert.ok(Math.abs((await positionPrompt(page, "top", 210)) - 210) < 1);
    // Cross the former unload threshold before returning.
    await settleLayout(page);
    assert.equal(await page.locator("body").getAttribute("data-disposals"), null);
    assert.equal(await prompt.count(), 1);
    assert.equal(await image.getAttribute("src"), originalImage);

    await positionPrompt(page, "top", -80);
    assert.equal(await prompt.count(), 1);
    assert.equal(await image.getAttribute("src"), originalImage);
    assert.equal(imageRequests, 1);

    const port = page.locator("[data-scrollport]");
    const savedTop = await port.evaluate((node) => node.scrollTop);
    await page.getByRole("button", { name: "Hide transcript" }).click();
    await page.locator("[data-scrollport]").waitFor({ state: "hidden" });
    await settleLayout(page);
    // The enclosing tab can regain its layout box before the transcript resumes.
    // Its temporary scroll origin must not evict rows at the saved position.
    await port.evaluate((node: HTMLElement) => {
      node.hidden = false;
      node.scrollTop = 0;
    });
    await settleLayout(page);
    await page.getByRole("button", { name: "Show transcript" }).evaluate((button, top) => {
      document.querySelector<HTMLElement>("[data-scrollport]")!.scrollTop = top;
      (button as HTMLButtonElement).click();
    }, savedTop);
    await page.locator("[data-scrollport]").waitFor({ state: "visible" });
    await settleLayout(page);
    assert.equal(await page.locator("body").getAttribute("data-opens"), "1");
    assert.equal(await page.locator("body").getAttribute("data-disposals"), null);
    assert.equal(await image.getAttribute("src"), originalImage);
    assert.equal(imageRequests, 1);

    await page.locator("[data-prompt]").evaluate((node) => {
      const range = document.createRange();
      range.selectNodeContents(node);
      document.getSelection()!.removeAllRanges();
      document.getSelection()!.addRange(range);
    });
    assert.ok(Math.abs((await positionPrompt(page, "top", 500)) - 500) < 1);
    await settleLayout(page);
    assert.equal(await prompt.count(), 1);
    assert.equal(await image.getAttribute("src"), originalImage);
    await page.evaluate(() => document.getSelection()!.removeAllRanges());
    await page.waitForFunction(() => document.body.dataset.disposals === "1", undefined, {
      timeout: 3000,
    });
    await prompt.waitFor({ state: "detached", timeout: 3000 });
    await image.waitFor({ state: "detached", timeout: 3000 });

    assert.ok(Math.abs((await positionPrompt(page, "top", 40)) - 40) < 1);
    await prompt.waitFor({ state: "attached", timeout: 3000 });
    await image.waitFor({ state: "attached", timeout: 3000 });
    assert.equal(await page.locator("body").getAttribute("data-opens"), "2");
    assert.equal(imageRequests, 2);

    await t.test(
      "long code window loads an approaching gap without moving its visible anchor",
      async () => {
        const longPage = await browser.newPage({ viewport: { width: 800, height: 600 } });
        await longPage.goto(
          `${server.resolvedUrls!.local[0]}transcript-visibility-test#long-reply`,
        );
        await longPage.locator("[data-prompt]").waitFor();
        await positionPrompt(longPage, "bottom", 40);
        await longPage.locator('[data-piece="319"]').waitFor({ state: "attached" });
        await longPage.locator('[data-piece="319"]').evaluate((node) => {
          const port = document.querySelector<HTMLElement>("[data-scrollport]")!;
          port.scrollTop +=
            node.getBoundingClientRect().bottom - port.getBoundingClientRect().bottom;
        });
        await settleLayout(longPage);
        assert.equal(await longPage.locator('[data-piece="219"]').count(), 0);
        const forwardReads = await longPage.locator("body").getAttribute("data-forward-reads");
        const anchor = await longPage.evaluate(() => {
          const port = document.querySelector<HTMLElement>("[data-scrollport]")!;
          const gap = port.querySelector('[data-markdown-gap="code"]')!;
          const top = port.getBoundingClientRect().top;
          port.scrollTop += gap.getBoundingClientRect().bottom - top + 80;
          const piece = Array.from(port.querySelectorAll<HTMLElement>("[data-piece]")).find(
            (node) => node.getBoundingClientRect().bottom > top,
          )!;
          return {
            id: piece.dataset.piece,
            offset: piece.getBoundingClientRect().top - top,
            gapDistance: top - gap.getBoundingClientRect().bottom,
            pieceBottom: piece.getBoundingClientRect().bottom - top,
            portHeight: port.clientHeight,
          };
        });
        assert.ok(Math.abs(anchor.gapDistance - 80) <= 1, `gap distance: ${anchor.gapDistance}`);
        assert.ok(anchor.pieceBottom > 0 && anchor.offset < anchor.portHeight);
        await longPage.locator('[data-piece="219"]').waitFor({ state: "attached", timeout: 3000 });
        // Give the restoration's scroll and resize notifications time to trigger a reverse read.
        await longPage.waitForTimeout(250);
        assert.equal(
          await longPage.locator("body").getAttribute("data-forward-reads"),
          forwardReads,
        );
        assert.equal(await longPage.locator('[data-piece="219"]').count(), 1);
        const newOffset = await longPage
          .locator(`[data-piece="${anchor.id}"]`)
          .evaluate(
            (node) =>
              node.getBoundingClientRect().top -
              document.querySelector("[data-scrollport]")!.getBoundingClientRect().top,
          );
        assert.ok(Math.abs(newOffset - anchor.offset) <= 1, `${anchor.offset} became ${newOffset}`);
        assert.equal(await longPage.locator("body").getAttribute("data-opens"), "1");
      },
    );
  },
);
