import assert from "node:assert/strict";
import test from "node:test";
import type { Locator, Page } from "playwright";
import { afterPaint } from "../../support/AfterPaint.ts";
import { deferred } from "../../support/Deferred.ts";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("EditableMessageFixture");
const fixtureImage = '<svg xmlns="http://www.w3.org/2000/svg" width="96" height="64"/>';

async function routeFixtureImage(page: Page) {
  await page.route("**/api/sessions/chat/user-images/*", (route) => {
    const imageId = route.request().url().split("/").at(-1);
    return route.request().method() === "PUT"
      ? route.fulfill({ json: { imageId, width: 96, height: 64 } })
      : route.fulfill({ contentType: "image/svg+xml", body: fixtureImage });
  });
}

async function pasteFixtureImage(input: Locator) {
  await input.evaluate((node, content) => {
    const clipboardData = new DataTransfer();
    clipboardData.items.add(new File([content], "fixture.svg", { type: "image/svg+xml" }));
    node.dispatchEvent(new ClipboardEvent("paste", { bubbles: true, clipboardData }));
  }, fixtureImage);
}

void test("a failed edit read replaces loading with the error and keeps the original readable", async (t) => {
  const page = await fixture.newPage(t);
  const release = deferred<void>();
  await page.route("**/api/sessions/chat/content?*", async (route) => {
    await release.promise;
    await route.fulfill({ status: 500 });
  });
  await page.goto(await fixture.url("?read"));
  const status = page.getByRole("status");
  try {
    await page.getByRole("button", { name: "Edit message" }).press("Enter");
    const loading = page.locator('.message-editor-actions[aria-busy="true"]');
    assert.equal(
      await loading.evaluate((node) => {
        for (const motion of node.getAnimations()) motion.currentTime = 0;
        return getComputedStyle(node).visibility;
      }),
      "visible",
    );
    await status.filter({ hasText: "Loading message" }).waitFor();
  } finally {
    release.resolve();
  }
  await status.filter({ hasText: "HTTP 500" }).waitFor();
  assert.doesNotMatch(await status.innerText(), /Loading/);
  const draft = page.getByRole("textbox", { name: "Edit message" });
  assert.equal(await draft.count(), 0);
  await page.getByText("Example prompt").waitFor();
  assert.equal(await page.getByRole("button", { name: "Send edited message" }).count(), 0);
  await page.getByRole("button", { name: "Cancel" }).click();
  await status.waitFor({ state: "detached" });
});

void test("a valid edit ignores composition and held Enter until a fresh press sends it", async (t) => {
  const page = await fixture.newPage(t);
  page.setDefaultTimeout(5_000);
  const submissions: string[] = [];
  await page.route("**/api/sessions/chat/message-edits", (route) => {
    const { text, operationId } = route.request().postDataJSON();
    submissions.push(text);
    return route.fulfill({
      json: { sessionId: "chat", operationId, historyRevision: 2, executionId: "next" },
    });
  });
  await page.goto(await fixture.url());
  await page.getByRole("button", { name: "Edit message" }).press("Enter");
  const draft = page.getByRole("textbox", { name: "Edit message" });
  await draft.fill("雪");
  const send = page.getByRole("button", { name: "Send edited message" });
  assert.equal(await send.innerText(), "Send");
  assert.ok(await send.isEnabled());
  const checkKeys = async (marker: KeyboardEventInit) => {
    for (const key of ["Enter", "Escape"]) {
      await draft.dispatchEvent("keydown", { key, ...marker });
      assert.ok(await draft.isVisible(), `${key} must not close the editor`);
      assert.ok(await draft.isEditable(), `${key} must not send the edit`);
    }
  };
  await draft.dispatchEvent("compositionstart");
  await checkKeys({});
  await draft.dispatchEvent("compositionend");
  await checkKeys({ isComposing: true });
  await checkKeys({ keyCode: 229 });
  await draft.dispatchEvent("keydown", { key: "Enter", repeat: true });
  assert.ok(await draft.isEditable(), "holding Enter to open an editor must not send the edit");
  assert.equal(await draft.inputValue(), "雪");
  await draft.press("Shift+Enter");
  assert.equal(await draft.inputValue(), "雪\n");
  await draft.press("Enter");
  await draft.waitFor({ state: "detached" });
  assert.deepEqual(submissions, ["雪\n"]);

  await page.getByText("Example prompt").click();
  await draft.fill("Replacement");
  await send.click();
  await draft.waitFor({ state: "detached" });
  assert.deepEqual(submissions, ["雪\n", "Replacement"]);
});

