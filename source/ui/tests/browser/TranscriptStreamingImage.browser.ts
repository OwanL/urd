import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

async function streamingImageFixture(t: TestContext) {
  const server = await createServer({
    configFile: false,
    server: { port: 0, watch: null },
    appType: "custom",
  });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url?.split("?")[0] !== "/streaming-image") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/TranscriptStreamingImageFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  page.setDefaultTimeout(5_000);
  const url = `${server.resolvedUrls!.local[0]}streaming-image`;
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
  const original = await image.elementHandle();
  const source = await image.getAttribute("src");
  const openImage = surface.getByRole("link", { name: "Open image: Inline screenshot" });
  await openImage.focus();
  await image.evaluate((node: HTMLImageElement) => node.decode());
  const next = page.getByRole("button", { name: "Next publication" });
  for (const update of [1, 2, 3]) {
    await next.dispatchEvent("click");
    await surface.getByText(`Publication ${update}`).waitFor();
    assert.equal(
      await original!.evaluate((node) => node.isConnected),
      true,
      `publication ${update} detached the image`,
    );
    assert.equal(await image.getAttribute("src"), source);
    assert.ok(await openImage.evaluate((node) => document.activeElement === node));
    assert.deepEqual(requests, ["?historyRevision=0"]);
  }
  await next.click();
  await surface.getByText("Publication 4").waitFor();
  await image.waitFor();
  assert.equal(await original!.evaluate((node) => node.isConnected), false);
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
