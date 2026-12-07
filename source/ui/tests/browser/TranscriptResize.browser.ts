import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Page } from "playwright";
import { startTranscriptHost, submitComposerPrompt, waitForRun } from "./TranscriptHost.ts";
import { afterPaint, visibleTranscriptText } from "./TranscriptFrames.ts";

void test(
  "a tall transcript measures past the reuse limit before revealing",
  { timeout: 120_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const session = await host.create();
    for (let index = 0; index < 80; index++) {
      const execution = await host.run(session, `Compact prompt ${index}`, {
        text: `Compact answer ${index}.`,
      });
      await waitForRun(host.client, session, execution);
    }
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const repairs: number[] = [];
    const page = await host.browserPage(
      await browser.newContext({ viewport: { width: 1700, height: 8400 } }),
      session,
      async (page) => {
        page.on("request", (request) => {
          if (
            request.method() !== "POST" ||
            !new URL(request.url()).pathname.endsWith("/transcript")
          )
            return;
          const maximum = request.postDataJSON()?.coverage?.maximumBlocks;
          if (typeof maximum === "number") repairs.push(maximum);
        });
      },
    );
    await visibleTranscriptText(page, "Compact answer 79.");
    await visibleTranscriptText(page, "Compact answer 16.");
    const distanceFromTop = await page
      .getByRole("region", { name: "Conversation" })
      .evaluate((port) => {
        const top = port.getBoundingClientRect().top;
        const rows = Array.from(port.querySelectorAll("[data-transcript-row]"), (row) =>
          row.getBoundingClientRect(),
        );
        return (rows.find((row) => row.bottom > top)?.top ?? Infinity) - top;
      });
    assert.ok(distanceFromTop < 60, `covered rows start ${distanceFromTop}px below the port`);
    assert.ok(
      repairs.some((maximum) => maximum > 96),
      `expected measured retry: ${repairs}`,
    );
    assert.equal(await page.getByRole("alert").filter({ hasText: "viewport" }).count(), 0);
  },
);

