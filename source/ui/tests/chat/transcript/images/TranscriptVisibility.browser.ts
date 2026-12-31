import assert from "node:assert/strict";
import test from "node:test";
import type { Page } from "playwright";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const browser = viteBrowserFixture("TranscriptVisibilityFixture");

async function positionPrompt(page: Page, edge: "bottom" | "top", distance: number) {
  return page.evaluate(
    ({ edge, distance }) => {
      const port = document.querySelector<HTMLElement>("[data-scrollport]")!;
      const prompt = document.querySelector<HTMLElement>("[data-prompt]")!;
      const portRect = port.getBoundingClientRect();
      const promptRect = prompt.getBoundingClientRect();
      const delta =
        edge === "bottom"
          ? promptRect.top - portRect.bottom - distance
          : promptRect.bottom - portRect.top + distance;
      port.scrollTop += delta;
      const after = prompt.getBoundingClientRect();
      return edge === "bottom" ? after.top - portRect.bottom : portRect.top - after.bottom;
    },
    { edge, distance },
  );
}

async function settleLayout(page: Page) {
  await page.evaluate(
    () =>
      new Promise<void>((resolve) => {
        requestAnimationFrame(() =>
          requestAnimationFrame(() => requestAnimationFrame(() => resolve())),
        );
      }),
  );
}

void test(
  "live images preload, pin and reuse cached bytes until viewport deactivation",
  { timeout: 15000 },
  async (t) => {
    let imageRequests = 0;
    const page = await browser.newPage(t, { viewport: { width: 800, height: 600 } });
    await page.route("**/api/sessions/session/user-images/image", (route) => {
      imageRequests++;
      return route.fulfill({
        contentType: "image/svg+xml",
        body: '<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24"/>',
      });
    });
    // A scroll before observation starts has no direction, so the 320px forward
    // preload margin would still be the undirected 144px margin.
    await page.addInitScript(() => {
      const observe = IntersectionObserver.prototype.observe;
      IntersectionObserver.prototype.observe = function (target) {
        observe.call(this, target);
        if (target.matches(".transcript-image")) target.setAttribute("data-observed", "");
      };
    });
    await page.goto(await browser.url());
    await page.locator("[data-prompt] [data-observed]").waitFor();

    const bottomDistance = await positionPrompt(page, "bottom", 220);
    assert.ok(Math.abs(bottomDistance - 220) < 1, `bottom distance: ${bottomDistance}`);
    const image = page.getByAltText("Attached image");
    await image.waitFor({ state: "attached", timeout: 3000 });
    const originalImage = await image.getAttribute("src");
    assert.equal(imageRequests, 1);

    assert.ok(Math.abs((await positionPrompt(page, "top", 210)) - 210) < 1);
    // Cross the former unload threshold before returning.
    await settleLayout(page);
    assert.equal(await image.getAttribute("src"), originalImage);

    await positionPrompt(page, "top", -80);
    assert.equal(await image.getAttribute("src"), originalImage);
    assert.equal(imageRequests, 1);

    await page.locator("[data-prompt]").evaluate((node) => {
      const range = document.createRange();
      range.selectNodeContents(node);
      document.getSelection()!.removeAllRanges();
      document.getSelection()!.addRange(range);
    });
    assert.ok(Math.abs((await positionPrompt(page, "top", 500)) - 500) < 1);
    await settleLayout(page);
    assert.equal(await image.getAttribute("src"), originalImage);
    await page.evaluate(() => document.getSelection()!.removeAllRanges());
    await image.waitFor({ state: "detached", timeout: 3000 });

    assert.ok(Math.abs((await positionPrompt(page, "top", 40)) - 40) < 1);
    await image.waitFor({ state: "attached", timeout: 3000 });
    assert.equal(imageRequests, 1);

    await page.getByRole("button", { name: "Hide transcript" }).click();
    await image.waitFor({ state: "detached" });
    await page.getByRole("button", { name: "Show transcript" }).click();
    await positionPrompt(page, "top", -80);
    await image.waitFor({ state: "attached" });
    assert.equal(imageRequests, 2);
  },
);

void test("draft previews load only while visible and unpaused", { timeout: 15000 }, async (t) => {
  const page = await browser.newPage(t);
  let requests = 0;
  await page.route("**/api/sessions/session/user-images/*", (route) => {
    requests++;
    return route.fulfill({
      contentType: "image/svg+xml",
      body: '<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24"/>',
    });
  });
  await page.goto(await browser.url("?draft"));
  await positionPrompt(page, "bottom", 40);
  await settleLayout(page);
  assert.equal(requests, 0);
  await positionPrompt(page, "bottom", -150);
  const images = page.locator("img");
  await images.nth(2).waitFor();
  const url = await images.first().getAttribute("src");
  await page.getByRole("button").click();
  await images.first().waitFor({ state: "detached" });
  assert.equal(
    await page.evaluate(
      (src) =>
        fetch(src!).then(
          () => true,
          () => false,
        ),
      url,
    ),
    false,
  );
  await page.getByRole("button").click();
  await images.nth(2).waitFor();
  await positionPrompt(page, "bottom", 40);
  await images.first().waitFor({ state: "detached" });
  assert.equal(requests, 6);
});

void test(
  "cancelled drafts hold slots until fetch and decode settle and discard stale results",
  { timeout: 15000 },
  async (t) => {
    const page = await browser.newPage(t);
    await page.addInitScript(() => {
      const signals: AbortSignal[] = [];
      const decodes: (() => void)[] = [];
      const fetch = window.fetch;
      window.fetch = (url, options) => {
        if (!String(url).includes("/user-images/")) return fetch(url, options);
        signals.push(options!.signal!);
        const response = new Response(new Blob(["image"], { type: "image/png" }));
        if (signals.length === 1)
          return new Promise<Response>((resolve) => {
            Object.assign(window, { finishFetch: () => resolve(response) });
          });
        return Promise.resolve(response);
      };
      HTMLImageElement.prototype.decode = () =>
        new Promise<void>((resolve) => decodes.push(resolve));
      Object.assign(window, { signals, decodes });
    });
    await page.goto(await browser.url("?draft"));
    await positionPrompt(page, "bottom", -150);
    await page.waitForFunction("window.decodes.length >= 1");
    await page.getByRole("button").click();
    await page.waitForFunction("window.signals.every(signal => signal.aborted)");
    await page.getByRole("button").click();
    await settleLayout(page);
    assert.equal(await page.evaluate("window.signals.length"), 2);
    await page.evaluate("window.decodes.shift()()");
    await page.waitForFunction("window.signals.length >= 3");
    await settleLayout(page);
    assert.equal(await page.evaluate("window.signals.length"), 3);
    await page.evaluate("window.finishFetch()");
    await page.waitForFunction("window.signals.length >= 4");
    await settleLayout(page);
    assert.equal(await page.evaluate("window.decodes.length"), 2);
    assert.equal(await page.locator("img, [role=status]").count(), 0);
  },
);
