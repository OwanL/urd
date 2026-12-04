import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { afterPaint, transcriptPort, visibleTranscriptText } from "./TranscriptFrames.ts";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

void test(
  "slow adjacent loads keep the visible source steady and sustained scrolling crosses windows",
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
    const readAnchor = () =>
      port.evaluate((node) => {
        const { top, bottom } = node.getBoundingClientRect();
        const lines = node.querySelectorAll(
          '.transcript-surface:not([data-transcript-staging]) [data-kind="codeLine"]',
        );
        for (const line of lines) {
          const bounds = line.getBoundingClientRect();
          if (bounds.bottom <= top || bounds.top >= bottom) continue;
          return {
            line: Number(line.textContent?.match(/history-line-(\d+)/)?.[1]),
            offset: bounds.top - top,
          };
        }
        throw new Error("No code line at the viewport anchor");
      });
    const commitMark = "urd:transcript:viewport-commit";
    const commits = () =>
      page.evaluate((name) => performance.getEntriesByName(name).length, commitMark);
    const waitForCommit = (before: number) =>
      page.waitForFunction(
        ({ name, before }) => performance.getEntriesByName(name).length > before,
        { name: commitMark, before },
      );
    const wheel = async (delta: number) => {
      await page.mouse.wheel(0, delta);
      await afterPaint(page);
      return readAnchor();
    };
    const assertStationary = async (
      before: number,
      reversal: Awaited<ReturnType<typeof readAnchor>>,
    ) => {
      await waitForCommit(before);
      await afterPaint(page);
      const stationary = await readAnchor();
      assert.equal(stationary.line, reversal.line, "the arriving window changed the reading line");
      assert.ok(Math.abs(stationary.offset - reversal.offset) <= 1, "the reading line jumped");
      return stationary;
    };

    await visibleTranscriptText(page, lines.at(-1)!);
    await port.hover();
    const initial = await commits();
    await wheel(-40);
    await waitForCommit(initial);

    // Delay the registration itself, so no board for the first edge is in flight yet.
    let held: Promise<void> | undefined;
    const holdNextWatch = () => {
      let release!: () => void;
      held = new Promise<void>((resolve) => {
        release = resolve;
      });
      return release;
    };
    const watches: string[] = [];
    await page.route("**/api/events/*/transcript", async (route) => {
      const watch = route.request().postDataJSON() as { target?: { kind: string } };
      if (watch.target) {
        watches.push(watch.target.kind);
        const gate = held;
        held = undefined;
        await gate;
      }
      await route.continue();
    });
    let release = holdNextWatch();
    try {
      const before = await commits();
      for (let step = 0; step < 25 && !watches.length; step++) await wheel(-80);
      assert.equal(
        watches.length,
        1,
        "expected an adjacent read while moving across bounded history",
      );
      let edge = await readAnchor();
      for (let step = 0; step < 4; step++) edge = await wheel(-80);
      let reversal = edge;
      for (let step = 0; step < 4; step++) {
        const next = await wheel(80);
        assert.ok(next.line >= reversal.line, "downward scrolling moved to older source");
        reversal = next;
      }
      assert.ok(reversal.line > edge.line, "reversing while a request is held must scroll visibly");
      assert.equal(watches.length, 1, "movement must not repeatedly replace the held read");
      assert.equal(await commits(), before, "the adjacent window is still held");

      release();
      const stationary = await assertStationary(before, reversal);
      let previous = stationary;
      for (let step = 0; step < 60; step++) {
        const next = await wheel(-110);
        assert.ok(next.line <= previous.line, "upward scrolling moved to newer source");
        previous = next;
      }
      assert.ok(previous.line < stationary.line - 200, "older source must become visible");
      assert.ok(
        watches.length <= 3,
        `adjacent scroll caused redundant reads: ${watches.join(", ")}`,
      );

      const holdForwardRead = async () => {
        await port.press("Home");
        await visibleTranscriptText(page, "Show a long code block");
        await wheel(120);
        const before = await commits();
        watches.length = 0;
        release = holdNextWatch();
        for (let step = 0; step < 55 && !watches.length; step++) await wheel(430);
        assert.equal(watches.length, 1, "expected a bounded forward read");
        return { before, edge: await readAnchor() };
      };

      // Reversing within the overlap must not jump back to the old edge.
      const { before: fromStart, edge: forwardEdge } = await holdForwardRead();
      let returned = forwardEdge;
      for (let step = 0; step < 8; step++) returned = await wheel(-80);
      assert.ok(returned.line < forwardEdge.line, "reversing must reveal earlier lines");
      assert.equal(watches.length, 1);
      assert.equal(await commits(), fromStart, "the adjacent window is still held");
      release();
      const resumed = await assertStationary(fromStart, returned);
      let forward = resumed;
      for (let step = 0; step < 16; step++) {
        const next = await wheel(110);
        assert.ok(next.line >= forward.line, "forward scrolling moved to older source");
        forward = next;
      }
      assert.ok(forward.line > resumed.line + 30, "newer source must become visible");

      // Reversing past the overlap must keep the displayed position and recenter the read.
      const outside = await holdForwardRead();
      let earlier = outside.edge;
      for (let step = 0; step < 18; step++) earlier = await wheel(-400);
      assert.ok(earlier.line < outside.edge.line - 200);
      assert.equal(watches.length, 1);
      assert.equal(await commits(), outside.before);
      release();
      await assertStationary(outside.before, earlier);
      assert.deepEqual(watches, ["anchor", "anchor"], "only the recentered window can apply");
    } finally {
      release();
    }
  },
);