void test(
  "sends from latest keep the composer and transcript attached",
  { timeout: 120_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const session = await host.create();
    const reply = (end: string) =>
      Array.from({ length: 42 }, (_, n) => `Response paragraph ${n + 1}.`)
        .concat(end)
        .join("\n\n");
    await waitForRun(
      host.client,
      session,
      await host.run(session, "Existing prompt", { text: reply("Existing answer ends here") }),
    );
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await host.browserPage(
      await browser.newContext({ viewport: { width: 1280, height: 800 } }),
      session,
    );
    await visibleTranscriptText(page, "Existing answer ends here");
    const composer = page.getByRole("textbox", { name: "Message" });
    const send = page.getByRole("button", { name: "Send", exact: true });
    const cases = [
      {
        draft: "Keyboard first\ntwo\nthree\nfour\nfive",
        activate: () => composer.press("Enter"),
        end: "Keyboard answer ends here",
      },
      {
        draft: "Click first\ntwo\nthree\nfour\nfive",
        activate: () => send.click(),
        end: "Click answer ends here",
      },
      {
        draft: "Single-line send",
        activate: () => composer.press("Enter"),
        end: "Single-line answer ends here",
      },
    ];
    const failures: string[] = [];
    for (const { draft, activate, end } of cases) {
      await composer.fill(draft);
      await send.waitFor();
      await afterPaint(page);
      await composer.evaluate(async (field) => {
        await Promise.allSettled(field.getAnimations().map(({ finished }) => finished));
      });
      const sample = await composer.evaluateHandle((field: HTMLTextAreaElement) => {
        const port = document.querySelector<HTMLElement>("[data-transcript]")!;
        const sample = () => ({
          draft: field.value,
          edge: field.form!.getBoundingClientRect().top,
          toolbar: field.form!.querySelector(".composer-controls")!.getBoundingClientRect().top,
          gap: port.scrollHeight - port.clientHeight - port.scrollTop,
          jump: Boolean(document.querySelector(".jump-latest")),
        });
        const frames = [sample()];
        let frame: number;
        const record = () => {
          frames.push(sample());
          frame = requestAnimationFrame(record);
        };
        frame = requestAnimationFrame(record);
        return () => {
          cancelAnimationFrame(frame);
          return frames;
        };
      });
      host.model.enqueue({ text: reply(end), delayMs: 45, chunkSize: 140 });
      const execution = await submitComposerPrompt(page, host.client, session, activate);
      await waitForRun(host.client, session, execution);
      await visibleTranscriptText(page, end);
      // Received text already exists in the DOM while its row is still growing.
      // Check the final scroll position once the last row has its natural height.
      await page.waitForFunction(() => {
        const surface = document.querySelector(".transcript-surface:not(.transcript-stage)");
        return (
          surface &&
          !surface.getAnimations({ subtree: true }).some((animation) => {
            if (!(animation.effect instanceof KeyframeEffect)) return false;
            return animation.effect.getKeyframes().some((keyframe) => "height" in keyframe);
          })
        );
      });
      await afterPaint(page);
      const observed = await sample.evaluate((finish) => finish());
      await sample.dispose();
      const edges = observed.filter((frame) => frame.draft !== draft).map((frame) => frame.edge);
      const before = observed[0]!;
      const final = observed.at(-1)!;
      edges.unshift(before.edge);
      if (edges.slice(1).some((edge, index) => edge < edges[index]! - 1))
        failures.push(
          `${end}: composer reversed direction: ${JSON.stringify([...new Set(edges)])}`,
        );
      if (observed.some(({ toolbar }) => Math.abs(toolbar - before.toolbar) > 1))
        failures.push(`${end}: toolbar shifted`);
      if (observed.some(({ jump }) => jump)) failures.push(`${end}: Jump to latest appeared`);
      if (final.gap > 1) failures.push(`${end}: transcript stopped ${final.gap}px before the tail`);
      // Reset after a failure so every activation is tested from latest.
      if (final.jump) await page.getByRole("button", { name: "Jump to latest" }).click();
      await visibleTranscriptText(page, end);
    }
    assert.deepEqual(failures, []);

    const port = page.getByRole("region", { name: "Conversation" });
    const jump = page.getByRole("button", { name: "Jump to latest" });
    await composer.fill("one\ntwo\nthree\nfour\nfive");
    await port.hover({ position: { x: 5, y: 10 } });
    await composer.press("ControlOrMeta+a");
    await composer.press("Delete");
    const resize = await composer.evaluateHandle((field) => {
      const [animation] = field.getAnimations();
      if (!animation) throw new Error("Expected multiline resize motion");
      animation.pause();
      return animation;
    });
    try {
      await page.mouse.wheel(0, -250);
      await jump.waitFor();
    } finally {
      await resize.evaluate(async (animation) => {
        animation.play();
        await animation.finished;
      });
      await resize.dispose();
    }
    await afterPaint(page);
    assert.ok(await jump.isVisible(), "reader remains detached as the resize finishes");
  },
);

void test("reaching the bottom by resize hides Jump to latest without following", async (t) => {
  const host = await startTranscriptHost(t);
  const session = await host.create();
  const paragraphs = Array.from({ length: 24 }, (_, i) => `Resize paragraph ${i + 1}.`);
  await waitForRun(
    host.client,
    session,
    await host.run(session, "Resize reading position", { text: paragraphs.join("\n\n") }),
  );
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const size = { width: 1000, height: 600 };
  const page = await host.browserPage(
    await browser.newContext({ viewport: size, reducedMotion: "reduce" }),
    session,
  );
  await visibleTranscriptText(page, paragraphs.at(-1)!);
  const port = page.getByRole("region", { name: "Conversation" });
  const jump = page.getByRole("button", { name: "Jump to latest" });
  await port.focus();
  await port.press("Home");
  await jump.focus();

  await page.setViewportSize({ ...size, height: 1800 });
  await visibleTranscriptText(page, paragraphs.at(-1)!);
  const gap = await port.evaluate((node) => node.scrollHeight - node.clientHeight - node.scrollTop);
  assert.ok(Math.abs(gap) <= 1, `the resize should reach the visual bottom, gap=${gap}`);
  await afterPaint(page);
  assert.equal(await jump.isVisible(), false, "the true tail is already visible");
  assert.ok(
    await port.evaluate((node) => node === document.activeElement),
    "a disappearing Jump to latest should return focus to the conversation",
  );

  await page.setViewportSize(size);
  await jump.waitFor();
  assert.equal(await port.evaluate((node) => node.scrollTop), 0, "resize did not restore follow");
});

async function frames(page: Page) {
  await page.evaluate(async () => {
    for (let i = 0; i < 8; i++)
      await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
  });
}

