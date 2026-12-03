import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Page } from "playwright";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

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
