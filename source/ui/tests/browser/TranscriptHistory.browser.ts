import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { afterPaint, transcriptPort, visibleTranscriptText } from "./TranscriptFrames.ts";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

void test(
  "adjacent reads preserve the reading anchor without blocking native scrolling",
  { timeout: 120_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const session = await host.create();
    const lines = Array.from({ length: 4000 }, (_, i) => `history-line-${i}`);
    await waitForRun(
      host.client,
      session,
      await host.run(session, "Show a long code block", {
        text: `\`\`\`text\n${lines.join("\n")}\n\`\`\``,
      }),
    );
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await host.browserPage(
      await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: "reduce" }),
      session,
    );
    const port = page.locator(transcriptPort);
    await visibleTranscriptText(page, lines.at(-1)!);
    await port.hover();
    const anchor = () =>
      port.evaluate((node) => {
        const bounds = node.getBoundingClientRect();
        for (const line of node.querySelectorAll(
          '.transcript-surface:not([data-transcript-staging]) [data-kind="codeLine"]',
        )) {
          const rect = line.getBoundingClientRect();
          if (rect.bottom <= bounds.top || rect.top >= bounds.bottom) continue;
          return {
            line: Number(line.textContent?.match(/history-line-(\d+)/)?.[1]),
            offset: rect.top - bounds.top,
          };
        }
        throw new Error("No code line at the viewport anchor");
      });
    const commits = () =>
      page.evaluate(() => performance.getEntriesByName("urd:transcript:viewport-commit").length);
    const assertBounded = async () => {
      const count = await port
        .locator('.transcript-surface:not([data-transcript-staging]) [data-kind="codeLine"]')
        .count();
      assert.ok(count > 0 && count < 2000, `mounted code lines must stay bounded, got ${count}`);
    };
    await assertBounded();

    let release!: () => void;
    let hold = false;
    let requests = 0;
    await page.route("**/api/events/*/transcript", async (route) => {
      const watch = route.request().postDataJSON() as { coverage?: object };
      if (hold && watch.coverage) {
        hold = false;
        requests++;
        await new Promise<void>((resolve) => {
          release = resolve;
        });
      }
      await route.continue();
    });
    const moveToEdge = (direction: "before" | "after") =>
      port.evaluate((node, edge) => {
        node.scrollTop = edge === "before" ? 0 : node.scrollHeight - node.clientHeight;
      }, direction);
    const waitForHeld = async (direction: "before" | "after") => {
      const previous = requests;
      hold = true;
      // Local rows may extend the native range before the server edge is reached.
      for (let i = 0; i < 100 && requests === previous; i++) {
        await moveToEdge(direction);
        await page.mouse.wheel(0, direction === "before" ? -120 : 120);
        await afterPaint(page);
      }
      assert.equal(requests, previous + 1, `expected ${direction} edge read`);
      await moveToEdge(direction);
      await afterPaint(page);
    };
    try {
      await waitForHeld("before");
      const top = await port.evaluate((node) => node.scrollTop);
      assert.ok(top <= 1, `the loaded top must be reachable during the request, got ${top}`);
      assert.equal(
        await port.getByText("Show a long code block", { exact: true }).count(),
        0,
        "paging must not seek to the global beginning",
      );
      const before = await commits();
      await page.mouse.wheel(0, 240);
      await afterPaint(page);
      const reading = await anchor();
      assert.ok(
        (await port.evaluate((node) => node.scrollTop)) > top + 20,
        "reversing direction must move immediately while the read is held",
      );
      const selected = await port.evaluate((node) => {
        const viewport = node.getBoundingClientRect();
        const line = [...node.querySelectorAll('[data-kind="codeLine"]')].find(
          (row) => row.getBoundingClientRect().top > viewport.top + 16,
        );
        if (!line) throw new Error("Expected a visible line to select");
        const range = new Range();
        range.selectNodeContents(line);
        const selection = window.getSelection()!;
        selection.removeAllRanges();
        selection.addRange(range);
        return selection.toString();
      });
      assert.match(selected, /history-line-/);
      release();
      await page.waitForFunction(
        (count) =>
          document.querySelector("[data-transcript-staging]") ||
          performance.getEntriesByName("urd:transcript:viewport-commit").length > count,
        before,
      );
      await afterPaint(page);
      assert.equal(await page.evaluate(() => window.getSelection()?.toString()), selected);
      await page.evaluate(() => window.getSelection()?.removeAllRanges());
      await page.waitForFunction(
        (count) => performance.getEntriesByName("urd:transcript:viewport-commit").length > count,
        before,
      );
      await afterPaint(page);
      const restored = await anchor();
      assert.equal(restored.line, reading.line);
      assert.ok(
        Math.abs(restored.offset - reading.offset) <= 1,
        "adjacent arrival moved the reading anchor",
      );
      await assertBounded();

      // Move through enough older windows to evict the tail, then request a newer neighbour.
      for (let i = 0; i < 8; i++) {
        const count = await commits();
        for (let attempt = 0; attempt < 100 && (await commits()) === count; attempt++) {
          await moveToEdge("before");
          await page.mouse.wheel(0, -120);
          await afterPaint(page);
        }
        assert.ok((await commits()) > count, "expected another older window");
      }
      await assertBounded();
      await waitForHeld("after");
      const bottom = await port.evaluate((node) => node.scrollTop);
      const forwardCommit = await commits();
      await page.mouse.wheel(0, -240);
      await afterPaint(page);
      const forwardReading = await anchor();
      assert.ok(
        (await port.evaluate((node) => node.scrollTop)) < bottom - 20,
        "reverse scrolling must work while the forward read is held",
      );
      release();
      await page.waitForFunction(
        (count) => performance.getEntriesByName("urd:transcript:viewport-commit").length > count,
        forwardCommit,
      );
      await afterPaint(page);
      const forwardRestored = await anchor();
      assert.equal(forwardRestored.line, forwardReading.line);
      assert.ok(Math.abs(forwardRestored.offset - forwardReading.offset) <= 1);
      await assertBounded();
      await page.getByRole("button", { name: "Jump to latest" }).click();
      await visibleTranscriptText(page, lines.at(-1)!);
    } finally {
      release?.();
    }
  },
);
