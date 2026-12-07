import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";
import type {
  BrowserCopyReply,
  BrowserPage,
  BrowserPageCommand,
} from "../../chat/browser/BrowserPage.ts";

let server: ViteDevServer;
let browser: Browser;
let page: Page;

before(async () => {
  server = await createServer({ configFile: false, server: { port: 0 }, appType: "custom" });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/viewer-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      "<!doctype html><style>.browser-page-view { width: 400px; height: 300px; }</style>" +
        '<script type="module" src="/tests/browser/BrowserPageViewFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch({ headless: true });
  page = await browser.newPage();
  await page.goto(`${server.resolvedUrls!.local[0]}viewer-test`);
  await page.locator("canvas").waitFor();
  await page.waitForFunction(() => (window as unknown as { viewerReady?: boolean }).viewerReady);
  await page.locator("canvas").evaluate((canvas: HTMLCanvasElement) => {
    canvas.width = 200;
    canvas.height = 100;
    canvas.style.width = "100px";
    canvas.style.height = "50px";
  });
});

after(async () => {
  await browser?.close();
  await server?.close();
});

async function commands() {
  return page.evaluate(() =>
    (window as unknown as ViewerWindow).viewerCommands.splice(0).filter((c) => c.type !== "resize"),
  );
}

type PointerEventAt = [type: string, x: number, y: number];

async function pointerEvents(pointerType: string, ...events: PointerEventAt[]) {
  await page.locator("canvas").evaluate(
    (canvas: HTMLCanvasElement, args) => {
      const bounds = canvas.getBoundingClientRect();
      const capture = canvas.setPointerCapture;
      canvas.setPointerCapture = () => {}; // Synthetic events have no live pointer to capture.
      try {
        for (const [type, x, y] of args.events) {
          canvas.dispatchEvent(
            new PointerEvent(type, {
              bubbles: true,
              cancelable: true,
              pointerId: 7,
              pointerType: args.pointerType,
              button: type === "pointermove" ? -1 : 0,
              buttons: type === "pointerdown" || type === "pointermove" ? 1 : 0,
              clientX: bounds.left + x,
              clientY: bounds.top + y,
            }),
          );
        }
      } finally {
        canvas.setPointerCapture = capture;
      }
    },
    { pointerType, events },
  );
}

interface ViewerWindow {
  viewerCommands: BrowserPageCommand[];
  viewerStream: {
    open(): void;
    close(): void;
    frame(blob: Blob): void;
    copy(reply: BrowserCopyReply): void;
  };
  viewerDecode: {
    stallNext(): void;
    release(): void;
    reset(): void;
    stats(): { decodeRequests: number; inFlight: number; peakConcurrent: number };
  };
  viewerShowPage(page: BrowserPage): void;
  viewerHidePage(): void;
}

async function decodeStats() {
  return page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.stats());
}

// Paints a solid block into a fresh canvas and hands the encoded blob to the
// page stream, exactly as the socket would deliver it.
async function deliverFrame(fill: string): Promise<void> {
  await page.evaluate((source) => {
    const image = document.createElement("canvas");
    image.width = 4;
    image.height = 4;
    const context = image.getContext("2d")!;
    context.fillStyle = source;
    context.fillRect(0, 0, 4, 4);
    return new Promise<void>((resolve) => {
      image.toBlob((blob) => {
        (window as unknown as ViewerWindow).viewerStream.frame(blob!);
        resolve();
      });
    });
  }, fill);
}

async function canvasState(): Promise<{ width: number; pixel: number[] }> {
  return page.locator("canvas").evaluate((canvas) => {
    const frame = canvas as HTMLCanvasElement;
    return {
      width: frame.width,
      pixel: [...frame.getContext("2d")!.getImageData(0, 0, 1, 1).data.slice(0, 4)],
    };
  });
}

function waitForCanvasPixel(color: [number, number, number]) {
  return page.waitForFunction(([red, green, blue]) => {
    const canvas = document.querySelector("canvas");
    if (!canvas) return false;
    const pixel = canvas.getContext("2d")!.getImageData(0, 0, 1, 1).data;
    return pixel[0] === red && pixel[1] === green && pixel[2] === blue;
  }, color);
}

async function waitForDecodesIdle() {
  await page.waitForFunction(() => {
    const decode = (window as unknown as ViewerWindow).viewerDecode;
    return decode.stats().inFlight === 0;
  });
}

