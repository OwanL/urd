import assert from "node:assert/strict";
import { before, test } from "node:test";
import type { BrowserContextOptions, Page } from "playwright";
import { afterPaint } from "../../support/AfterPaint.ts";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("BrowserViewerGeometryFixture", { mobileViewport: true });
const desktop = fixture.serialPage();
const touch = fixture.serialPage({ hasTouch: true });
let url: string;
before(async () => {
  url = await fixture.url();
});

async function newPage(options?: BrowserContextOptions): Promise<Page> {
  const page = await (options?.hasTouch ? touch() : desktop());
  await page.setViewportSize(options?.viewport || { width: 1280, height: 720 });
  return page;
}

async function navigate(page: Page, target: string) {
  if (page.url() === "about:blank") {
    await page.goto(target);
    return;
  }
  await page.evaluate((href) => {
    history.replaceState(null, "", href);
    const fixture = window as unknown as {
      resetGeometryFixture: () => void;
      loginRequests?: unknown[];
    };
    delete fixture.loginRequests;
    fixture.resetGeometryFixture();
  }, target);
}

type Rect = { x: number; y: number; width: number; height: number };
type Edge = "left" | "bottom";

async function openViewer(width = 1200, height = 800): Promise<Page> {
  const page = await newPage({ viewport: { width, height } });
  await navigate(page, url);
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.waitForFunction(() => document.querySelector("canvas")?.width === 1280);
  return page;
}

void test("one composer edge follows the launcher, resizing and multiline drafts", async (t) => {
  const page = await fixture.newPage(t, {
    viewport: { width: 539, height: 421 },
    deviceScaleFactor: 1.5,
    reducedMotion: "reduce",
  });
  await page.goto(url);
  await page.getByRole("button", { name: "Join browser" }).waitFor();
  const checkEdge = async (shoulder: number) => {
    await afterPaint(page);
    const [composer, edge] = await rects(page, ".composer", ".composer-edge path");
    close(edge.x, composer.x, "left");
    close(edge.y, composer.y - shoulder, "top");
    close(edge.x + edge.width, composer.x + composer.width, "right");
    close(edge.y + edge.height, composer.y + composer.height, "bottom");
  };
  await checkEdge(24);
  await page.setViewportSize({ width: 391, height: 421 });
  await page.getByRole("textbox", { name: "Message" }).fill("one\ntwo\nthree");
  await checkEdge(24);
  await page.evaluate(() => {
    document.body.style.zoom = "1.25";
  });
  await checkEdge(30);
  await page.evaluate(() => (location.hash = "no-pages"));
  await page.locator(".browser-launcher").waitFor({ state: "detached" });
  await checkEdge(0);
});

for (const hasTouch of [false, true]) {
  void test(`browser tabs can come and go without resizing the transcript (${hasTouch ? "touch" : "desktop"})`, async () => {
    const page = await newPage({
      hasTouch,
      viewport: { width: hasTouch ? 320 : 1200, height: 800 },
    });
    const target = new URL(url);
    if (hasTouch) target.searchParams.set("question", "");
    target.hash = "no-pages";
    await navigate(page, target.href);
    if (hasTouch) {
      await page.getByRole("button", { name: "Other answer" }).waitFor();
      await page.locator(".user-question-tray").evaluate(async (tray) => {
        await Promise.all(tray.getAnimations().map((animation) => animation.finished));
      });
    }
    const transcript = await rect(page, ".transcript");
    await page.evaluate(() => (location.hash = "multiple-pages"));
    const join = page.getByRole("button", { name: "Join browser" });
    await join.waitFor();
    const [composer, launcher] = await rects(page, ".composer", ".browser-launcher");
    close(composer.x + composer.width - (launcher.x + launcher.width), 9, "launcher right inset");
    assert.ok(
      launcher.width >= (hasTouch ? 36 : 34) && launcher.height >= (hasTouch ? 36 : 32),
      "launcher has a full-size click target",
    );
    assert.ok(launcher.y + launcher.height <= composer.y + 1, "launcher sits above composer");
    if (hasTouch) {
      const question = await rect(page, ".user-questions");
      assert.ok(question.x + question.width < launcher.x, "tab leaves question controls clear");
    }
    sameRect(await rect(page, ".transcript"), transcript);
    assert.equal(await page.locator(".browser-viewer-panel").count(), 0);

    // The transparent corner outside the visible shoulders must still launch the viewer.
    await join.click({ position: { x: 1, y: 1 } });
    await page.getByRole("tab", { name: "Example" }).waitFor();
    sameRect(await rect(page, ".transcript"), transcript);
    await page.evaluate(() => (location.hash = "no-pages"));
    await page.getByRole("tab", { name: "Example" }).waitFor({ state: "detached" });
    assert.equal(await page.locator(".browser-launcher").count(), 0);
    assert.equal(await page.locator(".browser-viewer-panel").count(), 0);
    sameRect(await rect(page, ".transcript"), transcript);
  });
}

