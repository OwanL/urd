import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import type { Page } from "playwright";
import type { BrowserPageCommand } from "../../src/chat/browser/BrowserPage.ts";
import type { UserMessageSubmission } from "../../src/sessions/inputs/UserMessageSubmission.ts";
import { decodeWorkspace } from "../../src/workspace/WorkspaceState.ts";
import { focused } from "../support/ChromeControlsSupport.ts";
import { deferred } from "../support/Deferred.ts";
import { selection } from "../support/fixtures/SessionSnapshots.ts";
import { afterPaint } from "../support/AfterPaint.ts";
import { chatId, startMembershipHost } from "./WorkspaceMembershipHost.ts";

void test("New chat focuses the composer even when the button never takes focus", async (t) => {
  const first = chatId(1);
  const host = await startMembershipHost(t, [first]);
  host.status(first, "running");
  const { page, url } = await host.view(first);
  await page.goto(url);
  // The focused tab collapses into Working sessions when we leave it.
  await page.locator(".working-tab-slot [role=tab]").focus();
  const newChat = page.getByRole("button", { name: "New chat" });
  const draft = page.getByRole("region", { name: "New chat" });
  const composer = draft.getByRole("textbox", { name: "Message" });
  await newChat.dispatchEvent("click");
  await page.keyboard.type("Draft");
  assert.equal(await composer.inputValue(), "Draft");
  await newChat.click();
  await page.keyboard.type(" text");
  assert.equal(await composer.inputValue(), "Draft text");
});

void test("switching sessions focuses the pending answer unless typing has started", async (t) => {
  const first = chatId(1);
  const waiting = chatId(2);
  const host = await startMembershipHost(t, [first, waiting]);
  host.status(waiting, "waiting", true);
  const { page, url } = await host.view(first);
  const gate = deferred<void>();
  t.after(() => gate.resolve());
  let hold = false;
  let answers = ["Yes", "No"];
  await page.route(`**/api/sessions/${waiting}/user-questions`, async (route) => {
    if (hold) await gate.promise;
    await route.fulfill({
      json: [
        {
          id: "question",
          askingSessionId: waiting,
          question: "Continue?",
          context: null,
          answers,
          sourceTitle: null,
          background: false,
        },
      ],
    });
  });
  await page.goto(url);
  const tab = page.locator(`#tab-${waiting}`);
  const answer = page.getByRole("textbox", { name: "Custom answer" });
  const composer = page.getByRole("textbox", { name: "Message" });
  const other = page.locator(`#tab-${first}`);
  await tab.locator(".tab-question-marker").waitFor();
  await other.press("ArrowLeft");
  await page.getByText("Continue?", { exact: true }).waitFor();
  assert.ok(await focused(tab), "arrow navigation stays in the tab strip");
  await page.keyboard.press("ArrowRight");
  await other.and(page.locator('[aria-selected="true"]')).waitFor();

  await tab.click();
  await page.getByText("Continue?", { exact: true }).waitFor();
  assert.ok(await page.getByRole("button", { name: "Yes" }).isVisible());
  assert.ok(await answer.isVisible());
  await page.keyboard.type("Not yet");
  assert.equal(await answer.inputValue(), "Not yet");
  assert.equal(await composer.inputValue(), "");

  await other.click();
  await page.keyboard.type("First draft");
  assert.equal(await composer.inputValue(), "First draft");
  answers = [];
  await tab.click();
  await answer.waitFor();
  assert.ok(await focused(answer));
  assert.equal(await answer.inputValue(), "Not yet");

  await other.click();
  hold = true;
  await tab.click();
  await page.keyboard.type("Follow-up");
  gate.resolve();
  await answer.waitFor();
  assert.ok(await focused(composer));
  assert.equal(await composer.inputValue(), "Follow-up");
  assert.equal(await answer.inputValue(), "Not yet");
});

void test(
  "workspace handoffs, membership and live questions preserve the reading view",
  { timeout: 40_000 },
  async (t) => {
    const [first, second, question, added] = [1, 2, 3, 4].map(chatId) as [
      string,
      string,
      string,
      string,
    ];
    const host = await startMembershipHost(t, [first, second, question]);
    const { page, url, view } = await host.view(first);
    await page.goto(url, { timeout: 20_000 });
    const firstPane = page.locator(`#chat-view[aria-labelledby="tab-${first}"]`);
    const secondPane = page.locator(`#chat-view[aria-labelledby="tab-${second}"]`);
    const newChat = page.locator('#chat-view[aria-label="New chat"]');
    const transcript = /\/api\/events\/[^/]+\/transcript$/;
    await firstPane.waitFor();

    let gate = deferred<void>();
    let started = deferred<void>();
    let completed = deferred<void>();
    let cancelled = false;
    await page.route(transcript, async (route) => {
      if ((route.request().postDataJSON() as { session?: string }).session === second) {
        started.resolve();
        await gate.promise;
      }
      try {
        await route.continue();
      } catch (error) {
        // Navigating away can abort the held request before it resumes.
        if (!cancelled) throw error;
      } finally {
        completed.resolve();
      }
    });
    try {
      await page.locator(`#tab-${second}`).click();
      await started.promise;
      assert.equal(await firstPane.isVisible(), false);
      assert.equal(await secondPane.isVisible(), true, "a cold tab opens before its first read");
      assert.equal(await secondPane.locator("[data-transcript]").count(), 0);
      assert.ok(await focused(secondPane.getByRole("textbox", { name: "Message" })));
      await page.getByRole("button", { name: "New chat" }).click();
      await newChat.waitFor();
      cancelled = true;
      gate.resolve();
      await completed.promise;
      await newChat.waitFor();
      assert.equal(await secondPane.count(), 0, "a cancelled handoff cannot replace New chat");
      const bounds = await newChat.evaluate((element) => ({
        chat: element.getBoundingClientRect().bottom,
        workspace: element.closest(".workspace")!.getBoundingClientRect().bottom,
      }));
      assert.ok(Math.abs(bounds.chat - bounds.workspace) <= 1);

      gate = deferred<void>();
      started = deferred<void>();
      completed = deferred<void>();
      cancelled = false;
      await page.locator(`#tab-${second}`).click();
      await started.promise;
      assert.equal(await newChat.isVisible(), false);
      await secondPane.getByRole("textbox", { name: "Message" }).fill("Keep this draft");
      gate.resolve();
      await secondPane.locator("[data-transcript]").waitFor();
    } finally {
      gate.resolve();
    }

    const composer = page.getByRole("textbox", { name: "Message" });
    assert.equal(await composer.inputValue(), "Keep this draft");
    host.status(question, "waiting", true);
    await page.locator(`#tab-${question} .tab-question-marker`).waitFor();
    assert.deepEqual(
      await page
        .locator(".chat-tabs [role=tab]")
        .evaluateAll((tabs) => tabs.map((tab) => tab.id.slice(4))),
      [question, first, second],
    );
    host.sessions.add(added);
    host.emit(view, ["sessions-changed"]);
    await page.locator(`#tab-${added}`).waitFor();
    assert.equal(await composer.inputValue(), "Keep this draft");
    assert.equal(await composer.evaluate((element) => element.matches(":focus")), true);
    await secondPane.waitFor();
  },
);

