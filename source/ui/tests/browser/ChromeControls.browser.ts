import assert from "node:assert/strict";
import { describe, test } from "node:test";
import type { BrowserContext, Locator } from "playwright";
import type { UiPreferencePatch, UiPreferences } from "../../preferences/PreferencesClient.ts";
import type { ActivityNode } from "../../sessions/SessionActivity.ts";
import { deferred } from "../support/Deferred.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const attention = viteBrowserFixture("AttentionSoundsFixture");
const tabScroll = viteBrowserFixture("ChatTabsScrollFixture", { mobileViewport: true });
const composerActions = viteBrowserFixture("ComposerActionsFixture", { mobileViewport: true });
const composerSizing = viteBrowserFixture("ComposerSizingFixture");
const optimisticClose = viteBrowserFixture("OptimisticCloseFixture");
const workingTime = viteBrowserFixture("WorkingTimeFixture", { mobileViewport: true });

const focused = (locator: Locator) =>
  locator.evaluate((element) => element === document.activeElement);

async function mockPreferences(context: BrowserContext) {
  let ui: UiPreferences = { alwaysAnimate: null, attentionSounds: null };
  const state = { nextFailure: null as Promise<void> | null };
  await context.route("**/api/preferences**", async (route) => {
    if (route.request().method() === "POST") {
      const failure = state.nextFailure;
      state.nextFailure = null;
      if (failure) {
        await failure;
        return route.fulfill({ status: 503 });
      }
      const patch = route.request().postDataJSON() as UiPreferencePatch;
      ui = { ...ui, ...patch };
    }
    await route.fulfill({ json: { ui } });
  });
  return state;
}

