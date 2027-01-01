import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import type { Page } from "playwright";
import type { BrowserPageCommand } from "../../src/chat/browser/BrowserPage.ts";
import type { UserMessageSubmission } from "../../src/sessions/inputs/UserMessageSubmission.ts";
import { decodeWorkspace } from "../../src/workspace/WorkspaceState.ts";
import { focused } from "../support/ChromeControlsSupport.ts";
import { deferred } from "../support/Deferred.ts";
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
      const skeleton = secondPane.locator(".transcript-skeleton:not([data-edge])");
      await skeleton.waitFor();
      assert.equal(await skeleton.isVisible(), true);
      assert.equal(await skeleton.getAttribute("aria-label"), "Loading history");
      const early = await skeleton.evaluate((node) => {
        const animation = node.getAnimations()[0]!;
        animation.pause();
        animation.currentTime = 80;
        return Number(getComputedStyle(node).opacity);
      });
      assert.ok(early > 0 && early < 0.5, "a short cold read doesn't flash a full skeleton");
      assert.equal(
        await secondPane
          .locator(".transcript-scrollport")
          .evaluate((node) => getComputedStyle(node).overflowY),
        "auto",
      );
      await page.evaluate(() => document.documentElement.setAttribute("data-reduced-motion", ""));
      assert.equal(await skeleton.evaluate((node) => getComputedStyle(node).opacity), "1");
      await page.evaluate(() => document.documentElement.removeAttribute("data-reduced-motion"));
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
      assert.equal(
        await skeleton.count(),
        0,
        "the loading state ends with the transcript response",
      );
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
  host.transcriptSizes.set(id, 40);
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
  host.transcriptSizes.set(chatId(1), 40);
  const { page, url } = await host.view(chatId(1), { mobile: true });
  const width = 390;
  const height = 750;
  await page.setViewportSize({ width, height });
  await page.goto(url);
  const cdp = await page.context().newCDPSession(page);
  const chat = page.locator(`#chat-view[data-chat-session="${chatId(1)}"]`);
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
    const [sessionsVisible, layout] = await Promise.all([
      page.getByRole("button", { name: "Open sessions" }).isVisible(),
      chat.evaluate((pane) => {
        const composer = pane.querySelector<HTMLElement>(".composer")!;
        const input = pane.querySelector<HTMLTextAreaElement>(".composer textarea")!;
        const transcript = pane.querySelector<HTMLElement>(".transcript")!;
        return {
          bottom: composer.getBoundingClientRect().bottom,
          field: {
            height: input.clientHeight,
            below: input.scrollHeight - input.clientHeight - input.scrollTop,
            line: parseFloat(getComputedStyle(input).lineHeight),
          },
          remaining: transcript.scrollHeight - transcript.clientHeight - transcript.scrollTop,
        };
      }),
    ]);
    assert.ok(sessionsVisible);
    assert.ok(Math.abs(layout.bottom - (baseline - size)) <= 1);
    assert.ok(layout.field.height <= (height - size) / 4 + 1);
    assert.ok(
      layout.field.below < layout.field.line / 2,
      "the last line of the draft should stay visible",
    );
    assert.ok(Math.abs(layout.remaining) <= 1);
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
      return {
        id: row.getAttribute("data-transcript-block"),
        offset: row.getBoundingClientRect().top - top,
      };
    });
  const anchor = await readingPoint();
  const checkReadingPoint = async () => {
    const current = await readingPoint();
    assert.equal(current.id, anchor.id);
    assert.ok(Math.abs(current.offset - anchor.offset) <= 1, "keyboard moved the reading point");
  };
  for (const size of [300, 0]) {
    await setKeyboard(size);
    await checkReadingPoint();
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

  await transcript.tap({ position: { x: 8, y: 20 } });
  assert.ok(!(await focused(input)), "tapping the conversation dismisses the keyboard");
  assert.equal(await input.inputValue(), draft);
  await checkReadingPoint();

  // The top-layer chat list should fill the panned visual viewport below the header.
  await setVisualViewport(420, 80, 1);
  await page.getByRole("button", { name: "Open sessions" }).tap();
  const menu = page.getByRole("menu", { name: "Open sessions" });
  const [strip, panBounds] = await Promise.all([
    page.locator(".top-strip").evaluate((el) => el.getBoundingClientRect().height),
    menu.boundingBox(),
  ]);
  assert.deepEqual(panBounds, { x: 0, y: 80 + strip, width, height: 420 - strip });
  await setVisualViewport(height, 0, 1);
  assert.deepEqual(await menu.boundingBox(), { x: 0, y: strip, width, height: height - strip });
  await page.keyboard.press("Escape");
  assert.equal(await input.inputValue(), draft);
  await checkReadingPoint();
});

