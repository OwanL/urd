import assert from "node:assert/strict";
import test from "node:test";
import { afterPaint } from "../../../support/AfterPaint.ts";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const browser = viteBrowserFixture("TranscriptWindowImageFixture");

void test("a visible image survives scrolling, adjacent pages and returning to latest", async (t) => {
  const page = await browser.newPage(t, { reducedMotion: "reduce" });
  page.setDefaultTimeout(5_000);
  let requests = 0;
  await page.route("**/markdown-images/**", (route) => {
    requests++;
    return route.fulfill({
      contentType: "image/png",
      body: Buffer.from(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aXioAAAAASUVORK5CYII=",
        "base64",
      ),
    });
  });
  await page.goto(await browser.url());
  const port = page.getByRole("region", { name: "Conversation" });
  const image = port.getByRole("img", { name: "Screenshot" });
  const original = (await image.elementHandle())!;
  const source = await image.getAttribute("src");
  const position = () =>
    image.evaluate((node) => {
      const bounds = node.getBoundingClientRect();
      const viewport = node.closest("[data-transcript]")!.getBoundingClientRect();
      return {
        index: Number(
          node.closest<HTMLElement>("[data-transcript-block]")!.dataset.transcriptIndex,
        ),
        top: bounds.top - viewport.top,
        visible: bounds.top >= viewport.top && bounds.bottom <= viewport.bottom,
      };
    });
  const apply = async (name: string, version: number) => {
    await page.getByRole("button", { name, exact: true }).click();
    await page.locator(`[data-transcript-position-version="${version}"]`).waitFor();
    await afterPaint(page);
    assert.ok(await original.evaluate((node) => node.isConnected), `${name} detached the image`);
    assert.equal(await image.getAttribute("src"), source);
    assert.equal(requests, 1);
    assert.ok((await position()).visible);
  };

  const initial = await position();
  await port.evaluate((node) => (node.scrollTop -= 40));
  await afterPaint(page);
  await apply("Anchor", 2);
  assert.ok((await position()).top > initial.top);
  await port.evaluate((node) => (node.scrollTop -= 300));
  await afterPaint(page);
  const before = await position();
  await apply("Older", 3);
  const after = await position();
  assert.equal(after.index, before.index + 5);
  assert.ok(Math.abs(after.top - before.top) <= 1, "paging moved the visible image");
  await apply("Latest", 4);
  assert.ok(Math.abs((await position()).top - initial.top) <= 1);
});