void test("the prompt opens editing without a floating action on mouse, touch or keyboard", async (t) => {
  const url = await fixture.url();
  const page = await fixture.newPage(t, { viewport: { width: 1200, height: 400 } });
  await page.goto(url);
  const prompt = page.locator(".message-user").filter({ hasText: "Example prompt" });
  await prompt.waitFor();
  await t.test("the Markdown paragraph sits evenly inside the bubble", async () => {
    const { top, bottom } = await prompt.evaluate((element) => {
      const bubble = element.getBoundingClientRect();
      const paragraph = element.querySelector("p")!.getBoundingClientRect();
      return { top: paragraph.top - bubble.top, bottom: bubble.bottom - paragraph.bottom };
    });
    assert.equal(bottom, top, "the final paragraph must not add space below the text");
  });
  const bubble = (await prompt.boundingBox())!;
  const edit = page.getByRole("button", { name: "Edit message" });
  const editor = page.getByRole("textbox", { name: "Edit message" });
  await page.mouse.click(bubble.x / 2, bubble.y + bubble.height / 2);
  assert.equal(await editor.count(), 0, "blank row space does not open the editor");
  await prompt.hover();
  assert.equal(await edit.evaluate((button) => getComputedStyle(button).opacity), "0");
  await prompt.click();
  await editor.fill("A longer question that wraps across several lines. ".repeat(6));
  const width = await editor.evaluate((field) => field.clientWidth);
  await editor.fill("How long?");
  assert.equal(await editor.evaluate((field) => field.clientWidth), width);
  await page.keyboard.press("Escape");
  await prompt.waitFor();
  assert.ok(await edit.evaluate((button) => button === document.activeElement));

  await page.getByRole("button", { name: "Toggle row" }).press("Tab");
  assert.ok(await edit.evaluate((button) => button === document.activeElement));
  const noOutline = (node: Element) => getComputedStyle(node).outlineStyle === "none";
  const hasFocusMark = (node: Element) => getComputedStyle(node).backgroundSize === "14px 2px";
  assert.equal(await prompt.evaluate(noOutline), true);
  assert.equal(await prompt.evaluate(hasFocusMark), true, "the bubble marks keyboard focus");
  await page.emulateMedia({ forcedColors: "active" });
  assert.equal(
    await prompt.evaluate(noOutline),
    false,
    "the hidden edit action needs a visible cue",
  );
  await page.emulateMedia({ forcedColors: "none" });
  await prompt.evaluate((node) =>
    Promise.all(node.getAnimations().map((motion) => motion.finished)),
  );
  assert.deepEqual(await prompt.boundingBox(), bubble);
  await page.keyboard.press("Space");
  await editor.waitFor();
  const surface = page.locator("[data-message-editor]");
  assert.equal(
    await editor.evaluate((node) => node === document.activeElement),
    true,
    "keyboard activation must focus the edit field",
  );
  assert.equal(await surface.evaluate(noOutline), true);
  assert.equal(await surface.evaluate(hasFocusMark), false);
  assert.equal(await editor.evaluate(noOutline), true);
  assert.equal(await editor.evaluate(hasFocusMark), false, "the caret is the text-field cue");
  await page.keyboard.press("Tab");
  const cancel = page.getByRole("button", { name: "Cancel" });
  assert.equal(await cancel.evaluate(noOutline), true);
  assert.equal(await cancel.evaluate(hasFocusMark), true, "buttons keep a compact cue");
  assert.equal(await surface.evaluate(noOutline), true);
  await page.getByRole("button", { name: "Toggle row" }).click();
  await page.getByRole("textbox", { name: "Outside editor" }).focus();
  await page.evaluate(() => document.querySelector<HTMLButtonElement>("button")!.click());
  await page.getByRole("textbox", { name: "Edit message" }).waitFor();
  assert.ok(
    await page
      .getByRole("textbox", { name: "Outside editor" })
      .evaluate((element) => element === document.activeElement),
    "remounting an existing draft must not steal focus",
  );
  await page.evaluate(() => {
    [...document.querySelectorAll<HTMLButtonElement>("button")]
      .find((button) => button.textContent === "Cancel")!
      .click();
    document.querySelector<HTMLInputElement>('input[aria-label="Outside editor"]')!.focus();
  });
  await editor.waitFor({ state: "detached" });
  await afterPaint(page);
  assert.ok(
    await page
      .getByRole("textbox", { name: "Outside editor" })
      .evaluate((element) => element === document.activeElement),
    "cancel must not steal focus from a later interaction",
  );

  await edit.focus();
  await edit.press("Enter");
  await page.getByRole("textbox", { name: "Edit message" }).waitFor();
  await page.evaluate(() => {
    document.querySelector<HTMLInputElement>('input[aria-label="Outside editor"]')!.focus();
    [...document.querySelectorAll<HTMLButtonElement>("button")]
      .find((button) => button.textContent === "Cancel")!
      .click();
    (document.activeElement as HTMLElement).blur();
  });
  await editor.waitFor({ state: "detached" });
  await afterPaint(page);
  assert.equal(
    await page.evaluate(() => document.activeElement === document.body),
    true,
    "cancel must not steal focus after a later blur",
  );

  const touch = await fixture.newPage(t, { viewport: { width: 400, height: 400 }, hasTouch: true });
  await touch.goto(url);
  const touchEdit = touch.getByRole("button", { name: "Edit message" });
  assert.equal(await touchEdit.evaluate((button) => getComputedStyle(button).opacity), "0");
  await touch.getByText("Example prompt").tap();
  const touchEditor = touch.getByRole("textbox", { name: "Edit message" });
  assert.equal(await touchEditor.evaluate((node) => getComputedStyle(node).fontSize), "16px");
  const oneLine = (await touchEditor.boundingBox())!;
  await touchEditor.fill("First line\nSecond line");
  assert.ok((await touchEditor.boundingBox())!.height > oneLine.height, "grow on the second line");
});

