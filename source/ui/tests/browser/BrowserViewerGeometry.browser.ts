import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";

let server: ViteDevServer;
let browser: Browser;

before(async () => {
  server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  server.middlewares.use((request, response, next) => {
    if (request.url?.split("?")[0] !== "/geometry-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><meta name="viewport" content="width=device-width, initial-scale=1"><script type="module" src="/tests/browser/BrowserViewerGeometryFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch({ headless: true });
});

after(async () => {
  await browser?.close();
  await server?.close();
});

type Rect = { x: number; y: number; width: number; height: number };
type Edge = "left" | "right" | "top" | "bottom";

async function openViewer(width = 1200, height = 800): Promise<Page> {
  const page = await browser.newPage({ viewport: { width, height } });
  await page.goto(`${server.resolvedUrls!.local[0]}geometry-test`);
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.waitForFunction(() => document.querySelector("canvas")?.width === 1280);
  return page;
}

void test("browser launcher keeps its contour on hover and open while retaining keyboard focus", async () => {
  const page = await browser.newPage({ viewport: { width: 1200, height: 800 } });
  try {
    await page.goto(`${server.resolvedUrls!.local[0]}geometry-test`);
    const launcher = page.locator(".browser-launcher");
    const contour = page.locator(".browser-launcher-contour");
    const baseStroke = await contour.evaluate((element) => getComputedStyle(element).stroke);

    await launcher.hover();
    assert.equal(await contour.evaluate((element) => getComputedStyle(element).stroke), baseStroke);
    await launcher.click();
    await page.locator("canvas").waitFor();
    await page.mouse.move(0, 0);
    assert.equal(await contour.evaluate((element) => getComputedStyle(element).stroke), baseStroke);

    await launcher.focus();
    await page.keyboard.press("Tab");
    await page.keyboard.press("Shift+Tab");
    assert.equal(await launcher.evaluate((element) => element.matches(":focus-visible")), true);
    assert.equal(await contour.evaluate((element) => getComputedStyle(element).strokeWidth), "2px");
  } finally {
    await page.close();
  }
});

void test("keyboard navigation switches between browser tabs", async () => {
  const page = await browser.newPage();
  try {
    await page.goto(`${server.resolvedUrls!.local[0]}geometry-test#multiple-pages`);
    await page.getByRole("button", { name: "Join browser" }).click();
    const first = page.getByRole("tab", { name: "Example" });
    const second = page.getByRole("tab", { name: "Second page" });
    await first.press("ArrowRight");
    await page.getByRole("tabpanel", { name: "Second page" }).locator("canvas").waitFor();
    assert.equal(await first.getAttribute("aria-selected"), "false");
    assert.equal(await second.evaluate((tab) => tab === document.activeElement), true);
    await page.keyboard.press("ArrowLeft");
    await page.getByRole("tabpanel", { name: "Example" }).locator("canvas").waitFor();
    assert.equal(await first.getAttribute("aria-selected"), "true");
    assert.equal(await first.evaluate((tab) => tab === document.activeElement), true);
  } finally {
    await page.close();
  }
});

for (const hasTouch of [false, true]) {
  void test(`browser tabs can come and go without resizing the transcript (${hasTouch ? "touch" : "desktop"})`, async () => {
    const page = await browser.newPage({
      hasTouch,
      viewport: { width: hasTouch ? 320 : 1200, height: 800 },
    });
    try {
      const url = `${server.resolvedUrls!.local[0]}geometry-test${hasTouch ? "?question" : ""}`;
      await page.goto(`${url}#no-pages`);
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
      sameRect(await rect(page, ".transcript"), transcript);
      await page.evaluate(() => (location.hash = "no-pages"));
      await page.getByRole("tab", { name: "Example" }).waitFor({ state: "detached" });
      assert.equal(await page.locator(".browser-launcher").count(), 0);
      assert.equal(await page.locator(".browser-viewer-panel").count(), 0);
      sameRect(await rect(page, ".transcript"), transcript);
    } finally {
      await page.close();
    }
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

async function drag(page: Page, selector: string, x: number, y: number) {
  const box = await rect(page, selector);
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(x, y, { steps: 10 });
  await page.mouse.up();
}

async function snap(page: Page, edge: Edge) {
  const workspace = await rect(page, ".chat-view");
  const x =
    edge === "left"
      ? workspace.x + 1
      : edge === "right"
        ? workspace.x + workspace.width - 1
        : workspace.x + workspace.width / 2;
  const y =
    edge === "top"
      ? workspace.y + 1
      : edge === "bottom"
        ? workspace.y + workspace.height - 1
        : workspace.y + workspace.height / 2;
  await drag(page, ".browser-viewer-grip", x, y);
  await mode(page, edge);
}

async function assertSplit(page: Page, edge: Edge) {
  const workspace = await rect(page, ".chat-view");
  const panel = await rect(page, ".browser-viewer-panel");
  const chat = await rect(page, ".chat-pane");
  assert.ok(chat.width > 0 && chat.height > 0, "chat remains visible");
  await assertChatContentsFit(page);
  if (edge === "left" || edge === "right") {
    close(panel.y, workspace.y, "panel top");
    close(panel.height, workspace.height, "panel height");
    close(chat.y, workspace.y, "chat top");
    close(chat.height, workspace.height, "chat height");
    close(panel.width + chat.width, workspace.width, "split width");
    close(edge === "left" ? panel.x : chat.x, workspace.x, "split left");
    close(
      edge === "left" ? panel.x + panel.width : chat.x + chat.width,
      edge === "left" ? chat.x : panel.x,
      "split seam",
    );
  } else {
    close(panel.x, workspace.x, "panel left");
    close(panel.width, workspace.width, "panel width");
    close(chat.x, workspace.x, "chat left");
    close(chat.width, workspace.width, "chat width");
    close(panel.height + chat.height, workspace.height, "split height");
    close(edge === "top" ? panel.y : chat.y, workspace.y, "split top");
    close(
      edge === "top" ? panel.y + panel.height : chat.y + chat.height,
      edge === "top" ? chat.y : panel.y,
      "split seam",
    );
  }
}

for (const edge of ["left", "right", "top", "bottom"] as const) {
  void test(`dragging to ${edge} snaps into a true chat split`, async () => {
    const page = await openViewer();
    try {
      await snap(page, edge);
      await assertSplit(page, edge);
    } finally {
      await page.close();
    }
  });
}

void test("dragging a docked header undocks with the previous floating size", async () => {
  const page = await openViewer();
  try {
    const corner = await rect(page, '.browser-resize-handle[data-edge="se"]');
    await drag(page, '.browser-resize-handle[data-edge="se"]', corner.x - 80, corner.y - 60);
    const floating = await rect(page, ".browser-viewer-panel");
    await snap(page, "left");
    const workspace = await rect(page, ".chat-view");
    const grip = await rect(page, ".browser-viewer-grip");
    await page.mouse.move(grip.x + grip.width / 2, grip.y + grip.height / 2);
    await page.mouse.down();
    await page.mouse.move(workspace.x + workspace.width / 2, workspace.y + 100, { steps: 10 });
    await mode(page, "floating");
    const undocked = await rect(page, ".browser-viewer-panel");
    close(undocked.width, floating.width, "floating width during drag");
    close(undocked.height, floating.height, "floating height during drag");
    await page.mouse.up();
    await page.getByRole("button", { name: "Maximize viewer" }).click();
    await page.getByRole("button", { name: "Restore viewer" }).click();
    sameRect(await rect(page, ".browser-viewer-panel"), undocked);
  } finally {
    await page.close();
  }
});

void test("pulling a full-width maximized viewer away leaves a visible gap during the gesture", async () => {
  const page = await openViewer(580, 800);
  try {
    const workspace = await rect(page, ".chat-view");
    const floating = await rect(page, ".browser-viewer-panel");
    close(floating.width, workspace.width, "initial floating width");
    await page.getByRole("button", { name: "Maximize viewer" }).click();
    const grip = await rect(page, ".browser-viewer-grip");
    const startX = grip.x + grip.width / 2;
    const startY = grip.y + grip.height / 2;
    const x = workspace.x + workspace.width / 2;
    const y = startY + 90;
    await page.mouse.move(startX, startY);
    await page.mouse.down();
    await page.mouse.move(x, y, { steps: 10 });
    await mode(page, "floating");
    const pulled = await rect(page, ".browser-viewer-panel");
    assert.ok(pulled.width < workspace.width - 20, "pulled panel is narrower");
    assert.ok(
      pulled.x > workspace.x && pulled.x + pulled.width < workspace.x + workspace.width,
      "horizontal gap",
    );
    assert.ok(
      pulled.y > workspace.y && pulled.y + pulled.height < workspace.y + workspace.height,
      "vertical gap",
    );
    assert.ok(
      Math.abs((x - pulled.x) / pulled.width - (startX - workspace.x) / workspace.width) < 0.02,
      "horizontal grab point stays anchored",
    );
    await page.mouse.up();
  } finally {
    await page.close();
  }
});

void test("a short pull from a docked top edge does not immediately snap back", async () => {
  const page = await openViewer();
  try {
    await snap(page, "top");
    const grip = await rect(page, ".browser-viewer-grip");
    const x = grip.x + grip.width / 2;
    const y = grip.y + grip.height / 2;
    await page.mouse.move(x, y);
    await page.mouse.down();
    await page.mouse.move(x + 8, y);
    await mode(page, "floating");
    await page.mouse.up();
    await mode(page, "floating");
  } finally {
    await page.close();
  }
});

void test("a docked header can drag along the workspace edge into another split", async () => {
  const page = await openViewer();
  try {
    await snap(page, "right");
    await snap(page, "top");
    await assertSplit(page, "top");
  } finally {
    await page.close();
  }
});

void test("corner and side handles resize the floating panel", async () => {
  const page = await openViewer();
  try {
    const before = await rect(page, ".browser-viewer-panel");
    const corner = await rect(page, '.browser-resize-handle[data-edge="se"]');
    await drag(
      page,
      '.browser-resize-handle[data-edge="se"]',
      corner.x + corner.width / 2 - 100,
      corner.y + corner.height / 2 - 80,
    );
    const afterCorner = await rect(page, ".browser-viewer-panel");
    assert.ok(
      afterCorner.width < before.width - 20 && afterCorner.height < before.height - 20,
      "corner changes both dimensions",
    );
    const side = await rect(page, '.browser-resize-handle[data-edge="e"]');
    await drag(
      page,
      '.browser-resize-handle[data-edge="e"]',
      side.x + side.width / 2 + 50,
      side.y + side.height / 2,
    );
    const afterSide = await rect(page, ".browser-viewer-panel");
    assert.ok(afterSide.width > afterCorner.width + 20, "side changes width");
    close(afterSide.height, afterCorner.height, "side preserves height");
  } finally {
    await page.close();
  }
});

void test("floating panel stays within the workspace when the viewport shrinks", async () => {
  const page = await openViewer();
  try {
    await drag(page, ".browser-viewer-grip", 1000, 650);
    await page.setViewportSize({ width: 360, height: 600 });
    await page.waitForFunction(() => {
      const panel = document.querySelector(".browser-viewer-panel")!.getBoundingClientRect();
      const workspace = document.querySelector(".chat-view")!.getBoundingClientRect();
      return (
        panel.left >= workspace.left - 1 &&
        panel.top >= workspace.top - 1 &&
        panel.right <= workspace.right + 1 &&
        panel.bottom <= workspace.bottom + 1
      );
    });
    await assertCanvasFits(page);
    await assertChatContentsFit(page);
    const floating = await rect(page, ".browser-viewer-panel");
    await page.getByRole("button", { name: "Maximize viewer" }).click();
    await mode(page, "maximized");
    await assertCanvasFits(page);
    await page.getByRole("button", { name: "Restore viewer" }).click();
    await mode(page, "floating");
    sameRect(await rect(page, ".browser-viewer-panel"), floating);
    await assertCanvasFits(page);
    await assertChatContentsFit(page);
    await page.setViewportSize({ width: 1200, height: 800 });
    await drag(page, ".browser-viewer-grip", 1000, 650);
    await page.getByRole("button", { name: "Maximize viewer" }).click();
    await mode(page, "maximized");
    await page.setViewportSize({ width: 360, height: 600 });
    await page.getByRole("button", { name: "Restore viewer" }).click();
    await mode(page, "floating");
    const restored = await rect(page, ".browser-viewer-panel");
    const workspace = await rect(page, ".chat-view");
    assert.ok(
      restored.x >= workspace.x && restored.x + restored.width <= workspace.x + workspace.width + 1,
      "restored panel fits narrow workspace",
    );
    await assertCanvasFits(page);
    await assertChatContentsFit(page);
  } finally {
    await page.close();
  }
});

void test("maximize corner hit and minimize restore the floating rectangle", async () => {
  const page = await openViewer();
  try {
    const before = await rect(page, ".browser-viewer-panel");
    const maximize = page.getByRole("button", { name: "Maximize viewer" });
    const bounds = (await maximize.boundingBox())!;
    // The rightmost control overlaps the north-east corner's expanded grab area.
    await page.mouse.click(bounds.x + bounds.width - 2, bounds.y + 2);
    await mode(page, "maximized");
    await page.getByRole("button", { name: "Minimize viewer" }).click();
    await page.locator(".browser-viewer-panel").waitFor({ state: "detached" });
    await page.getByRole("button", { name: "Join browser" }).click();
    await mode(page, "maximized");
    await page.getByRole("button", { name: "Restore viewer" }).click();
    await mode(page, "floating");
    sameRect(await rect(page, ".browser-viewer-panel"), before);
  } finally {
    await page.close();
  }
});

void test("docked split resizes by pointer and keyboard and survives minimize", async () => {
  const page = await openViewer();
  try {
    await snap(page, "left");
    const before = await rect(page, ".browser-viewer-panel");
    const divider = await rect(page, ".browser-divider");
    await drag(
      page,
      ".browser-divider",
      divider.x + divider.width / 2 + 100,
      divider.y + divider.height / 2,
    );
    const resized = await rect(page, ".browser-viewer-panel");
    assert.ok(resized.width > before.width + 50, "pointer changes split");
    await assertSplit(page, "left");
    await page.getByRole("separator", { name: "Browser split" }).focus();
    await page.keyboard.press("ArrowRight");
    const keyboard = await rect(page, ".browser-viewer-panel");
    assert.ok(keyboard.width > resized.width, "arrow changes split");
    await assertSplit(page, "left");
    await page.getByRole("button", { name: "Minimize viewer" }).click();
    await page.locator(".browser-viewer-panel").waitFor({ state: "detached" });
    await page.getByRole("button", { name: "Join browser" }).click();
    await mode(page, "left");
    sameRect(await rect(page, ".browser-viewer-panel"), keyboard);
    await assertSplit(page, "left");
  } finally {
    await page.close();
  }
});

void test("frame fits in narrow docked, maximized and restored layouts", async () => {
  const page = await openViewer(360, 800);
  try {
    const floating = await rect(page, ".browser-viewer-panel");
    await snap(page, "bottom");
    await assertSplit(page, "bottom");
    await assertCanvasFits(page);
    await page.getByRole("button", { name: "Maximize viewer" }).click();
    await mode(page, "maximized");
    sameRect(await rect(page, ".browser-viewer-panel"), await rect(page, ".chat-view"));
    await assertCanvasFits(page);
    await page.getByRole("button", { name: "Restore viewer" }).click();
    await mode(page, "floating");
    const restored = await rect(page, ".browser-viewer-panel");
    close(restored.width, floating.width, "restored floating width");
    close(restored.height, floating.height, "restored floating height");
    const workspace = await rect(page, ".chat-view");
    assert.ok(
      restored.x >= workspace.x && restored.y >= workspace.y,
      "restored panel stays in workspace",
    );
    assert.ok(
      restored.x + restored.width <= workspace.x + workspace.width + 1 &&
        restored.y + restored.height <= workspace.y + workspace.height + 1,
      "restored panel fits workspace",
    );
    await assertCanvasFits(page);
    await assertChatContentsFit(page);
  } finally {
    await page.close();
  }
});

void test("viewer header has ordered minimize and maximize buttons with keyboard restore", async () => {
  const page = await openViewer();
  try {
    const header = page.locator(".browser-viewer-header");
    const maximize = page.getByRole("button", { name: "Maximize viewer" });
    assert.equal(await header.locator("select").count(), 0);
    assert.equal(await header.getByRole("tablist").count(), 0);
    assert.equal(await header.getByText("Example", { exact: true }).count(), 1);
    assert.deepEqual(
      await header
        .locator("button[aria-label]")
        .evaluateAll((buttons) => buttons.map((button) => button.getAttribute("aria-label"))),
      ["Minimize viewer", "Maximize viewer"],
    );
    const original = await rect(page, ".browser-viewer-panel");
    const maximizeIcon = await maximize.locator("svg path").getAttribute("d");
    await maximize.focus();
    await page.keyboard.press("Enter");
    await mode(page, "maximized");
    const restore = page.getByRole("button", { name: "Restore viewer" });
    assert.equal(await restore.evaluate((button) => button === document.activeElement), true);
    assert.notEqual(await restore.locator("svg path").getAttribute("d"), maximizeIcon);
    await restore.press("Space");
    await mode(page, "floating");
    assert.equal(await maximize.evaluate((button) => button === document.activeElement), true);
    sameRect(await rect(page, ".browser-viewer-panel"), original);
  } finally {
    await page.close();
  }
});

void test("a save prompt follows navigation and sends the prompt origin and id", async () => {
  const page = await browser.newPage();
  try {
    await page.goto(`${server.resolvedUrls!.local[0]}geometry-test#login-prompt-save-before`);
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
  } finally {
    await page.close();
  }
});

void test("a fill prompt sends the prompt origin", async () => {
  const page = await browser.newPage();
  try {
    await page.goto(`${server.resolvedUrls!.local[0]}geometry-test#login-prompt-fill`);
    await page.getByRole("button", { name: "Join browser" }).click();
    await page.getByRole("tab", { name: "Target" }).click();
    const prompt = page.getByRole("group", { name: "Use saved login?" });
    await prompt.getByRole("button", { name: "Fill", exact: true }).click();
    await page.getByRole("status").filter({ hasText: "Login filled." }).waitFor();
    const request = await page.evaluate(
      () => (window as unknown as { loginRequest: unknown }).loginRequest,
    );
    assert.deepEqual(request, {
      url: `${new URL(page.url()).origin}/api/sessions/session/browser/target/login`,
      method: "POST",
      body: { action: "fill", origin: "https://target.example" },
    });
  } finally {
    await page.close();
  }
});

void test("dismissing a save prompt sends a dismiss request without showing a notice", async () => {
  const page = await browser.newPage();
  try {
    await page.goto(`${server.resolvedUrls!.local[0]}geometry-test#login-prompt-save`);
    await page.getByRole("button", { name: "Join browser" }).click();
    await page.getByRole("tab", { name: "Target" }).click();
    const prompt = page.getByRole("group", { name: "Save login?" });
    await prompt.getByRole("button", { name: "Not now" }).click();
    await prompt.waitFor({ state: "detached" });
    assert.equal(await page.locator(".browser-saved-login-notice").count(), 0);
    const request = await page.evaluate(
      () => (window as unknown as { loginRequest: unknown }).loginRequest,
    );
    assert.deepEqual(request, {
      url: `${new URL(page.url()).origin}/api/sessions/session/browser/target/login`,
      method: "POST",
      body: { action: "dismiss-prompt", origin: "https://target.example", promptId: "prompt-1" },
    });
  } finally {
    await page.close();
  }
});

void test("a fill prompt for a stale origin is not exposed for the selected page", async () => {
  const page = await browser.newPage();
  try {
    await page.goto(`${server.resolvedUrls!.local[0]}geometry-test#login-prompt-stale`);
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
  } finally {
    await page.close();
  }
});

void test("saved login menu sends the selected HTTPS origin and reports the result", async () => {
  const page = await browser.newPage();
  try {
    await page.goto(`${server.resolvedUrls!.local[0]}geometry-test#saved-login`);
    await page.getByRole("button", { name: "Join browser" }).click();
    const control = page.getByRole("button", { name: "Saved login" });
    await control.focus();
    await control.press("Enter");
    await page.getByRole("button", { name: "Save login" }).waitFor();
    await page.getByRole("button", { name: "Forget login" }).waitFor();
    await page.keyboard.press("Tab");
    assert.equal(await page.evaluate(() => document.activeElement?.textContent), "Fill login");
    await page.keyboard.press("Enter");
    await page.getByRole("status").filter({ hasText: "Login filled." }).waitFor();
    const request = await page.evaluate(
      () => (window as unknown as { loginRequest: unknown }).loginRequest,
    );
    assert.deepEqual(request, {
      url: `${new URL(page.url()).origin}/api/sessions/session/browser/page/login`,
      method: "POST",
      body: { action: "fill", origin: "https://example.com" },
    });
  } finally {
    await page.close();
  }
});
