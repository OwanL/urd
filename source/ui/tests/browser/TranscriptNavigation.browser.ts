import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";
import { visibleTranscriptText } from "./TranscriptFrames.ts";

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
    const browser = await chromium.launch({
      ignoreDefaultArgs: ["--hide-scrollbars"],
      args: ["--disable-features=OverlayScrollbar"],
    });
    t.after(() => browser.close());
    const context = await browser.newContext({
      viewport: { width: 390, height: 700 },
      isMobile: true,
      hasTouch: true,
      reducedMotion: "reduce",
    });
    const page = await host.browserPage(context, session);
    const port = page.getByRole("region", { name: "Conversation" });
    const jump = page.getByRole("button", { name: "Jump to latest" });
    await visibleTranscriptText(page, "Navigation paragraph 159");
    await port.focus();
    await page.keyboard.press("Home");
    await visibleTranscriptText(page, opening);
    await jump.waitFor();
    assert.equal(await port.evaluate((node) => document.activeElement === node), true);
    await page.keyboard.press("End");
    await visibleTranscriptText(page, "Navigation paragraph 159");
    await jump.waitFor({ state: "hidden" });

    // Dispatch a genuine touch gesture through Chromium, not a programmatic scroll.
    const box = await port.boundingBox();
    assert.ok(box);
    const cdp = await context.newCDPSession(page);
    const x = box.x + box.width / 2;
    await cdp.send("Input.dispatchTouchEvent", {
      type: "touchStart",
      touchPoints: [{ x, y: box.y + 180 }],
    });
    await cdp.send("Input.dispatchTouchEvent", {
      type: "touchMove",
      touchPoints: [{ x, y: box.y + 400 }],
    });
    await cdp.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
    await jump.waitFor();
    await jump.click();
    await visibleTranscriptText(page, "Navigation paragraph 159");
    await jump.waitFor({ state: "hidden" });

    const desktop = await host.browserPage(
      await browser.newContext({ viewport: { width: 2000, height: 750 }, reducedMotion: "reduce" }),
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
      // Hold a single native drag through multiple bounded windows; repeated clicks
      // would mask losing the scrollbar's pointer interaction during a replacement.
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
          +number < 130 &&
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
    await desktop.mouse.move(thumb.x - 100, thumb.top + 200);
    let thumbPosition = 1;
    for (let step = 0; step < 18; step++) {
      await desktop.mouse.wheel(0, -120);
      const next = await desktopPort.evaluate(async (node) => {
        await new Promise<void>((done) =>
          requestAnimationFrame(() => requestAnimationFrame(() => done())),
        );
        return node.scrollTop / Math.max(1, node.scrollHeight - node.clientHeight);
      });
      assert.ok(
        next <= thumbPosition + 0.025,
        `upward wheel reversed the thumb: ${thumbPosition} to ${next}`,
      );
      thumbPosition = next;
    }
    assert.ok(thumbPosition < 0.95, "wheel input moves the thumb away from the tail");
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
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await host.browserPage(
    await browser.newContext({ viewport: { width: 900, height: 600 }, reducedMotion: "reduce" }),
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
