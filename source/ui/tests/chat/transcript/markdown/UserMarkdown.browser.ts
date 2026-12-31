import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("TranscriptViewportFixture");

void test("claimed and placed Markdown fragments share a single user bubble", async (t) => {
  const page = await fixture.newPage(t, { reducedMotion: "reduce" });
  await page.goto(await fixture.url("?split"));
  await page.locator('[data-transcript-position-version="300"]').waitFor();
  await page.getByText("Send", { exact: true }).click();
  const parts = page.locator(".message-user");
  const shape = async () => {
    await parts.nth(1).waitFor();
    const [first, last] = await parts.evaluateAll((nodes) =>
      nodes.map((node) => {
        const { left, width, top, bottom } = node.getBoundingClientRect();
        const style = getComputedStyle(node);
        return {
          left,
          width,
          top,
          bottom,
          start: style.borderTopLeftRadius,
          end: style.borderBottomRightRadius,
        };
      }),
    );
    assert.ok(first && last);
    assert.equal(first.left, last.left);
    assert.equal(first.width, last.width);
    assert.equal(first.bottom, last.top);
    assert.notEqual(first.start, "0px");
    assert.equal(first.end, "0px");
    assert.equal(last.start, "0px");
    assert.notEqual(last.end, "0px");
    return first.width;
  };
  const claimed = await shape();
  await page.getByText("Acknowledge").click();
  await page.locator('[data-transcript-position-version="301"]').waitFor();
  assert.equal(await shape(), claimed);
});
