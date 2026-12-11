import assert from "node:assert/strict";
import test from "node:test";
import { chromiumFixture } from "../support/ChromiumFixture.ts";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";
import { transcriptPort, visibleTranscriptText } from "./TranscriptFrames.ts";

const chromium = chromiumFixture();
const classicScrollbarChromium = chromiumFixture({
  ignoreDefaultArgs: ["--hide-scrollbars"],
  args: ["--disable-features=OverlayScrollbar"],
});

// Run explicitly with a Release Server containing the built production UI.
const options = { timeout: 120_000 };

void test(
  "transcript has one native scrolling surface for keyboard, touch and drag",
  options,
  async (t) => {
    const host = await startTranscriptHost(t);
    const session = await host.create();
    const opening = "Navigation opening";
    const answer = Array.from(
      { length: 160 },
      (_, index) => `Navigation paragraph ${index}: ${"A sentence for scrolling. ".repeat(8)}`,
    ).join("\n\n");
    await waitForRun(host.client, session, await host.run(session, opening, { text: answer }));
    const context = await classicScrollbarChromium.newContext(t, {
      viewport: { width: 390, height: 700 },
      isMobile: true,
      hasTouch: true,
      reducedMotion: "reduce",
    });
    const page = await host.browserPage(context, session);
    const port = page.getByRole("region", { name: "Conversation" });
    const jump = page.getByRole("button", { name: "Jump to latest" });
    await visibleTranscriptText(page, "Navigation paragraph 159");
    assert.equal(await page.locator("[data-transcript]").count(), 1);
    assert.equal(await page.getByRole("slider", { name: "Transcript position" }).count(), 0);
    const presentation = port.locator(".transcript-presentation");
    assert.equal(await presentation.count(), 1);
    assert.notEqual(
      await presentation.evaluate((node) => getComputedStyle(node).position),
      "absolute",
      "transcript rows must participate in native flow",
    );

    let release!: () => void;
    let target: string | undefined;
    let hold = true;
    await page.route("**/api/events/*/transcript", async (route) => {
      const watch = route.request().postDataJSON() as { target?: { kind: string } };
      if (hold && !target && watch.target) {
        target = watch.target.kind;
        await new Promise<void>((resolve) => {
          release = resolve;
        });
      }
      await route.continue();
    });
    try {
      await port.focus();
      const tail = await port.evaluate((node) => node.scrollTop);
      await page.keyboard.press("Home");
      await page.waitForFunction(
        ({ selector, tail }) => (document.querySelector(selector)?.scrollTop ?? tail) < tail,
        { selector: transcriptPort, tail },
      );
      await jump.waitFor();
      assert.equal(
        await port.getByText(opening, { exact: true }).count(),
        0,
        "Home does not seek to the global start",
      );
      assert.equal(await port.evaluate((node) => document.activeElement === node), true);
      assert.notEqual(target, "fraction", "Home must not issue a global fraction seek");
    } finally {
      hold = false;
      release?.();
    }
    const returnToLatest = async (input: "Home" | "touch") => {
      if (input === "touch") await jump.tap();
      else await jump.click();
      try {
        await visibleTranscriptText(page, "Navigation paragraph 159");
        await jump.waitFor({ state: "hidden" });
      } catch (cause) {
        const marks = await page.evaluate(() =>
          performance
            .getEntriesByType("mark")
            .filter((entry) => entry.name.startsWith("urd:transcript:"))
            .map((entry) => [entry.name, (entry as PerformanceMark).detail]),
        );
        throw new Error(`Jump to latest after ${input}: ${JSON.stringify(marks.slice(-30))}`, {
          cause,
        });
      }
    };
    await returnToLatest("Home");

    // Dispatch a genuine touch gesture through Chromium, not a programmatic scroll.
    const box = await port.boundingBox();
    assert.ok(box);
    const cdp = await context.newCDPSession(page);
    const x = box.x + box.width / 2;
    await port.evaluate((node) => {
      node.addEventListener(
        "scroll",
        () => (node.dataset.testScrollAt = String(performance.now())),
      );
    });
    await cdp.send("Input.dispatchTouchEvent", {
      type: "touchStart",
      touchPoints: [{ x, y: box.y + 180 }],
    });
    for (const offset of [230, 280, 330, 380, 400]) {
      await cdp.send("Input.dispatchTouchEvent", {
        type: "touchMove",
        touchPoints: [{ x, y: box.y + offset }],
      });
    }
    await cdp.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
    await jump.waitFor();
    // Tap after the native gesture and any edge compensation have settled.
    await page.waitForFunction((selector) => {
      const node = document.querySelector<HTMLElement>(selector);
      return node?.dataset.testScrollAt && performance.now() - +node.dataset.testScrollAt > 180;
    }, transcriptPort);
    await returnToLatest("touch");

    const desktop = await host.browserPage(
      await classicScrollbarChromium.newContext(t, {
        viewport: { width: 2000, height: 750 },
        reducedMotion: "reduce",
      }),
      session,
    );
    await visibleTranscriptText(desktop, "Navigation paragraph 159");
    const desktopPort = desktop.getByRole("region", { name: "Conversation" });
    const originalPort = await desktopPort.elementHandle();
    const thumb = await desktopPort.evaluate((node) => {
      const { right, top, width } = node.getBoundingClientRect();
      const gutter = width - node.clientWidth;
      const height = node.clientHeight;
      const size = (height * height) / node.scrollHeight;
      return { gutter, x: right - gutter / 2, y: top + height - size / 2, top };
    });
    assert.ok(thumb.gutter > 0, "the test needs a classic native scrollbar");
    await desktop.mouse.move(thumb.x, thumb.y);
    await desktop.mouse.down();
    try {
      // A native drag moves within the currently loaded extent.
      for (let step = 1; step <= 24; step++) {
        await desktop.mouse.move(thumb.x, thumb.y - step * 14);
        await desktop.evaluate(
          () => new Promise<void>((done) => requestAnimationFrame(() => done())),
        );
      }
    } finally {
      await desktop.mouse.up();
    }
    await desktop.getByRole("button", { name: "Jump to latest" }).waitFor();
    const earlier = await desktopPort.evaluate((node) => {
      const viewport = node.getBoundingClientRect();
      return Array.from(node.querySelectorAll("p")).some((paragraph) => {
        const number = /Navigation paragraph (\d+):/.exec(paragraph.textContent ?? "")?.[1];
        const bounds = paragraph.getBoundingClientRect();
        return (
          number !== undefined &&
          +number < 159 &&
          bounds.bottom > viewport.top &&
          bounds.top < viewport.bottom
        );
      });
    });
    assert.ok(earlier, "one upward scrollbar drag should reach older loaded history");
    assert.equal(
      await desktopPort.evaluate((node, original) => node === original, originalPort),
      true,
    );
    await desktop.getByRole("button", { name: "Jump to latest" }).click();
    await visibleTranscriptText(desktop, "Navigation paragraph 159");
    assert.equal(await desktop.getByRole("slider", { name: "Transcript position" }).count(), 0);
  },
);