// Read related bounds in the same frame after the layout has settled.
async function rects(page: Page, first: string, second: string): Promise<[Rect, Rect]> {
  return page.evaluate(
    ([first, second]) => {
      function bounds(selector: string): Rect {
        const matches = document.querySelectorAll(selector);
        if (matches.length !== 1 || !matches[0]!.checkVisibility({ visibilityProperty: true }))
          throw new Error(`Expected one visible ${selector}`);
        const { x, y, width, height } = matches[0]!.getBoundingClientRect();
        return { x, y, width, height };
      }
      return [bounds(first), bounds(second)] as [Rect, Rect];
    },
    [first, second] as const,
  );
}

async function rect(page: Page, selector: string): Promise<Rect> {
  const box = await page.locator(selector).boundingBox();
  assert.ok(box, `${selector} is visible`);
  return box;
}

function close(actual: number, expected: number, message: string) {
  assert.ok(Math.abs(actual - expected) <= 2, `${message}: ${actual} != ${expected}`);
}

function sameRect(actual: Rect, expected: Rect) {
  for (const key of ["x", "y", "width", "height"] as const) close(actual[key], expected[key], key);
}

async function assertCanvasFits(page: Page) {
  const { surface, canvas } = await page.evaluate(() => ({
    surface: document
      .querySelector(".browser-page-surface")!
      .getBoundingClientRect()
      .toJSON() as Rect,
    canvas: document.querySelector("canvas")!.getBoundingClientRect().toJSON() as Rect,
  }));
  assert.ok(
    canvas.width > 100 && canvas.height > 50,
    `canvas is usable: ${JSON.stringify(canvas)}`,
  );
  assert.ok(
    canvas.width <= surface.width + 1 && canvas.height <= surface.height + 1,
    "canvas fits surface",
  );
  assert.ok(
    Math.abs(canvas.width / canvas.height - 1280 / 720) < 0.02,
    "canvas preserves frame aspect ratio",
  );
  const scale = Math.min(1.2, surface.width / 1280, surface.height / 720);
  assert.ok(
    Math.abs(canvas.width - 1280 * scale) < 1 && Math.abs(canvas.height - 720 * scale) < 1,
    "canvas uses available surface",
  );
}

async function mode(page: Page, value: string) {
  await page.waitForFunction(
    (expected) =>
      document.querySelector(".browser-viewer-panel")?.getAttribute("data-mode") === expected,
    value,
  );
}

async function drag(page: Page, box: Rect, x: number, y: number) {
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(x, y, { steps: 1 });
  await page.mouse.up();
}

async function snap(page: Page, edge: Edge | "right") {
  const [workspace, grip] = await rects(page, ".chat-view", ".browser-viewer-grip");
  const x =
    edge === "left"
      ? workspace.x + 1
      : edge === "right"
        ? workspace.x + workspace.width - 1
        : workspace.x + workspace.width / 2;
  const y =
    edge === "bottom" ? workspace.y + workspace.height - 1 : workspace.y + workspace.height / 2;
  await drag(page, grip, x, y);
  await mode(page, edge);
}

