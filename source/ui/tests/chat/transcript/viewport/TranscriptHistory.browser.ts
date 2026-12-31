import assert from "node:assert/strict";
import { setTimeout as delay } from "node:timers/promises";
import test, { type TestContext } from "node:test";
import { PreferencesClient } from "../../../../src/preferences/PreferencesClient.ts";
import { deferred } from "../../../support/Deferred.ts";
import { chromiumFixture } from "../../../support/ChromiumFixture.ts";
import { afterPaint } from "../../../support/AfterPaint.ts";
import { transcriptPort, visibleTranscriptText } from "../TranscriptFrames.ts";
import { transcriptHostFixture, waitForRun } from "../TranscriptHost.ts";

const chromium = chromiumFixture();

// The transcript is read-only. Each case gets fresh browser storage and a new watch.
const getHost = transcriptHostFixture();
let history: ReturnType<typeof createHistory> | undefined;

async function createHistory() {
  const host = await getHost();
  await new PreferencesClient(host.origin).setUiPreferences({ alwaysAnimate: false });
  const session = await host.create();
  const lines = Array.from({ length: 1200 }, (_, i) => `history-line-${i}`);
  await waitForRun(
    host.client,
    session,
    await host.run(session, "Show a long code block", {
      chunkSize: 4096, // These reads start after settlement, not during token streaming.
      text: `\`\`\`text\n${lines.join("\n")}\n\`\`\``,
    }),
  );
  return { host, session, lines };
}