void test("shrinking a draft keeps the transcript anchored from the first frame", async (t) => {
  const id = chatId(1);
  const host = await startMembershipHost(t, [id]);
  const { page, url } = await host.view(id);
  await page.goto(url);
  const port = page.locator("#chat-view [data-transcript]");
  const input = page.getByRole("textbox", { name: "Message" });
  await port.locator('[data-transcript-block="marker-39"]').waitFor();
  assert.ok(await page.evaluate(() => CSS.supports("field-sizing", "content")));
  await input.fill("First line\nSecond line\n");
  await afterPaint(page);
  // Freeze the first frame, before a later viewport resize can hide a lost anchor.
  await input.evaluate((field) => {
    const animate = field.animate.bind(field);
    field.animate = (keyframes, options) => {
      const animation = animate(keyframes, options);
      animation.pause();
      animation.currentTime = 0;
      return animation;
    };
  });
  const gap = () => port.evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop);
  assert.ok(Math.abs(await gap()) <= 1);
  await input.press("Backspace");
  await afterPaint(page);
  assert.ok(Math.abs(await gap()) <= 1, "the last line should not jump ahead of the composer");

  await input.fill("First line\n");
  await port.evaluate((el) => {
    el.scrollTop -= 250;
  });
  const jump = page.getByRole("button", { name: "Jump to latest" });
  await jump.waitFor();
  const scrollTop = () => port.evaluate((el) => el.scrollTop);
  const detached = await scrollTop();
  await input.press("Backspace");
  await afterPaint(page);
  const after = await scrollTop();
  assert.ok(
    Math.abs(after - detached) <= 1,
    `reading position changed from ${detached} to ${after}`,
  );
  assert.ok(await jump.isVisible(), "resizing must not resume following");
});

void test("a tab shows cached messages and its draft before the current tail arrives", async (t) => {
  const first = chatId(1);
  const second = chatId(2);
  const host = await startMembershipHost(t, [first, second]);
  const { page, url } = await host.view(second);
  const firstPane = page.locator(`#chat-view[data-chat-session="${first}"]`);
  const secondPane = page.locator(`#chat-view[data-chat-session="${second}"]`);
  const destination = secondPane.locator("[data-transcript]");
  const cached = destination.locator('[data-transcript-block="marker-3"]');
  const composer = secondPane.getByRole("textbox", { name: "Message" });
  const send = secondPane.getByRole("button", { name: "Send", exact: true });
  const tab = page.locator(`#tab-${second}`);
  host.transcriptSizes.set(second, 4);
  await page.goto(url);
  await cached.waitFor();
  const draft = "Second chat draft\n".repeat(15) + "Last line";
  await composer.fill(draft);
  const model = secondPane.locator(".model-picker-trigger");
  const time = secondPane.locator(".working-time-control");
  const context = secondPane.locator(".session-context-value");
  await time.waitFor();
  const labels = () =>
    Promise.all([
      model.innerText(),
      time.innerText(),
      context.innerText(),
      secondPane.locator(".composer-accounting").evaluate((el) => el.getBoundingClientRect().width),
    ]);
  const confirmed = await labels();
  assert.deepEqual(confirmed.slice(0, 3), ["model-id", "1m", "2k/100k"]);
  let refresh: Promise<void> | undefined;
  await page.route("**/api/events/*/transcript", async (route) => {
    if ((route.request().postDataJSON() as { session?: string }).session === second) await refresh;
    await route.continue();
  });

  // First confirm the exact cached window, then return after the chat grew offscreen.
  for (const size of [4, 40]) {
    await page.locator(`#tab-${first}`).click();
    await firstPane.locator("[data-transcript]").waitFor();
    host.transcriptSizes.set(second, size);
    const gate = deferred<void>();
    refresh = gate.promise;
    try {
      const firstFrame = await tab.evaluate(async (button: HTMLButtonElement) => {
        button.click();
        await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
        const slot = button.closest(".chat-tab")!;
        return {
          selected: button.getAttribute("aria-selected"),
          messages: !!document.querySelector("#chat-view [data-transcript]"),
          line: getComputedStyle(slot, "::after").content,
          animations: slot.getAnimations().length,
        };
      });
      assert.deepEqual(firstFrame, {
        selected: "true",
        messages: true,
        line: "none",
        animations: 0,
      });
      assert.equal(await firstPane.isVisible(), false);
      assert.equal(await cached.isVisible(), true);
      assert.equal(await composer.inputValue(), draft);
      assert.ok(
        await composer.evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop <= 1),
        "the restored draft should show where typing continues",
      );
      assert.equal(await send.isDisabled(), true, "cached messages cannot authorize Send");
      assert.equal(await model.isDisabled(), true);
      assert.equal(
        await secondPane.locator(".session-context-indicator").getAttribute("aria-disabled"),
        "true",
      );
      assert.deepEqual(await labels(), confirmed, "keep the saved model and usage during refresh");
    } finally {
      gate.resolve();
    }
    await send.and(page.locator(":enabled")).waitFor();
    // Send tracks the confirmed session. The refreshed rows commit on a separate frame.
    await destination
      .locator(
        `.transcript-surface:not([data-transcript-staging]) [data-transcript-block="marker-${size - 1}"]`,
      )
      .waitFor();
    const position = await destination.evaluate((port) => {
      const rows = port.querySelectorAll<HTMLElement>("[data-transcript-block]");
      return {
        last: rows[rows.length - 1]?.dataset.transcriptBlock,
        gap: port.scrollHeight - port.clientHeight - port.scrollTop,
      };
    });
    assert.equal(position.last, `marker-${size - 1}`);
    assert.ok(Math.abs(position.gap) <= 1);
  }
});