// Pause at creation: a busy worker can miss the whole animation between a
// click and the next measurement. Capture both width and height on cancel.
function pauseBubbleResize(includeContents: boolean) {
  const animate = Element.prototype.animate;
  Element.prototype.animate = function (frames, options) {
    const motion = animate.call(this, frames, options);
    if (includeContents && this.closest(".message-editor")) {
      motion.pause();
      motion.currentTime = 0;
    } else if (this.matches(".message-user")) {
      motion.pause();
      if (!this.matches(".message-editor"))
        queueMicrotask(() => {
          Element.prototype.animate = animate;
        });
    }
    return motion;
  };
}

void test("loading retains the multiline prompt and editing keeps the caret in view", async (t) => {
  const page = await fixture.newPage(t, { viewport: { width: 900, height: 540 } });
  page.setDefaultTimeout(3000);
  const port = page.locator("[data-transcript]");
  const position = () => port.evaluate((node) => node.scrollTop);
  const prompt = page.locator(".message-user").filter({ hasText: "Walk" });
  const input = page.getByRole("textbox", { name: "Edit message" });
  const outside = page.getByRole("textbox", { name: "Outside editor" });
  // Reopen the same prompt after cancellation. A stale caret, animation or
  // scroll restoration from the previous edit must not leak into the next one.
  const prompts = [
    [45, ["long", "keyboard", "middle"]],
    [12, ["fitting", "clipped", "manual scroll", "focus moved"]],
  ] as const;
  for (const [lines, scenarios] of prompts) {
    await page.goto(await fixture.url(`?lines=${lines}`));
    const text = await prompt.innerText();
    const long = (await prompt.boundingBox())!.height > (await port.boundingBox())!.height;
    assert.equal(long, lines === 45, "exercise both scrolling and fitting prompts");
    for (const scenario of scenarios) await edit(scenario, text, long);
  }

  async function edit(scenario: (typeof prompts)[number][1][number], text: string, long: boolean) {
    const clipped = !long && scenario !== "fitting";
    if (scenario === "long") await page.evaluate(pauseBubbleResize, false);
    if (scenario === "middle")
      await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
    const release = deferred<void>();
    await page.route(
      "**/api/sessions/chat/content?*",
      async (route) => {
        await release.promise;
        const message = {
          executionId: "run",
          messageId: "message",
          role: "user",
          historyRevision: 1,
        };
        await route.fulfill({
          json: { from: { message, segmentIndex: 0, utf8Offset: 0 }, text, hasMore: false },
        });
      },
      { times: 1 },
    );
    await prompt.evaluate((node) => node.scrollIntoView({ block: "end" }));
    if (clipped || scenario === "middle") await port.evaluate((node) => (node.scrollTop = 150));
    const action = page.getByRole("button", { name: "Edit message" });
    if (scenario === "keyboard") await action.focus();
    const index = text.indexOf("next", scenario === "middle" ? 270 : text.lastIndexOf("Walk"));
    const { initial, box, click } = await prompt.evaluate((node, offset) => {
      const text = node.querySelector("[data-transcript-source-mapping]")!.firstChild!;
      const range = document.createRange();
      range.setStart(text, offset);
      range.setEnd(text, offset + 1);
      const rect = range.getBoundingClientRect();
      const { x, y, width, height } = node.getBoundingClientRect();
      return {
        initial: node.closest("[data-transcript]")!.scrollTop,
        box: { x, y, width, height },
        click: { x: rect.left + 1, y: rect.top + rect.height / 2 },
      };
    }, index);
    try {
      if (scenario === "keyboard") await page.keyboard.press("Enter");
      else await page.mouse.click(click.x, click.y);
      await page.getByRole("status").filter({ hasText: "Loading" }).waitFor();
      assert.deepEqual(await prompt.boundingBox(), box);
      assert.equal(await input.count(), 0);
      if (scenario === "focus moved")
        await outside.evaluate((node) => node.focus({ preventScroll: true }));
    } finally {
      release.resolve();
    }
    await input.waitFor();
    if (scenario === "focus moved") {
      assert.ok(await outside.evaluate((node) => document.activeElement === node));
      assert.equal(await position(), initial);
      return;
    }
    const surface = page.locator(".message-editor");
    if (scenario === "middle")
      assert.equal(
        await surface.evaluate((node) => node.getAnimations({ subtree: true }).length),
        0,
      );
    if (scenario === "long") {
      const widths = await surface.evaluate((node) => {
        const motion = node
          .getAnimations()
          .find((animation) =>
            (animation.effect as KeyframeEffect).getKeyframes().some((frame) => frame.width),
          );
        if (!motion) return [];
        return [0, 0.5, 1].map((portion) => {
          motion.currentTime = Number(motion.effect!.getTiming().duration) * portion;
          return node.getBoundingClientRect().width;
        });
      });
      assert.ok(widths.length && Math.abs(widths[0]! - box.width) < 1, "expand from the bubble");
      assert.ok(
        widths[0]! < widths[1]! && widths[1]! < widths[2]!,
        "the editor should widen smoothly",
      );
    }
    await surface.evaluate((node) =>
      node.getAnimations().forEach((animation) => animation.finish()),
    );
    // Compare the caret, scroll position and editor bounds in the same layout.
    const { field, editor, ready, slotHeight } = await input.evaluate(
      (node: HTMLTextAreaElement) => {
        const { y, height } = node.closest(".message-editor")!.getBoundingClientRect();
        return {
          editor: { y, height },
          ready: node.closest("[data-transcript]")!.scrollTop,
          slotHeight: node.closest(".editable-message")!.getBoundingClientRect().height,
          field: {
            focused: node === document.activeElement,
            caret: node.selectionStart,
            top: node.scrollTop,
            height: node.clientHeight,
            line: parseFloat(getComputedStyle(node).lineHeight),
          },
        };
      },
    );
    assert.ok(editor.y >= 0 && editor.y + editor.height <= 541, JSON.stringify(editor));
    if (scenario === "long") {
      assert.ok(
        Math.abs(editor.y + editor.height - box.y - box.height) < 2,
        "keep the bottom edge",
      );
      assert.ok(editor.height > 490, "use the visible message rather than shrinking it to 40vh");
    }
    const caret = scenario === "keyboard" ? text.length : index;
    assert.ok(field.focused);
    assert.equal(field.caret, caret, scenario);
    const y = (text.slice(0, caret).split("\n").length - 1) * field.line - field.top;
    assert.ok(y >= -1 && y + field.line <= field.height + 1, `caret offscreen: ${y}`);
    if (clipped) assert.ok(ready < initial);
    if (scenario === "fitting") assert.equal(ready, initial);
    if (long) assert.equal(slotHeight, editor.height, "do not reserve an empty scroll region");
    if (scenario === "keyboard") await page.keyboard.type(" Please");
    else await page.keyboard.insertText(" Please");
    assert.equal(await input.inputValue(), `${text.slice(0, caret)} Please${text.slice(caret)}`);
    assert.equal(await position(), ready);
    const scroll = scenario === "manual scroll";
    if (scroll) await port.evaluate((node) => (node.scrollTop += 40));
    await page.keyboard.press("Escape");
    await prompt.waitFor();
    const motions = await prompt.evaluate((node) => {
      const animations = node.getAnimations();
      for (const animation of animations) animation.finish();
      return animations.length;
    });
    if (scenario === "long") {
      assert.ok(motions > 0, "collapse on cancel");
      assert.deepEqual(await prompt.boundingBox(), box);
    }
    assert.equal(await position(), scroll ? ready + 40 : initial, scenario);
  }
});

