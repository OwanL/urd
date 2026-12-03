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
    await page.mouse.wheel(0, -80);
    await page.getByRole("button", { name: "Jump to latest" }).waitFor();
    await page.waitForFunction(
      (selector) => (document.querySelector<HTMLElement>(selector)?.scrollTop ?? 0) > 1,
      transcriptPort,
    );
    await port.evaluate((node: HTMLElement) => {
      node.scrollTop = 1;
    });
    // Let the programmatic scroll event settle; the next pixel is a real wheel scroll.
    await page.evaluate(
      () =>
        new Promise<void>((done) =>
          requestAnimationFrame(() => requestAnimationFrame(() => done())),
        ),
    );
    await page.evaluate((selector) => {
      const viewport = document.querySelector<HTMLElement>(selector)!;
      viewport.addEventListener(
        "scroll",
        () => {
          const top = viewport.getBoundingClientRect().top;
          const codeLines = [...viewport.querySelectorAll<HTMLElement>('[data-kind="codeLine"]')];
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
    }, transcriptPort);
    await page.mouse.wheel(0, -1);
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
    await page.waitForFunction(
      ({ selector, first }) => {
        const lines = document.querySelectorAll<HTMLElement>(`${selector} [data-kind="codeLine"]`);
        return [...lines].some((line) => {
          const match = line.textContent?.match(/code-line-(\d+)/);
          return match && Number(match[1]) < first;
        });
      },
      { selector: transcriptPort, first: anchor.first },
    );
    await page.waitForTimeout(250);
    const line = port.locator('[data-kind="codeLine"]').filter({ hasText: lines[anchor.number]! });
    assert.equal(await line.count(), 1, "the original anchor remains mounted exactly once");
    const offset = await line.evaluate(
      (node, selector) =>
        node.getBoundingClientRect().top -
        document.querySelector(selector)!.getBoundingClientRect().top,
      transcriptPort,
    );
    assert.ok(Math.abs(offset - anchor.offset) <= 1, `${anchor.offset} became ${offset}`);
  },
);