void test(
  "suspending the workspace closes the viewer socket without losing focus or audio intent",
  { timeout: 15_000 },
  async (t) => {
    const id = chatId(1);
    const host = await startMembershipHost(t, [id]);
    const { page, url } = await host.view(id);
    const pages = [{ id, ownerId: id, title: "Board", active: true, url: "https://example.org" }];
    await page.route(`**/api/sessions/${id}/browser`, (route) =>
      route.fulfill({ json: { pages } }),
    );
    const jpeg = await page.evaluate(() =>
      document.createElement("canvas").toDataURL("image/jpeg"),
    );
    const frame = Buffer.from(jpeg.split(",")[1]!, "base64");
    const audio: boolean[] = [];
    const pointer: string[] = [];
    const closed = deferred<void>();
    const resumed = deferred<void>();
    const typed = deferred<string>();
    let connections = 0;
    await page.routeWebSocket(`**/browser-view/${id}/${id}`, (socket) => {
      const connection = ++connections;
      socket.onClose(() => closed.resolve());
      socket.onMessage((data) => {
        const command = JSON.parse(String(data)) as BrowserPageCommand;
        if (command.type === "resize") socket.send(frame);
        if (command.type === "pointer") pointer.push(command.phase);
        if (command.type === "audio") {
          audio.push(command.enabled);
          if (connection === 2 && command.enabled) resumed.resolve();
        }
        if (command.type === "text") typed.resolve(command.text);
      });
    });
    await page.goto(url);
    await page.getByRole("button", { name: "Join browser" }).click();
    await page.getByRole("button", { name: "Browser audio volume" }).click();
    await page.getByRole("slider", { name: "Browser audio volume" }).press("ArrowUp");
    await page.keyboard.press("Escape");
    const canvas = page.locator(".browser-page-frame");
    await canvas.hover();
    await page.mouse.down();
    await page.evaluate(() => window.dispatchEvent(new PageTransitionEvent("pagehide")));
    await closed.promise;
    assert.equal(await page.getByLabel("Input for Board").isEditable(), false);
    assert.deepEqual(pointer, ["down", "cancel"]);
    assert.deepEqual(audio, [true, false]);
    await page.mouse.up();
    await page.evaluate(() => window.dispatchEvent(new PageTransitionEvent("pageshow")));
    await resumed.promise;
    await page.locator(".browser-page-frame:not([width='1'])").waitFor();
    await page.keyboard.insertText("hello");
    assert.equal(await typed.promise, "hello");
    assert.equal(connections, 2);
  },
);

void test("the composer follows the keyboard without losing the draft or transcript position", async (t) => {
  const host = await startMembershipHost(t, [chatId(1)]);
  const { page, url } = await host.view(chatId(1), { mobile: true });
  const width = 390;
  const height = 750;
  await page.setViewportSize({ width, height });
  await page.goto(url);
  const cdp = await page.context().newCDPSession(page);
  const chat = page.locator(`#chat-view[aria-labelledby="tab-${chatId(1)}"]`);
  const input = chat.getByRole("textbox", { name: "Message" });
  const transcript = chat.locator(".transcript");
  const composer = chat.locator(".composer");
  const bottom = () => composer.evaluate((el) => el.getBoundingClientRect().bottom);
  const setKeyboard = async (size: number) => {
    await cdp.send(
      "Emulation.setVirtualKeyboardGeometryOverride",
      size ? { keyboardRect: { x: 0, y: height - size, width, height: size } } : {},
    );
    await afterPaint(page);
  };
  const draft = "Unsent draft\n".repeat(7) + "Last line";
  await input.tap();
  await page.keyboard.insertText(draft);
  await afterPaint(page);
  const baseline = await bottom();
  for (const size of [280, 330, 0]) {
    await setKeyboard(size);
    assert.ok(await page.getByRole("button", { name: "Open chats" }).isVisible());
    assert.ok(Math.abs((await bottom()) - (baseline - size)) <= 1);
    const field = await input.evaluate((el) => ({
      height: el.clientHeight,
      below: el.scrollHeight - el.clientHeight - el.scrollTop,
      line: parseFloat(getComputedStyle(el).lineHeight),
    }));
    assert.ok(field.height <= (height - size) / 4 + 1);
    assert.ok(field.below < field.line / 2, "the last line of the draft should stay visible");
    const remaining = await transcript.evaluate(
      (el) => el.scrollHeight - el.clientHeight - el.scrollTop,
    );
    assert.ok(Math.abs(remaining) <= 1);
  }
  await input.evaluate((el) => (el.scrollTop = 0));
  await transcript.evaluate((el) => (el.scrollTop = 100));
  await page.getByRole("button", { name: "Jump to latest" }).waitFor();
  // Loading the earlier rows can change scrollTop without moving the text.
  const readingPoint = () =>
    transcript.evaluate((el) => {
      const top = el.getBoundingClientRect().top;
      const row = [...el.querySelectorAll("[data-transcript-block]")].find(
        (block) => block.getBoundingClientRect().bottom > top,
      )!;
      return [row.getAttribute("data-transcript-block"), row.getBoundingClientRect().top - top];
    });
  const anchor = await readingPoint();
  for (const size of [300, 0]) {
    await setKeyboard(size);
    assert.deepEqual(await readingPoint(), anchor);
    assert.equal(await input.evaluate((el) => el.scrollTop), 0);
  }
  // Some browsers pan the page instead of resizing the layout viewport.
  const setVisualViewport = (visibleHeight: number, offsetTop: number, scale: number) =>
    page.evaluate(
      (values) => {
        const viewport = window.visualViewport!;
        for (const [name, value] of Object.entries(values))
          Object.defineProperty(viewport, name, { value, configurable: true });
        viewport.dispatchEvent(new Event("resize"));
      },
      { height: visibleHeight, offsetTop, scale },
    );
  await setVisualViewport(420, 80, 1);
  const panned = await bottom();
  assert.ok(Math.abs(panned - (baseline - height + 420 + 80)) <= 1);
  // Pinching and panning shouldn't reflow the chat or undo the keyboard inset.
  await setVisualViewport(210, 180, 2);
  assert.equal(await bottom(), panned);
  await setVisualViewport(height / 2, 180, 2);
  assert.equal(await bottom(), baseline);
  assert.equal(await input.inputValue(), draft);
  assert.ok(await input.evaluate((el) => el === document.activeElement));

  // The top-layer chat list should fill the panned visual viewport below the header.
  await setVisualViewport(420, 80, 1);
  await page.getByRole("button", { name: "Open chats" }).tap();
  const menu = page.getByRole("menu", { name: "Open chats" });
  assert.deepEqual(await menu.boundingBox(), { x: 0, y: 128, width, height: 372 });
  await setVisualViewport(height, 0, 1);
  assert.deepEqual(await menu.boundingBox(), { x: 0, y: 48, width, height: height - 48 });
  await page.keyboard.press("Escape");
  assert.equal(await input.inputValue(), draft);
  assert.deepEqual(await readingPoint(), anchor);
});

