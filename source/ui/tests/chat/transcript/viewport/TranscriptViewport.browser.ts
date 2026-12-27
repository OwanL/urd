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

void test("a claimed message continues its entrance when placed in history", async (t) => {
  const page = await fixture.newPage(t, { reducedMotion: "no-preference" });
  await page.goto(await fixture.url());
  await page.locator('[data-transcript-position-version="300"]').waitFor();
  await afterPaint(page);
  await page.evaluate(() => {
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (frames, options) {
      const animation = animate.call(this, frames, options);
      if (this.querySelector(".message-user")) animation.pause();
      return animation;
    };
  });
  await page.getByText("Send", { exact: true }).click();
  const before = await page.locator(".message-user").evaluate((bubble) => {
    const tail = bubble.closest("[data-live-height-tail]")!;
    const [animation] = tail.getAnimations();
    if (!animation) throw new Error("Expected a pending entrance");
    animation.currentTime = 70;
    return tail.getBoundingClientRect().height;
  });
  assert.ok(before > 0);
  await page.getByText("Acknowledge").click();
  await page.locator('[data-transcript-position-version="301"]').waitFor();
  await afterPaint(page);
  const row = page.locator('[data-transcript-row="row-300"]');
  const height = await row.evaluate((element) => element.getBoundingClientRect().height);
  assert.ok(Math.abs(height - before) <= 1, `handoff jumped from ${before} to ${height}`);
  assert.equal(await page.locator(".message-user").count(), 1);
});