for (const scenario of ["first frame", "remove mid-reveal", "reduced motion"]) {
  void test(`image paste during editor opening: ${scenario}`, async (t) => {
    const page = await fixture.newPage(t, { viewport: { width: 430, height: 760 } });
    await routeFixtureImage(page);
    await page.goto(await fixture.url("?images"));
    const reduced = scenario === "reduced motion";
    if (reduced)
      await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
    else await page.evaluate(pauseBubbleResize, true);
    await page.locator(".message-user").click();
    const editor = page.locator(".message-editor");
    const input = editor.locator("textarea");
    const tray = editor.locator(".draft-image-previews");
    const measure = (progress: number) =>
      editor.evaluate((node, progress) => {
        const animations = node.getAnimations({ subtree: true });
        for (const motion of animations)
          motion.currentTime = Number(motion.effect!.getTiming().duration) * progress;
        const bounds = node.getBoundingClientRect();
        const field = node.querySelector("textarea")!.getBoundingClientRect();
        const actions = node.querySelector(".message-editor-actions")!.getBoundingClientRect();
        return {
          animations: animations.length,
          height: bounds.height,
          fieldTop: field.top - bounds.top,
          fieldVisible: field.top >= bounds.top && field.bottom <= bounds.bottom + 1,
          actionsVisible: actions.top >= bounds.top && actions.bottom <= bounds.bottom + 1,
        };
      }, progress);
    const opening = scenario === "remove mid-reveal" ? 0.75 : 0;
    const before = await measure(opening);
    await pasteFixtureImage(input);
    await tray.waitFor();
    if (!reduced) {
      const start = await measure(0);
      assert.ok(Math.abs(start.height - before.height) < 1, "grow from the current opening height");
      assert.ok(
        Math.abs(start.fieldTop - before.fieldTop) < 1 && start.fieldVisible,
        "keep the text in place",
      );
      const middle = await measure(0.5);
      assert.ok(middle.height > start.height && middle.fieldVisible && middle.actionsVisible);
      if (scenario === "remove mid-reveal") {
        await tray.getByRole("button", { name: "Remove image 1" }).press("Enter");
        await tray.waitFor({ state: "detached" });
      } else assert.ok((await measure(1)).height > middle.height, "reveal the tray gradually");
    }
    const end = await measure(1);
    assert.ok(end.fieldVisible && end.actionsVisible);
    if (reduced) assert.equal(end.animations, 0);
    await input.fill("Still editable");
    assert.equal(await input.inputValue(), "Still editable");
    await page.keyboard.press("Escape");
    await page.getByText("Example prompt").waitFor();
  });
}

