import assert from "node:assert/strict";
import test from "node:test";
import { chromiumFixture } from "../support/ChromiumFixture.ts";
import { afterPaint, transcriptPort, visibleTranscriptText } from "./TranscriptFrames.ts";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

const chromium = chromiumFixture();

void test(
  "adjacent reads preserve the reading anchor without blocking native scrolling",
  { timeout: 120_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const session = await host.create();
    const lines = Array.from({ length: 1200 }, (_, i) => `history-line-${i}`);
    await waitForRun(
      host.client,
      session,
      await host.run(session, "Show a long code block", {
        text: `\`\`\`text\n${lines.join("\n")}\n\`\`\``,
      }),
    );
    const page = await host.browserPage(
      await chromium.newContext(t, {
        viewport: { width: 1280, height: 800 },
        reducedMotion: "reduce",
      }),
      session,
    );
    const port = page.locator(transcriptPort);
    await visibleTranscriptText(page, lines.at(-1)!);
    await port.hover();
    const anchor = () =>
      port.evaluate((node) => {
        const bounds = node.getBoundingClientRect();
        const lines = [
          ...node.querySelectorAll(
            '.transcript-surface:not([data-transcript-staging]) [data-kind="codeLine"]',
          ),
        ];
        for (const [index, line] of lines.entries()) {
          const rect = line.getBoundingClientRect();
          if (rect.bottom <= bounds.top || rect.top >= bounds.bottom) continue;
          return {
            line: Number(line.textContent?.match(/history-line-(\d+)/)?.[1]),
            offset: rect.top - bounds.top,
            scrollHeight: node.scrollHeight,
            bottomDistance: node.scrollHeight - node.clientHeight - node.scrollTop,
            lineHeight: (lines[index + 1]?.getBoundingClientRect().top ?? rect.bottom) - rect.top,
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
      assert.ok(
        count > 0 && count < lines.length,
        `mounted code lines must stay bounded, got ${count}`,
      );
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
    const waitForHeld = async (direction: "before" | "after") => {
      const previous = requests;
      hold = true;
      // Local rows may extend the native range before the server edge is reached.
      for (let i = 0; i < 100 && requests === previous; i++) {
        await page.mouse.wheel(0, direction === "before" ? -90 : 90);
        await afterPaint(page);
      }
      assert.equal(requests, previous + 1, `expected ${direction} edge read`);
      await afterPaint(page);
    };
    try {
      await waitForHeld("before");
      let top = await port.evaluate((node) => node.scrollTop);
      for (let step = 0; step < 20 && top > 1; step++) {
        await page.mouse.wheel(0, -600);
        await afterPaint(page);
        top = await port.evaluate((node) => node.scrollTop);
      }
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
    } finally {
      release?.();
    }
  },
);
