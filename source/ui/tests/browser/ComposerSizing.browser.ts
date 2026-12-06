import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";

let server: ViteDevServer;
let browser: Browser;
let page: Page;

const input = () => page.locator('textarea[aria-label="Message"]');
const blankHeight = 40;

async function height() {
  return (await input().evaluate((element) => element.getBoundingClientRect().height)) as number;
}

before(async () => {
  server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/composer-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/ComposerSizingFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch({ headless: true });
  page = await browser.newPage({ viewport: { width: 600, height: 600 } });
  await page.goto(`${server.resolvedUrls!.local[0]}composer-test`);
  await page.waitForSelector('textarea[aria-label="Message"]');
});

after(async () => {
  await browser?.close();
  await server?.close();
});

void test("composer stays blank-height initially and grows back after clearing", async () => {
  assert.ok(Math.abs((await height()) - blankHeight) < 1, "blank height off");
  await input().fill("hello");
  assert.ok(Math.abs((await height()) - blankHeight) < 1, "one line changed the blank height");
  await input().fill("");
  assert.ok(
    Math.abs((await height()) - blankHeight) < 1,
    "clearing did not return to blank height",
  );
});

void test("composer grows with content and is managed without inline JS heights", async () => {
  const supportsFieldSizing = await page.evaluate(() => CSS.supports("field-sizing", "content"));
  const lines = Array.from({ length: 6 }, (_, i) => `line ${i + 1}`).join("\n");
  await input().fill(lines);
  assert.ok((await height()) > blankHeight + 40, "did not grow with content");
  const inlineHeight = await input().evaluate((element) => element.style.height);
  if (supportsFieldSizing) assert.equal(inlineHeight, "", "JS resize ran");
  else assert.match(inlineHeight, /^[\d.]+px$/, "JS fallback did not size the input");
});

void test("long drafts scroll after five visible lines or a quarter of a short viewport", async () => {
  await input().fill("one\ntwo\nthree\nfour\nfive");
  const fiveLines = await height();
  assert.ok(await input().evaluate((element) => element.scrollHeight <= element.clientHeight + 1));

  await input().fill("A long wrapping paragraph. ".repeat(100));
  assert.ok(Math.abs((await height()) - fiveLines) < 1, "wrapping exceeded five lines");
  await input().evaluate((element) => {
    element.scrollTop = element.scrollHeight;
  });
  assert.ok(await input().evaluate((element) => element.scrollTop > 50), "input is not scrollable");

  await page.setViewportSize({ width: 600, height: 320 });
  assert.equal(await height(), 80);
  await page.setViewportSize({ width: 600, height: 600 });
  await input().fill("");
});

void test("composer rewraps and regrows when the width changes", async () => {
  await page.setViewportSize({ width: 600, height: 600 });
  await input().fill("a long line of text that will wrap more when the viewport narrows");
  const wide = await height();
  await page.setViewportSize({ width: 200, height: 600 });
  const narrow = await height();
  await page.setViewportSize({ width: 600, height: 600 });
  const restored = await height();
  assert.ok(narrow > wide, "narrowing did not increase the height");
  assert.ok(Math.abs(restored - wide) < 1, "widening did not restore the height");
  await input().fill("");
});

async function resizeFrames(key: string, expected: string) {
  const recording = await input().evaluateHandle((field: HTMLTextAreaElement, value: string) => {
    const form = field.form!;
    const toolbar = form.querySelector(".composer-controls")!;
    const sample = () => ({
      text: field.value,
      caret: field.selectionEnd,
      height: field.getBoundingClientRect().height,
      textTop: field.getBoundingClientRect().top,
      edge: form.getBoundingClientRect().top,
      toolbar: toolbar.getBoundingClientRect().top,
    });
    const before = sample();
    async function record() {
      const frames = [];
      let settled = 0;
      for (let i = 0; i < 120; i++) {
        await new Promise(requestAnimationFrame);
        const frame = sample();
        if (frame.text !== value) continue;
        frames.push(frame);
        settled = field.getAnimations().length ? 0 : settled + 1;
        if (settled >= 3) return frames;
      }
      throw new Error("Composer resize did not settle");
    }
    return { before, frames: record() };
  }, expected);
  try {
    await input().press(key);
    return await recording.evaluate(async ({ before, frames }) => ({
      before,
      frames: await frames,
    }));
  } finally {
    await recording.dispose();
  }
}

for (const reduced of [false, true]) {
  void test(`multiline composer keeps its toolbar anchored with ${reduced ? "reduced" : "normal"} motion`, async () => {
    await page.emulateMedia({ reducedMotion: reduced ? "reduce" : "no-preference" });
    for (const [draft, key, expected] of [
      ["one", "Shift+Enter", "one\n"],
      ["one\ntwo\nthree\nfour\nfive", "Enter", ""],
      ["one\ntwo\nthree\nfour\nfive", "Delete", ""],
    ] as const) {
      await input().fill(draft);
      // Measure a single resize from rest, not a retarget of the fixture's fill animation.
      await input().evaluate(async (field) => {
        await new Promise(requestAnimationFrame);
        await new Promise(requestAnimationFrame);
        await Promise.allSettled(field.getAnimations().map((animation) => animation.finished));
      });
      if (key === "Delete") await input().press("ControlOrMeta+a");
      const { before, frames } = await resizeFrames(key, expected);
      const final = frames.at(-1)!;
      assert.ok(Math.abs(final.edge - before.edge) > 10, `${key}: did not resize`);
      assert.ok(
        frames.every((f) => f.toolbar === before.toolbar),
        `${key}: toolbar shifted`,
      );
      assert.ok(
        frames.every((f) => f.height === final.height && f.caret === expected.length),
        `${key}: input lagged`,
      );
      if (key === "Shift+Enter")
        assert.ok(
          frames.every((f) => Math.abs(f.textTop - final.textTop) < 1),
          "caret line moved during growth",
        );
      const inBetween = frames.some(
        (f) =>
          f.edge > Math.min(before.edge, final.edge) + 0.5 &&
          f.edge < Math.max(before.edge, final.edge) - 0.5,
      );
      assert.equal(inBetween, !reduced, `${key}: unexpected resize motion`);
      const direction = Math.sign(final.edge - before.edge);
      const edges = [before.edge, ...frames.map((frame) => frame.edge)];
      assert.ok(
        edges.slice(1).every((edge, index) => direction * (edge - edges[index]!) >= -1),
        `${key}: composer reversed direction: ${edges.join(", ")}`,
      );
    }
  });
}
