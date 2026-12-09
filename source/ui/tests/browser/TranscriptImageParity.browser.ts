import assert from "node:assert/strict";
import { test, type TestContext } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { createServer } from "vite";
import { deferred } from "../support/Deferred.ts";

void test(
  "managed GIFs animate and pasted images decode on demand without shifting layout",
  { timeout: 30_000 },
  async (t) => {
    const releases = new Map<string, () => void>();
    t.after(() => {
      for (const release of releases.values()) release();
    });
    const { page, address } = await imageFixture(t);
    const errors: string[] = [];
    page.on("pageerror", (error) => errors.push(String(error)));
    const small = await imageBytes(page, 40, 20);
    const largePng = await imageBytes(page, 3000, 2200);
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
        body: name === "managed" ? gif : name === "legacy" ? largePng : small,
      });
    });
    await page.goto(address);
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

void test("transcript image reads recover after failed fetch and HTTP 503", async (t) => {
  const { page, address } = await imageFixture(t, "retry");
  const png = await imageBytes(page, 40, 20);
  const readCount = new Map<string, number>();
  await page.route("**/api/sessions/session/**", async (route) => {
    const name = imageName(route.request().url());
    const count = (readCount.get(name) ?? 0) + 1;
    readCount.set(name, count);
    if (count !== 1) return route.fulfill({ contentType: "image/png", body: png });
    if (name === "offline") return route.abort("connectionreset");
    return route.fulfill({ status: 503 });
  });
  await page.goto(address);
  await page.getByAltText("recover", { exact: true }).waitFor();
  await page.getByAltText("offline", { exact: true }).waitFor();
  assert.deepEqual(
    readCount,
    new Map([
      ["recover", 2],
      ["offline", 2],
    ]),
  );
});

