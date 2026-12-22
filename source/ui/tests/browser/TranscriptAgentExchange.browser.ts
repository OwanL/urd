import assert from "node:assert/strict";
import test from "node:test";
import { deferred } from "../support/Deferred.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";
import { afterPaint, recordTranscriptFrames, visibleTranscriptText } from "./TranscriptFrames.ts";

const fixture = viteBrowserFixture("TranscriptAgentExchangeFixture");
const marker = "This is the line the reader was looking at.";
const prompt = Array.from({ length: 8 }, (_, i) =>
  i === 5 ? marker : `Question line ${i + 1}.`,
).join("\n");
const answer = "The release notes match the changes.";
const askRead = "**/api/sessions/session/tool-calls/request-12/call-12?**";

for (const background of [true, false]) {
  const mode = background ? "background" : "foreground";
  void test(`newer work preserves the ${mode} agent exchange being inspected`, async (t) => {
    const page = await fixture.newPage(t);
    page.setDefaultTimeout(5_000);
    let reads = 0;
    const refresh = deferred<void>();
    t.after(() => refresh.resolve());
    await page.route(askRead, async (route) => {
      if (++reads > 1) await refresh.promise;
      const returned = new URL(route.request().url()).searchParams.get("returned") === "true";
      await route.fulfill({
        json: {
          input: JSON.stringify({ recipient: "Reviewer", prompt, wake: !background }),
          output: background && !returned ? "Started ask_agent#1" : answer,
          truncated: false,
          projectionFinal: true,
          inputTokens: null,
          outputTokens: null,
        },
      });
    });
    await page.goto(await fixture.url(background ? "?background" : ""));
    const port = page.getByRole("region", { name: "Conversation" });
    const surface = port.locator(".transcript-surface:not(.transcript-stage)");
    const exchange = surface.locator('[data-transcript-row="row-12"]');
    await exchange.evaluate((node) => node.scrollIntoView({ block: "center" }));
    await page.getByRole("button", { name: "Jump to latest" }).waitFor();
    await visibleTranscriptText(page, "Asked Reviewer");
    assert.equal(reads, 0, "scrolling through a question does not fetch the exchange");
    await exchange.getByRole("button").focus();
    const inspector = page.getByRole("dialog", { name: "Tool call details" });
    await inspector.getByText(marker, { exact: false }).waitFor();
    await inspector
      .getByText(background ? "Started ask_agent#1" : answer, { exact: true })
      .waitFor();
    await afterPaint(page);
    const stopRecording = await recordTranscriptFrames(page);
    await page.getByRole("button", { name: "Publish newer work" }).dispatchEvent("click");
    await port.and(page.locator('[data-transcript-position-version="2"]')).waitFor();
    await afterPaint(page);
    refresh.resolve();
    await afterPaint(page);
    const frames = await stopRecording();
    const nextRow = (frame: (typeof frames)[number]) =>
      frame.rows.find((row) => row.id === "row-13");
    const initial = nextRow(frames[0]!);
    assert.ok(initial && initial.top > 0, "the row beneath the exchange must be on screen");
    const published = frames.filter(({ positionVersion }) => positionVersion === "2");
    assert.ok(published.length > 1);
    for (const frame of published) {
      const question = frame.rows.find((row) => row.id === "row-12");
      assert.ok(question?.text.includes("Asked Reviewer"), "the visible question disappeared");
      const next = nextRow(frame);
      assert.ok(
        next && Math.abs(next.top - initial.top) <= 1,
        "the row beneath the exchange shifted",
      );
    }
    await visibleTranscriptText(page, "Asked Reviewer");
    await inspector.getByText(marker, { exact: false }).waitFor();
    await page.keyboard.press("Escape");
    if (background) {
      await page.getByRole("button", { name: "Jump to latest" }).click();
      const returned = surface.locator('[data-transcript-row="row-29"]').getByRole("button");
      await returned.press("Enter");
      await inspector.getByText("Returned", { exact: true }).waitFor();
      await inspector.getByText(answer, { exact: true }).waitFor();
    }
  });
}