async function waitForCompactChat(page: Page, title: string) {
  const heading = page.locator(".top-strip").getByRole("heading", { name: title, exact: true });
  const chat = page
    .getByRole("region", { name: title, exact: true })
    .and(page.locator("#chat-view"));
  await Promise.all([heading.waitFor(), chat.waitFor()]);
  return chat;
}

void test("desktop keeps the full tab strip unless the window is narrow and phone-shaped", async (t) => {
  const host = await startMembershipHost(t, [chatId(1), chatId(2), chatId(3)]);
  host.retitle(chatId(1), "Review the mobile navigation and simplify the chat header");
  host.status(chatId(3), "running");
  const { page, url } = await host.view(chatId(2));
  await page.setViewportSize({ width: 480, height: 360 });
  await page.goto(url);
  const header = page.locator(".top-strip");
  const picker = header.getByRole("button", { name: "Open sessions" });
  const active = header.getByRole("tab", { name: "Chat 2", selected: true });
  const launcher = header.getByRole("button", { name: "Working sessions: 1" });
  await active.waitFor();
  await launcher.waitFor();
  assert.equal(await picker.count(), 0);
  assert.equal(await header.getByRole("tab").count(), 2);
  await active.focus();
  await page.setViewportSize({ width: 480, height: 850 });
  await waitForCompactChat(page, "Chat 2");
  assert.ok(await focused(picker), "focus from the strip moves to Open sessions");
  assert.equal(await header.locator('[role="tab"]').count(), 0);
  assert.equal(await header.locator('button[aria-label^="Working sessions:"]').count(), 0);
  const newChat = header.getByRole("button", { name: "New chat", exact: true });
  const [toggleBounds, newChatBounds] = await Promise.all([
    picker.boundingBox(),
    newChat.boundingBox(),
  ]);
  assert.ok(
    toggleBounds && newChatBounds && toggleBounds.x + toggleBounds.width <= newChatBounds.x,
  );
  assert.equal(await header.locator(".chat-tab-list").count(), 0);

  await page.setViewportSize({ width: 480, height: 360 });
  await active.waitFor();
  assert.ok(await focused(active), "returning to desktop restores focus to the selected tab");

  const input = page.getByRole("textbox", { name: "Message" });
  await input.fill("Keep this draft");
  assert.equal(await input.inputValue(), "Keep this draft");
  assert.ok(await focused(input));

  await page.setViewportSize({ width: 768, height: 480 });
  await afterPaint(page);
  await launcher.press("ArrowDown");
  const desktopMenu = page.getByRole("menu", { name: "Working sessions" });
  const row = desktopMenu.getByRole("menuitem");
  await row.getByText("Chat 3").waitFor();
  await row.getByText("$1.23").waitFor();
  assert.ok(await focused(row));
  await page.keyboard.press("Escape");
  assert.ok(await focused(launcher));
});

