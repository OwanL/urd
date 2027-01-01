import assert from "node:assert/strict";
import test from "node:test";
import { chromiumFixture } from "../../../support/ChromiumFixture.ts";
import { afterPaint } from "../../../support/AfterPaint.ts";
import { transcriptHostFixture, waitForRun } from "../TranscriptHost.ts";

const chromium = chromiumFixture();
const getHost = transcriptHostFixture();

void test("one code fence scrolls horizontally as a unit without moving the next fence", async (t) => {
  const host = await getHost();
  const session = await host.create();
  const line = 'const walk = { start: "City Centre", end: "Shelly Bay", duration: 45 };';
  // The continuation is too short to scroll by itself. It must still pan with the fence.
  const rows = Array.from({ length: 66 }, (_, i) => (i < 40 ? `${line} // ${i}` : `walk(${i});`));
  const run = await host.run(session, "Compare routes", {
    text: ["```js", ...rows, "```", "", "```js", line, "```"].join("\n"),
    chunkSize: 4096,
  });
  await waitForRun(host.client, session, run);
  const page = await host.browserPage(
    await chromium.newContext(t, { viewport: { width: 390, height: 1800 } }),
    session,
  );
  const parts = page.locator("pre");
  await parts.nth(2).waitFor();
  assert.deepEqual(
    await parts.evaluateAll((nodes) =>
      nodes.map((node) => getComputedStyle(node).scrollbarWidth !== "none"),
    ),
    [false, true, true],
    "only the end of each fence should show a horizontal scrollbar",
  );
  const offsets = () => parts.evaluateAll((nodes) => nodes.map((node) => node.scrollLeft));
  await parts.first().evaluate((node) => node.scrollTo(120, 0));
  await afterPaint(page);
  assert.deepEqual(await offsets(), [120, 120, 0]);
  await parts.nth(1).evaluate((node) => node.scrollTo(40, 0));
  await afterPaint(page);
  assert.deepEqual(await offsets(), [40, 40, 0]);
});

void test("an unclosed inline-code span is projected only while assistant text streams", async (t) => {
  const host = await getHost();
  const session = await host.create();
  const page = await host.browserPage(
    await chromium.newContext(t, { viewport: { width: 760, height: 900 } }),
    session,
  );
  // Intentionally omit the closing tick. The final parser must restore the literal.
  const text = "Set `URD_DEFAULT_WORKSPACE_DIRECTORY";
  const run = await host.run(session, "Show the variable", { text, chunkSize: 3, delayMs: 70 });
  const reply = page.locator(".message-assistant").last();
  const code = reply.locator('code[data-kind="inlineCode"]');
  await code.filter({ hasText: "URD" }).waitFor();
  await waitForRun(host.client, session, run);
  await code.waitFor({ state: "detached" });
  assert.equal(await reply.locator(".transcript-markdown").textContent(), text);
});
