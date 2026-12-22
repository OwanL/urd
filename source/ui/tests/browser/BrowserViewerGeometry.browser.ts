import assert from "node:assert/strict";
import { before, test } from "node:test";
import type { BrowserContextOptions, Page } from "playwright";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("BrowserViewerGeometryFixture", { mobileViewport: true });
let desktop: Page;
let touch: Page;
let url: string;

// These pages are shared across serial tests; the fixture closes their browser at file teardown.
const sharedPageLifetime = { after: () => {} };

before(async () => {
  url = await fixture.url();
  desktop = await fixture.newPage(sharedPageLifetime);
});

async function newPage(options?: BrowserContextOptions): Promise<Page> {
  const page = options?.hasTouch
    ? (touch ??= await fixture.newPage(sharedPageLifetime, { hasTouch: true }))
    : desktop;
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
      loginRequest?: unknown;
    };
    delete fixture.loginRequests;
    delete fixture.loginRequest;
    fixture.resetGeometryFixture();
  }, target);
}

type Rect = { x: number; y: number; width: number; height: number };

async function openViewer(width = 1200, height = 800): Promise<Page> {
  const page = await newPage({ viewport: { width, height } });
  await navigate(page, url);
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.waitForFunction(() => document.querySelector("canvas")?.width === 1280);
  return page;
}

for (const hasTouch of [false, true]) {
  void test(`browser pages use a responsive dock (${hasTouch ? "touch" : "desktop"})`, async () => {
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
    const composer = await rect(page, ".composer");
    const launcher = await rect(page, ".browser-launcher");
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
    await assertDock(page, hasTouch);
    await assertCanvasFits(page);
    await page.evaluate(() => (location.hash = "no-pages"));
    await page.getByRole("tab", { name: "Example" }).waitFor({ state: "detached" });
    assert.equal(await page.locator(".browser-launcher").count(), 0);
    assert.equal(await page.locator(".browser-viewer-panel").count(), 0);
    sameRect(await rect(page, ".transcript"), transcript);
  });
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
  const surface = await rect(page, ".browser-page-surface");
  const canvas = await rect(page, "canvas");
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
  const scale = Math.min(1, surface.width / 1280, surface.height / 720);
  assert.ok(
    Math.abs(canvas.width - 1280 * scale) < 1 && Math.abs(canvas.height - 720 * scale) < 1,
    "canvas uses available surface",
  );
}

async function assertChatContentsFit(page: Page) {
  const chat = await rect(page, ".chat-pane");
  for (const selector of [".transcript-area", ".composer"]) {
    const content = await rect(page, selector);
    assert.ok(
      content.x >= chat.x - 1 &&
        content.y >= chat.y - 1 &&
        content.x + content.width <= chat.x + chat.width + 1 &&
        content.y + content.height <= chat.y + chat.height + 1,
      `${selector} fits chat: ${JSON.stringify({ chat, content })}`,
    );
  }
}

async function mode(page: Page, value: string) {
  await page.waitForFunction(
    (expected) =>
      document.querySelector(".browser-viewer-panel")?.getAttribute("data-mode") === expected,
    value,
  );
}

async function assertDock(page: Page, stacked: boolean) {
  const workspace = await rect(page, ".chat-view");
  const panel = await rect(page, ".browser-viewer-panel");
  const chat = await rect(page, ".chat-pane");
  assert.ok(chat.width > 0 && chat.height > 0, "chat remains usable");
  assert.ok(panel.width > 0 && panel.height > 0, "browser remains usable");
  await assertChatContentsFit(page);
  if (stacked) {
    close(panel.x, workspace.x, "panel left");
    close(panel.width, workspace.width, "panel width");
    close(chat.x, workspace.x, "chat left");
    close(chat.width, workspace.width, "chat width");
    close(chat.y, workspace.y, "chat top");
    close(panel.y, chat.y + chat.height, "browser follows chat");
    close(panel.height + chat.height, workspace.height, "split height");
  } else {
    close(panel.y, workspace.y, "panel top");
    close(panel.height, workspace.height, "panel height");
    close(chat.y, workspace.y, "chat top");
    close(chat.height, workspace.height, "chat height");
    close(chat.x, workspace.x, "chat left");
    close(panel.x, chat.x + chat.width, "browser follows chat");
    close(panel.width + chat.width, workspace.width, "split width");
  }
}

