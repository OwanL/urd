import assert from "node:assert/strict";
import { describe, test } from "node:test";
import type { ActivityNode } from "../../../src/sessions/SessionActivity.ts";
import { afterPaint } from "../../support/AfterPaint.ts";
import { deferred } from "../../support/Deferred.ts";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";
import { focused } from "../../support/ChromeControlsSupport.ts";

const composerActions = viteBrowserFixture("ComposerActionsFixture", { mobileViewport: true });
const composerSizing = viteBrowserFixture("ComposerSizingFixture");

const activity: ActivityNode = {
  sessionId: "session-a",
  executionId: "execution-a",
  phase: { label: "Reasoning", startedAt: "2026-12-01T00:00:00Z" },
  calls: [
    {
      requestId: "request-a",
      callId: "call-a",
      name: "bash",
      label: "build",
      startedAt: "2026-12-01T00:00:00Z",
      isBackground: false,
      stopping: false,
      agent: null,
    },
    {
      requestId: "request-b",
      callId: "call-b",
      name: "subagent",
      label: "small",
      startedAt: "2026-12-01T00:00:00Z",
      isBackground: true,
      stopping: false,
      agent: {
        sessionId: "session-child",
        executionId: "execution-child",
        title: "worker",
        phase: null,
        calls: [
          {
            requestId: "request-child",
            callId: "call-child",
            name: "bash",
            label: "server",
            startedAt: "2026-12-01T00:00:00Z",
            isBackground: true,
            stopping: false,
            agent: null,
          },
        ],
      },
    },
  ],
};