void test("expanded work keeps one keyboard-operable pinned disclosure", options, async (t) => {
  const host = await startTranscriptHost(t);
  const session = await host.create();
  for (let index = 0; index < 30; index++)
    host.model.enqueue({
      text: "",
      toolCall: { id: `pin-read-${index}`, name: "read", arguments: { path: "missing-fixture" } },
    });
  host.model.enqueue({ text: "Pinned work final answer" });
  await waitForRun(host.client, session, await host.run(session, "Build a long work history"));
  const page = await host.browserPage(
    await chromium.newContext(t, {
      viewport: { width: 900, height: 600 },
      reducedMotion: "reduce",
    }),
    session,
  );
  await visibleTranscriptText(page, "Pinned work final answer");
  const watches: unknown[] = [];
  const watchResponses: string[] = [];
  page.on("request", (request) => {
    if (request.method() === "POST" && /\/transcript$/.test(new URL(request.url()).pathname))
      watches.push(request.postDataJSON());
  });
  page.on("response", (response) => {
    if (/\/transcript$/.test(new URL(response.url()).pathname))
      watchResponses.push(`${response.status()} ${response.url()}`);
  });
  const trigger = page.locator("[data-work-trigger]");
  await trigger.waitFor();
  assert.equal(await trigger.getAttribute("aria-expanded"), "false");
  await trigger.click();
  try {
    await page.waitForFunction(() =>
      document.querySelector('[data-work-trigger][aria-expanded="true"]'),
    );
  } catch (cause) {
    const state = await page.evaluate(() => ({
      controls: [...document.querySelectorAll("[data-work-trigger], [data-work-placeholder]")].map(
        (node) => node.outerHTML,
      ),
      alerts: [...document.querySelectorAll('[role="alert"]')].map((node) => node.textContent),
      marks: performance
        .getEntriesByType("mark")
        .filter((entry) => entry.name.startsWith("urd:transcript:"))
        .map((entry) => ({ name: entry.name, detail: (entry as PerformanceMark).detail })),
    }));
    throw new Error(`Work expansion failed: ${JSON.stringify({ watches, state })}`, { cause });
  }
  try {
    await page.waitForFunction(
      () => document.querySelectorAll("[data-transcript-kind=tool]").length > 5,
    );
  } catch (cause) {
    const state = await page.evaluate(() => ({
      alerts: [...document.querySelectorAll('[role="alert"], [role="status"]')].map(
        (node) => node.textContent,
      ),
      marks: performance
        .getEntriesByType("mark")
        .filter((entry) => entry.name.startsWith("urd:transcript:"))
        .map((entry) => ({ name: entry.name, detail: (entry as PerformanceMark).detail })),
    }));
    throw new Error(
      `Opened work did not commit: ${JSON.stringify({ watches, watchResponses, state })}`,
      { cause },
    );
  }
  const port = page.getByRole("region", { name: "Conversation" });
  await port.hover();
  for (
    let index = 0;
    index < 12 && !(await page.locator(".transcript-pinned-work").isVisible());
    index++
  )
    await page.mouse.wheel(0, 160);
  const pinned = page.locator(".transcript-pinned-work [data-work-trigger]");
  try {
    await pinned.waitFor();
  } catch (cause) {
    const geometry = await port.evaluate((node) => ({
      top: node.scrollTop,
      height: node.scrollHeight,
      clientHeight: node.clientHeight,
      bounds: node.getBoundingClientRect().toJSON(),
      blocks: [...node.querySelectorAll<HTMLElement>("[data-transcript-index]")].map((block) => ({
        index: block.dataset.transcriptIndex,
        kind: block.dataset.transcriptKind,
        row: block.dataset.transcriptRow,
        bounds: block.getBoundingClientRect().toJSON(),
      })),
    }));
    throw new Error(`Work pin missing: ${JSON.stringify({ geometry, watches })}`, { cause });
  }
  assert.equal(await trigger.count(), 1, "only one accessible disclosure is present");
  assert.equal(await pinned.getAttribute("aria-expanded"), "true");
  await pinned.focus();
  await page.keyboard.press("Enter");
  await page.waitForFunction(() =>
    document.querySelector('[data-work-trigger][aria-expanded="false"]'),
  );
  await visibleTranscriptText(page, "Pinned work final answer");
});
