import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

interface ScrollFixture {
  reads: { fraction: number; startedAt: number }[];
  resetReads: () => void;
}

declare global {
  interface Window {
    virtualTranscriptScroll: ScrollFixture;
  }
}

void test(
  "VirtualTranscript renders a visible row after continuous coalesced programmatic scrolling settles",
  { timeout: 20000 },
  async (t) => {
    const server = await createServer({
      configFile: false,
      optimizeDeps: { noDiscovery: true },
      server: { port: 0 },
      appType: "custom",
    });
    t.after(() => server.close());
    server.middlewares.use((request, response, next) => {
      if (request.url !== "/virtual-transcript-scroll-test") return next();
      response.setHeader("Content-Type", "text/html");
      response.end(
        '<!doctype html><script type="module" src="/tests/browser/VirtualTranscriptScrollFixture.tsx"></script>',
      );
    });
    await server.listen();
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await browser.newPage({ viewport: { width: 900, height: 600 } });
    await page.goto(`${server.resolvedUrls!.local[0]}virtual-transcript-scroll-test`);
    const scrollport = page.getByRole("region", { name: "Conversation" });
    await page.locator(".transcript-scroll-row").first().waitFor({ timeout: 6000 });
    await page.waitForFunction(() => window.virtualTranscriptScroll.reads.length > 0);

    const outcome = await page.evaluate(async () => {
      const root = document.querySelector<HTMLElement>(".transcript-virtual")!;
      const frame = () => new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
      const visibleRowCount = () => {
        const bounds = root.getBoundingClientRect();
        return [...root.querySelectorAll<HTMLElement>(".transcript-scroll-row")].filter((row) => {
          const rect = row.getBoundingClientRect();
          return rect.top < bounds.bottom && rect.bottom > bounds.top;
        }).length;
      };
      for (let index = 0; index < 8; index++) await frame();
      window.virtualTranscriptScroll.resetReads();
      const maximum = root.scrollHeight - root.clientHeight;
      const fractions = Array.from({ length: 30 }, (_, index) => 0.18 + index * 0.018);
      const movementStartedAt = performance.now();
      for (const fraction of fractions) {
        root.scrollTop = maximum * fraction;
        await frame();
      }
      const movementDuration = performance.now() - movementStartedAt;
      const requestedTop = root.scrollTop;
      const requestedFraction = maximum > 0 ? requestedTop / maximum : 0;
      const startedAt = performance.now();
      while (performance.now() - startedAt < 1800) {
        if (visibleRowCount() > 0 && performance.now() - startedAt > 400) break;
        await frame();
      }
      return {
        visibleRows: visibleRowCount(),
        visibleRowIds: [...root.querySelectorAll<HTMLElement>(".transcript-scroll-row")]
          .filter((row) => {
            const rect = row.getBoundingClientRect();
            const bounds = root.getBoundingClientRect();
            return rect.top < bounds.bottom && rect.bottom > bounds.top;
          })
          .map((row) => row.dataset.row),
        movementDuration,
        scrollTop: root.scrollTop,
        requestedTop,
        scrollHeight: root.scrollHeight,
        requestedFraction,
        finalFraction: root.scrollTop / Math.max(1, root.scrollHeight - root.clientHeight),
        reads: window.virtualTranscriptScroll.reads.map(({ fraction }) => fraction),
        settleMs: performance.now() - startedAt,
      };
    });

    assert.ok(outcome.visibleRows > 0, "a transcript row must be visible after scrolling settles");
    assert.ok(
      outcome.reads.length > 0,
      `scrolling must exercise real position-window reads: ${JSON.stringify(outcome)}`,
    );
    const readBudget = Math.ceil(outcome.movementDuration / 45) + 3;
    assert.ok(
      outcome.reads.length <= readBudget,
      `30 continuous updates over ${outcome.movementDuration.toFixed(0)} ms should coalesce to at most ${readBudget} reads, got ${outcome.reads.length}`,
    );
    const expectedTargetRank = Math.floor(outcome.reads.at(-1)! * 2400);
    assert.ok(
      outcome.visibleRowIds.some((id) => {
        const rank = Number(id?.slice("row-".length));
        return rank >= expectedTargetRank - 60 && rank <= expectedTargetRank + 60;
      }),
      `settled visible rows should contain the last requested window near row ${expectedTargetRank}, got ${outcome.visibleRowIds.join(", ")}`,
    );
    assert.ok(
      Math.abs(outcome.scrollTop - outcome.requestedTop) <= 2 * 600,
      `scroll position drifted from the requested location: ${JSON.stringify(outcome)}`,
    );
    assert.ok(
      outcome.finalFraction > 0.55 && outcome.finalFraction < 0.95,
      `settled position should remain near the requested middle-to-late range: ${JSON.stringify(outcome)}`,
    );
    assert.equal(await scrollport.count(), 1);

    await t.test("a seek lands at the requested row and offset", async () => {
      // Make measured and estimated heights identical. A change in total scroll height
      // otherwise makes pixel drift ambiguous: reflow can preserve the logical anchor.
      await page.addStyleTag({ content: ".transcript-entry { padding-bottom: 0; }" });
      await page.waitForFunction(
        () =>
          document.querySelector("[data-transcript-entry]")?.getBoundingClientRect().height === 60,
      );
      const rank = 700;
      const offset = -11;
      const row = page.locator(`[data-entry-rank="${rank}"]`);
      await scrollport.evaluate(
        (node, { rank, offset }) => {
          node.scrollTop = 16 + rank * 60 - offset;
        },
        { rank, offset },
      );
      await row.waitFor({ timeout: 3000 });
      await page.waitForFunction(
        ({ rank, offset }) => {
          const port = document.querySelector(".transcript-virtual")!;
          const row = port.querySelector(`[data-entry-rank="${rank}"]`);
          return (
            row &&
            Math.abs(row.getBoundingClientRect().top - port.getBoundingClientRect().top - offset) <=
              1
          );
        },
        { rank, offset },
        { timeout: 3000 },
      );
    });
  },
);
