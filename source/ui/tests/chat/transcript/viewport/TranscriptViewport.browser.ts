import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";
import { afterPaint } from "../../../support/AfterPaint.ts";
import { assertStableRows, recordTranscriptFrames } from "../TranscriptFrames.ts";

const fixture = viteBrowserFixture("TranscriptViewportFixture");

void test(
  "transcript keeps native navigation, bounded rows and reading position through updates and resize",
  { timeout: 30_000 },
  async (t) => {
    const page = await fixture.newPage(t, {
      viewport: { width: 900, height: 700 },
      reducedMotion: "reduce",
    });
    await page.goto(await fixture.url());
    const port = page.getByRole("region", { name: "Conversation" });
    await port.getByText("Message 299:", { exact: false }).waitFor();
    await page.waitForFunction(() =>
      document.querySelector('[data-transcript-position-version="300"]'),
    );
    await afterPaint(page);
    assert.equal(await page.locator("[data-transcript]").count(), 1);
    assert.equal(await page.getByRole("slider", { name: "Transcript position" }).count(), 0);
    const mounted = () => port.locator("[data-transcript-block]").count();
    assert.ok((await mounted()) < 300, "tail renders only a bounded slice");
    await port.focus();
    await port.evaluate((node) => {
      // A programmatic scrollend can precede the end of Chromium's PageUp animation.
      // Wait for scroll events to become quiet rather than accepting the first scrollend.
      let timer: number;
      const onScroll = () => {
        clearTimeout(timer);
        timer = window.setTimeout(() => {
          node.removeEventListener("scroll", onScroll);
          node.dataset.testScrollSettled = "true";
        }, 200);
      };
      node.addEventListener("scroll", onScroll);
    });
    await page.keyboard.press("PageUp");
    await page.waitForFunction(
      () =>
        document.querySelector<HTMLElement>("[data-transcript]")?.dataset.testScrollSettled ===
        "true",
    );
    const jump = page.getByRole("button", { name: "Jump to latest" });
    await jump.waitFor();
    const anchor = await port.evaluate((node) => {
      const top = node.getBoundingClientRect().top;
      const row = [...node.querySelectorAll<HTMLElement>("[data-transcript-block]")].find(
        (row) => row.getBoundingClientRect().bottom > top,
      )!;
      return { id: row.dataset.transcriptBlock!, top: row.getBoundingClientRect().top - top };
    });
    const stopRecording = await recordTranscriptFrames(page, { recordMissing: true });
    await page.getByRole("button", { name: "Append" }).click();
    await page.waitForFunction(() =>
      document.querySelector('[data-transcript-position-version="301"]'),
    );
    await afterPaint(page);
    assertStableRows(await stopRecording(), 301);
    const anchoredRow = port.locator(`[data-transcript-block="${anchor.id}"]`);
    const top = await anchoredRow.evaluate((row) => {
      const viewport = row.closest<HTMLElement>("[data-transcript]")!;
      return row.getBoundingClientRect().top - viewport.getBoundingClientRect().top;
    });
    assert.ok(Math.abs(top - anchor.top) <= 1, "appending preserves the detached reading anchor");
    assert.ok(await jump.isVisible(), "appending while detached does not resume following");
    await page.evaluate(() => {
      document.querySelector<HTMLElement>("main")!.style.width = "600px";
    });
    await page.waitForFunction(
      () => document.querySelector("main")!.getBoundingClientRect().width === 600,
    );
    assert.ok(await jump.isVisible());
    await jump.click();
    await port.getByText("Message 300:", { exact: false }).waitFor();
    await jump.waitFor({ state: "hidden" });
    assert.ok((await mounted()) < 301, "returning to tail keeps mounted work bounded");
  },
);

void test("edge fades track the scrollbar without passing its width to transcript rows", async (t) => {
  const page = await fixture.newPage(t, { reducedMotion: "reduce" });
  await page.goto(await fixture.url());
  const port = page.getByRole("region", { name: "Conversation" });
  await port.waitFor();
  await afterPaint(page);
  assert.equal(
    await port.evaluate((node) => getComputedStyle(node).getPropertyValue("--transcript-gutter")),
    "",
    "scrollbar measurements must not be inherited by the transcript",
  );
  const fades = page.locator(".transcript-edge-fades");
  const background = () => fades.evaluate((node) => getComputedStyle(node).backgroundImage);
  assert.notEqual(await background(), "none");
  assert.equal(await fades.evaluate((node) => getComputedStyle(node).pointerEvents), "none");
  for (const width of ["thin", "none"]) {
    await port.evaluate((node, width) => (node.style.scrollbarWidth = width), width);
    await afterPaint(page);
    assert.equal(
      await fades.evaluate((node) => node.clientWidth),
      await port.evaluate((node) => node.clientWidth),
      "the fades stop before the native scrollbar",
    );
  }
  await port.focus();
  assert.ok(await fades.isHidden(), "the fades must not obscure keyboard focus");
  await port.blur();
  await page.emulateMedia({ forcedColors: "active" });
  assert.equal(await background(), "none");
});