void test("desktop keeps the full tab strip unless the window is narrow and phone-shaped", async (t) => {
  const host = await startMembershipHost(t, [chatId(1), chatId(2), chatId(3)]);
  host.retitle(chatId(1), "Review the mobile navigation and simplify the chat header");
  host.status(chatId(3), "running");
  const { page, url } = await host.view(chatId(2));
  await page.setViewportSize({ width: 480, height: 360 });
  await page.goto(url);
  const header = page.locator(".top-strip");
  const picker = header.getByRole("button", { name: "Open chats" });
  const active = header.getByRole("tab", { name: "Chat 2", selected: true });
  await active.waitFor();
  await header.getByRole("button", { name: "Working sessions: 1" }).waitFor();
  assert.equal(await picker.count(), 0);
  assert.equal(await header.getByRole("tab").count(), 2);
  await active.focus();
  await page.setViewportSize({ width: 480, height: 850 });
  await picker.waitFor();
  assert.ok(await active.evaluate((el) => el === document.activeElement));

  const input = page.getByRole("textbox", { name: "Message" });
  await input.fill("Keep this draft");
  for (const [width, height, compact] of [
    [320, 320, false],
    [600, 899, false],
    [600, 900, true],
    [601, 1100, false],
    [844, 390, false],
  ] as const) {
    await page.setViewportSize({ width, height });
    await afterPaint(page);
    assert.equal(await picker.isVisible(), compact, `${width} × ${height}`);
    assert.equal(await header.getByRole("tab").count(), compact ? 1 : 2);
    assert.ok(await header.evaluate((el) => el.scrollHeight <= el.clientHeight));
    assert.ok(await active.isVisible());
    assert.ok(await input.evaluate((el) => el === document.activeElement));
    assert.equal(await input.inputValue(), "Keep this draft");
  }
});

async function holdTabSwitches(
  t: TestContext,
  { status = "idle", mobile = false, title = "Chat 2" } = {},
) {
  const host = await startMembershipHost(t, [chatId(1), chatId(2), chatId(3)]);
  host.status(chatId(2), status);
  host.retitle(chatId(2), title);
  const { page, url } = await host.view(chatId(2), { mobile });
  const resize = async (layout: "full" | "compact") => {
    const compact = layout === "compact";
    await page.setViewportSize(
      mobile
        ? { width: 800, height: compact ? 450 : 451 }
        : { width: 520, height: compact ? 780 : 779 },
    );
    await afterPaint(page);
  };
  await resize("full");
  await page.goto(url);
  const bar = page.locator(".chat-tab-bar");
  const active = bar.getByRole("tab", { name: title, selected: true });
  await active.waitFor();
  if (status === "running") await active.locator(".activity-dot").waitFor();
  const finish = () =>
    bar.evaluate((el) => {
      for (const animation of el.getAnimations({ subtree: true }))
        if (animation.effect?.getComputedTiming().iterations !== Infinity) animation.finish();
    });
  await finish();
  // Hold the switch early enough for the selected tab to still overlap its neighbours.
  await page.evaluate(() => {
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (keyframes, options) {
      const animation = animate.call(this, keyframes, options);
      if (this.closest(".chat-tab-bar")) {
        animation.pause();
        animation.currentTime = Number(animation.effect?.getTiming().duration) / 8;
      }
      return animation;
    };
  });
  return { host, page, bar, active, resize, finish };
}

for (const status of ["idle", "running"]) {
  void test(`the selected ${status} tab moves between layouts unless motion is reduced`, async (t) => {
    const { page, bar, active, resize, finish } = await holdTabSwitches(t, { status });
    const position = () =>
      active.evaluate((el) => {
        const tab = el.closest(".chat-tab")!;
        const { left, right } = tab.getBoundingClientRect();
        const edge = tab.parentElement!.getBoundingClientRect().right;
        return { left, width: Math.min(edge, right) - left };
      });
    const full = await position();
    await resize("compact");
    const expanding = await position();
    await finish();
    const compact = await position();
    assert.ok(full.width < expanding.width && expanding.width < compact.width);
    await resize("full");
    const shrinking = await position();
    assert.ok(full.width < shrinking.width && shrinking.width < compact.width);
    if (status === "idle") {
      assert.ok(compact.left < expanding.left && expanding.left < full.left);
      assert.ok(compact.left < shrinking.left && shrinking.left < full.left);
    }
    await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
    assert.deepEqual(await position(), full, "enabling reduced motion settles the current switch");
    await resize("compact");
    assert.deepEqual(await position(), compact);
    assert.equal(await bar.evaluate((el) => el.getAnimations({ subtree: true }).length), 0);
  });
}

void test("compact tabs start at the original edges of wide and partially scrolled titles", async (t) => {
  const { bar, active, resize, finish } = await holdTabSwitches(t, {
    title:
      "Review the mobile navigation and simplify the chat header before deploying to production",
  });
  const edges = () =>
    active.evaluate((el) => {
      const { left, right } = el.closest(".chat-tab")!.getBoundingClientRect();
      return { left, right };
    });
  const full = await edges();
  for (const offset of [0, 50, -50]) {
    await bar.locator(".chat-tabs").evaluate((el, x) => (el.scrollLeft += x), offset);
    const from = await edges();
    assert.equal(from.left, full.left - offset);
    await resize("compact");
    await bar.evaluate((el) => {
      for (const animation of el.getAnimations({ subtree: true })) animation.currentTime = 0;
    });
    assert.deepEqual(await edges(), from, "the first frame preserves the title and close position");
    await finish();
    const compact = await edges();
    assert.ok(Math.abs(compact.left - full.left) <= 1);
    assert.ok(compact.right < full.right);
    await resize("full");
    await finish();
  }
});

// Tabs disappear optimistically, before the server has recorded the close.
async function closeChat(page: Page, id: string, activate: () => Promise<void>) {
  const [response] = await Promise.all([
    page.waitForResponse(`**/api/sessions/${id}/close`),
    activate(),
  ]);
  assert.equal(response.status(), 204);
}

void test("a press on a moving close button can complete or be cancelled", async (t) => {
  const { host, page, bar, resize } = await holdTabSwitches(t);
  const close = bar.getByRole("button", { name: "Close Chat 2" });
  const full = await close.boundingBox();
  await resize("compact");
  await close.hover();
  const pressed = await close.boundingBox();
  // Resume just before the bar handles the press, not while aiming the pointer.
  await bar.evaluate((el) => {
    document.addEventListener(
      "pointerdown",
      () => {
        for (const animation of el.getAnimations({ subtree: true })) animation.play();
      },
      { capture: true, once: true },
    );
  });
  await page.mouse.down();
  await afterPaint(page);
  assert.deepEqual(await close.boundingBox(), pressed, "the button stays under the pointer");
  await page.mouse.move(260, 100);
  await page.mouse.up();
  assert.deepEqual(host.closed, []);

  await resize("full");
  assert.notDeepEqual(await close.boundingBox(), full, "click before the switch finishes");
  await closeChat(page, chatId(2), () => close.click());
  await bar.getByRole("tab", { name: /Chat 2/ }).waitFor({ state: "hidden" });
  assert.deepEqual(host.closed, [chatId(2)]);
});

