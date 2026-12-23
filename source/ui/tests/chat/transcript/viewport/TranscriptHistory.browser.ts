import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { deferred } from "../../../support/Deferred.ts";
import { chromiumFixture } from "../../../support/ChromiumFixture.ts";
import { afterPaint } from "../../../support/AfterPaint.ts";
import { transcriptPort, visibleTranscriptText } from "../TranscriptFrames.ts";
import { startTranscriptHost, waitForRun } from "../TranscriptHost.ts";

const chromium = chromiumFixture();

async function runAnchorArrivalCase(t: TestContext, scenario: "reversed-scroll" | "drag-upgrade") {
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
      for (const line of lines) {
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
    assert.ok(
      count > 0 && count < lines.length,
      `mounted code lines must stay bounded, got ${count}`,
    );
  };
  await assertBounded();

  const release = deferred<void>();
  const upgradeHeld = deferred<void>();
  let hold = true;
  let heldRequests = 0;
  await page.route("**/api/events/*/transcript", async (route) => {
    const watch = route.request().postDataJSON() as { coverage?: object };
    if (hold && watch.coverage) {
      hold = false;
      heldRequests++;
      if (heldRequests === 2) upgradeHeld.resolve();
      await release.promise;
    }
    await route.continue();
  });
  try {
    // Local rows may extend the native range before the server edge is reached.
    for (let i = 0; i < 100 && heldRequests === 0; i++) {
      await page.mouse.wheel(0, -90);
      await afterPaint(page);
    }
    assert.equal(heldRequests, 1, "expected an older-edge read");
    await afterPaint(page);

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

    await page.mouse.wheel(0, 240);
    await afterPaint(page);
    assert.ok(
      (await port.evaluate((node) => node.scrollTop)) > top + 20,
      "reversing direction must move immediately while the read is held",
    );

    if (scenario === "drag-upgrade") {
      const bounds = await port.boundingBox();
      assert.ok(bounds);
      const x = bounds.x + bounds.width / 2;
      await page.mouse.move(x, bounds.y + 180);
      hold = true;
      await page.mouse.down();
      await page.mouse.move(x, bounds.y - 20, { steps: 6 });
      await page.waitForFunction(
        (selector) => document.querySelector(selector)!.scrollTop <= 1,
        transcriptPort,
      );
      await upgradeHeld.promise;
      assert.equal(heldRequests, 2, "dragging to the older edge upgrades the held read");
      await page.mouse.up();
      await afterPaint(page);
    }

    const reading = await anchor();
    const selected =
      scenario === "drag-upgrade"
        ? await page.evaluate(() => window.getSelection()!.toString())
        : await port.evaluate((node) => {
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

    const beforeRelease = await commits();
    release.resolve();
    await page.waitForFunction(
      (count) =>
        document.querySelector("[data-transcript-staging]") ||
        performance.getEntriesByName("urd:transcript:viewport-commit").length > count,
      beforeRelease,
    );
    await afterPaint(page);
    assert.equal(await page.evaluate(() => window.getSelection()?.toString()), selected);
    await page.evaluate(() => window.getSelection()?.removeAllRanges());
    await page.waitForFunction(
      (count) => performance.getEntriesByName("urd:transcript:viewport-commit").length > count,
      beforeRelease,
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
    release.resolve();
    await page.mouse.up();
  }
}

void test(
  "reversed-scroll arrivals preserve selected text and the reading anchor",
  { timeout: 120_000 },
  (t) => runAnchorArrivalCase(t, "reversed-scroll"),
);

void test(
  "dragging to the older edge upgrades a held read and preserves native selection and anchor",
  { timeout: 120_000 },
  (t) => runAnchorArrivalCase(t, "drag-upgrade"),
);