void test("a transiently shorter row does not detach the following transcript", async (t) => {
  const page = await fixture.newPage(t, { reducedMotion: "reduce" });
  await page.goto(await fixture.url());
  const port = page.getByRole("region", { name: "Conversation" });
  const tail = port.locator('[data-transcript-block="row-299"]');
  await tail.waitFor();
  await afterPaint(page);
  await tail.evaluate((row) => {
    // A layout read between removing a preview and restoring its space for an
    // animation can clamp scrollTop, even though the final height hasn't changed.
    row.style.display = "none";
    row.getBoundingClientRect();
    row.style.removeProperty("display");
  });
  await afterPaint(page);
  await page.getByRole("button", { name: "Append" }).click();
  await page.locator('[data-transcript-position-version="301"]').waitFor();
  await afterPaint(page);
  const jump = page.getByRole("button", { name: "Jump to latest" });
  const assertAtTail = async () => {
    const gap = await port.evaluate(
      (node) => node.scrollHeight - node.clientHeight - node.scrollTop,
    );
    assert.ok(Math.abs(gap) <= 1, `the transcript stopped ${gap}px above the latest message`);
    assert.equal(await jump.count(), 0);
  };
  await assertAtTail();

  // A lasting collapse must still move the new bottom into view, without blank space.
  const before = await port.evaluate((node) => node.scrollTop);
  await tail.evaluate((row) => (row.style.display = "none"));
  await afterPaint(page);
  const after = await port.evaluate((node) => node.scrollTop);
  assert.ok(after < before, "the old scroll range was retained after the row collapsed");
  await assertAtTail();
  await tail.evaluate((row) => row.style.removeProperty("display"));
  await afterPaint(page);
  await assertAtTail();

  // Even a short, direct scroll up should still detach.
  await port.evaluate((node) => (node.scrollTop -= 8));
  await jump.waitFor();
});

function pauseMessageAnimations() {
  const animate = Element.prototype.animate;
  Element.prototype.animate = function (frames, options) {
    const animation = animate.call(this, frames, options);
    if (this.querySelector(".message-user")) {
      // pause() takes effect on a frame. Pin the initial geometry even on a busy renderer.
      animation.pause();
      animation.currentTime = 0;
    }
    return animation;
  };
}

const motionPage = fixture.serialPage({ reducedMotion: "no-preference" });

void test("automatic work folding closes the space above the answer without a jump", async () => {
  const page = await motionPage();
  await page.goto(await fixture.url("?work"));
  const answer = page.locator('[data-transcript] [data-transcript-row="row-3"]');
  await answer.waitFor();
  await afterPaint(page);
  const before = (await answer.boundingBox())!.y;
  await page.evaluate(() => {
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (frames, options) {
      const animation = animate.call(this, frames, options);
      if (this.matches('[data-transcript-kind="workedFor"]')) {
        animation.pause();
        animation.currentTime = 0;
      }
      return animation;
    };
  });
  await page.getByRole("button", { name: "Complete" }).click();
  const work = page.locator('[data-transcript] [data-transcript-kind="workedFor"]');
  await work.waitFor();
  await afterPaint(page);
  assert.ok(Math.abs((await answer.boundingBox())!.y - before) <= 1, "answer moved on handoff");
  assert.ok(await work.locator('[inert][aria-hidden="true"]').count());
  const handoff = await work.evaluate((row) => {
    for (const animation of row.getAnimations({ subtree: true })) {
      animation.pause();
      animation.currentTime = 100;
    }
    const details = row.querySelector("[data-work-fold]")!;
    const summary = row.querySelector("[data-live-height-content]")!;
    return {
      lastEdge: details.lastElementChild!.getBoundingClientRect().bottom,
      answerEdge: row.getBoundingClientRect().bottom,
      details: Number(getComputedStyle(details).opacity),
      summary: Number(getComputedStyle(summary).opacity),
    };
  });
  assert.ok(
    Math.abs(handoff.lastEdge - handoff.answerEdge) <= 1,
    "outgoing details should stay anchored just above the answer",
  );
  assert.ok(handoff.details > 0 && handoff.summary > 0, "no empty interval before the summary");
  await afterPaint(page);
  const during = (await answer.boundingBox())!.y;
  await page.emulateMedia({ reducedMotion: "reduce" });
  await work.locator("[inert]").waitFor({ state: "detached" });
  const after = (await answer.boundingBox())!.y;
  assert.ok(
    before > during && during > after,
    `expected continuous collapse: ${before}, ${during}, ${after}`,
  );
  await page.emulateMedia({ reducedMotion: "no-preference" });
});

