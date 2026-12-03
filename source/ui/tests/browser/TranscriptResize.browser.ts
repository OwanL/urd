import assert from "node:assert/strict";
import test from "node:test";
import { chromium, type Page } from "playwright";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";
import { visibleTranscriptText } from "./TranscriptFrames.ts";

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