void test("canceling an edit with a pasted image collapses the bubble from its full height", async (t) => {
  const page = await fixture.newPage(t, { reducedMotion: "no-preference" });
  await routeFixtureImage(page);
  await page.goto(await fixture.url("?images"));
  await page.evaluate(pauseBubbleResize, false);
  const prompt = page.locator(".message-user");
  const original = (await prompt.boundingBox())!.height;
  await prompt.click();
  const editor = page.locator(".message-editor");
  await editor.evaluate((node) => node.getAnimations().forEach((motion) => motion.finish()));
  await pasteFixtureImage(editor.locator("textarea"));
  await editor.getByAltText("Attached image").waitFor();
  const expanded = (await editor.boundingBox())!.height;
  assert.ok(expanded > original + 80, "the attachment exceeds the small action row allowance");
  await page.getByRole("button", { name: "Cancel" }).click();
  await editor.waitFor({ state: "detached" });
  const heights = await prompt.evaluate((node) => {
    const animation = node
      .getAnimations()
      .find((item) =>
        (item.effect as KeyframeEffect | null)?.getKeyframes().some((frame) => "height" in frame),
      );
    if (!animation) return null;
    animation.pause();
    const duration = Number(animation.effect?.getTiming().duration);
    return [0, duration / 2, duration].map((time) => {
      animation.currentTime = time;
      return node.getBoundingClientRect().height;
    });
  });
  assert.ok(heights, "cancel animates the prompt height");
  assert.ok(Math.abs(heights[0]! - expanded) < 2, "start at editor height");
  assert.ok(Math.abs(heights[2]! - original) < 2, "end at original prompt height");
  assert.ok(heights[0]! > heights[1]! && heights[1]! > heights[2]!);
});