async function assertSplit(page: Page, edge: Edge) {
  // Compare the entire split in one layout frame, including after a resize.
  const { workspace, panel, chat, transcript, composer } = await page.evaluate(() => {
    const bounds = (selector: string) =>
      document.querySelector(selector)!.getBoundingClientRect().toJSON() as Rect;
    return {
      workspace: bounds(".chat-view"),
      panel: bounds(".browser-viewer-panel"),
      chat: bounds(".chat-pane"),
      transcript: bounds(".transcript-area"),
      composer: bounds(".composer"),
    };
  });
  assert.ok(chat.width > 0 && chat.height > 0, "chat remains visible");
  for (const content of [transcript, composer]) {
    assert.ok(
      content.width > 0 &&
        content.height > 0 &&
        content.x >= chat.x - 1 &&
        content.y >= chat.y - 1 &&
        content.x + content.width <= chat.x + chat.width + 1 &&
        content.y + content.height <= chat.y + chat.height + 1,
      `${edge} split fits chat contents: ${JSON.stringify({ chat, content })}`,
    );
  }
  if (edge === "left") {
    close(panel.y, workspace.y, "panel top");
    close(panel.height, workspace.height, "panel height");
    close(chat.y, workspace.y, "chat top");
    close(chat.height, workspace.height, "chat height");
    close(panel.width + chat.width, workspace.width, "split width");
    close(panel.x, workspace.x, "split left");
    close(panel.x + panel.width, chat.x, "split seam");
  } else {
    close(panel.x, workspace.x, "panel left");
    close(panel.width, workspace.width, "panel width");
    close(chat.x, workspace.x, "chat left");
    close(chat.width, workspace.width, "chat width");
    close(panel.height + chat.height, workspace.height, "split height");
    close(chat.y, workspace.y, "split top");
    close(chat.y + chat.height, panel.y, "split seam");
  }
  return panel;
}

void test("floating and docked bounds stay usable through resize and minimize", async () => {
  const page = await openViewer();
  const panel = ".browser-viewer-panel";
  await drag(page, await rect(page, ".browser-viewer-grip"), 680, 240);
  await drag(page, await rect(page, '[data-edge="se"]'), 1050, 720);
  const floating = await rect(page, panel);
  await page.setViewportSize({ width: 520, height: 380 });
  await afterPaint(page);
  sameRect(...(await rects(page, panel, ".chat-view")));
  await page.setViewportSize({ width: 1200, height: 800 });
  await afterPaint(page);
  sameRect(await rect(page, panel), floating);

  // Exercise both split axes and opposite resize directions.
  const edges = [
    { edge: "left", dx: 100, dy: 0, key: "ArrowRight", dimension: "width" },
    { edge: "bottom", dx: 0, dy: -100, key: "ArrowUp", dimension: "height" },
  ] as const;
  for (const { edge, dx, dy, key, dimension } of edges) {
    await snap(page, edge);
    const before = await assertSplit(page, edge);
    const divider = await rect(page, ".browser-divider");
    await drag(
      page,
      divider,
      divider.x + divider.width / 2 + dx,
      divider.y + divider.height / 2 + dy,
    );
    const resized = await assertSplit(page, edge);
    assert.ok(resized[dimension] > before[dimension] + 50, `${edge} pointer changes split`);
    await page.getByRole("separator", { name: "Browser split" }).focus();
    await page.keyboard.press(key);
    const keyboard = await assertSplit(page, edge);
    assert.ok(keyboard[dimension] > resized[dimension], `${edge} arrow changes split`);
    await assertCanvasFits(page);

    if (edge === "left") {
      await page.getByRole("button", { name: "Minimize viewer" }).click();
      await page.locator(panel).waitFor({ state: "detached" });
      await page.getByRole("button", { name: "Join browser" }).click();
      await mode(page, edge);
      sameRect(await assertSplit(page, edge), keyboard);

      await page.setViewportSize({ width: 480, height: 800 });
      await afterPaint(page);
      close((await rect(page, panel)).width, 240, "minimum horizontal split");
      await page.setViewportSize({ width: 1200, height: 800 });
      await afterPaint(page);
      sameRect(await rect(page, panel), keyboard);
    }

    if (edge === "bottom") {
      await page.setViewportSize({ width: 1200, height: 320 });
      await afterPaint(page);
      close((await rect(page, panel)).height, 160, "minimum vertical split");
      await page.setViewportSize({ width: 1200, height: 800 });
      await afterPaint(page);
      sameRect(await rect(page, panel), keyboard);
    }
  }
});

