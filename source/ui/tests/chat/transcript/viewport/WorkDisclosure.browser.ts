import assert from "node:assert/strict";
import test from "node:test";
import { afterPaint } from "../../../support/AfterPaint.ts";
import { chromiumFixture } from "../../../support/ChromiumFixture.ts";
import { startTranscriptHost, waitForRun } from "../TranscriptHost.ts";

const chromium = chromiumFixture();

void test("the expanded work disclosure scrolls away with the transcript", async (t) => {
  const host = await startTranscriptHost(t);
  const session = await host.create();
  const steps = Array.from({ length: 36 }, (_, i) => `Checking result ${i}.`);
  host.model.enqueue({
    text: steps.join("\n\n"),
    chunkSize: 4096,
    toolCall: { id: "check", name: "read", arguments: { path: "missing-fixture" } },
  });
  host.model.enqueue({ text: "Final answer." });
  await waitForRun(host.client, session, await host.run(session, "Check the results"));
  const page = await host.browserPage(
    await chromium.newContext(t, { viewport: { width: 900, height: 650 } }),
    session,
  );
  const port = page.getByRole("region", { name: "Conversation" });
  const work = page.getByRole("button", { name: /Worked for/ });
  const expanded = page.getByRole("button", { name: /Worked for/, expanded: true });
  await port.evaluate((node) => (node.scrollTop = 0));
  await afterPaint(page);
  const closed = (await work.boundingBox())!;
  await work.press("Enter");
  await expanded.waitFor();
  await afterPaint(page);
  const initial = (await work.boundingBox())!;
  assert.ok(
    Math.abs(initial.y - closed.y) <= 1,
    `opening moved the heading from ${closed.y} to ${initial.y}`,
  );
  const top = (await port.boundingBox())!.y;
  await port.evaluate((node) => (node.scrollTop = 240));
  await afterPaint(page);
  const scrolled = (await work.boundingBox())!;
  assert.ok(scrolled.y + scrolled.height <= top, "the heading should be above the conversation");

  await port.evaluate((node) => (node.scrollTop = 0));
  await afterPaint(page);
  assert.equal((await work.boundingBox())!.y, initial.y);
  await work.press("Space");
  await page.getByRole("button", { name: /Worked for/, expanded: false }).waitFor();
  assert.ok(await work.evaluate((button) => button === document.activeElement));
  await page.keyboard.press("Enter");
  await expanded.waitFor();
});