void test("compact sessions list orders chats and preserves selection", async (t) => {
  const tabs = [1, 2, 3, 4, 5, 6].map(chatId);
  const current = chatId(4);
  const host = await startMembershipHost(t, tabs);
  host.status(chatId(2), "running");
  host.status(chatId(3), "waiting", true);
  host.status(chatId(6), "running");
  host.retitle(current, "Current conversation");
  const { page, url } = await host.view(current, { mobile: true });
  await page.setViewportSize({ width: 390, height: 800 });
  await page.route("**/api/workspace/tabs", (route) => {
    if (route.request().method() !== "GET") return route.fallback();
    return route.fulfill({ json: { revision: 0, tabs, pinnedCount: 2 } });
  });
  await page.goto(url);

  const header = page.locator(".top-strip");
  const pane = await waitForCompactChat(page, "Current conversation");
  assert.equal(await pane.getAttribute("data-chat-session"), current);
  assert.equal(await header.locator('[role="tab"]').count(), 0);
  const toggle = header.getByRole("button", { name: "Open sessions" });
  const plus = header.getByRole("button", { name: "New chat", exact: true });
  await toggle.tap();

  const menu = page.getByRole("menu", { name: "Open sessions" });
  await menu.waitFor();
  await Promise.all([
    menu.getByRole("menuitem", { name: /Chat 3 Answer needed/ }).waitFor(),
    menu.getByRole("menuitem", { name: /Pinned Chat 2 Running/ }).waitFor(),
    menu.getByRole("menuitem", { name: /Chat 6 Running/ }).waitFor(),
  ]);
  assert.deepEqual(await menu.locator(".sessions-menu-title").allTextContents(), [
    "Chat 1",
    "Chat 3",
    "Current conversation",
    "Chat 5",
    "Chat 2",
    "Chat 6",
  ]);
  assert.ok(await focused(menu.getByRole("menuitem").first()));
  assert.equal(
    await menu.getByRole("menuitem", { name: /Current conversation/ }).getAttribute("aria-current"),
    "true",
  );
  const running = menu.getByRole("menuitem", { name: /Chat 6 Running/ });
  await Promise.all([
    running.getByText("1m", { exact: true }).waitFor(),
    running.getByText("$1.23", { exact: true }).waitFor(),
  ]);

  await running.tap();
  await page.getByRole("region", { name: "Chat 6" }).waitFor();
  assert.equal(await header.getByRole("heading").innerText(), "Chat 6");
  assert.ok(await focused(toggle));
  await toggle.tap();
  assert.equal(await running.getAttribute("aria-current"), "true");
  await plus.tap();
  const composer = page.getByRole("textbox", { name: "Message" });
  await page.getByRole("region", { name: "New chat" }).waitFor();
  assert.ok(await focused(composer));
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

void test("400 and 503 responses restore the submitted draft without a false transcript entry", async (t) => {
  const id = chatId(2);
  const host = await startMembershipHost(t, [id]);
  const { page, url } = await host.view(id);
  let response = deferred<number>();
  t.after(() => response.resolve(503));
  await page.route(`**/api/sessions/${id}/prompt-queue`, async (route) => {
    if (route.request().method() !== "POST") return route.fallback();
    await route.fulfill({ status: await response.promise });
  });
  await page.goto(url);
  const field = page.getByRole("textbox", { name: "Message" });
  const text = "First line\nSecond line";
  const message = page.locator("#chat-view .message-user");
  for (const status of [400, 503]) {
    response = deferred<number>();
    await field.fill(text);
    await page.getByRole("button", { name: "Send", exact: true }).click();
    await afterPaint(page);
    assert.equal(await field.inputValue(), "");
    assert.equal(await message.innerText(), text);
    assert.doesNotMatch(await page.locator("#chat-view").innerText(), /Sending…|Queueing…/);
    response.resolve(status);
    await page
      .getByText(status === 400 ? /Message not queued/ : /Queue submission uncertain/)
      .waitFor();
    assert.equal(await message.count(), 0);
    assert.equal(await field.inputValue(), text);
    assert.equal(
      await page.getByRole("button", { name: "Retry original prompt" }).isVisible(),
      status === 503,
    );
  }
});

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