void test("a vertical drag on the shrinking selection does not reorder overlapping tabs", async (t) => {
  const { page, bar, active, resize, finish } = await holdTabSwitches(t);
  await resize("compact");
  await finish();
  await resize("full");
  const neighbour = bar.getByRole("tab", { name: "Chat 3" });
  const left = async () => (await neighbour.boundingBox())!.x;
  const box = (await active.boundingBox())!;
  const x = box.x + box.width / 2;
  const y = box.y + box.height / 2;
  await page.mouse.move(x, y);
  await page.mouse.down();
  const start = await left();
  await page.mouse.move(x, y + 8);
  await bar.locator(".is-dragging").waitFor();
  assert.equal(await left(), start);
  await page.mouse.up();
});

void test("a touch tap reaches the close button during the switch to compact tabs", async (t) => {
  const { host, page, bar, resize } = await holdTabSwitches(t, { mobile: true });
  await resize("compact");
  const close = bar.getByRole("button", { name: "Close Chat 2" });
  await closeChat(page, chatId(2), () => close.tap());
  await bar.getByRole("tab", { name: /Chat 2/ }).waitFor({ state: "hidden" });
  assert.deepEqual(host.closed, [chatId(2)]);
});

void test("mobile keeps the active tab and working sessions beside the all-chats chevron", async (t) => {
  const running = chatId(2);
  const other = chatId(3);
  const longTitle = "Review the mobile navigation and simplify the chat header";
  const host = await startMembershipHost(t, [chatId(1), running, other, chatId(4)]);
  host.status(running, "running");
  host.retitle(other, longTitle);
  host.status(chatId(4), "waiting", true);
  host.pin(chatId(1));
  const { page, url } = await host.view(other, { mobile: true });
  await page.setViewportSize({ width: 320, height: 480 });
  await page.goto(url);
  const header = page.locator(".top-strip");
  const picker = header.getByRole("button", { name: /Open chats/ });
  const newChat = header.getByRole("button", { name: "New chat", exact: true });
  const menu = page.getByRole("menu", { name: "Open chats" });
  const active = header.getByRole("tab", { selected: true });
  const launcher = header.getByRole("button", { name: "Working sessions: 1" });
  await active.getByText(longTitle).waitFor();
  assert.equal(await header.getByRole("tab").count(), 1);
  assert.equal(await header.getByRole("button", { name: /Actions for/ }).count(), 0);
  await launcher.waitFor();
  assert.ok(
    await header.evaluate((el) => el.scrollWidth === el.clientWidth && el.clientHeight <= 48),
  );
  const close = await header.getByRole("button", { name: `Close ${longTitle}` }).boundingBox();
  const chevron = await picker.boundingBox();
  const plus = await newChat.boundingBox();
  assert.ok(close && chevron && plus);
  assert.ok(close.x + close.width <= chevron.x && chevron.x + chevron.width <= plus.x);
  assert.equal(chevron.width, plus.width);
  assert.equal(chevron.height, plus.height);
  await picker.tap();
  await menu.waitFor();
  const back = header.getByRole("button", { name: "Chats", exact: true });
  assert.equal(await active.isVisible(), false);
  assert.equal(await launcher.isVisible(), false);
  assert.deepEqual(await menu.boundingBox(), { x: 0, y: 48, width: 320, height: 432 });
  assert.deepEqual(await newChat.boundingBox(), plus);
  await back.tap();
  await menu.waitFor({ state: "hidden" });
  await active.tap();
  await menu.getByRole("menuitem", { name: /Pinned Chat 1/ }).waitFor();
  await menu.getByRole("menuitem", { name: /Chat 4 Answer needed/ }).waitFor();
  assert.equal(await menu.getByLabel(/^Close Chat [24]$/).count(), 0);
  assert.equal(await menu.locator('[aria-current="true"]').innerText(), longTitle);
  const working = menu.getByRole("menuitem", { name: "Chat 2 Running" });
  await working.getByText("$1.23").waitFor();
  await working.tap();
  await active.getByText("Chat 2").waitFor();
  assert.equal(await header.getByRole("tab").count(), 1);
  assert.equal(await header.getByRole("button", { name: "Close Chat 2" }).count(), 0);
  assert.ok(await active.evaluate((el) => !!el.closest(".working-tab-slot")));
  await launcher.waitFor();
  await picker.press("Enter");
  assert.equal(await menu.getByRole("menuitem").count(), 4);
  assert.equal(await active.isVisible(), false);
  assert.equal(await launcher.isVisible(), false);
  await page.keyboard.press("ArrowDown");
  await page.keyboard.press("Enter");
  await active.getByText(longTitle).waitFor();
  const composer = page.getByRole("textbox", { name: "Message" });
  await launcher.tap();
  await active.getByText("Chat 2").waitFor();
  assert.ok(await focused(composer));
  await picker.tap();
  await menu.waitFor();
  await newChat.tap();
  await menu.waitFor({ state: "hidden" });
  await active.waitFor({ state: "hidden" });
  assert.ok(await focused(composer));
  await picker.tap();
  await menu.getByRole("menuitem", { name: /Pinned Chat 1/ }).tap();
  await header.getByRole("tab", { name: /Chat 1, Pinned/, selected: true }).waitFor();
  assert.ok(await focused(composer));
  const touch = await page.context().newCDPSession(page);
  const avatar = await active.boundingBox();
  assert.ok(avatar);
  await touch.send("Input.dispatchTouchEvent", {
    type: "touchStart",
    touchPoints: [{ x: avatar.x + avatar.width / 2, y: avatar.y + avatar.height / 2 }],
  });
  const unpin = page.getByRole("menuitem", { name: "Unpin tab" });
  await unpin.waitFor();
  await touch.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
  await afterPaint(page);
  assert.ok(await unpin.isVisible());
  assert.equal(await menu.count(), 0);
  await page.keyboard.press("Escape");
  await active.press("Shift+F10");
  await unpin.waitFor();
  await page.keyboard.press("Escape");
  await picker.press("ArrowDown");
  assert.equal(await menu.isVisible(), false);
  await picker.tap();
  await menu.waitFor();
  await page.keyboard.press("Escape");
  await page.keyboard.press("Enter");
  await menu.waitFor();
  await page.setViewportSize({ width: 844, height: 390 });
  await afterPaint(page);
  assert.ok(await menu.isVisible(), "rotating a phone should keep the chat list open");
  assert.deepEqual(await menu.boundingBox(), { x: 0, y: 48, width: 844, height: 342 });
  assert.ok(await back.isVisible());
  await page.setViewportSize({ width: 768, height: 480 });
  await menu.waitFor({ state: "hidden" });
  assert.equal(await picker.count(), 0);
  assert.ok(await active.evaluate((el) => el === document.activeElement));
  await page.getByRole("tab", { name: longTitle }).waitFor();
  assert.equal(await page.getByRole("tab").count(), 3);
  await launcher.press("ArrowDown");
  const desktopMenu = page.getByRole("menu", { name: "Working sessions" });
  const row = desktopMenu.getByRole("menuitem");
  await row.getByText("Chat 2").waitFor();
  await row.getByText("$1.23").waitFor();
  assert.ok(await row.evaluate((el) => el === document.activeElement));
  await page.keyboard.press("Escape");
  assert.ok(await launcher.evaluate((el) => el === document.activeElement));
});