async function runAnchorArrivalCase(
  t: TestContext,
  scenario:
    | "past-text"
    | "long-scroll"
    | "continued-scroll"
    | "failed-scroll"
    | "jump-latest"
    | "reversed-scroll"
    | "drag-upgrade",
  reducedMotion: "reduce" | "no-preference" = "reduce",
) {
  const { host, session, lines } = await (history ??= createHistory());
  const page = await host.browserPage(
    await chromium.newContext(t, {
      viewport: { width: 1280, height: 800 },
      reducedMotion,
    }),
    session,
    async (page) => {
      // Force read-ahead even on a warm host. Otherwise the first window can
      // cover the whole fling or leave no newer edge to hold on reversal.
      if (scenario === "reversed-scroll" || scenario === "drag-upgrade") return;
      await page.route(
        "**/api/events/*/transcript",
        async (route) => {
          // Keep native animation frames in sync with Chromium's wheel delivery.
          await delay(180);
          await route.continue();
        },
        { times: 1 },
      );
    },
  );
  const port = page.locator(transcriptPort);
  await visibleTranscriptText(page, lines.at(-1)!);
  await port.hover();

  const anchor = (expected?: number) =>
    port.evaluate((node, expected) => {
      const bounds = node.getBoundingClientRect();
      const lines = [
        ...node.querySelectorAll(
          '.transcript-surface:not([data-transcript-staging]) [data-kind="codeLine"]',
        ),
      ];
      for (const line of lines) {
        const rect = line.getBoundingClientRect();
        const index = Number(line.textContent?.match(/history-line-(\d+)/)?.[1]);
        const visible = rect.bottom > bounds.top && rect.top < bounds.bottom;
        if (expected === undefined ? visible : index === expected)
          return { line: index, offset: rect.top - bounds.top };
      }
      throw new Error("No code line at the viewport anchor");
    }, expected);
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
  const newer = deferred<void>();
  const upgradeHeld = deferred<void>();
  let hold = true;
  let heldRequests = 0;
  await page.route("**/api/events/*/transcript", async (route) => {
    const watch = route.request().postDataJSON() as { coverage?: object };
    if (hold && watch.coverage) {
      hold = false;
      heldRequests++;
      if (heldRequests === 2) upgradeHeld.resolve();
      if (heldRequests === 2 && scenario !== "drag-upgrade") await newer.promise;
      else await release.promise;
      if (scenario === "failed-scroll") return route.abort();
    }
    await route.continue();
  });
  try {
    // Local rows may extend the native range before the server edge is reached.
    const step = await port.evaluate((node) => Math.floor(node.clientHeight / 2));
    for (let i = 0; i < 30 && heldRequests === 0; i++) {
      await page.mouse.wheel(0, -step);
      await afterPaint(page);
    }
    assert.equal(heldRequests, 1, "expected an older-edge read");
    await afterPaint(page);

    const distance = (edge: "before" | "after" = "before") =>
      port.evaluate((node, edge) => {
        const messages = node.querySelector(
          ".transcript-surface:not([data-transcript-staging]) .transcript-messages",
        )!;
        const view = node.getBoundingClientRect();
        const body = messages.getBoundingClientRect();
        return edge === "before" ? view.top - body.top : body.bottom - view.bottom;
      }, edge);
    // The wheel can already have crossed into the placeholder by the time the
    // request is intercepted. Align from either side before measuring travel.
    let top = await distance();
    for (let step = 0; step < 30 && Math.abs(top) > 1; step++) {
      await page.mouse.wheel(0, -top);
      await afterPaint(page);
      top = await distance();
    }
    assert.ok(
      Math.abs(top) <= 1,
      `the loaded top must be reachable during the request, got ${top}`,
    );
    assert.equal(
      await port.getByText("Show a long code block", { exact: true }).count(),
      0,
      "paging must not seek to the global beginning",
    );

    const loadingOlder = port.getByRole("status", { name: "Loading older messages" });
    const firstLoadingLine = (placeholder = loadingOlder) =>
      placeholder.evaluate((node) => {
        const bounds = node.closest("[data-transcript]")!.getBoundingClientRect();
        for (const line of node.querySelectorAll("span")) {
          const rect = line.getBoundingClientRect();
          if (rect.top >= bounds.top && rect.bottom <= bounds.bottom) return rect.top;
        }
        throw new Error("The loading screen is empty");
      });

    if (scenario === "long-scroll") {
      const edge = await anchor();
      // Measured trailing space survives page changes and includes the borders
      // between code blocks, unlike an estimate from the height of one line.
      const fromEnd = () =>
        port.evaluate((node) => node.scrollHeight - node.clientHeight - node.scrollTop);
      const initial = await fromEnd();
      const rows = await loadingOlder.locator("span").count();
      // Mix fast flings and small steps while the first request is still pending.
      let travel = 0;
      for (const pixels of [1800, 1800, 800, 1800, 470, 470]) {
        await page.mouse.wheel(0, -pixels);
        await afterPaint(page);
        travel += pixels;
        const moved = -(await distance());
        assert.ok(Math.abs(moved - travel) <= 1, `stopped at ${moved}px of ${travel}px`);
        await firstLoadingLine();
      }
      assert.equal(
        await loadingOlder.locator("span").count(),
        rows,
        "recycle the placeholder rows",
      );
      const line = await loadingOlder.evaluateHandle((node) => {
        const bounds = node.closest("[data-transcript]")!.getBoundingClientRect();
        return [...node.querySelectorAll("span")].find((el) => {
          const top = el.getBoundingClientRect().top;
          return top > bounds.top + 105 && top < bounds.bottom;
        })!;
      });
      const lineTop = () => line.evaluate((el) => el.getBoundingClientRect().top);
      const original = await lineTop();
      await page.mouse.wheel(0, 105);
      await afterPaint(page);
      travel -= 105;
      assert.ok(Math.abs((await lineTop()) - original + 105) <= 1, "skeleton moves with the wheel");
      assert.ok(Math.abs((await distance()) + travel) <= 1);
      // An intermediate page can change the nearest real row while the same
      // placeholders are still on screen. Don't jump when that page lands.
      const heldTop = await firstLoadingLine();
      const intermediate: number[] = [];
      await page.route("**/api/events/*/transcript", async (route) => {
        if ((await distance()) > -travel + 1) intermediate.push(await firstLoadingLine());
        await route.fallback();
      });
      release.resolve();
      await loadingOlder.waitFor({ state: "hidden" });
      await afterPaint(page);
      assert.ok(intermediate.length, "expected another page past the first arrival");
      for (const top of intermediate)
        assert.ok(Math.abs(top - heldTop) <= 1, `loading row moved from ${heldTop} to ${top}`);
      assert.ok((await anchor()).line < edge.line, "older text replaces the skeleton");
      const delta = (await fromEnd()) - initial;
      assert.ok(Math.abs(delta - travel) <= 1, `restored ${delta}px of ${travel}px`);
      await assertBounded();
      return;
    }

    if (scenario === "past-text") {
      const edge = await anchor();
      const height = await port.evaluate((node) => node.clientHeight);
      const extra = Math.round(height / 2);
      const reverse = Math.round(height / 8);
      const travel = height + extra - reverse;
      await page.mouse.wheel(0, -height);
      await afterPaint(page);
      await page.mouse.wheel(0, -extra);
      await afterPaint(page);
      await page.mouse.wheel(0, reverse);
      await afterPaint(page);
      assert.ok(Math.abs((await distance()) + travel) <= 1, "scroll past the last real row");
      await firstLoadingLine();
      release.resolve();
      await loadingOlder.waitFor({ state: "hidden" });
      await afterPaint(page);
      assert.ok((await anchor()).line < edge.line, "older rows should now fill the view");
      // The old edge is now offscreen. Measure that same line rather than
      // estimating the height of the newly mounted Markdown blocks.
      const restored = await anchor(edge.line);
      const expected = edge.offset + travel;
      assert.ok(
        Math.abs(restored.offset - expected) <= 1,
        `expected ${expected}, got ${restored.offset}`,
      );
      await assertBounded();
      return;
    }

    if (
      scenario === "continued-scroll" ||
      scenario === "failed-scroll" ||
      scenario === "jump-latest"
    ) {
      const edge = await anchor();
      // Exercise incremental travel and reversal once. Retry and Jump to latest
      // start at the same offset, reached with one uninterrupted wheel gesture.
      let travel = 0;
      for (const delta of scenario === "continued-scroll" ? [50, 50, 50, 50, -60] : [140]) {
        travel += delta;
        await page.mouse.wheel(0, -delta);
        await afterPaint(page);
        await firstLoadingLine();
        const moved = await anchor();
        assert.equal(moved.line, edge.line);
        assert.ok(
          Math.abs(moved.offset - edge.offset - travel) <= 1,
          `wheel stopped at the loaded edge: ${moved.offset - edge.offset}px of ${travel}px`,
        );
      }
      const pending = await anchor();
      assert.ok(Math.abs(pending.offset - edge.offset - 140) <= 1);
      if (scenario === "continued-scroll") {
        const bounds = await port.boundingBox();
        assert.ok(bounds);
        await page.mouse.move(bounds.x + 80, bounds.y + 180);
        await page.mouse.down();
        await afterPaint(page);
        assert.deepEqual(await anchor(), pending, "pressing a real row must not collapse the gap");
        await page.mouse.up();
        await port.focus();
        await page.keyboard.press("Home");
        await afterPaint(page);
        assert.ok(Math.abs(await distance()) <= 1, "Home must stop at measured history");
        await page.mouse.wheel(0, -140);
        await afterPaint(page);
      }
      release.resolve();
      const retry = page.locator(".transcript-notice").getByRole("button", { name: "Retry" });
      if (scenario === "failed-scroll") {
        await retry.waitFor();
        await afterPaint(page);
        assert.ok(Math.abs(await distance()) <= 1);
        assert.equal((await anchor()).line, edge.line);
        await retry.click();
        await retry.waitFor({ state: "hidden" });
        await page.mouse.wheel(0, -100);
        await visibleTranscriptText(page, lines[edge.line - 1]!);
      } else {
        await visibleTranscriptText(page, lines[edge.line - 1]!);
        const restored = await anchor(edge.line);
        assert.ok(
          Math.abs(restored.offset - pending.offset) <= 1,
          `arrival moved the edge line from ${pending.offset} to ${restored.offset}`,
        );
      }

      // Scroll back through already measured history. The loading rows must sit
      // next to the last message, not on the far side of the measured spacer.
      hold = true;
      let bottom = await distance("after");
      for (let step = 0; step < 30 && (hold || bottom > 1); step++) {
        await page.mouse.wheel(0, Math.max(1, bottom));
        await afterPaint(page);
        bottom = await distance("after");
      }
      assert.equal(heldRequests, 2);
      await page.mouse.wheel(0, 180);
      await afterPaint(page);
      const loading = port.getByRole("status", { name: "Loading newer messages" });
      const placeholder = await loading.boundingBox();
      const bounds = await port.boundingBox();
      assert.ok(placeholder && bounds);
      assert.ok(Math.abs(placeholder.y - (bounds.y + bounds.height - 180)) <= 2);
      const reading = await anchor();
      await page.mouse.wheel(0, bounds.height);
      await afterPaint(page);
      assert.ok((await distance("after")) < -bounds.height, "scroll beyond the final loaded row");
      if (scenario === "jump-latest") {
        const held = deferred<void>();
        await page.route("**/api/events/*/transcript", async (route) => {
          const watch = route.request().postDataJSON() as { target?: { kind: string } };
          if (watch.target?.kind !== "tail") return route.fallback();
          held.resolve();
          await newer.promise;
          await route.continue();
        });
        const before = await distance("after");
        const extent = await port.evaluate((node) => node.scrollHeight);
        const line = await firstLoadingLine(loading);
        await page.clock.install({ time: new Date(0) });
        await page.clock.pauseAt(new Date(1000));
        await page.getByRole("button", { name: "Jump to latest" }).click();
        await held.promise;
        await page.clock.runFor(48);
        assert.equal(
          await loading.count(),
          1,
          "keep the exposed gap filled until the tail arrives",
        );
        if (reducedMotion === "reduce") {
          assert.equal(await firstLoadingLine(loading), line, "keep the skeleton in place");
          assert.equal(await distance("after"), before);
        } else {
          const start = before - (await distance("after"));
          assert.ok(start > 0, "start moving toward the latest messages without waiting for them");
          await page.clock.runFor(250);
          const travel = before - (await distance("after"));
          assert.ok(
            travel > start && travel < bounds.height,
            `expected a short scroll, got ${start} to ${travel}px`,
          );
          await firstLoadingLine(loading);
        }
        assert.equal(
          await port.evaluate((node) => node.scrollHeight),
          extent,
          "keep the scroll range",
        );
        await page.clock.resume();
        newer.resolve();
        await visibleTranscriptText(page, lines.at(-1)!);
        await loading.waitFor({ state: "hidden" });
        await assertBounded();
        return;
      }
      newer.resolve();
      if (scenario === "failed-scroll") {
        await retry.waitFor();
        await afterPaint(page);
        assert.ok(Math.abs(await distance("after")) <= 1, "failure must return to real text");
        await page.mouse.wheel(0, 160);
        await afterPaint(page);
        assert.ok(Math.abs(await distance("after")) <= 1, "don't scroll into a failed page");
        await retry.click();
        await retry.waitFor({ state: "hidden" });
        await loading.waitFor({ state: "hidden" });
        await afterPaint(page);
        assert.ok((await anchor()).line > reading.line, "retry must reach the requested page");
      } else {
        await loading.waitFor({ state: "hidden" });
        await afterPaint(page);
        const line = await anchor(reading.line);
        assert.ok(Math.abs(line.offset - (reading.offset - bounds.height)) <= 1);
      }
      await assertBounded();
      return;
    }

    await page.mouse.wheel(0, 240);
    await afterPaint(page);
    assert.ok(
      (await distance()) > top + 20,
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
      await page.waitForFunction((selector) => {
        const port = document.querySelector(selector)!;
        const body = port.querySelector(
          ".transcript-surface:not([data-transcript-staging]) .transcript-messages",
        )!;
        return Math.abs(port.getBoundingClientRect().top - body.getBoundingClientRect().top) <= 1;
      }, transcriptPort);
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
    newer.resolve();
    await page.mouse.up();
  }
}

void test(
  "a fling to the measured bottom shows loading rows until the last page arrives",
  { timeout: 30_000 },
  async (t) => {
    const { host, session, lines } = await (history ??= createHistory());
    const page = await host.browserPage(
      await chromium.newContext(t, { viewport: { width: 1000, height: 740 } }),
      session,
    );
    const port = page.locator(transcriptPort);
    await visibleTranscriptText(page, lines.at(-1)!);
    await port.hover();
    // Leave room to mount the local rows and still fling past the adjacent page.
    const measured = () =>
      port.evaluate((node) => {
        const surface = node.querySelector(".transcript-surface:not([data-transcript-staging])")!;
        return (
          parseFloat(getComputedStyle(surface).paddingBottom) > 20 * node.clientHeight &&
          !node.querySelector("[data-loading-edge], [data-transcript-staging]")
        );
      });
    const stride = await port.evaluate((node) => 4 * node.clientHeight);
    const pending = port.locator("[data-loading-edge], [data-transcript-staging]").first();
    for (let i = 0; i < 40 && !(await measured()); i++) {
      await page.mouse.wheel(0, -stride);
      await afterPaint(page);
      // Let this page land before measuring or extending the next fling.
      await pending.waitFor({ state: "detached" });
    }
    assert.ok(await measured(), "expected measured history below the mounted page");
    const extent = await port.evaluate((node) => node.scrollHeight);
    const release = deferred<void>();
    await page.route("**/api/events/*/transcript", async (route) => {
      await release.promise;
      await route.continue();
    });
    try {
      // A reversal over cached rows can fill immediately. Reach the actual network edge.
      const edge = port.locator('[data-loading-edge="after"]');
      for (let i = 0; i < 20 && !(await edge.count()); i++) {
        const distance = await port.evaluate((node) => {
          const body = node.querySelector(".transcript-surface:not([inert]) .transcript-messages")!;
          return body.getBoundingClientRect().bottom - node.getBoundingClientRect().bottom;
        });
        // Stay inside the page so this step doesn't extend the fling runway.
        await page.mouse.wheel(0, Math.max(1, distance - 32));
        await afterPaint(page);
      }
      assert.ok(await edge.count(), "expected a pending page beyond the mounted rows");
      const request = page.waitForRequest("**/api/events/*/transcript");
      await page.mouse.wheel(0, 40_000);
      await request;
      await afterPaint(page);
      const visibleBars = () =>
        port.evaluate((node) => {
          const view = node.getBoundingClientRect();
          return [...node.querySelectorAll(".transcript-skeleton span")].filter((bar) => {
            const rect = bar.getBoundingClientRect();
            return rect.top >= view.top && rect.bottom <= view.bottom;
          }).length;
        });
      assert.ok((await visibleBars()) > 0, "a measured seek must not leave the transcript blank");
      assert.equal(await page.getByText("Loading history…").count(), 0);
      await port.evaluate((node) => node.scrollBy(0, -900));
      await afterPaint(page);
      assert.ok((await visibleBars()) > 0, "reversing within the same gap still shows rows");
      // Reverse until the last loaded lines re-enter the top half of the viewport.
      await port.evaluate((node) => {
        const body = node.querySelector(".transcript-surface:not([inert]) .transcript-messages")!;
        const bottom = body.getBoundingClientRect().bottom - node.getBoundingClientRect().top;
        node.scrollBy(0, bottom - node.clientHeight / 2);
      });
      await afterPaint(page);
      assert.ok((await visibleBars()) > 0, "the partially visible gap still needs loading rows");
      await port.evaluate((node) => node.scrollTo(0, node.scrollHeight));
      await afterPaint(page);
      assert.equal(await port.evaluate((node) => node.scrollHeight), extent, "no artificial range");
    } finally {
      release.resolve();
    }
    await visibleTranscriptText(page, lines.at(-1)!);
    await afterPaint(page);
    assert.ok(
      await port.evaluate((node) => node.scrollHeight - node.clientHeight - node.scrollTop <= 1),
    );
    assert.equal(await port.locator(".transcript-skeleton").count(), 0);
  },
);

void test(
  "scrolling through multiple pending pages keeps the full distance with bounded placeholders",
  { timeout: 30_000 },
  (t) => runAnchorArrivalCase(t, "long-scroll"),
);

void test(
  "scrolling a full screen into unloaded history keeps the distance travelled on arrival",
  { timeout: 30_000 },
  (t) => runAnchorArrivalCase(t, "past-text"),
);

void test(
  "wheel travel past a pending edge is preserved when older or newer history arrives",
  { timeout: 30_000 },
  (t) => runAnchorArrivalCase(t, "continued-scroll"),
);

void test("a failed edge read returns to real history and offers retry", { timeout: 30_000 }, (t) =>
  runAnchorArrivalCase(t, "failed-scroll"),
);

void test(
  "Jump to latest keeps the placeholder in an exposed history gap until real messages arrive",
  { timeout: 30_000 },
  (t) => runAnchorArrivalCase(t, "jump-latest"),
);

void test(
  "Jump to latest scrolls through the loading rows while the tail is pending",
  { timeout: 30_000 },
  (t) => runAnchorArrivalCase(t, "jump-latest", "no-preference"),
);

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
