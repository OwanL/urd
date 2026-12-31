import assert from "node:assert/strict";
import test from "node:test";
import { afterPaint } from "../../../support/AfterPaint.ts";
import { chromiumFixture } from "../../../support/ChromiumFixture.ts";
import { startTranscriptHost, waitForRun } from "../TranscriptHost.ts";

const chromium = chromiumFixture();

void test("expanded work sticks inside the conversation and returns focus on collapse", async (t) => {
  const host = await startTranscriptHost(t);
  const session = await host.create();
  const steps = Array.from({ length: 36 }, (_, i) => `Checking result ${i}.`);
  steps[12] = "[This link must not be clickable behind the header](https://example.org/)";
  host.model.enqueue({
    text: steps.join("\n\n"),
    chunkSize: 4096,
    toolCall: { id: "check", name: "read", arguments: { path: "missing-fixture" } },
  });
  host.model.enqueue({ text: `Final answer.\n\n${"Further details.\n\n".repeat(20)}` });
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
  const marker = (await port.evaluate((node) => node.scrollTop)) + initial.y - top;
  const scrollTo = async (offset: number) => {
    await port.evaluate((node, y) => (node.scrollTop = y), marker + offset);
    await afterPaint(page);
  };
  for (const offset of [8, 48, 160]) {
    await scrollTo(offset);
    const pinned = (await work.boundingBox())!;
    assert.ok(Math.abs(pinned.y - top) <= 1, `header at ${pinned.y}, expected ${top}`);
    assert.equal(pinned.x, initial.x);
  }
  await page.keyboard.press("Tab");
  const preparation = port.getByRole("button", { name: /Preparation/ });
  assert.ok(await preparation.evaluate((button) => button === document.activeElement));
  await afterPaint(page);
  await page.keyboard.press("Shift+Tab");
  assert.ok(await work.evaluate((button) => button === document.activeElement));
  await scrollTo(160);
  await work.hover();
  const before = await port.evaluate((node) => node.scrollTop);
  await page.mouse.wheel(0, 100);
  await page.waitForFunction(
    (y) => document.querySelector("[data-transcript]")!.scrollTop > y,
    before,
  );
  await port.getByRole("link").evaluate((link) => {
    const node = link.closest("[data-transcript]")!;
    node.scrollTop += link.getBoundingClientRect().top - node.getBoundingClientRect().top - 8;
  });
  await afterPaint(page);
  const covered = await port.getByRole("link").evaluate((link) => {
    const rect = link.getBoundingClientRect();
    return !document.elementFromPoint(rect.right - 10, rect.top + 6)?.closest("a");
  });
  assert.ok(covered, "the opaque header must intercept clicks over hidden content");
  await port.evaluate((node) => (node.scrollTop = node.scrollHeight));
  const answer = port.getByText("Final answer.", { exact: true });
  await answer.evaluate((element) => {
    const node = element.closest("[data-transcript]")!;
    node.scrollTop += element.getBoundingClientRect().top - node.getBoundingClientRect().top - 18;
  });
  await afterPaint(page);
  const edge = (await work.boundingBox())!;
  assert.ok(
    edge.y + edge.height <= (await answer.boundingBox())!.y,
    "work must not cover the reply",
  );
  await port.evaluate((node) => (node.scrollTop += 64));
  await afterPaint(page);
  assert.equal(await page.locator(".transcript-pinned-work").count(), 0, "the reply ends the pin");
  await scrollTo(160);
  await work.press("Space");
  await page.getByRole("button", { name: /Worked for/, expanded: false }).waitFor();
  assert.ok(await work.evaluate((button) => button === document.activeElement));
  await page.keyboard.press("Enter");
  await expanded.waitFor();
});