void describe("Browser chrome", { concurrency: 3 }, () => {
  void test("browser chimes work in the background without keeping chat subscriptions", async (t) => {
    const context = await attention.newContext(t);
    await mockPreferences(context);
    const page = await context.newPage();
    await page.goto(await attention.url());
    await page.waitForFunction(() => window.attentionFixture?.registrations.length === 1);
    const send = (kind: string) =>
      page.evaluate((kind) => window.attentionFixture.send("attention", { kind }), kind);
    const flushEvents = async (marker: string) => {
      await page.evaluate((detail) => {
        window.attentionFixture.send("browser-provisioning", { state: "downloading", detail });
      }, marker);
      await page.waitForFunction(
        (text) => document.querySelector("output")?.textContent === text,
        marker,
      );
    };
    await send("question"); // No user gesture yet.
    await flushEvents("before gesture");
    assert.deepEqual(await page.evaluate(() => window.attentionFixture.frequencies), []);
    await page.getByRole("button", { name: "Use Urd" }).click();
    await page.evaluate(() => window.attentionFixture.setHidden(true));
    await page.waitForFunction(() => window.attentionFixture.registrations.length === 2);
    assert.deepEqual(await page.evaluate(() => window.attentionFixture.registrations[1]), {
      open: [],
      watched: [],
    });
    await send("question");
    await send("completion");
    await send("unknown");
    await flushEvents("after chimes");
    const notes = await page.evaluate(() => window.attentionFixture.frequencies);
    assert.equal(notes.length, 4);
    assert.ok(notes[0]! > notes[1]!, "the question chime descends");
    assert.ok(notes[2]! < notes[3]!, "the completion chime rises");

    await page.evaluate(() => window.attentionFixture.setHidden(false));
    await page.waitForFunction(() => window.attentionFixture.registrations.length === 3);
    assert.equal(await page.evaluate(() => window.attentionFixture.streamCount), 1);
    const sounds = page.getByRole("checkbox", { name: "Sounds" });
    await sounds.uncheck();
    await send("question");
    await flushEvents("muted");
    assert.deepEqual(await page.evaluate(() => window.attentionFixture.frequencies), notes);
    await page.locator("input:enabled").first().waitFor();
    assert.equal(await sounds.isChecked(), false);
  });

  void test("closing a chat discards browser refresh hints, including late arrivals", async (t) => {
    const context = await attention.newContext(t);
    await mockPreferences(context);
    const page = await context.newPage();
    await page.goto(await attention.url());
    await page.waitForFunction(() => window.attentionFixture?.registrations.length === 1);
    await page.evaluate(() => window.attentionFixture.send("browser", { session: "chat" }));
    await page.locator('output[data-refresh="chat"]').waitFor({ state: "attached" });
    await page.getByRole("button", { name: "Close chat" }).click();
    await page.waitForFunction(() => window.attentionFixture.registrations.length === 2);
    await page.locator('output[data-refresh=""]').waitFor({ state: "attached" });
    await page.evaluate(() => {
      window.attentionFixture.send("browser", { session: "chat" });
      window.attentionFixture.send("browser-provisioning", {
        state: "downloading",
        detail: "Done",
      });
    });
    await page.getByText("Done", { exact: true }).waitFor();
    assert.equal(await page.locator("output").getAttribute("data-refresh"), "");
  });

  void test("motion rolls back a failed save and syncs successful saves across tabs", async (t) => {
    const context = await attention.newContext(t, { reducedMotion: "reduce" });
    const mock = await mockPreferences(context);
    const page = await context.newPage();
    const url = await attention.url();
    const peer = await context.newPage();
    await Promise.all([page.goto(url), peer.goto(url)]);
    const motion = page.getByRole("checkbox", { name: "Always animate" });
    assert.equal(await motion.isChecked(), false);
    await page.locator("html[data-reduced-motion] > body").waitFor();

    await peer.locator("input:enabled").first().waitFor();
    const failure = deferred<void>();
    mock.nextFailure = failure.promise;
    try {
      await motion.check();
      await page.locator("html[data-reduced-motion] > body").waitFor({ state: "hidden" });
      assert.equal(await motion.isDisabled(), true);
    } finally {
      failure.resolve();
    }
    await page.getByRole("alert").waitFor();
    assert.equal(await motion.isChecked(), false);
    await page.locator("html[data-reduced-motion] > body").waitFor();

    await motion.check();
    await peer.locator("html[data-reduced-motion] > body").waitFor({ state: "hidden" });
    const peerMotion = peer.getByRole("checkbox", { name: "Always animate" });
    assert.equal(await peerMotion.isChecked(), true);
  });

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
    await reasoning.press("ArrowDown");
    const menu = page.getByRole("listbox", { name: "Reasoning effort" });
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
    await draft.press("Shift+Enter");
    assert.match(await draft.inputValue(), /\n/);
    await draft.press("Enter");
    assert.deepEqual(await calls(), ["send", "continue", "stop", "send"]);
  });

  void test("Activity aborts a stale read and can stop a nested call without stopping the session", async (t) => {
    const page = await composerActions.newPage(t);
    const oldStarted = deferred<void>();
    const release = deferred<void>();
    await page.route("**/api/sessions/*/activity?*", async (route) => {
      if (new URL(route.request().url()).searchParams.get("executionId") === "execution-old") {
        oldStarted.resolve();
        await release.promise;
        await route.fulfill({ json: null }).catch(() => {});
        return;
      }
      return route.fulfill({ json: activity });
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
      assert.equal(await focused(action), true);
      await page.evaluate(() => window.composerFixture.update({ executionId: "execution-a" }));
      assert.equal((await aborted).failure()?.errorText, "net::ERR_ABORTED");
    } finally {
      release.resolve();
    }
    const child = dialog.getByRole("button", { name: "Stop server" });
    await child.waitFor();
    await page.keyboard.press("ArrowDown");
    await page.keyboard.press("End");
    assert.equal(await focused(child), true);
    const stop = page.waitForRequest("**/api/sessions/*/activity/cancel");
    await page.keyboard.press("Enter");
    const request = await stop;
    assert.equal(new URL(request.url()).pathname, "/api/sessions/session-a/activity/cancel");
    assert.equal(request.method(), "POST");
    assert.deepEqual(request.postDataJSON(), {
      rootExecutionId: "execution-a",
      sessionId: "session-child",
      executionId: "execution-child",
      requestId: "request-child",
      callId: "call-child",
    });
    await dialog.getByText("Stopping…", { exact: true }).waitFor();
    assert.equal(await child.isDisabled(), true);
    assert.equal(await dialog.getByRole("button", { name: "Stop build" }).isEnabled(), true);
    await page.keyboard.press("Escape");
    await dialog.waitFor({ state: "hidden" });
    assert.equal(await focused(action), true);
    assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), []);
  });

  void test("tapping Send keeps a focused mobile composer ready for the next message", async (t) => {
    const page = await composerActions.newPage(t, { hasTouch: true, isMobile: true });
    await page.goto(await composerActions.url());
    const input = page.getByRole("textbox", { name: "Message" });
    await input.tap();
    await page.keyboard.insertText("Hello");
    await page.getByRole("button", { name: "Send" }).tap();
    assert.deepEqual(await page.evaluate(() => window.composerFixture.calls()), ["send"]);
    assert.equal(await focused(input), true);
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

  void test("composer grows to a cap and keeps keyboard focus visible without reflow", async (t) => {
    const page = await composerSizing.newPage(t, {
      viewport: { width: 600, height: 600 },
      reducedMotion: "reduce",
    });
    await page.goto(await composerSizing.url());
    const input = page.getByRole("textbox", { name: "Message" });
    const composer = page.locator(".composer");
    const height = async () => (await input.boundingBox())!.height;
    const blank = await height();
    const border = () => composer.evaluate((element) => getComputedStyle(element).borderColor);
    const before = await composer.boundingBox();
    const unfocused = await border();
    await page.keyboard.press("Tab");
    assert.equal(await input.evaluate((element) => element.matches(":focus-visible")), true);
    assert.notEqual(await border(), unfocused);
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

    // Forced colors replace the normal ring with the system highlight, with no layout shift.
    const action = page.locator(".composer-action");
    await input.fill("draft");
    await page.keyboard.press("Tab");
    await action.focus();
    assert.equal(await action.evaluate((element) => element.matches(":focus-visible")), true);
    const actionBox = await action.boundingBox();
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

  void test("touch and wheel scroll wide-layout tabs without activation; drag cancellation leaves keyboard reorder usable", async (t) => {
    const page = await tabScroll.newPage(t, {
      viewport: { width: 768, height: 300 },
      hasTouch: true,
      isMobile: true,
      reducedMotion: "reduce",
    });
    await page.goto(await tabScroll.url());
    const strip = page.locator(".chat-tabs");
    const first = page.getByRole("tab", { name: "Chat number 0" });
    const second = page.getByRole("tab", { name: "Chat number 1" });
    const reorders = page.locator("output");
    const bounds = (await strip.boundingBox())!;
    const y = bounds.y + bounds.height / 2;
    const x = bounds.x + bounds.width - 45;
    const cdp = await page.context().newCDPSession(page);

    async function assertScrolled() {
      await page.waitForFunction(() => document.querySelector(".chat-tabs")!.scrollLeft > 0);
      assert.equal(await first.getAttribute("aria-selected"), "true");
      assert.equal(await reorders.textContent(), "0");
    }

    await page.mouse.move(x, y);
    await page.mouse.wheel(0, 220);
    await assertScrolled();
    await strip.evaluate((element) => (element.scrollLeft = 0));
    await cdp.send("Input.dispatchTouchEvent", { type: "touchStart", touchPoints: [{ x, y }] });
    for (const distance of [35, 80, 135, 185]) {
      await cdp.send("Input.dispatchTouchEvent", {
        type: "touchMove",
        touchPoints: [{ x: x - distance, y }],
      });
    }
    await cdp.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
    await assertScrolled();
    await page.getByRole("button", { name: "Activate last chat" }).click();
    const last = page.getByRole("tab", { name: "Chat number 9", selected: true });
    await last.waitFor();
    await page.waitForFunction(() => {
      const tab = document.getElementById("tab-chat-9")!.getBoundingClientRect();
      const frame = document.querySelector(".chat-tabs")!.getBoundingClientRect();
      return tab.left >= frame.left - 1 && tab.right <= frame.right + 1;
    });

    await first.click();
    await strip.evaluate((element) => (element.scrollLeft = 0));
    const start = (await first.boundingBox())!;
    const target = (await second.boundingBox())!;
    const order = () =>
      strip.getByRole("tab").evaluateAll((tabs) => tabs.slice(0, 2).map(({ id }) => id));
    async function drag() {
      await page.mouse.move(start.x + start.width / 2, y);
      await page.mouse.down();
      await page.mouse.move(target.x + target.width - 10, y, { steps: 4 });
    }
    await drag();
    await page.keyboard.press("Escape");
    await page.mouse.up();
    assert.deepEqual(await order(), ["tab-chat-0", "tab-chat-1"]);
    assert.equal(await reorders.textContent(), "0");
    await drag();
    await page.mouse.up();
    assert.deepEqual(await order(), ["tab-chat-1", "tab-chat-0"]);
    await first.press("Alt+Shift+ArrowLeft");
    assert.deepEqual(await order(), ["tab-chat-0", "tab-chat-1"]);
    assert.equal(await reorders.textContent(), "2");
    assert.equal(await focused(first), true);
  });

  void test("closing a chat moves focus immediately, restores drafts on rejection, and only announces confirmed closes", async (t) => {
    const page = await optimisticClose.newPage(t, { reducedMotion: "reduce" });
    await page.goto(await optimisticClose.url());
    const tabs = page.getByRole("tablist", { name: "Chats" });
    const first = page.getByRole("tab", { name: "First chat" });
    const second = page.getByRole("tab", { name: "Second chat" });
    const draft = page.getByRole("textbox", { name: "Message" });
    const announcement = page.locator('.chat-tab-bar > [aria-live="polite"][aria-atomic="true"]');
    const settle = (status: 204 | 409, count?: number, id?: string) =>
      page.evaluate(
        ({ status, count, id }) => window.optimisticClose.settleClose(status, count, id),
        {
          status,
          count,
          id,
        },
      );
    await first.click();
    await draft.fill("Restore this draft");
    await second.press("Shift+F10");
    const menu = page.getByRole("menu", { name: "Second chat actions" });
    await menu.waitFor();
    assert.match(await tabs.ariaSnapshot(), /^- tablist "Chats":\n  - tab [^\n]+\n  - tab [^\n]+$/);
    await menu.getByRole("menuitem", { name: "Pin tab", exact: true }).click();
    await page.locator(".is-pinned").getByRole("tab", { name: "Second chat" }).waitFor();
    assert.equal(await first.getAttribute("aria-selected"), "true");
    assert.equal(await page.getByRole("button", { name: "Close Second chat" }).count(), 0);
    await second.press("Shift+F10");
    await menu.getByRole("menuitem", { name: "Unpin tab", exact: true }).click();
    await menu.waitFor({ state: "hidden" });
    await page.waitForFunction(() => document.activeElement?.getAttribute("role") === "tab");
    await first.press("Delete");
    await page.waitForFunction(() => window.optimisticClose.closePending === 1);
    await first.waitFor({ state: "detached" });
    await page.evaluate(() => new Promise(requestAnimationFrame));
    assert.equal(await focused(second), true, "focus the surviving tab while its pane is loading");
    await page.evaluate(() => window.optimisticClose.releaseSecondTranscript());
    await page.waitForFunction(
      () => document.activeElement?.getAttribute("aria-selected") === "true",
    );
    assert.equal(await focused(second), true);
    assert.equal(await announcement.textContent(), "Second chat unpinned");

    await draft.fill("Keep working here");
    await settle(409);
    await first.waitFor();
    assert.equal(await second.getAttribute("aria-selected"), "true");
    assert.equal(await focused(draft), true);
    assert.equal(await draft.inputValue(), "Keep working here");
    await first.click();
    assert.equal(await draft.inputValue(), "Restore this draft");
    const firstId = (await first.getAttribute("id"))!.slice("tab-".length);
    const secondId = (await second.getAttribute("id"))!.slice("tab-".length);
    await first.press("Delete");
    await second.and(page.locator('[aria-selected="true"]')).waitFor();
    await second.press("Delete");
    await page.waitForFunction(() => window.optimisticClose.closePending === 2);
    await settle(204, 7, secondId);
    await page.waitForFunction(
      () => document.querySelector(".tab-announcement")?.textContent === "7 closed today",
    );
    await settle(204, 6, firstId);
    await page.waitForFunction(
      (id) => !sessionStorage.getItem("urd.workspace.v1")?.includes(id),
      firstId,
    );
    // The close handler consumes the receipt after the workspace update.
    await page.evaluate(() => new Promise(requestAnimationFrame));
    assert.equal(await announcement.textContent(), "7 closed today");
    assert.equal(await first.count(), 0);
  });

  void test("working time opens its nested details and only polls descendant time while open", async (t) => {
    const page = await workingTime.newPage(t);
    await page.clock.install();
    let reads = 0;
    let fail = false;
    await page.route("**/api/sessions/root/agent-time", (route) => {
      reads++;
      assert.equal(route.request().headers()["x-urd-client"], "browser");
      return fail
        ? route.fulfill({ status: 503 })
        : route.fulfill({
            json: {
              completedMilliseconds: 300_000,
              startedAt: null,
              hasUnknownDuration: false,
            },
          });
    });
    await page.goto(await workingTime.url("?agents"));
    const time = page.getByRole("button", { name: /Agent working time/ });
    const summary = page.getByRole("dialog", { name: "Working time breakdown" });
    const tools = summary.getByRole("button", { name: /Tools 3m/ });
    const detail = page.getByRole("dialog", { name: "Tools timing breakdown" });
    await time.waitFor();
    await page.clock.fastForward(1_500);
    assert.equal(reads, 0);
    await time.press("Enter");
    await summary.getByRole("heading", { name: "Agent time" }).waitFor();
    await tools.hover();
    await page.clock.fastForward(150);
    await detail.getByText("Overlapping calls count once.").waitFor();
    await tools.press("Escape");
    await detail.waitFor({ state: "detached" });
    assert.equal(await summary.isVisible(), true);
    assert.equal(await focused(tools), true);
    await tools.press("ArrowRight");
    await detail.waitFor();
    await page.keyboard.press("ArrowLeft");
    await detail.waitFor({ state: "detached" });

    fail = true;
    await page.clock.fastForward(1_200);
    await summary.getByText("Agent time unavailable.").waitFor();
    assert.ok(reads >= 2);
    await page.keyboard.press("Escape");
    await summary.waitFor({ state: "detached" });
    assert.equal(await focused(time), true);
    const stopped = reads;
    await page.clock.fastForward(1_500);
    assert.equal(reads, stopped);
  });

  void test("touch switches between working time and drilldown and restores focus on Back", async (t) => {
    const page = await workingTime.newPage(t, {
      viewport: { width: 390, height: 660 },
      hasTouch: true,
      isMobile: true,
      forcedColors: "active",
    });
    await page.goto(await workingTime.url());
    await page.getByRole("button", { name: /Agent working time/ }).tap();
    const summary = page.getByRole("heading", { name: "Working time", exact: true });
    const tools = page.getByRole("button", { name: /Tools 3m/ });
    await tools.tap();
    await page.getByRole("dialog", { name: "Tools timing breakdown" }).waitFor();
    assert.equal(await summary.isVisible(), false);
    await page.getByRole("button", { name: "Back to working time" }).tap();
    await summary.waitFor();
    assert.equal(await focused(tools), true);
  });
});
