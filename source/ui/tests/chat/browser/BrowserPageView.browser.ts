import assert from "node:assert/strict";
import { after, before, test } from "node:test";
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
  page = await fixture.newPage({ after: () => {} });
  await page.goto(await fixture.url());
  await page.locator("canvas").waitFor();
  await page.waitForFunction(() => (window as unknown as { viewerReady?: boolean }).viewerReady);
  await page.locator("canvas").evaluate((canvas: HTMLCanvasElement) => {
    canvas.width = 200;
    canvas.height = 100;
    canvas.parentElement!.style.width = "100px";
  });
});

after(() => page?.close());

async function commands() {
  return page.evaluate(() =>
    (window as unknown as ViewerWindow).viewerCommands.splice(0).filter((c) => c.type !== "resize"),
  );
}

interface ViewerWindow {
  viewerCommands: BrowserPageCommand[];
  viewerStream: {
    open(): void;
    close(): void;
    copy(reply: BrowserCopyReply): void;
  };
  viewerShowPage(page: BrowserPage): void;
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

void test("select-all resolves the modifier on the browser host and preserves other chords", async () => {
  await page.getByRole("application").focus();
  await page.keyboard.press("ControlOrMeta+a");
  assert.deepEqual(await commands(), [{ type: "key", key: "ControlOrMeta+a" }]);

  try {
    for (const [platform, selectAll, literal] of [
      ["MacIntel", "Meta+a", "Control+a"],
      ["Win32", "Control+a", "Meta+a"],
      ["Linux x86_64", "Control+a", "Meta+a"],
    ] as const) {
      await page.evaluate((value) => {
        Object.defineProperty(navigator, "platform", { configurable: true, value });
      }, platform);
      await page.keyboard.press(selectAll);
      assert.deepEqual(await commands(), [{ type: "key", key: "ControlOrMeta+a" }], platform);
      await page.keyboard.press(literal);
      assert.deepEqual(await commands(), [{ type: "key", key: literal }], platform);
    }
  } finally {
    await page.evaluate(() => Reflect.deleteProperty(navigator, "platform"));
  }

  await page.getByRole("application").focus();
  await page.keyboard.press("Meta+Shift+a");
  assert.deepEqual(await commands(), [{ type: "key", key: "Meta+Shift+a" }]);
  await page.getByRole("application").focus();
  await page.keyboard.press("Control+Alt+a");
  assert.deepEqual(await commands(), [{ type: "key", key: "Control+Alt+a" }]);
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
  await page.keyboard.press("ControlOrMeta+v");
  assert.deepEqual(await commands(), [{ type: "text", text: "current selection" }]);
  assert.equal(await page.getByLabel("Text to copy").count(), 0);
});