void test("saved JPEG dimensions accept only genuine EXIF axis swaps", async (t) => {
  const { page, address } = await imageFixture(t, "validation");
  const jpeg = await imageBytes(page, 40, 20, "image/jpeg");
  // EXIF/TIFF IFD0 with Orientation 6, placed just after SOI. Leave the JPEG pixel data intact.
  const exif = Buffer.from(
    "ffe1002245786966000049492a0008000000010012010300010000000600000000000000",
    "hex",
  );
  const rotated = Buffer.concat([jpeg.subarray(0, 2), exif, jpeg.subarray(2)]);
  const requests: string[] = [];
  await page.route("**/api/sessions/session/**", (route) => {
    const name = imageName(route.request().url());
    requests.push(name);
    if (name === "missing") return route.fulfill({ status: 404 });
    if (name === "linked") return route.fulfill({ status: 503 });
    if (name === "wrong-media")
      return route.fulfill({ contentType: "text/html", body: "Not an image" });
    if (name === "broken")
      return route.fulfill({ contentType: "image/png", body: "Invalid image" });
    return route.fulfill({
      contentType: "image/jpeg",
      body: name === "rotated" ? rotated : unrotated,
    });
  });
  const unrotated = await imageBytes(page, 20, 40, "image/jpeg");
  await page.goto(address);
  for (const name of ["unrotated", "broken", "wrong-media", "missing"])
    await page.getByText(`${name} (image unavailable)`, { exact: true }).waitFor();
  const image = page.getByAltText("rotated", { exact: true });
  await image.waitFor();
  assert.deepEqual(
    await image.evaluate((element: HTMLImageElement) => {
      const box = element.closest(".stored-user-image")!.getBoundingClientRect();
      return [element.naturalWidth, element.naturalHeight, box.width, box.height];
    }),
    [20, 40, 40, 20],
  );
  const linked = page.locator('a[href="#destination"]');
  await linked.getByText("linked (image unavailable)").waitFor();
  assert.equal(await linked.locator("button, [tabindex]").count(), 0);
  await linked.press("Enter");
  await page.waitForURL(/#destination$/);
  assert.deepEqual(requests.sort(), [
    "broken",
    "linked",
    "linked",
    "missing",
    "rotated",
    "unrotated",
    "wrong-media",
  ]);
});

void test("an exhausted image releases its slot for another oversized visible image", async (t) => {
  const { page, address } = await imageFixture(t, "release");
  const png = await imageBytes(page, 3000, 2200);
  const requests: string[] = [];
  await page.route("**/api/sessions/session/**", (route) => {
    const name = imageName(route.request().url());
    requests.push(name);
    return name === "unavailable" && requests.length <= 2
      ? route.fulfill({ status: 503 })
      : route.fulfill({ contentType: "image/png", body: png });
  });
  await page.goto(address);
  const retry = page.getByRole("button", { name: "Retry image: unavailable" });
  await page.getByAltText("following", { exact: true }).waitFor();
  assert.deepEqual(requests, ["unavailable", "unavailable", "following"]);
  await retry.press("Enter");
  await page.getByAltText("unavailable", { exact: true }).waitFor();
  assert.deepEqual(requests, ["unavailable", "unavailable", "following", "unavailable"]);
});

void test("visible images can swap the single oversized slot on demand", async (t) => {
  const secondResponse = deferred<void>();
  t.after(() => secondResponse.resolve());
  const { page, address } = await imageFixture(t, "swap");
  const png = await imageBytes(page, 3000, 2200);
  const requests: string[] = [];
  await page.addInitScript(() => {
    const create = URL.createObjectURL.bind(URL);
    const revoke = URL.revokeObjectURL.bind(URL);
    const active = new Set<string>();
    URL.createObjectURL = (blob) => {
      const url = create(blob);
      active.add(url);
      document.documentElement.dataset.createdImages = String(
        Number(document.documentElement.dataset.createdImages ?? 0) + 1,
      );
      document.documentElement.dataset.peakImages = String(
        Math.max(active.size, Number(document.documentElement.dataset.peakImages ?? 0)),
      );
      return url;
    };
    URL.revokeObjectURL = (url) => {
      active.delete(url);
      revoke(url);
    };
  });
  await page.route("**/api/sessions/session/**", async (route) => {
    const name = imageName(route.request().url());
    requests.push(name);
    if (name === "second") await secondResponse.promise;
    return route.fulfill({ contentType: "image/png", body: png });
  });
  await page.goto(address);
  const first = page.getByAltText("first", { exact: true });
  const second = page.getByAltText("second", { exact: true });
  const firstLoad = page.getByRole("button", { name: "Load image: first" });
  const secondLoad = page.getByRole("button", { name: "Load image: second" });
  await first.waitFor();
  await secondLoad.press("Enter");
  const secondLoading = page.getByRole("button", { name: "Loading image: second" });
  await secondLoading.waitFor();
  await firstLoad.press("Enter");
  await page.getByText("Another image is loading. Try again.").waitFor();
  await secondLoading.focus();
  secondResponse.resolve();
  await second.waitFor();
  assert.equal(await second.evaluate((element) => document.activeElement === element), true);
  await firstLoad.press("Enter");
  await first.waitFor();
  await secondLoad.waitFor();
  assert.equal(await second.count(), 0);
  assert.deepEqual(requests, ["first", "second"]);
  assert.equal(await page.locator("html").getAttribute("data-peak-images"), "1");
  assert.equal(await page.locator("html").getAttribute("data-created-images"), "3");
});

async function imageFixture(t: TestContext, scenario?: string) {
  const server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  let browser: Browser | undefined;
  t.after(async () => {
    await browser?.close();
    await server.close();
  });
  server.middlewares.use((request, response, next) => {
    if (request.url?.split("?")[0] !== "/transcript-image-parity") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><div id="app"></div><script type="module" src="/tests/browser/TranscriptImageParityFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch({ headless: true });
  const page = await browser.newPage({ viewport: { width: 900, height: 600 } });
  page.setDefaultTimeout(5_000);
  const address = `${server.resolvedUrls!.local[0]}transcript-image-parity${scenario ? `?case=${scenario}` : ""}`;
  return { page, address };
}

async function imageBytes(page: Page, width: number, height: number, mime = "image/png") {
  const base64 = await page.evaluate(
    ({ width, height, mime }) => {
      const canvas = document.createElement("canvas");
      canvas.width = width;
      canvas.height = height;
      return canvas.toDataURL(mime).split(",")[1]!;
    },
    { width, height, mime },
  );
  return Buffer.from(base64, "base64");
}

function imageName(address: string) {
  const segments = new URL(address).pathname.split("/");
  return segments.at(segments.includes("markdown-images") ? -2 : -1)!;
}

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
