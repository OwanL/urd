import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer } from "vite";

void test(
  "managed GIFs animate and pasted images decode on demand without shifting layout",
  { timeout: 30_000 },
  async (t) => {
    const server = await createServer({
      configFile: false,
      server: { port: 0 },
      appType: "custom",
    });
    let browser: Browser | undefined;
    const releases = new Map<string, () => void>();
    t.after(async () => {
      for (const release of releases.values()) release();
      await browser?.close();
      await server.close();
    });
    server.middlewares.use((request, response, next) => {
      if (request.url !== "/transcript-image-parity") return next();
      response.setHeader("Content-Type", "text/html");
      response.end(
        '<!doctype html><div id="app"></div><script type="module" src="/tests/browser/TranscriptImageParityFixture.tsx"></script>',
      );
    });
    await server.listen();
    browser = await chromium.launch({ headless: true });
    const page = await browser.newPage({ viewport: { width: 900, height: 600 } });
    page.setDefaultTimeout(5_000);
    const errors: string[] = [];
    page.on("pageerror", (error) => errors.push(String(error)));
    const images = await page.evaluate(() => {
      function png(width: number, height: number) {
        const canvas = document.createElement("canvas");
        canvas.width = width;
        canvas.height = height;
        return canvas.toDataURL("image/png").split(",")[1]!;
      }
      return { small: png(40, 20), large: png(3000, 2200) };
    });
    // Two differently colored frames in a looping 40 × 20 GIF.
    const gif = Buffer.from(
      "R0lGODlhKAAUAHD/MSH/C05FVFNDQVBFMi4wAwEAAAAh+QQFMgACACwAAAAAKAAUAIEAAP79AAAA/wD///8I" +
        "MAADCBxIsKDBgwgTKlzIsKHDhxAjSpxIsaLFixgzatzIsaPHjyBDihxJsqTJkxQDAgAh+QQFMgACACwAAAAA" +
        "KAAUAIEAAP79AAAA/wD///8IMAABCBxIsKDBgwgTKlzIsKHDhxAjSpxIsaLFixgzatzIsaPHjyBDihxJsqTJkxQDAgA7",
      "base64",
    );
    const requests: string[] = [];
    let managedStarted!: () => void;
    let pastedStarted!: () => void;
    const managedRequest = new Promise<void>((resolve) => {
      managedStarted = resolve;
    });
    const pastedRequest = new Promise<void>((resolve) => {
      pastedStarted = resolve;
    });
    await page.route("**/api/sessions/session/**", async (route) => {
      const url = new URL(route.request().url());
      const name = url.pathname.includes("markdown-images")
        ? "managed"
        : url.pathname.split("/").at(-1)!;
      requests.push(name);
      if ((name === "managed" || name === "pasted") && !releases.has(name)) {
        await new Promise<void>((resolve) => {
          releases.set(name, resolve);
          (name === "managed" ? managedStarted : pastedStarted)();
        });
      }
      await route.fulfill({
        contentType: name === "managed" ? "image/gif" : "image/png",
        body:
          name === "managed"
            ? gif
            : Buffer.from(name === "legacy" ? images.large : images.small, "base64"),
      });
    });
    await page.goto(`${server.resolvedUrls!.local[0]}transcript-image-parity`);
    const root = page.locator("#viewport");
    const hosts = page.locator(".stored-user-image");
    await page.waitForFunction(() => document.querySelectorAll(".stored-user-image").length === 3);
    // Put the managed target inside the root viewport instead of relying on its top edge.
    await root.evaluate((element) => {
      element.scrollTop = 100;
    });
    try {
      await waitForRequest(managedRequest, "managed");
    } catch (cause) {
      const layout = await root.evaluate((element) => ({
        scrollTop: element.scrollTop,
        height: element.clientHeight,
        images: [...element.querySelectorAll(".stored-user-image")].map((image) => ({
          bounds: image.getBoundingClientRect().toJSON(),
          html: image.outerHTML,
        })),
      }));
      throw new Error(
        `Managed image did not load: ${JSON.stringify({ errors, requests, layout })}`,
        {
          cause,
        },
      );
    }
    const managed = hosts.nth(0);
    const pasted = hosts.nth(1);
    const dimensions = async (host: typeof managed) =>
      host.evaluate((element) => {
        const { width, height } = element.getBoundingClientRect();
        return [width, height] as const;
      });
    assert.deepEqual(await dimensions(managed), [40, 20]);
    assert.deepEqual(await dimensions(pasted), [40, 20]);
    assert.equal(await managed.locator("img").count(), 0);
    const progress = managed.getByRole("progressbar", { name: "Loading image" });
    await progress.waitFor();
    const [indicatorWidth, indicatorHeight] = await dimensions(progress);
    assert.ok(Math.abs(indicatorWidth - indicatorHeight) < 1, "loading uses a circular spinner");
    assert.equal(await progress.evaluate((element) => element.getAnimations().length), 1);
    await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
    assert.equal(await progress.evaluate((element) => element.getAnimations().length), 0);
    assert.deepEqual(await dimensions(managed), [40, 20]);
    assert.deepEqual(requests, ["managed"], "offscreen images must not be fetched");
    releases.get("managed")!();
    const image = managed.getByAltText("Managed");
    await image.waitFor();
    assert.equal(await progress.count(), 0);
    assert.deepEqual(await dimensions(managed), [40, 20]);
    const firstFrame = await image.screenshot();
    const animationDeadline = performance.now() + 2_000;
    let frame = firstFrame;
    while (frame.equals(firstFrame) && performance.now() < animationDeadline)
      frame = await image.screenshot();
    assert.ok(!frame.equals(firstFrame), "the managed GIF should advance to a different frame");

    // Discard decoded pixels and remount as if the row left the rendered window.
    await root.evaluate((element) => {
      element.scrollTop = 700;
    });
    await image.waitFor({ state: "detached" });
    await page.getByRole("button", { name: "Unmount first image" }).click();
    await root.evaluate((element) => {
      element.scrollTop = 100;
    });
    await page.getByRole("button", { name: "Remount first image" }).click();
    await image.waitFor();
    assert.equal(requests.filter((name) => name === "managed").length, 1);

    // Keep the second image mounted while removing the first observer target.
    await page.getByRole("button", { name: "Unmount first image" }).click();
    const survivor = hosts.nth(0);
    await root.evaluate((element) => {
      element.scrollTop = 800;
    });
    await waitForRequest(pastedRequest, "pasted");
    assert.deepEqual(await dimensions(survivor), [40, 20]);
    assert.equal(await survivor.locator("img").count(), 0);
    releases.get("pasted")!();
    await survivor.getByAltText("Pasted").waitFor();
    assert.deepEqual(await dimensions(survivor), [40, 20]);

    // It exceeds the shared decode budget: near is insufficient, but visible is allowed.
    await root.evaluate((element) => {
      element.scrollTop = 1100;
    });
    await page.waitForTimeout(200);
    assert.equal(requests.includes("legacy"), false);
    const largeHost = hosts.nth(1);
    const before = await dimensions(largeHost);
    assert.ok(before[0] > 0 && before[1] > 0);
    await root.evaluate((element) => {
      element.scrollTop = 1600;
    });
    const large = largeHost.getByAltText("Oversized legacy");
    await large.waitFor();
    assert.deepEqual(await dimensions(largeHost), before);
    const beforeScroll = await large.getAttribute("src");
    await root.evaluate(async (element) => {
      element.scrollTop = 1290;
      await new Promise<void>((resolve) =>
        requestAnimationFrame(() => requestAnimationFrame(() => resolve())),
      );
    });
    assert.equal(await large.getAttribute("src", { timeout: 500 }), beforeScroll);
    await root.evaluate((element) => {
      element.scrollTop = 1600;
    });
    assert.equal(await large.getAttribute("src"), beforeScroll);
    assert.equal(requests.filter((name) => name === "legacy").length, 1);

    // An oversized image still releases its decoded pixels if left offscreen.
    await root.evaluate((element) => {
      element.scrollTop = 1290;
    });
    await large.waitFor({ state: "detached" });
    await root.evaluate((element) => {
      element.scrollTop = 1600;
    });
    await large.waitFor();
    assert.notEqual(await large.getAttribute("src"), beforeScroll);
    assert.equal(requests.filter((name) => name === "legacy").length, 1);
  },
);

async function waitForRequest(request: Promise<void>, name: string) {
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    await Promise.race([
      request,
      new Promise<never>((_, reject) => {
        timer = setTimeout(
          () => reject(new Error(`Timed out waiting for ${name} image request`)),
          5_000,
        );
      }),
    ]);
  } finally {
    clearTimeout(timer);
  }
}