void test("maximizing and restoring a dock fits both phone and desktop frames", async () => {
  const page = await openViewer(360, 800);
  await snap(page, "bottom");
  await page.locator(".browser-divider").press("ArrowUp");
  const panel = ".browser-viewer-panel";
  for (const viewport of [
    { width: 360, height: 800 },
    { width: 1920, height: 1080 },
  ]) {
    await page.setViewportSize(viewport);
    await afterPaint(page);
    const dock = await assertSplit(page, "bottom");
    await assertCanvasFits(page);
    await page.getByRole("button", { name: "Maximize viewer" }).click();
    await mode(page, "maximized");
    sameRect(...(await rects(page, panel, ".chat-view")));
    await assertCanvasFits(page);
    await page.getByRole("button", { name: "Restore viewer" }).click();
    await mode(page, "bottom");
    sameRect(await assertSplit(page, "bottom"), dock);
    await assertCanvasFits(page);
  }
});

void test("viewer controls keep their glyphs, accessible names and responsive layout", async () => {
  const page = await newPage({ hasTouch: true, viewport: { width: 480, height: 800 } });
  await navigate(page, `${url}#saved-login-tabs`);
  await page.getByRole("button", { name: "Join browser" }).click();
  const glyph = (label: string) => page.getByRole("button", { name: label }).locator("svg path");
  const volume = page.getByRole("button", { name: "Browser audio volume" });
  const slider = page.getByRole("slider", { name: "Browser audio volume" });
  await volume.waitFor();
  assert.equal(
    await glyph("Saved login").getAttribute("d"),
    "M14 3a6 6 0 0 0-5.7 7.9L3 16.2V21h4.8l1.9-1.9v-2.8h2.8l1.6-1.6A6 6 0 0 0 14 3ZM15.5 8.5h.01",
  );
  assert.equal(await glyph("Minimize viewer").getAttribute("d"), "M5 16h14");
  assert.equal(await glyph("Maximize viewer").getAttribute("d"), "M5 5h14v14H5Z");

  const fullHeight = (await rect(page, ".browser-viewer-header")).height;
  await snap(page, "right");
  assert.equal(await slider.count(), 0);
  const { header, controls } = await page.evaluate(() => {
    const header = document
      .querySelector(".browser-viewer-header")!
      .getBoundingClientRect()
      .toJSON() as Rect;
    const controls = Array.from(
      document.querySelectorAll(".browser-viewer-header button"),
      (button) => {
        const { x, width } = button.getBoundingClientRect();
        return { x, width };
      },
    );
    return { header, controls };
  });
  close(header.height, fullHeight, "header stays one row");
  assert.equal(controls.length, 7);
  let end = header.x;
  for (const box of controls) {
    assert.ok(box.x >= end && box.width >= 24, "all tabs and buttons stay reachable");
    end = box.x + box.width;
  }
  assert.ok(end <= header.x + header.width);
  await volume.tap();
  await slider.waitFor();
  await page.setViewportSize({ width: 1200, height: 800 });
  assert.equal(await slider.getAttribute("aria-orientation"), "vertical");
  await volume.tap();
  await slider.waitFor({ state: "detached" });
  close(
    (await rect(page, ".browser-viewer-header")).height,
    fullHeight,
    "wide header stays one row",
  );
  await page.getByRole("button", { name: "Maximize viewer" }).click();
  await page.getByRole("button", { name: "Restore viewer" }).waitFor();
  assert.equal(await glyph("Restore viewer").getAttribute("d"), "M4 8h12v12H4ZM8 8V4h12v12h-4");
  await page.getByRole("button", { name: "Restore viewer" }).click();
  await mode(page, "right");
  assert.equal(await glyph("Maximize viewer").getAttribute("d"), "M5 5h14v14H5Z");
});