void describe("Composer controls", { concurrency: 3 }, () => {
  void test("composer fences held Send, Resume and Stop gestures from a different action", async (t) => {
    const page = await composerActions.newPage(t, { reducedMotion: "reduce" });
    await page.route("**/api/sessions/*/activity?*", (route) => route.fulfill({ json: null }));
    await page.goto(await composerActions.url());
    const action = page.locator(".composer-action");
    const draft = page.getByRole("textbox", { name: "Message" });
    const update = (state: Parameters<Window["composerFixture"]["update"]>[0]) =>
      page.evaluate((state) => window.composerFixture.update(state), state);
    const calls = () => page.evaluate(() => window.composerFixture.calls());

    assert.equal(await action.isDisabled(), true);
    assert.equal(await action.getAttribute("data-state"), "idle");
    assert.equal(
      await action.locator(".composer-action-shape").getAttribute("d"),
      "M6 4 L20 12 L6 20 L6 12 Z",
    );
    const reasoning = page.getByRole("button", { name: /^Reasoning effort:/ });
    assert.deepEqual(
      await reasoning.locator("span").evaluate((element) => {
        const style = getComputedStyle(element);
        return [style.fontSize, style.fontWeight, style.textTransform];
      }),
      ["12px", "300", "lowercase"],
    );
    const menu = page.getByRole("listbox", { name: "Reasoning effort" });
    await reasoning.press("ArrowDown");
    assert.equal(await menu.isVisible(), false);
    await reasoning.click();
    await menu.getByRole("option", { name: "Low", exact: true }).click();
    assert.equal(await reasoning.getAttribute("aria-label"), "Reasoning effort: Low");
    assert.equal(await focused(reasoning), true);
    for (const target of [{ modelKey: "other/gpt-6-astra" }, { activitySessionId: "session-b" }]) {
      await reasoning.click();
      await update(target);
      assert.equal(await menu.isVisible(), false);
    }
    await draft.fill("Initial draft");
    const box = (await action.boundingBox())!;
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
    for (const gesture of ["pointer", "keyboard"]) {
      if (gesture === "pointer") await page.mouse.down();
      else {
        await action.focus();
        await page.keyboard.down("Space");
      }
      await update({ starting: true });
      assert.equal(await action.isDisabled(), true);
      await update({ starting: false, working: true });
      if (gesture === "pointer") await page.mouse.up();
      else await page.keyboard.up("Space");
      assert.deepEqual(await calls(), []);
      await update({ working: false });
    }
    await action.click();
    await update({
      working: true,
      stopping: true,
      canContinue: true,
      continuationAvailable: true,
      resumeCheckpoint: true,
      interruptId: "interrupt-a",
      queueDraft: true,
      text: "Keep draft",
    });
    assert.equal(await action.getAttribute("aria-label"), "Resume");
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
    await page.mouse.down();
    await update({ interruptId: "interrupt-b" });
    await update({ interruptId: "interrupt-a" });
    await page.mouse.up();
    assert.deepEqual(await calls(), ["send"]);
    await action.click();
    assert.equal(await draft.inputValue(), "Keep draft");

    await update({ pendingResumeOperationId: "resume-a" });
    assert.equal(await action.getAttribute("aria-label"), "Stop");
    assert.deepEqual(await action.boundingBox(), box);
    assert.equal(await focused(action), true);
    await page.keyboard.down("Space");
    await update({ pendingResumeOperationId: "resume-b" });
    await page.keyboard.up("Space");
    assert.deepEqual(await calls(), ["send", "continue"]);
    await action.click();
    await draft.dispatchEvent("compositionstart");
    await draft.press("Enter");
    await draft.dispatchEvent("compositionend");
    await draft.dispatchEvent("keydown", { key: "Enter", repeat: true });
    assert.deepEqual(await calls(), ["send", "continue", "stop"]);
    await draft.press("Shift+Enter");
    assert.match(await draft.inputValue(), /\n/);
    await draft.press("Enter");
    assert.deepEqual(await calls(), ["send", "continue", "stop", "send"]);
  });

  void test("composer controls fade when locked and unlocked unless motion is reduced", async (t) => {
    const page = await composerActions.newPage(t, { reducedMotion: "no-preference" });
    await page.goto(await composerActions.url());
    const controls = page.locator(".composer-selections .selector, .composer-action");
    const fades = (working: boolean) =>
      controls.evaluateAll((buttons, working) => {
        window.composerFixture.update({ working });
        return buttons.map((button) => {
          const fade = button
            .getAnimations()
            .find((a) => a instanceof CSSTransition && a.transitionProperty === "opacity");
          fade?.finish();
          return !!fade;
        });
      }, working);
    // The active Stop button must not flash when it replaces the initial one.
    assert.deepEqual(await fades(true), [true, true, false]);
    assert.deepEqual(await fades(false), [true, true, true]);
    await page.emulateMedia({ reducedMotion: "reduce" });
    await page.waitForSelector(":root[data-reduced-motion]");
    assert.deepEqual(await fades(true), [false, false, false]);
  });

  void test("Activity aborts a stale read and can stop a nested call without stopping the session", async (t) => {
    const page = await composerActions.newPage(t);
    const oldStarted = deferred<void>();
    const release = deferred<void>();
    let currentActivity: ActivityNode = activity;
    await page.route("**/api/sessions/*/activity?*", async (route) => {
      if (new URL(route.request().url()).searchParams.get("executionId") === "execution-old") {
        oldStarted.resolve();
        await release.promise;
        await route.fulfill({ json: null }).catch(() => {});
        return;
      }
      return route.fulfill({ json: currentActivity });
    });
    await page.route("**/api/sessions/*/activity/cancel", (route) =>
      route.fulfill({ json: { requested: true } }),
    );
    await page.goto(await composerActions.url());
    const draft = page.getByRole("textbox", { name: "Message" });
    const action = page.locator(".composer-action");
    const dialog = page.getByRole("dialog", { name: "Activity" });
    const aborted = page.waitForEvent("requestfailed", (request) =>
      request.url().endsWith("activity?executionId=execution-old"),
    );
    try {
      await page.evaluate(() =>
        window.composerFixture.update({ working: true, executionId: "execution-old" }),
      );
      await draft.press("Tab");
      await oldStarted.promise;
      assert.equal(await dialog.getByRole("status", { name: "Loading activity" }).count(), 1);
      assert.equal(await focused(action), true);
      await page.evaluate(() => window.composerFixture.update({ executionId: "execution-a" }));
      assert.equal((await aborted).failure()?.errorText, "net::ERR_ABORTED");
    } finally {
      release.resolve();
    }
    const build = dialog.getByRole("button", { name: "Stop build" });
    const worker = dialog.getByRole("button", { name: "Stop worker" });
    const child = dialog.getByRole("button", { name: "Stop server" });
    await child.waitFor();
    await page.keyboard.press("ArrowDown");
    assert.equal(await focused(action), true);
    await page.keyboard.press("Tab");
    await page.keyboard.press("End");
    assert.equal(await focused(build), true);
    await page.keyboard.press("Tab");
    assert.equal(await focused(worker), true);
    await page.keyboard.press("Tab");
    assert.equal(await focused(child), true);
    const childStop = page.waitForRequest("**/api/sessions/*/activity/cancel");
    await page.keyboard.press("Enter");
    const childRequest = await childStop;
    assert.equal(new URL(childRequest.url()).pathname, "/api/sessions/session-a/activity/cancel");
    assert.equal(childRequest.method(), "POST");
    assert.deepEqual(childRequest.postDataJSON(), {
      rootExecutionId: "execution-a",
      sessionId: "session-child",
      executionId: "execution-child",
      requestId: "request-child",
      callId: "call-child",
    });
    await dialog.getByText("Stopping…", { exact: true }).waitFor();
    assert.equal(await child.isDisabled(), true);
    assert.equal(await build.isEnabled(), true);
    await dialog.locator(".activity-row").filter({ hasText: "build" }).hover();
    const buildStop = page.waitForRequest("**/api/sessions/*/activity/cancel");
    await build.click();
    assert.deepEqual((await buildStop).postDataJSON(), {
      rootExecutionId: "execution-a",
      sessionId: "session-a",
      executionId: "execution-a",
      requestId: "request-a",
      callId: "call-a",
    });
    currentActivity = { ...activity, calls: activity.calls.slice(1) };
    await build.waitFor({ state: "detached" });
    assert.equal(await worker.isEnabled(), true);
    assert.equal(await focused(dialog.locator(".activity-content")), true);
    await page.keyboard.press("Escape");
    await dialog.waitFor({ state: "hidden" });
    assert.equal(await focused(action), true);
    assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), []);
  });

  void test("mobile keyboard Send queues a follow-up while the composer still offers Stop", async (t) => {
    const page = await composerActions.newPage(t, { hasTouch: true, isMobile: true });
    await page.goto(await composerActions.url());
    const input = page.getByRole("textbox", { name: "Message" });
    const calls = () => page.evaluate(() => window.composerFixture.calls());
    assert.equal(await input.getAttribute("enterkeyhint"), "send");
    await input.tap();
    await page.keyboard.insertText("Hello");
    await page.getByRole("button", { name: "Send" }).tap();
    assert.deepEqual(await calls(), ["send"]);
    assert.equal(await focused(input), false);

    await page.evaluate(() =>
      window.composerFixture.update({ working: true, queueDraft: true, text: "" }),
    );
    await input.tap();
    await page.keyboard.insertText("Follow\nup");
    assert.equal(await input.inputValue(), "Follow\nup");
    assert.equal(await page.getByRole("button", { name: "Activity" }).count(), 0);
    assert.equal(await page.locator(".composer-action").getAttribute("aria-label"), "Stop");
    await page.keyboard.press("Enter");
    assert.deepEqual(await calls(), ["send", "send"]);
    assert.equal(await focused(input), false);

    await input.fill("Another");
    await input.press("Shift+Enter");
    assert.equal(await input.inputValue(), "Another\n");
    // Some software keyboards request a line break without an Enter keydown.
    const lineBreak = () =>
      input.evaluate((field) =>
        field.dispatchEvent(
          new InputEvent("beforeinput", { inputType: "insertLineBreak", cancelable: true }),
        ),
      );
    await input.dispatchEvent("compositionstart");
    assert.equal(await lineBreak(), true);
    await input.dispatchEvent("compositionend");
    assert.equal(await lineBreak(), false);
    assert.equal(await focused(input), false);
    await page.getByRole("button", { name: "Stop", exact: true }).tap();
    assert.deepEqual(await calls(), ["send", "send", "send", "stop"]);
    assert.equal(await page.getByRole("dialog", { name: "Activity" }).count(), 0);
  });

  void test("the first line stays inside the composer as it grows", async (t) => {
    const page = await composerSizing.newPage(t, { reducedMotion: "no-preference" });
    await page.goto(await composerSizing.url());
    const input = page.getByRole("textbox", { name: "Message" });
    await input.fill("one");
    await input.evaluate((field) => {
      // Hold the top edge at the start of the resize, closest to the first line.
      const animate = field.animate.bind(field);
      field.animate = (keyframes, options) => {
        const animation = animate(keyframes, options);
        animation.pause();
        animation.currentTime = 0;
        return animation;
      };
    });
    await input.press("Shift+Enter");
    const inset = await input.evaluate((field) => {
      const composer = field.closest("form")!;
      const top =
        field.getBoundingClientRect().top + parseFloat(getComputedStyle(field).paddingTop);
      return top - composer.getBoundingClientRect().top;
    });
    assert.ok(inset > 1, `first line is ${inset}px from the outer edge`);
  });

  void test("narrowing a wrapped draft follows the end caret unless reading earlier lines", async (t) => {
    const page = await composerSizing.newPage(t, { viewport: { width: 840, height: 600 } });
    await page.goto(await composerSizing.url());
    const input = page.getByRole("textbox", { name: "Message" });
    await input.focus();
    await page.keyboard.insertText("A long wrapping paragraph. ".repeat(40) + "\nLast line");
    const lastLineVisible = () =>
      input.evaluate(
        (el) =>
          el.scrollHeight - el.clientHeight - el.scrollTop <
          parseFloat(getComputedStyle(el).lineHeight) / 2,
      );
    await afterPaint(page);
    assert.ok(await lastLineVisible());
    await page.setViewportSize({ width: 500, height: 600 });
    await afterPaint(page);
    assert.ok(await lastLineVisible(), "the final line should still be visible after rewrapping");

    await input.evaluate((el) => (el.scrollTop = 20));
    await page.setViewportSize({ width: 320, height: 480 });
    await afterPaint(page);
    assert.equal(await input.evaluate((el) => el.scrollTop), 20);
  });

  void test("composer grows to a cap without changing the edge on focus", async (t) => {
    const page = await composerSizing.newPage(t, {
      viewport: { width: 600, height: 600 },
      reducedMotion: "reduce",
    });
    await page.goto(await composerSizing.url());
    const input = page.getByRole("textbox", { name: "Message" });
    const composer = page.locator(".composer");
    const height = async () => (await input.boundingBox())!.height;
    const blank = await height();
    const border = () =>
      composer.locator(".composer-edge path").evaluate((path) => getComputedStyle(path).stroke);
    const before = await composer.boundingBox();
    const unfocused = await border();
    await page.keyboard.press("Tab");
    assert.equal(await input.evaluate((element) => element.matches(":focus-visible")), true);
    assert.equal(await border(), unfocused);
    assert.deepEqual(
      await input.evaluate((element) => {
        const style = getComputedStyle(element);
        return [style.outlineStyle, style.boxShadow, style.backgroundImage];
      }),
      ["none", "none", "none"],
    );
    // Sending the first message locks the draft without moving keyboard focus.
    const lockedBackground = await input.evaluate((field: HTMLTextAreaElement) => {
      field.readOnly = true;
      const background = getComputedStyle(field).backgroundImage;
      field.readOnly = false;
      return background;
    });
    assert.equal(lockedBackground, "none");
    assert.deepEqual(await composer.boundingBox(), before);

    await input.fill("one");
    assert.equal(await height(), blank);
    await input.press("Shift+Enter");
    assert.ok((await height()) > blank);
    const toolbar = page.locator(".composer-controls");
    const toolbarTop = (await toolbar.boundingBox())!.y;
    await input.fill("one\ntwo\nthree\nfour\nfive");
    const cap = await height();
    assert.equal(await input.evaluate((field) => field.scrollHeight <= field.clientHeight), true);
    await input.fill("A long wrapping paragraph. ".repeat(100));
    assert.equal(await height(), cap);
    assert.equal(
      await input.evaluate((element) => element.scrollHeight > element.clientHeight),
      true,
    );
    assert.equal((await toolbar.boundingBox())!.y, toolbarTop);
    await page.setViewportSize({ width: 600, height: 320 });
    assert.equal(await height(), 80);
    await input.fill("");
    assert.equal(await height(), blank);

    // Forced colors still use the system highlight, with no layout shift.
    const action = page.locator(".composer-action");
    await input.fill("draft");
    await page.keyboard.press("Tab");
    await action.focus();
    assert.equal(await action.evaluate((element) => element.matches(":focus-visible")), true);
    const actionBox = await action.boundingBox();
    assert.equal(
      await action.evaluate((element) => getComputedStyle(element).outlineStyle),
      "none",
    );
    await page.emulateMedia({ forcedColors: "active" });
    assert.deepEqual(
      await action.evaluate((element) => {
        const style = getComputedStyle(element);
        const sample = document.createElement("span");
        sample.style.color = "Highlight";
        document.body.append(sample);
        const highlight = getComputedStyle(sample).color;
        sample.remove();
        return [style.outlineStyle, style.outlineWidth, style.outlineColor === highlight];
      }),
      ["solid", "2px", true],
    );
    assert.deepEqual(await action.boundingBox(), actionBox);
  });
});