void test(
  "width-only resize preserves spacing between transcript blocks",
  { timeout: 120_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const session = await host.create();
    const first =
      "First answer line\n\nSecond answer line\n\nThird answer line\n\nFourth answer line";
    await waitForRun(
      host.client,
      session,
      await host.run(session, "First prompt", { text: first }),
    );
    await waitForRun(
      host.client,
      session,
      await host.run(session, "Following prompt", { text: "Following assistant reply" }),
    );
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const context = await browser.newContext({ viewport: { width: 800, height: 600 } });
    t.after(() => context.close());
    const page = await host.browserPage(context, session);
    const answer = page
      .locator("[data-transcript-block]")
      .filter({ hasText: "Fourth answer line" });
    const reply = page
      .locator("[data-transcript-block]")
      .filter({ hasText: "Following assistant reply" });
    await answer.waitFor();
    await reply.waitFor();
    await frames(page);
    const beforeAnswer = await answer.boundingBox();
    const beforeReply = await reply.boundingBox();
    assert.ok(beforeAnswer && beforeReply && beforeAnswer.height > 0 && beforeReply.height > 0);
    assert.ok(
      beforeReply.y >= beforeAnswer.y + beforeAnswer.height - 1,
      "initial blocks do not overlap",
    );

    await page.setViewportSize({ width: 790, height: 600 });
    await frames(page);
    const afterAnswer = await answer.boundingBox();
    const afterReply = await reply.boundingBox();
    assert.ok(afterAnswer && afterReply && afterAnswer.height > 0 && afterReply.height > 0);
    assert.equal(afterAnswer.height, beforeAnswer.height, "answer did not rewrap");
    assert.ok(
      afterReply.y >= afterAnswer.y + afterAnswer.height - 1,
      `reply overlaps answer: ${JSON.stringify({ afterAnswer, afterReply })}`,
    );
  },
);

void test(
  "scrolling at a resize-clamped true tail resumes following",
  { timeout: 120_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const session = await host.create();
    const paragraphs = Array.from({ length: 24 }, (_, index) => `Clamped paragraph ${index + 1}.`);
    await waitForRun(
      host.client,
      session,
      await host.run(session, "Clamped tail", { text: paragraphs.join("\n\n") }),
    );
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const size = { width: 1000, height: 600 };
    const page = await host.browserPage(
      await browser.newContext({ viewport: size, reducedMotion: "reduce" }),
      session,
    );
    await visibleTranscriptText(page, paragraphs.at(-1)!);
    const port = page.getByRole("region", { name: "Conversation" });
    const jump = page.getByRole("button", { name: "Jump to latest" });
    for (const method of ["wheel", "keyboard"] as const) {
      await port.focus();
      await port.press("Home");
      await jump.waitFor();
      await port.hover();
      const distance = await port.evaluate((node) => node.scrollHeight - node.clientHeight - 150);
      await page.mouse.wheel(0, distance);
      await page.waitForFunction(() => {
        const node = document.querySelector<HTMLElement>("[data-transcript]")!;
        const gap = node.scrollHeight - node.clientHeight - node.scrollTop;
        return gap > 100 && gap < 200;
      });
      await page.setViewportSize({ ...size, height: 800 });
      await afterPaint(page);
      const gap = await port.evaluate(
        (node) => node.scrollHeight - node.clientHeight - node.scrollTop,
      );
      assert.ok(Math.abs(gap) <= 1, `resize must clamp at the true tail, gap=${gap}`);
      assert.equal(await jump.isVisible(), false);
      if (method === "wheel") {
        await port.hover();
        await page.mouse.wheel(0, 100);
      } else {
        await port.focus();
        await port.press("End");
      }
      await afterPaint(page);
      await page.setViewportSize(size);
      await afterPaint(page);
      const dimensions = await port.evaluate((node) => ({
        maximum: node.scrollHeight - node.clientHeight,
        top: node.scrollTop,
      }));
      assert.ok(
        dimensions.maximum > 100,
        `the shrunken port must scroll: ${JSON.stringify(dimensions)}`,
      );
      const after = dimensions.maximum - dimensions.top;
      assert.ok(
        Math.abs(after) <= 1,
        `${method} at the clamped tail should resume follow, gap=${after}`,
      );
      assert.equal(await jump.isVisible(), false);
    }
  },
);