void test("rotating a phone keeps the focused chat in view without undoing manual scrolling", async (t) => {
  const ids = Array.from({ length: 20 }, (_, i) => chatId(i + 1));
  const host = await startMembershipHost(t, ids);
  const { page, url } = await host.view(chatId(20), { mobile: true });
  const portrait = { width: 390, height: 844 };
  const landscape = { width: 844, height: 390 };
  await page.setViewportSize(portrait);
  await page.goto(url);
  await page.getByRole("button", { name: "Open chats" }).press("Enter");
  const menu = page.getByRole("menu", { name: "Open chats" });
  const row = menu.getByRole("menuitem", { name: "Chat 19" });
  await page.keyboard.press("ArrowUp");
  assert.ok(await focused(row));
  await page.setViewportSize(landscape);
  await afterPaint(page);
  assert.ok(await focused(row));
  assert.ok(
    await menu.evaluate((el) => {
      const item = document.activeElement!.getBoundingClientRect();
      const top = el.getBoundingClientRect().top + el.clientTop;
      return item.top >= top && item.bottom <= top + el.clientHeight;
    }),
  );

  await page.setViewportSize(portrait);
  await afterPaint(page);
  await menu.evaluate((el) => (el.scrollTop = 0));
  assert.ok(await row.evaluate((el) => el.getBoundingClientRect().top >= window.innerHeight));
  await page.setViewportSize(landscape);
  await afterPaint(page);
  assert.equal(await menu.evaluate((el) => el.scrollTop), 0);
});

void test("Open chats closes a row directly and stays open until the last chat", async (t) => {
  const [pinned, active, next] = [chatId(1), chatId(2), chatId(3)];
  const host = await startMembershipHost(t, [pinned, active, next]);
  host.pin(pinned);
  const { page, url } = await host.view(active, { mobile: true });
  await page.setViewportSize({ width: 320, height: 480 });
  await page.goto(url);
  const selected = page.getByRole("tab", { selected: true });
  await selected.getByText("Chat 2").waitFor();
  await page.getByRole("button", { name: "Open chats" }).tap();
  const menu = page.getByRole("menu", { name: "Open chats" });
  const closePin = menu.getByLabel("Close Chat 1");
  const target = await closePin.boundingBox();
  const title = await menu.getByRole("menuitem", { name: "Pinned Chat 1" }).boundingBox();
  assert.ok(target && title && target.width >= 44 && target.height >= 44);
  assert.ok(title.x + title.width <= target.x && target.x + target.width <= 320);
  await closeChat(page, pinned, () => closePin.tap());
  await closePin.waitFor({ state: "hidden" });
  assert.equal(await menu.locator('[aria-current="true"]').innerText(), "Chat 2");
  assert.ok(
    await menu
      .getByRole("menuitem", { name: "Chat 2" })
      .evaluate((el) => el === document.activeElement),
  );
  await closeChat(page, active, () => menu.getByLabel("Close Chat 2").tap());
  await menu.locator('[aria-current="true"]').getByText("Chat 3").waitFor();
  await page.keyboard.press("Tab");
  assert.ok(await menu.getByLabel("Close Chat 3").evaluate((el) => el === document.activeElement));
  await closeChat(page, next, () => page.keyboard.press("Enter"));
  await menu.waitFor({ state: "hidden" });
  const newChat = page.getByRole("button", { name: "New chat" });
  assert.ok(await newChat.evaluate((el) => el === document.activeElement));
  assert.deepEqual(host.closed, [pinned, active, next]);
});

void test("mobile cycles working sessions and keeps the next idle chat on close", async (t) => {
  const first = chatId(1);
  const second = chatId(2);
  const host = await startMembershipHost(t, [first, second, chatId(3), chatId(4)]);
  host.status(second, "running");
  host.status(chatId(3), "running");
  const { page, url } = await host.view(first, { mobile: true });
  await page.setViewportSize({ width: 390, height: 800 });
  await page.goto(url);
  const active = page.getByRole("tab", { selected: true });
  const launcher = page.getByRole("button", { name: "Working sessions: 2" });
  await active.getByText("Chat 1").waitFor();
  await launcher.tap();
  await active.getByText("Chat 2").waitFor();
  assert.equal(
    await active.evaluate((tab) => tab.closest(".working-tab-slot")!.getAnimations().length),
    0,
    "the selected working tab must not expand from a sliver",
  );
  await active.tap();
  await active.getByText("Chat 3").waitFor();
  const menu = page.getByRole("menu", { name: "Working sessions" });
  await active.press("ArrowDown");
  assert.equal(await menu.isVisible(), false);
  await launcher.press("ArrowDown");
  const row = menu.getByRole("menuitem");
  await row.getByText("Chat 2").waitFor();
  assert.equal(await row.count(), 1);
  await row.tap();
  await active.getByText("Chat 2").waitFor();
  await active.press("ArrowLeft");
  assert.equal(await active.getByText("Chat 2").isVisible(), true);
  await page.getByRole("button", { name: "Open chats" }).tap();
  await page.getByRole("menuitem", { name: /Chat 1/ }).tap();
  await active.getByText("Chat 1").waitFor();
  const close = page.getByRole("button", { name: "Close Chat 1" });
  await closeChat(page, first, () => close.tap());
  await active.getByText("Chat 4").waitFor();
  assert.ok(await active.evaluate((el) => el === document.activeElement));
  assert.deepEqual(host.closed, [first]);
  await launcher.waitFor();
  host.status(chatId(4), "running");
  await page.getByRole("button", { name: "Working sessions: 3" }).waitFor();
  await active.locator(".activity-dot").waitFor();
  await active.press("Shift+F10");
  const tabMenu = page.getByRole("menu", { name: "Chat 4 actions" });
  const closeAction = tabMenu.getByRole("menuitem", { name: "Close chat", exact: true });
  await closeAction.waitFor();
  assert.equal(await closeAction.isDisabled(), true);
  await page.keyboard.press("Escape");
  await tabMenu.waitFor({ state: "hidden" });
  host.status(chatId(4), "idle");
  await page.getByRole("button", { name: "Close Chat 4" }).waitFor();
  assert.deepEqual(host.closed, [first]);
});