void test("a small viewer requests a desktop viewport with its content aspect ratio, including on reconnect", async () => {
  const waitForSize = () =>
    page.waitForFunction(() => {
      const sent = (
        window as unknown as { viewerCommands: { type: string; width?: number; height?: number }[] }
      ).viewerCommands;
      return sent.some((c) => c.type === "resize" && c.width === 1280 && c.height === 960);
    });
  await waitForSize();
  await commands();
  await page.evaluate(() => {
    const { viewerStream } = window as unknown as ViewerWindow;
    viewerStream.close();
    viewerStream.open();
  });
  await waitForSize();
  await commands();
});

void test("a real mouse drag selects to the edge but does not click when released outside", async () => {
  const { x, y } = (await page.locator("canvas").boundingBox())!;
  await page.mouse.move(x + 20, y + 10);
  await page.mouse.down();
  await page.mouse.move(x + 35, y + 15);
  await page.mouse.move(x + 112, y + 60);
  await page.mouse.up();
  const sent = await commands();
  assert.deepEqual(sent[0], { type: "pointer", phase: "down", x: 40, y: 20 });
  assert.deepEqual(sent.at(-2), { type: "pointer", phase: "move", x: 199, y: 99 });
  assert.deepEqual(sent.at(-1), { type: "pointer", phase: "cancel" });
});

void test("mouse moves coalesce and never cross a release or lost capture", async () => {
  await pointerEvents(
    "mouse",
    ["pointerdown", 20, 10],
    ["pointermove", 24, 17],
    ["pointermove", 35, 19],
    ["pointerup", 36, 20],
  );
  assert.deepEqual(await commands(), [
    { type: "pointer", phase: "down", x: 40, y: 20 },
    { type: "pointer", phase: "move", x: 70, y: 38 },
    { type: "pointer", phase: "up", x: 72, y: 40 },
  ]);
  await pointerEvents(
    "mouse",
    ["pointerdown", 20, 10],
    ["pointermove", 24, 17],
    ["lostpointercapture", 24, 17],
    ["pointerup", 26, 18],
  );
  await page.evaluate(() => new Promise<void>((resolve) => requestAnimationFrame(() => resolve())));
  assert.deepEqual(await commands(), [
    { type: "pointer", phase: "down", x: 40, y: 20 },
    { type: "pointer", phase: "cancel" },
  ]);
});

void test("touch taps, scrolls and cancellations are unchanged", async () => {
  await pointerEvents("touch", ["pointerdown", 99, 49], ["pointerup", 103, 52]);
  assert.deepEqual(await commands(), [{ type: "click", x: 199, y: 99 }]);
  await pointerEvents(
    "touch",
    ["pointerdown", 40, 30],
    ["pointermove", 30, 20],
    ["pointerup", 30, 20],
  );
  assert.deepEqual(await commands(), [{ type: "wheel", dx: 20, dy: 20, x: 60, y: 40 }]);
  await pointerEvents(
    "touch",
    ["pointerdown", 20, 10],
    ["pointercancel", 20, 10],
    ["pointerup", 20, 10],
  );
  assert.deepEqual(await commands(), []);
});

void test("real side buttons send one history command each without navigating the outer tab", async () => {
  const href = await page.evaluate(() => {
    history.replaceState(null, "", "#outside");
    history.pushState(null, "", "#viewer");
    history.pushState(null, "", "#forward");
    history.back();
    return new URL("#viewer", location.href).href;
  });
  await page.waitForURL(href);
  const bounds = (await page.locator("canvas").boundingBox())!;
  const cdp = await page.context().newCDPSession(page);
  try {
    for (const button of ["back", "forward"] as const) {
      const x = bounds.x + 10;
      const y = bounds.y + 10;
      await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", button, x, y });
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", button, x, y });
      assert.deepEqual(await commands(), [{ type: "history", direction: button }]);
      assert.equal(page.url(), href);
    }
    await cdp.send("Input.dispatchMouseEvent", {
      type: "mousePressed",
      button: "forward",
      x: 700,
      y: 600,
    });
    await cdp.send("Input.dispatchMouseEvent", {
      type: "mouseReleased",
      button: "forward",
      x: 700,
      y: 600,
    });
    assert.deepEqual(await commands(), []);
  } finally {
    await cdp.detach();
  }
});

void test("Tab retains native focus navigation instead of being forwarded", async () => {
  await page.getByRole("application").focus();
  assert.equal(
    await page
      .getByLabel("Input for Example")
      .evaluate((element) => element === document.activeElement),
    true,
  );
  await page.keyboard.press("Tab");
  assert.equal(
    await page
      .getByLabel("Input for Example")
      .evaluate((element) => element === document.activeElement),
    false,
  );
  assert.deepEqual(await commands(), []);
});

