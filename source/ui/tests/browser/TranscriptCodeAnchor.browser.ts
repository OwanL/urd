import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { transcriptPort, visibleTranscriptText } from "./TranscriptFrames.ts";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

// Run explicitly with a Release Server containing the built production UI.
void test(
  "loading earlier long code preserves the visible source anchor",
  { timeout: 120_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const id = await host.create();
    const lines = Array.from({ length: 4000 }, (_, i) => `code-line-${String(i).padStart(4, "0")}`);
    await waitForRun(
      host.client,
      id,
      await host.run(id, "Show a long code block", {
        text: `\`\`\`text\n${lines.join("\n")}\n\`\`\``,
      }),
    );

    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await host.browserPage(
      await browser.newContext({ viewport: { width: 800, height: 600 }, reducedMotion: "reduce" }),
      id,
    );
    await visibleTranscriptText(page, lines.at(-1)!);
    const port = page.locator(transcriptPort);
    await port.hover();
    // Detach from the tail with real user input before positioning at the loaded edge.
    const initialPort = await port.elementHandle();
    assert.ok(initialPort);
    const commitCount = () =>
      page.evaluate(() => performance.getEntriesByName("urd:transcript:viewport-commit").length);
    const waitForCommit = (count: number) =>
      page.waitForFunction(
        (before) => performance.getEntriesByName("urd:transcript:viewport-commit").length > before,
        count,
      );
    const commits = await commitCount();
    await page.mouse.wheel(0, -80);
    await page.getByRole("button", { name: "Jump to latest" }).waitFor();
    await waitForCommit(commits);
    const detachedCommits = await commitCount();
    const codeSelector =
      '.transcript-surface:not([data-transcript-staging]) [data-kind="codeLine"]';
    const distance = await port.evaluate((viewport, selector) => {
      const first = viewport.querySelector(selector)!;
      return Math.max(
        24,
        viewport.getBoundingClientRect().top - first.getBoundingClientRect().top - 40,
      );
    }, codeSelector);
    await port.evaluate((viewport, selector) => {
      viewport.addEventListener(
        "scroll",
        () => {
          const top = viewport.getBoundingClientRect().top;
          const codeLines = [...viewport.querySelectorAll<HTMLElement>(selector)];
          const number = (node: HTMLElement) =>
            Number(node.textContent?.match(/code-line-(\d+)/)?.[1]);
          const visible = codeLines.find((node) => node.getBoundingClientRect().bottom > top);
          if (!visible) return;
          document.documentElement.dataset.codeAnchor = JSON.stringify({
            number: number(visible),
            offset: visible.getBoundingClientRect().top - top,
            first: Math.min(...codeLines.map(number)),
          });
        },
        { once: true },
      );
    }, codeSelector);
    // Approach the measured edge; a history-wide wheel jump would be a distant seek.
    await page.mouse.wheel(0, -distance);
    await page.waitForFunction(() => Boolean(document.documentElement.dataset.codeAnchor));
    const anchor = JSON.parse((await page.locator("html").getAttribute("data-code-anchor"))!) as {
      number: number;
      offset: number;
      first: number;
    };
    assert.ok(
      Number.isInteger(anchor.first) && anchor.first > 0,
      "earlier code must initially be unloaded",
    );
    await waitForCommit(detachedCommits);
    assert.equal(await port.evaluate((node, original) => node === original, initialPort), true);
    const line = port.locator(codeSelector).filter({ hasText: lines[anchor.number]! });
    assert.equal(await line.count(), 1, "the original anchor remains mounted exactly once");
    const offset = await line.evaluate(
      (node, selector) =>
        node.getBoundingClientRect().top -
        document.querySelector(selector)!.getBoundingClientRect().top,
      transcriptPort,
    );
    assert.ok(Math.abs(offset - anchor.offset) <= 1, `${anchor.offset} became ${offset}`);

    // Cross the old mounted edge with ordinary wheel steps, letting each one paint.
    for (let step = 0; step < 3; step++) {
      await page.mouse.wheel(0, -120);
      await page.evaluate(
        () =>
          new Promise<void>((done) =>
            requestAnimationFrame(() => requestAnimationFrame(() => done())),
          ),
      );
    }
    await page.waitForFunction(
      ({ port, code, first }) => {
        const viewport = document.querySelector(port)!;
        const bounds = viewport.getBoundingClientRect();
        return [...viewport.querySelectorAll(code)].some((line) => {
          const number = Number(line.textContent?.match(/code-line-(\d+)/)?.[1]);
          const rect = line.getBoundingClientRect();
          return number < first && rect.top >= bounds.top && rect.bottom <= bounds.bottom;
        });
      },
      { port: transcriptPort, code: codeSelector, first: anchor.first },
    );
  },
);