void test("narrow Settings keeps one scrollable row and reveals the selected category on reopen", async (t) => {
  const host = await startMembershipHost(t, []);
  const { page, url } = await host.view("");
  await page.setViewportSize({ width: 320, height: 480 });
  await page.goto(url);
  const settings = page.getByRole("button", { name: "Settings", exact: true });
  const row = page.getByRole("tablist", { name: "Settings categories" });
  await settings.click();
  assert.ok(
    await row.evaluate((el) => {
      const tops = [...el.children].map((tab) => tab.getBoundingClientRect().top);
      return new Set(tops).size === 1 && el.scrollWidth > el.clientWidth;
    }),
  );
  await row.getByRole("tab", { name: "General", selected: true }).press("ArrowRight");
  await row.getByRole("tab", { name: "Providers", selected: true }).press("End");
  await page.getByRole("button", { name: "Close settings" }).click();
  await settings.click();
  const builds = row.getByRole("tab", { name: "Builds", selected: true });
  assert.ok(
    await builds.evaluate((tab) => {
      const bounds = tab.getBoundingClientRect();
      const strip = tab.parentElement!.getBoundingClientRect();
      return bounds.left >= strip.left - 1 && bounds.right <= strip.right + 1;
    }),
  );
});

void test("reload identifies the damaged draft and keeps the selected chat editable", async (t) => {
  const first = chatId(1);
  const second = chatId(2);
  const host = await startMembershipHost(t, [first, second]);
  const { page, url } = await host.view(second);
  await page.goto(url);
  const composer = page.getByRole("textbox", { name: "Message" });
  await page.locator(`#tab-${first}`).click();
  await page.locator(`#chat-view[aria-labelledby="tab-${first}"]`).waitFor();
  await composer.fill("Saved snapshot");
  await page.locator(`#tab-${second}`).click();
  await page.locator(`#chat-view[aria-labelledby="tab-${second}"]`).waitFor();
  await composer.fill("Keep these edits");
  await page.evaluate((id) => sessionStorage.setItem(`urd.workspace.v1.draft.${id}`, "{"), first);
  await page.reload();

  const notice = page.getByRole("alert").filter({ hasText: /saved snapshot.*Chat 1/ });
  await notice.waitFor();
  await page.locator(`#chat-view[aria-labelledby="tab-${second}"]`).waitFor();
  assert.equal(await composer.inputValue(), "Keep these edits");
  await composer.fill("Still editable");
  await notice.getByRole("button", { name: "Dismiss" }).click();
  await notice.waitFor({ state: "hidden" });
  await page.locator(`#tab-${first}`).click();
  await page.locator(`#chat-view[aria-labelledby="tab-${first}"]`).waitFor();
  assert.equal(await composer.inputValue(), "Saved snapshot");
});

void test("draft edits survive a parent render and failed storage until a successful retry", async (t) => {
  const id = chatId(2);
  const host = await startMembershipHost(t, [id]);
  const { page, url } = await host.view(id);
  await page.goto(url);
  const pane = page.locator(`#chat-view[aria-labelledby="tab-${id}"]`);
  const composer = pane.getByRole("textbox", { name: "Message" });
  await composer.fill("Keep this");
  await composer.dispatchEvent("compositionstart");
  await page.keyboard.insertText("雪");
  await composer.dispatchEvent("compositionend");
  await page.getByRole("button", { name: "Settings", exact: true }).click();
  await page.getByRole("button", { name: "Close settings" }).click();
  assert.equal(await composer.inputValue(), "Keep this雪");
  await page.evaluate(() => {
    const setItem = Storage.prototype.setItem;
    Storage.prototype.setItem = function (key, value) {
      if (key.startsWith("urd.workspace.v1.draft.")) {
        Storage.prototype.setItem = setItem;
        throw new DOMException("Full", "QuotaExceededError");
      }
      setItem.call(this, key, value);
    };
  });
  await composer.fill("Unsaved");
  const retry = page.getByRole("button", { name: "Retry save" });
  await retry.waitFor();
  await composer.fill("Latest draft");
  await retry.click();
  await retry.waitFor({ state: "hidden" });
  await page.reload();
  await composer.waitFor();
  assert.equal(await composer.inputValue(), "Latest draft");
});

async function pendingTitle(t: TestContext) {
  const id = chatId(2);
  const host = await startMembershipHost(t, [id]);
  const { page, url } = await host.view(id);
  await page.clock.install({ time: new Date(0) });
  await page.goto(url);
  const composer = page.getByRole("textbox", { name: "Message" });
  await page.locator(`#chat-view[aria-labelledby="tab-${id}"]`).waitFor();
  const saved = async () => {
    const raw = await page.evaluate(() => sessionStorage.getItem("urd.workspace.v1"));
    return decodeWorkspace(raw!).chats[id]!;
  };
  await page.waitForFunction((id) => {
    const raw = sessionStorage.getItem("urd.workspace.v1");
    return raw && JSON.parse(raw).chats[id]?.title === "Chat 2";
  }, id);
  await page.clock.pauseAt(new Date(60_000));
  host.retitle(id, "Generated title");
  await page.locator(`#tab-${id}`).getByText("Generated title").waitFor({ state: "attached" });
  return { id, page, composer, saved };
}

void test("generated titles render before persistence and fold intervening typing into page exit", async (t) => {
  const { page, composer, saved } = await pendingTitle(t);
  await composer.evaluate((input: HTMLTextAreaElement) => {
    input.value = "Typed after the title";
    input.dispatchEvent(new Event("input", { bubbles: true }));
  });
  assert.equal((await saved()).title, "Chat 2");
  await page.evaluate(() => window.dispatchEvent(new PageTransitionEvent("pagehide")));
  const chat = await saved();
  assert.equal(chat.title, "Generated title");
  assert.equal(chat.draft, "Typed after the title");
});