void test("viewer docks beside chat on desktop and below it on narrow screens", async () => {
  const desktop = await openViewer();
  await mode(desktop, "dock");
  await assertDock(desktop, false);
  await assertCanvasFits(desktop);

  const mobile = await openViewer(360, 800);
  await mode(mobile, "dock");
  await assertDock(mobile, true);
  await assertCanvasFits(mobile);

  const landscape = await openViewer(640, 360);
  await mode(landscape, "dock");
  await assertDock(landscape, false);
  await assertCanvasFits(landscape);
});

void test("maximize, restore and minimize preserve the dock and focus", async () => {
  const page = await openViewer();
  const docked = await rect(page, ".browser-viewer-panel");
  await page.waitForFunction(
    () => document.activeElement?.getAttribute("aria-label") === "Input for Example",
  );

  await page.getByRole("button", { name: "Maximize viewer" }).click();
  await mode(page, "maximized");
  sameRect(await rect(page, ".browser-viewer-panel"), await rect(page, ".chat-view"));
  await assertCanvasFits(page);

  await page.getByRole("button", { name: "Restore viewer" }).click();
  await mode(page, "dock");
  sameRect(await rect(page, ".browser-viewer-panel"), docked);
  await assertDock(page, false);

  await page.getByRole("button", { name: "Minimize viewer" }).click();
  await page.locator(".browser-viewer-panel").waitFor({ state: "detached" });
  await page.waitForFunction(() => document.activeElement?.classList.contains("browser-launcher"));
  await page.getByRole("button", { name: "Join browser" }).click();
  await mode(page, "dock");
  sameRect(await rect(page, ".browser-viewer-panel"), docked);
  await page.waitForFunction(
    () => document.activeElement?.getAttribute("aria-label") === "Input for Example",
  );
});

void test("viewer controls keep their glyphs and accessible names", async () => {
  const page = await newPage();
  await navigate(page, `${url}#saved-login`);
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.waitForFunction(() => document.querySelector("canvas")?.width === 1280);
  const glyph = (label: string) => page.getByRole("button", { name: label }).locator("svg path");
  assert.equal(
    await glyph("Saved login").getAttribute("d"),
    "M14 3a6 6 0 0 0-5.7 7.9L3 16.2V21h4.8l1.9-1.9v-2.8h2.8l1.6-1.6A6 6 0 0 0 14 3ZM15.5 8.5h.01",
  );
  assert.equal(await glyph("Minimize viewer").getAttribute("d"), "M5 16h14");
  assert.equal(await glyph("Maximize viewer").getAttribute("d"), "M5 5h14v14H5Z");
  await page.getByRole("button", { name: "Maximize viewer" }).click();
  await page.getByRole("button", { name: "Restore viewer" }).waitFor();
  assert.equal(await glyph("Restore viewer").getAttribute("d"), "M4 8h12v12H4ZM8 8V4h12v12h-4");
  await page.getByRole("button", { name: "Restore viewer" }).click();
  await page.getByRole("button", { name: "Maximize viewer" }).waitFor();
  assert.equal(await glyph("Maximize viewer").getAttribute("d"), "M5 5h14v14H5Z");
});

void test("a save prompt follows navigation and sends the prompt origin and id", async () => {
  const page = await newPage();
  await navigate(page, `${url}#login-prompt-save-before`);
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.getByRole("tab", { name: "Target" }).click();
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

void test("a fill prompt for a stale origin is not exposed for the selected page", async () => {
  const page = await newPage();
  await navigate(page, `${url}#login-prompt-stale`);
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.getByRole("tab", { name: "Target" }).click();
  assert.equal(await page.getByRole("group", { name: "Save login?" }).count(), 0);
  assert.equal(await page.getByRole("group", { name: "Use saved login?" }).count(), 0);
  assert.equal(await page.getByRole("button", { name: "Saved login" }).count(), 1);
  assert.equal(
    await page.evaluate(
      () => (window as unknown as { loginRequests?: unknown[] }).loginRequests?.length ?? 0,
    ),
    0,
  );
});
