import assert from "node:assert/strict";
import { before, test } from "node:test";
import type { Page } from "playwright";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";
import type {
  BrowserCopyReply,
  BrowserPage,
  BrowserPageCommand,
} from "../../../src/chat/browser/BrowserPage.ts";

const fixture = viteBrowserFixture("BrowserPageViewFixture");
let page: Page;

before(async () => {
  // The fixture closes the shared browser and its page after the suite.
  page = await fixture.newPage({ after: () => {} });
  await page.goto(await fixture.url());
  await page.locator("canvas").waitFor();
  await page.waitForFunction(() => (window as unknown as { viewerReady?: boolean }).viewerReady);
  await page.locator("canvas").evaluate((canvas: HTMLCanvasElement) => {
    canvas.width = 200;
    canvas.height = 100;
    canvas.style.width = "100px";
    canvas.style.height = "50px";
  });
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

void test("a stale reply cannot overwrite the clipboard after input, focus changes or reconnection", async () => {
  await page.context().grantPermissions(["clipboard-read"]);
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

void test("in-flight frames from a dropped connection are discarded on reconnect", async () => {
  await page.evaluate(() => (window as unknown as ViewerWindow).viewerDecode.reset());
  const previous = await canvasState();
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
  assert.deepEqual(await canvasState(), previous);
  assert.equal(await status.textContent(), "Waiting for first frame.");
  assert.deepEqual(await decodeStats(), { decodeRequests: 1, inFlight: 0, peakConcurrent: 1 });
  await deliverFrame("rgb(64, 32, 255)");
  await waitForCanvasPixel([64, 32, 255]);
});