void test("typing, paste, editing and composition send each input once", async () => {
  await page.getByRole("application").focus();
  await page.keyboard.type("Hi");
  await page.keyboard.press("Backspace");
  const extendSelection = "Shift+ArrowLeft";
  await page.keyboard.press(extendSelection);
  await page.keyboard.press("Control+a");
  await page.keyboard.insertText(" pasted 🐱");
  assert.deepEqual(await commands(), [
    { type: "text", text: "H" },
    { type: "text", text: "i" },
    { type: "key", key: "Backspace" },
    { type: "key", key: extendSelection },
    { type: "key", key: "Control+a" },
    { type: "text", text: " pasted 🐱" },
  ]);
  await page.getByLabel("Input for Example").evaluate((input: HTMLTextAreaElement) => {
    input.dispatchEvent(new CompositionEvent("compositionstart", { bubbles: true }));
    input.value = "に";
    input.dispatchEvent(new InputEvent("input", { bubbles: true, isComposing: true, data: "に" }));
    input.dispatchEvent(new CompositionEvent("compositionend", { bubbles: true, data: "に" }));
    input.dispatchEvent(new InputEvent("input", { bubbles: true, data: "に" }));
  });
  assert.deepEqual(await commands(), [{ type: "text", text: "に" }]);
  assert.equal(await page.getByRole("button", { name: "Send text" }).count(), 0);
});

void test("input bridge is read-only while disconnected and discards input", async () => {
  await commands();
  const input = page.getByLabel("Input for Example");
  assert.equal(
    await input.evaluate((element) => element.classList.contains("browser-page-input-bridge")),
    true,
  );
  assert.deepEqual(
    await input.evaluate((element: HTMLTextAreaElement) => ({
      spellcheck: element.spellcheck,
      autocapitalize: element.getAttribute("autocapitalize"),
      autocomplete: element.getAttribute("autocomplete"),
    })),
    { spellcheck: false, autocapitalize: "off", autocomplete: "off" },
  );
  await page.getByRole("application").focus();
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerStream.close());
  assert.equal(await page.locator(".browser-page-status").textContent(), "Connection lost.");
  assert.equal(await page.locator(".browser-page-status").isVisible(), true);
  assert.equal(await input.evaluate((element: HTMLTextAreaElement) => element.readOnly), true);
  assert.equal(await input.evaluate((element) => element === document.activeElement), true);
  assert.equal(await input.evaluate((element) => getComputedStyle(element).pointerEvents), "none");
  await page.keyboard.type("silent");
  await page.keyboard.insertText("paste");
  await input.evaluate((element: HTMLTextAreaElement) => {
    element.value = "stale";
    element.dispatchEvent(new InputEvent("input", { bubbles: true, data: "stale" }));
  });
  assert.equal(await input.inputValue(), "");
  assert.deepEqual(await commands(), []);

  await page.evaluate(() => (window as unknown as ViewerWindow).viewerStream.open());
  assert.equal(
    await page.locator(".browser-page-status").textContent(),
    "Waiting for first frame.",
  );
  assert.equal(await input.evaluate((element: HTMLTextAreaElement) => element.readOnly), false);
  assert.equal(await input.evaluate((element) => element === document.activeElement), true);
  assert.equal(await input.inputValue(), "");
  assert.deepEqual(await commands(), []);
  await page.keyboard.insertText("current");
  assert.deepEqual(await commands(), [{ type: "text", text: "current" }]);
});

void test("CDP IME composition sends committed text once", async () => {
  await commands();
  await page.getByLabel("Input for Example").focus();
  const cdp = await page.context().newCDPSession(page);
  try {
    await cdp.send("Input.imeSetComposition", {
      text: "に",
      selectionStart: 1,
      selectionEnd: 1,
    });
    await cdp.send("Input.insertText", { text: "に" });
  } finally {
    await cdp.detach();
  }
  assert.deepEqual(await commands(), [{ type: "text", text: "に" }]);
});

async function requestCopy(shortcut = "Control+c"): Promise<number> {
  await page.getByRole("application").focus();
  await page.keyboard.press(shortcut);
  const sent = await commands();
  assert.equal(sent.length, 1);
  const request = sent[0]!;
  assert.equal(request.type, "copy");
  assert.ok(request.requestId > 0 && request.requestId <= 0x7fffffff);
  return request.requestId;
}

async function deliverCopy(requestId: number, text: string | null) {
  await page.evaluate((reply) => (window as unknown as ViewerWindow).viewerStream.copy(reply), {
    type: "copy",
    requestId,
    text,
  } as const);
}

