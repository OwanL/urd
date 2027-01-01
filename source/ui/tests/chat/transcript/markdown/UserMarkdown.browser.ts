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

void test("attachments stay inset above the first paragraph from claim through placement", async (t) => {
  const page = await fixture.newPage(t, { reducedMotion: "reduce" });
  await page.route("**/user-images/*", (route) =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: '<svg xmlns="http://www.w3.org/2000/svg" width="120" height="80"/>',
    }),
  );
  await page.goto(await fixture.url("?split&images"));
  await page.locator('[data-transcript-position-version="300"]').waitFor();
  await page.getByText("Send", { exact: true }).click();
  const images = page.getByAltText("Attached image");
  const check = async () => {
    await images.nth(1).waitFor();
    assert.equal(await images.count(), 2);
    const first = page.locator(".message-user").filter({ hasText: "Could we stop" });
    assert.equal(await first.getByAltText("Attached image").count(), 2);
    const layout = await first.evaluate((bubble) => {
      const image = bubble.querySelector("img")!.getBoundingClientRect();
      const text = bubble.querySelector(".transcript-markdown")!.getBoundingClientRect();
      const bounds = bubble.getBoundingClientRect();
      return {
        top: image.top - bounds.top,
        left: image.left - bounds.left,
        textLeft: text.left - bounds.left,
        gap: text.top - image.bottom,
      };
    });
    assert.ok(layout.top > 0 && layout.left > 0 && layout.gap > 0);
    assert.equal(layout.left, layout.textLeft);
    return layout;
  };
  const claimed = await check();
  await page.getByText("Acknowledge").click();
  await page.locator('[data-transcript-position-version="301"]').waitFor();
  assert.deepEqual(await check(), claimed);
});