async function selectLoginTarget(page: Page) {
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.getByRole("tab", { name: "Target" }).click();
  // The prompt and selected tab render together from the same browser page list.
  await page.getByRole("tab", { name: "Target", selected: true }).waitFor();
}

void test("a save prompt follows navigation and sends the prompt origin and id", async () => {
  const page = await newPage();
  await navigate(page, `${url}#login-prompt-save-before`);
  await selectLoginTarget(page);
  assert.equal(await page.getByRole("group", { name: "Save login?" }).count(), 0);
  await page.evaluate(() => (location.hash = "#login-prompt-save"));
  const prompt = page.getByRole("group", { name: "Save login?" });
  await prompt.waitFor();
  assert.equal(await prompt.getByText("https://target.example").count(), 1);
  await prompt.getByRole("button", { name: "Save", exact: true }).click();
  await page.getByRole("status").filter({ hasText: "Login saved." }).waitFor();
  const requests = await page.evaluate(
    () => (window as unknown as { loginRequests: unknown[] }).loginRequests,
  );
  assert.deepEqual(requests, [
    {
      url: `${new URL(page.url()).origin}/api/sessions/session/browser/target/login`,
      method: "POST",
      body: { action: "save-prompt", origin: "https://target.example", promptId: "prompt-1" },
    },
  ]);
});

void test("HTTP saved-login actions preserve the exact origin and port", async () => {
  const page = await newPage();
  await navigate(page, `${url}#saved-login-http`);
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.getByRole("button", { name: "Saved login" }).click();
  await page.getByRole("button", { name: "Fill login" }).click();
  await page.getByRole("status").filter({ hasText: "Login filled." }).waitFor();
  const requests = await page.evaluate(
    () => (window as unknown as { loginRequests: unknown[] }).loginRequests,
  );
  assert.deepEqual(requests, [
    {
      url: `${new URL(page.url()).origin}/api/sessions/session/browser/page/login`,
      method: "POST",
      body: { action: "fill", origin: "http://example.com:8080" },
    },
  ]);
});

void test("a fill prompt must match the selected page's scheme, host and port", async () => {
  const page = await newPage();
  await navigate(page, `${url}#login-prompt-http`);
  await selectLoginTarget(page);
  // Watch the same selected tab across refreshes. Its title changes with the
  // response so a negative assertion cannot pass before the update arrives.
  for (const origin of [
    "http://stale.example:8080",
    "http://target.example:8081",
    "https://target.example:8080",
  ]) {
    await page.evaluate((origin) => (location.hash = `login-prompt-mismatch=${origin}`), origin);
    await page.getByRole("tab", { name: origin, selected: true }).waitFor();
    assert.equal(await page.getByRole("group", { name: /^(Save|Use saved) login\?$/ }).count(), 0);
    assert.equal(await page.getByRole("button", { name: "Saved login" }).count(), 1);
  }
  await page.evaluate(() => (location.hash = "login-prompt-http"));
  const prompt = page.getByRole("group", { name: "Use saved login?" });
  await prompt.waitFor();
  assert.equal(await prompt.getByText("http://target.example:8080").count(), 1);
  await prompt.getByRole("button", { name: "Fill", exact: true }).click();
  await page.getByRole("status").filter({ hasText: "Login filled." }).waitFor();
  const requests = await page.evaluate(
    () => (window as unknown as { loginRequests: unknown[] }).loginRequests,
  );
  assert.deepEqual(requests, [
    {
      url: `${new URL(page.url()).origin}/api/sessions/session/browser/target/login`,
      method: "POST",
      body: { action: "fill", origin: "http://target.example:8080" },
    },
  ]);
});