function waitForClipboard(text: string) {
  return page.waitForFunction(
    async (expected) => (await navigator.clipboard.readText()) === expected,
    text,
  );
}

void test("copy writes plain text to the client clipboard, preserves it on null, and still allows paste", async () => {
  const selected = "e75ccbb\nClipboard text 🐱";
  const request = await requestCopy();
  await deliverCopy(request, selected);
  // Grant read access only for inspection after the real keyboard-originated write.
  await page.context().grantPermissions(["clipboard-read"]);
  await waitForClipboard(selected);
  await deliverCopy(await requestCopy(), null);
  await page.keyboard.press("Control+v");
  assert.deepEqual(await commands(), [{ type: "text", text: selected }]);
  assert.equal(await page.getByLabel("Text to copy").count(), 0);
});

void test("a stale reply cannot overwrite the clipboard after input, focus changes or reconnection", async () => {
  const old = await requestCopy();
  const latest = await requestCopy("Meta+c");
  assert.notEqual(latest, old);
  await deliverCopy(latest, "current selection");
  await waitForClipboard("current selection");
  await deliverCopy(old, "old selection");
  const edited = await requestCopy();
  await page.keyboard.press("ArrowRight");
  assert.deepEqual(await commands(), [{ type: "key", key: "ArrowRight" }]);
  await deliverCopy(edited, "edited selection");
  const blurred = await requestCopy();
  await page.keyboard.press("Tab");
  await deliverCopy(blurred, "unfocused selection");
  const dropped = await requestCopy();
  await page.evaluate(() => {
    const { viewerStream } = window as unknown as ViewerWindow;
    viewerStream.close();
    viewerStream.open();
  });
  await deliverCopy(dropped, "disconnected selection");
  const switched = await requestCopy();
  await page.evaluate((requestId) => {
    const fixture = window as unknown as ViewerWindow;
    const previous = fixture.viewerStream;
    fixture.viewerShowPage({
      id: "switched",
      ownerId: "owner",
      title: "Switched",
      url: "https://example.org",
      active: true,
    });
    previous.copy({ type: "copy", requestId, text: "previous tab selection" });
  }, switched);
  await page.getByRole("application").focus();
  await page.keyboard.press("Control+v");
  assert.deepEqual(await commands(), [{ type: "text", text: "current selection" }]);
  assert.equal(await page.getByLabel("Text to copy").count(), 0);
});

void test("dropping the socket or unmounting never carries a pressed pointer into the next stream", async () => {
  await pointerEvents("mouse", ["pointerdown", 0, 0]);
  await page.evaluate(() => {
    const { viewerStream } = window as unknown as ViewerWindow;
    viewerStream.close();
    viewerStream.open();
  });
  await pointerEvents("mouse", ["pointermove", 0, 0], ["pointerup", 0, 0]);
  assert.deepEqual(await commands(), [{ type: "pointer", phase: "down", x: 0, y: 0 }]);
  await pointerEvents("mouse", ["pointerdown", 0, 0]);
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerHidePage());
  assert.deepEqual(await commands(), [
    { type: "pointer", phase: "down", x: 0, y: 0 },
    { type: "pointer", phase: "cancel" },
  ]);
  await page.evaluate(() =>
    (window as unknown as ViewerWindow).viewerShowPage({
      id: "remounted",
      ownerId: "owner",
      title: "Remounted",
      url: "https://example.org",
      active: true,
    }),
  );
});

void test("without async clipboard access, copy still uses the keyboard gesture when execCommand is allowed", async () => {
  await page.evaluate(() =>
    Object.defineProperty(navigator, "clipboard", { value: undefined, configurable: true }),
  );
  try {
    await deliverCopy(await requestCopy(), "plain HTTP fallback");
    await page.keyboard.press("Control+v");
    assert.deepEqual(await commands(), [{ type: "text", text: "plain HTTP fallback" }]);
    assert.equal(await page.getByLabel("Text to copy").count(), 0);
  } finally {
    await page.evaluate(() => Reflect.deleteProperty(navigator, "clipboard"));
  }
});

