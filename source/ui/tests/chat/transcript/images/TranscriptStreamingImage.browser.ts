import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("TranscriptStreamingImageFixture");

async function streamingImageFixture(t: TestContext) {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(5_000);
  const url = await fixture.url();
  const surface = page.locator(".transcript-surface:not(.transcript-stage)");
  return { page, surface, url };
}

void test("streamed transcript updates keep the visible image and its decoded URL", async (t) => {
  const { page, surface, url } = await streamingImageFixture(t);
  const requests: string[] = [];
  await page.route("**/markdown-images/**", async (route) => {
    requests.push(new URL(route.request().url()).search);
    await route.fulfill({
      contentType: "image/png",
      body: Buffer.from(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aXioAAAAASUVORK5CYII=",
        "base64",
      ),
    });
  });
  await page.goto(url);
  const image = surface.getByRole("img", { name: "Inline screenshot" });
  await image.waitFor();
  const original = (await image.elementHandle())!;
  const openImage = surface.getByRole("link", { name: "Open image: Inline screenshot" });
  await openImage.focus();
  const source = await image.evaluate(async (node: HTMLImageElement) => {
    await node.decode();
    return node.src;
  });
  const next = page.getByRole("button", { name: "Next publication" });
  for (const update of [1, 2]) {
    await next.dispatchEvent("click");
    await surface.getByText(`Publication ${update}`).waitFor();
    assert.equal(
      await original.evaluate((node) => node.isConnected),
      true,
      `publication ${update} detached the image`,
    );
    assert.equal(await image.evaluate((node: HTMLImageElement) => node.src), source);
    assert.ok(await openImage.evaluate((node) => document.activeElement === node));
    assert.deepEqual(requests, ["?historyRevision=0"]);
  }
  await next.dispatchEvent("click");
  await surface.getByText("Publication 3").waitFor();
  await image.evaluate((node: HTMLImageElement) => node.decode());
  assert.equal(await original.evaluate((node) => node.isConnected), false);
  assert.deepEqual(requests, ["?historyRevision=0", "?historyRevision=1"]);
});

void test("a clipped tail reveals the measured surface if retained content underfills", async (t) => {
  const { page, surface, url } = await streamingImageFixture(t);
  await page.route("**/markdown-images/**", (route) => route.fulfill({ status: 404 }));
  await page.goto(`${url}?clipped`);
  const expanded = surface.getByText("Expanded details");
  await expanded.waitFor();
  await surface.getByRole("button", { name: "Toggle details" }).dispatchEvent("click");
  await expanded.waitFor({ state: "detached" });
  await page.getByRole("button", { name: "Next publication" }).dispatchEvent("click");
  await surface.getByText("Publication 1").waitFor();
  await expanded.waitFor();
});