async function sendMessage(query = "") {
  const page = await motionPage();
  await page.goto(await fixture.url(query));
  await page.locator('[data-transcript-position-version="300"]').waitFor();
  await afterPaint(page);
  await page.evaluate(pauseMessageAnimations);
  await page.getByText("Send", { exact: true }).click();
  return page;
}

void test("an outgoing bubble rises from the bottom edge of the scrolling conversation", async () => {
  const page = await sendMessage();
  const port = page.locator('[data-transcript-position-version="300"]');
  const bubble = port.locator(".message-user");
  await bubble.waitFor({ state: "attached" });
  await afterPaint(page);
  const inset = () =>
    bubble.evaluate(
      (node) =>
        node.closest("[data-transcript]")!.getBoundingClientRect().bottom -
        node.getBoundingClientRect().top,
    );
  assert.ok(
    Math.abs(await inset()) <= 1,
    "the bubble starts at the composer, not above the bottom padding",
  );
  await bubble.evaluate((node) => {
    node.closest("[data-live-height-tail]")!.getAnimations()[0]!.currentTime = 28;
  });
  await afterPaint(page);
  const distance = await bubble.evaluate((node) => {
    const row = node.closest("[data-live-height-tail]")!;
    const progress = row.getAnimations()[0]!.effect!.getComputedTiming().progress!;
    const padding = getComputedStyle(row.closest(".transcript-messages")!).paddingBottom;
    return progress * (node.getBoundingClientRect().height + parseFloat(padding));
  });
  assert.ok(Math.abs((await inset()) - distance) <= 1, "the padding follows the same easing");
  assert.ok(
    await bubble.evaluate((node) => {
      const { left, width } = node.getBoundingClientRect();
      const { bottom } = node.closest("[data-transcript]")!.getBoundingClientRect();
      return node.contains(document.elementFromPoint(left + width / 2, bottom - 1));
    }),
    "no strip of background cuts off the bottom of the entering bubble",
  );
});

void test("a claimed message continues its entrance when placed in history", async () => {
  const page = await sendMessage();
  const textSize = () =>
    page.locator(".message-user").evaluate((bubble) => {
      const text = bubble.querySelector("[data-text-kind]")!;
      return getComputedStyle(text).fontSize;
    });
  const previewSize = await textSize();
  const before = await page.locator(".message-user").evaluate((bubble) => {
    const tail = bubble.closest("[data-live-height-tail]")!;
    const [animation] = tail.getAnimations();
    if (!animation) throw new Error("Expected a pending entrance");
    animation.currentTime = 50;
    return tail.getBoundingClientRect().height;
  });
  assert.ok(before > 0);
  await afterPaint(page);
  const top = () =>
    page.locator(".message-user").evaluate((bubble) => bubble.getBoundingClientRect().top);
  const claimedTop = await top();
  await page.getByText("Acknowledge").click();
  await page.locator('[data-transcript-position-version="301"]').waitFor();
  await afterPaint(page);
  const row = page.locator('[data-transcript-row="row-300"]');
  const height = await row.evaluate((element) => element.getBoundingClientRect().height);
  assert.ok(Math.abs(height - before) <= 1, `handoff jumped from ${before} to ${height}`);
  assert.equal(await row.locator(".response-header").count(), 1);
  const elapsed = await row.evaluate((element) => element.getAnimations()[0]!.currentTime);
  assert.equal(elapsed, 50, "adding the response header must not restart the entrance");
  assert.ok(
    Math.abs((await top()) - claimedTop) <= 1,
    "the bubble itself stays in place at handoff",
  );
  await row.evaluate((element) => {
    element.getAnimations()[0]!.currentTime = 66;
  });
  await afterPaint(page);
  assert.ok((await top()) < claimedTop - 1, "the bubble keeps rising on the next frame");
  assert.equal(await textSize(), previewSize);
  assert.equal(await page.locator(".message-user").count(), 1);
});

void test("a fast question cannot share the entering model header's paint area", async () => {
  const page = await sendMessage();
  await page.getByText("Acknowledge").click();
  await page.locator('[data-transcript-position-version="301"]').waitFor();
  const row = page.locator('[data-transcript-row="row-300"]');
  await row.evaluate((node) => {
    node.getAnimations()[0]!.currentTime = 110;
  });
  await page.getByText("Question", { exact: true }).click();
  await page.locator("[data-streaming-draft]").waitFor();
  const overlap = await row.evaluate((node) => {
    const header = node.querySelector(".response-header")!.getBoundingClientRect();
    const tool = document.querySelector(".tool-row")!.getBoundingClientRect();
    const style = getComputedStyle(node);
    const edge = node.getBoundingClientRect().bottom + parseFloat(style.overflowClipMargin);
    return Math.min(header.bottom, edge) - tool.top;
  });
  assert.ok(overlap < 1, `model header painted ${overlap}px into the question`);
});