for (const waitingFor of ["provider settings", "image uploads"]) {
  void test(`Enter captures a prompt while waiting for ${waitingFor}`, async (t) => {
    const id = chatId(2);
    const host = await startMembershipHost(t, [id], { ...selection, supportsImages: true });
    const { page, url } = await host.view(id);
    const release = deferred<void>();
    t.after(() => release.resolve());
    const imageIds: string[] = [];
    await page.route("**/api/providers/available", (route) =>
      route.fulfill({ json: [selection.connection] }),
    );
    await page.route(`**/api/sessions/${id}/subagent-providers`, async (route) => {
      if (route.request().method() === "GET")
        return route.fulfill({ json: { connectionIds: null } });
      await release.promise;
      await route.fulfill({ json: { connectionIds: [] } });
    });
    await page.route(`**/api/sessions/${id}/user-images/*`, async (route) => {
      if (route.request().method() !== "PUT") return route.fallback();
      const imageId = route.request().url().split("/").at(-1)!;
      imageIds.push(imageId);
      await release.promise;
      await route.fulfill({ json: { imageId, width: 1, height: 1 } });
    });
    const submissions: UserMessageSubmission[] = [];
    await page.route(`**/api/sessions/${id}/prompt-queue`, (route) => {
      if (route.request().method() !== "POST") return route.fallback();
      const submission = route.request().postDataJSON() as UserMessageSubmission;
      submissions.push(submission);
      return route.fulfill({ json: { sessionId: id, submission, status: "queued" } });
    });
    await page.goto(url);
    const panel = page.locator(`#chat-view[aria-labelledby="tab-${id}"]`);
    const composer = panel.getByRole("textbox", { name: "Message" });
    await composer.fill("Captured");
    if (waitingFor === "provider settings") {
      await page.getByRole("button", { name: "Subagent providers" }).click();
      await page.getByRole("checkbox", { name: "All connected providers" }).uncheck();
      await page.getByText("Saving…", { exact: true }).waitFor();
    } else {
      const uploading = page.waitForRequest(`**/api/sessions/${id}/user-images/*`);
      await composer.evaluate((input) => {
        const clipboardData = new DataTransfer();
        for (const name of ["first.png", "second.png"])
          clipboardData.items.add(new File([name], name, { type: "image/png" }));
        input.dispatchEvent(
          new ClipboardEvent("paste", { clipboardData, bubbles: true, cancelable: true }),
        );
      });
      await uploading;
    }
    await composer.press("Enter");
    const waiting = page.getByText("Waiting to queue…");
    await waiting.waitFor();
    await composer.fill("Newer draft");
    assert.equal(submissions.length, 0);
    const queued = page.waitForResponse(
      (response) =>
        response.request().method() === "POST" &&
        response.url().endsWith(`/api/sessions/${id}/prompt-queue`),
    );
    release.resolve();
    await queued;
    await waiting.waitFor({ state: "hidden" });
    await page.waitForFunction(
      (id) => !JSON.parse(sessionStorage.getItem("urd.workspace.v1")!).chats[id].pendingPrompt,
      id,
    );
    assert.deepEqual(
      submissions.map(({ text }) => text),
      ["Captured"],
    );
    assert.equal(imageIds.length, waitingFor === "image uploads" ? 2 : 0);
    assert.deepEqual(submissions[0]?.imageIds ?? [], imageIds);
    assert.equal(await composer.inputValue(), "Newer draft");
  });
}

void test("queue journal contains the latest title before dispatch", async (t) => {
  const { id, page, composer, saved } = await pendingTitle(t);
  const release = deferred<void>();
  t.after(() => release.resolve());
  await page.route(`**/api/sessions/${id}/prompt-queue`, async (route) => {
    if (route.request().method() !== "POST") return route.fallback();
    await release.promise;
    await route.fulfill({ status: 503 });
  });
  assert.equal((await saved()).title, "Chat 2");
  await composer.fill("Queued after the title");

  const dispatched = page.waitForRequest(
    (request) =>
      request.method() === "POST" && request.url().endsWith(`/api/sessions/${id}/prompt-queue`),
  );
  await composer.press("Enter");
  const request = await dispatched;
  const submission = request.postDataJSON() as UserMessageSubmission;
  assert.equal(submission.text, "Queued after the title");
  const assertJournaled = async () => {
    const chat = await saved();
    assert.equal(chat.title, "Generated title");
    assert.deepEqual(chat.pendingPrompt?.original, submission);
  };
  await assertJournaled();
  await page.clock.runFor(500);
  await assertJournaled();

  const response = page.waitForResponse((candidate) => candidate.request() === request);
  release.resolve();
  await response;
});

void test("viewer layout stays isolated per chat across switches and reloads", async (t) => {
  const first = chatId(1);
  const second = chatId(2);
  const host = await startMembershipHost(t, [first, second]);
  const { page, url } = await host.view(first);
  await page.setViewportSize({ width: 1200, height: 800 });
  for (const id of [first, second]) {
    const pages = [{ id, ownerId: id, title: "Board", active: true, url: "https://example.org" }];
    await page.route(`**/api/sessions/${id}/browser`, (route) =>
      route.fulfill({ json: { pages } }),
    );
  }
  await page.routeWebSocket("**/browser-view/**", () => {});
  await page.goto(url);

  const panel = page.locator(".browser-viewer-panel");
  async function join(id: string, mode: string) {
    const pane = page.locator(`#chat-view[data-chat-session="${id}"]`);
    await pane.waitFor();
    assert.equal(await panel.count(), 0, "restoring placement must not open the viewer");
    await pane.getByRole("button", { name: "Join browser" }).click();
    assert.equal(await panel.getAttribute("data-mode"), mode);
  }
  async function drag(selector: string, x: number, y: number) {
    await page.locator(selector).hover();
    await page.mouse.down();
    await page.mouse.move(x, y);
    await page.mouse.up();
    await afterPaint(page);
  }

  await join(first, "floating");
  await drag(".browser-viewer-grip", 1, 400);
  await drag(".browser-divider", 700, 400);
  const dock = await panel.boundingBox();
  assert.ok(dock && dock.width > 650, "dragging the split divider resizes the dock");

  await page.locator(`#tab-${second}`).click();
  await join(second, "floating");
  await drag(".browser-viewer-grip", 720, 230);
  const floating = await panel.boundingBox();

  await page.locator(`#tab-${first}`).click();
  await join(first, "left");
  assert.deepEqual(await panel.boundingBox(), dock);
  await page.getByRole("button", { name: "Maximize viewer" }).click();
  await page.reload();
  await join(first, "maximized");
  await page.getByRole("button", { name: "Restore viewer" }).click();
  assert.deepEqual(await panel.boundingBox(), dock);

  await page.locator(`#tab-${second}`).click();
  await join(second, "floating");
  assert.deepEqual(await panel.boundingBox(), floating);
});