void test(
  "nested scrolling only resumes follow when it chains to the transcript",
  { timeout: 120_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const session = await host.create();
    const paragraphs = Array.from({ length: 24 }, (_, index) => `Nested paragraph ${index + 1}.`);
    await waitForRun(
      host.client,
      session,
      await host.run(session, "Nested scrolling", { text: paragraphs.join("\n\n") }),
    );
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const size = { width: 1000, height: 600 };
    const page = await host.browserPage(
      await browser.newContext({ viewport: size, reducedMotion: "reduce" }),
      session,
    );
    await visibleTranscriptText(page, paragraphs.at(-1)!);
    const port = page.getByRole("region", { name: "Conversation" });
    const jump = page.getByRole("button", { name: "Jump to latest" });
    await port.focus();
    await port.press("Home");
    await jump.waitFor();
    await port.hover({ position: { x: 5, y: 10 } });
    const distance = await port.evaluate((node) => node.scrollHeight - node.clientHeight - 150);
    await page.mouse.wheel(0, distance);
    await page.waitForFunction(() => {
      const node = document.querySelector<HTMLElement>("[data-transcript]")!;
      const gap = node.scrollHeight - node.clientHeight - node.scrollTop;
      return gap > 100 && gap < 200;
    });
    await page.setViewportSize({ ...size, height: 800 });
    await afterPaint(page);
    assert.equal(await jump.isVisible(), false);
    await port.evaluate((node) => {
      const nested = document.createElement("div");
      nested.id = "nested-scroll-regression";
      nested.style.cssText =
        "position:fixed;top:100px;left:100px;width:200px;height:120px;overflow-y:auto;z-index:1000";
      const content = document.createElement("div");
      content.style.height = "800px";
      nested.append(content);
      node.append(nested);
    });
    const nested = page.locator("#nested-scroll-regression");
    await nested.hover();
    await page.mouse.wheel(0, 100);
    await page.waitForFunction(
      () => document.querySelector("#nested-scroll-regression")!.scrollTop > 0,
    );
    await page.setViewportSize(size);
    await afterPaint(page);
    const gap = await port.evaluate(
      (node) => node.scrollHeight - node.clientHeight - node.scrollTop,
    );
    assert.ok(gap > 100, `nested scrolling must not resume follow, gap=${gap}`);
    await jump.waitFor();

    // Touch events also bubble from the nested scroller. Dispatch them separately
    // because Playwright's touchscreen API does not provide a swipe gesture.
    await page.setViewportSize({ ...size, height: 800 });
    await afterPaint(page);
    await nested.evaluate((node) => {
      const touch = (y: number) =>
        new Touch({ identifier: 1, target: node, clientX: 150, clientY: y });
      node.dispatchEvent(new TouchEvent("touchstart", { bubbles: true, touches: [touch(180)] }));
      node.dispatchEvent(new TouchEvent("touchmove", { bubbles: true, touches: [touch(140)] }));
    });
    await page.setViewportSize(size);
    await afterPaint(page);
    const touchGap = await port.evaluate(
      (node) => node.scrollHeight - node.clientHeight - node.scrollTop,
    );
    assert.ok(touchGap > 100, `nested touch must not resume follow, gap=${touchGap}`);

    // An inner scroller can explicitly suppress chaining at its boundary.
    await page.setViewportSize({ ...size, height: 800 });
    await afterPaint(page);
    await nested.evaluate((node: HTMLElement) => {
      node.scrollTop = node.scrollHeight;
      node.style.overscrollBehaviorY = "contain";
    });
    await nested.hover();
    await page.mouse.wheel(0, 100);
    await afterPaint(page);
    await page.setViewportSize(size);
    await afterPaint(page);
    const containedGap = await port.evaluate(
      (node) => node.scrollHeight - node.clientHeight - node.scrollTop,
    );
    assert.ok(
      containedGap > 100,
      `contained scrolling must not resume follow, gap=${containedGap}`,
    );

    // At the child's boundary, normal scroll chaining resumes follow.
    await page.setViewportSize({ ...size, height: 800 });
    await afterPaint(page);
    await nested.evaluate((node: HTMLElement) => {
      node.style.overscrollBehaviorY = "auto";
    });
    await nested.hover();
    await page.mouse.wheel(0, 100);
    await afterPaint(page);
    await page.setViewportSize(size);
    await afterPaint(page);
    const chainedGap = await port.evaluate(
      (node) => node.scrollHeight - node.clientHeight - node.scrollTop,
    );
    assert.ok(Math.abs(chainedGap) <= 1, `scroll chaining should resume follow, gap=${chainedGap}`);
  },
);