void test("splitting an entering message does not move it away from the composer", async () => {
  const page = await sendMessage("?split");
  const bubbles = page.locator(".message-user");
  await bubbles.nth(1).evaluate((bubble) => {
    const tail = bubble.closest("[data-live-height-tail]")!;
    tail.getAnimations()[0]!.currentTime = 20;
  });
  await afterPaint(page);
  const top = () => bubbles.first().evaluate((bubble) => bubble.getBoundingClientRect().top);
  const before = await top();
  const edge = await page
    .locator("[data-transcript]")
    .evaluate((port) => port.getBoundingClientRect().bottom);
  assert.ok(before > edge - 42 && before < edge);
  await page.getByText("Acknowledge").click();
  await page.locator('[data-transcript-position-version="301"]').waitFor();
  await afterPaint(page);
  const after = await top();
  assert.ok(Math.abs(after - before) <= 1, `the bubble moved from ${before} to ${after}`);
  for (const time of [24, 42, 70, 130]) {
    await bubbles.evaluateAll((nodes, time) => {
      for (const node of nodes)
        node.closest("[data-transcript-row]")!.getAnimations()[0]!.currentTime = time;
    }, time);
    await afterPaint(page);
    const [first, second] = await bubbles.evaluateAll((nodes) =>
      nodes.map((node) => {
        const { top, bottom, left, width } = node.getBoundingClientRect();
        const y = Math.min(
          bottom,
          node.closest("[data-transcript]")!.getBoundingClientRect().bottom,
        );
        const visible =
          y - top < 2 || node.contains(document.elementFromPoint(left + width / 2, y - 1));
        return { top, bottom, visible };
      }),
    );
    assert.ok(
      second!.top >= Math.min(edge, first!.bottom) - 1,
      "the next block must not cover the first",
    );
    assert.ok(first!.visible && second!.visible, `no strip clips the blocks at ${time}ms`);
  }
});

async function splitPreview(query: string, elapsed?: number) {
  const page = await sendMessage(query);
  const bubbles = page.locator(".message-user");
  await bubbles.nth(1).evaluate((bubble, elapsed) => {
    const tail = bubble.closest("[data-live-height-tail]")!;
    const animation = tail.getAnimations()[0]!;
    if (elapsed === undefined) animation.finish();
    else animation.currentTime = elapsed;
  }, elapsed);
  await afterPaint(page);
  return page;
}

void test("a tall message keeps its visible tail when only its continuation is mounted", async () => {
  for (const elapsed of [undefined, 100]) {
    const page = await splitPreview("?split&header&tall", elapsed);
    const port = page.locator("[data-transcript]");
    const height = (await port.boundingBox())!.height;
    const bubble = port.locator(".message-user").last();
    const before = (await bubble.boundingBox())!;
    assert.ok(before.height > height);
    await page.getByText("Acknowledge").click();
    await page.locator('[data-transcript-position-version="301"]').waitFor();
    await afterPaint(page);
    const tail = port.locator('[data-transcript-row="row-300"]').last();
    assert.ok((await tail.boundingBox())!.height > height, "do not replay the entrance from zero");
    const after = (await bubble.boundingBox())!;
    assert.ok(Math.abs(after.y - before.y) <= 1, `message jumped from ${before.y} to ${after.y}`);
    const clock = await tail.evaluate((row) => row.getAnimations()[0]?.currentTime);
    assert.equal(clock, elapsed ?? 0, "only an unfinished preview lends its clock to the header");
  }
});

void test("placing a multi-block message preserves the visible part of each block", async () => {
  const page = await splitPreview("?split&header");
  const geometry = (selector: string) =>
    page.locator(selector).evaluateAll((blocks) =>
      blocks.map((block) => {
        const { top, height } = block.getBoundingClientRect();
        return { top, height };
      }),
    );
  const before = await geometry(".message-user");
  assert.equal(before.length, 2);
  await page.getByText("Acknowledge").click();
  await page.locator('[data-transcript-position-version="301"]').waitFor();
  await afterPaint(page);
  const placed = await geometry('[data-transcript-row="row-300"]');
  const fragments = await geometry(".message-user");
  assert.equal(
    fragments[1]!.top,
    fragments[0]!.top + fragments[0]!.height,
    "no gap above the header",
  );
  assert.equal(placed.length, before.length);
  for (const [index, { top, height }] of before.entries()) {
    assert.ok(Math.abs(placed[index]!.top - top) <= 1, `block ${index} moved`);
    assert.ok(Math.abs(placed[index]!.height - height) <= 1, `block ${index} resized`);
  }
});