void test("restricted clipboard access reveals temporary selectable text and clears it on disconnect", async () => {
  await page.evaluate(() => {
    Object.defineProperty(navigator, "clipboard", { value: undefined, configurable: true });
    document.execCommand = () => false;
  });
  try {
    const selected = "restricted clipboard text";
    await deliverCopy(await requestCopy(), selected);
    const manual = page.getByLabel("Text to copy");
    await manual.waitFor();
    assert.equal(await manual.inputValue(), selected);
    await page.getByRole("button", { name: "Copy", exact: true }).click();
    assert.deepEqual(
      await manual.evaluate((input: HTMLTextAreaElement) => [
        input.selectionStart,
        input.selectionEnd,
      ]),
      [0, selected.length],
    );
    await page.keyboard.press("Control+c"); // Native copy of the visible field.
    await page.getByRole("button", { name: "Dismiss" }).click();
    assert.equal(await manual.count(), 0);
    await page.keyboard.press("Control+v");
    assert.deepEqual(await commands(), [{ type: "text", text: selected }]);

    await deliverCopy(await requestCopy(), "temporary text");
    await manual.waitFor();
    await page.evaluate(() => (window as unknown as ViewerWindow).viewerStream.close());
    assert.equal(await manual.count(), 0);
    await page.evaluate(() => (window as unknown as ViewerWindow).viewerStream.open());
  } finally {
    await page.evaluate(() => {
      Reflect.deleteProperty(navigator, "clipboard");
      Reflect.deleteProperty(document, "execCommand");
    });
  }
});

// Frame-pipeline regressions; these run after the pointer tests so the canvas
// keeps its setup size until a real frame is painted.

void test("status stays visible until the first frame is actually drawn", async () => {
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.reset());
  const status = page.locator(".browser-page-status");
  assert.equal(await status.textContent(), "Waiting for first frame.");
  await page.evaluate(() =>
    (window as unknown as ViewerWindow).viewerStream.frame(
      new Blob([new Uint8Array([21, 7, 4, 0])], { type: "image/jpeg" }),
    ),
  );
  // Undecodable frames are dropped; the page is still waiting.
  assert.equal(await status.textContent(), "Waiting for first frame.");
  await deliverFrame("rgb(32, 96, 160)");
  await waitForCanvasPixel([32, 96, 160]);
  assert.equal(await status.count(), 0);
  assert.deepEqual(await decodeStats(), { decodeRequests: 2, inFlight: 0, peakConcurrent: 1 });
});

void test("busy streams decode one frame at a time and keep only the latest", async () => {
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.reset());
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.stallNext());
  await deliverFrame("rgb(200, 32, 32)");
  await deliverFrame("rgb(32, 200, 32)");
  await deliverFrame("rgb(64, 32, 255)");
  // The stalled decode is the only one in flight; later frames just replace
  // the queued one instead of piling up.
  assert.deepEqual(await decodeStats(), { decodeRequests: 1, inFlight: 1, peakConcurrent: 1 });
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.release());
  await waitForCanvasPixel([64, 32, 255]);
  assert.deepEqual(await decodeStats(), { decodeRequests: 2, inFlight: 0, peakConcurrent: 1 });
});

void test("in-flight frames from the previous page are discarded on page switches", async () => {
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.reset());
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.stallNext());
  await deliverFrame("rgb(200, 32, 32)");
  await page.evaluate(() =>
    (window as unknown as ViewerWindow).viewerShowPage({
      id: "page-2",
      ownerId: "owner",
      title: "Second",
      url: "https://example.org",
      active: true,
    }),
  );
  await page.locator(".browser-page-status").waitFor();
  assert.equal(
    await page.locator(".browser-page-status").textContent(),
    "Waiting for first frame.",
  );
  await page
    .locator("canvas")
    .waitForFunction((canvas) => (canvas as HTMLCanvasElement).width === 1);
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.release());
  await waitForDecodesIdle();
  // The stalled frame belonged to the old page and is never painted.
  assert.deepEqual(await canvasState(), { width: 1, pixel: [0, 0, 0, 0] });
  await deliverFrame("rgb(32, 160, 96)");
  await waitForCanvasPixel([32, 160, 96]);
});

void test("in-flight frames from a dropped connection are discarded on reconnect", async () => {
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.reset());
  const status = page.locator(".browser-page-status");
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.stallNext());
  await deliverFrame("rgb(200, 32, 32)");
  await deliverFrame("rgb(200, 160, 32)");
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerStream.close());
  assert.equal(await status.textContent(), "Connection lost.");
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerStream.open());
  assert.equal(await status.textContent(), "Waiting for first frame.");
  // Reconnecting before decode resolves must not allow an old or queued frame
  // to paint as the first frame of the new connection.
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.release());
  await waitForDecodesIdle();
  assert.deepEqual(await canvasState(), { width: 4, pixel: [32, 160, 96, 255] });
  assert.equal(await status.textContent(), "Waiting for first frame.");
  assert.deepEqual(await decodeStats(), { decodeRequests: 1, inFlight: 0, peakConcurrent: 1 });
  await deliverFrame("rgb(64, 32, 255)");
  await waitForCanvasPixel([64, 32, 255]);
});
