import assert from "node:assert/strict";
import test from "node:test";
import type { Page } from "playwright";
import { deferred } from "../workspace/WorkspaceCommandsFixture.ts";
import { chatId, registrationLimit, startMembershipHost } from "./WorkspaceMembershipHost.ts";

const readingId = chatId(1);
const tab = (page: Page, id: string) => page.locator(`#tab-${id}`);
const draft = (page: Page) => page.getByRole("textbox", { name: "Message" });

function waitForRegistration(page: Page, selected: string) {
  return page.waitForResponse(
    (response) =>
      response.status() === 204 &&
      new URL(response.url()).pathname.startsWith("/api/events/") &&
      !new URL(response.url()).pathname.endsWith("/transcript") &&
      (response.request().postDataJSON() as { open: string[] }).open.includes(selected),
  );
}

void test(
  "an unregistered chat closes across views without disrupting the reading view",
  { timeout: 20_000 },
  async (t) => {
    const ids = Array.from({ length: registrationLimit + 1 }, (_, index) => chatId(index + 1));
    const closingId = ids.at(-1)!;
    const host = await startMembershipHost(t, ids);
    const left = await host.view(closingId);
    const right = await host.view(readingId);
    await Promise.all([
      waitForRegistration(left.page, closingId),
      waitForRegistration(right.page, readingId),
      left.page.goto(left.url),
      right.page.goto(right.url),
    ]);

    const closingTab = tab(right.page, closingId);
    await closingTab.waitFor({ state: "attached" });
    assert.equal(right.view.open.length, registrationLimit);
    const limitWarning = right.page.getByRole("alert").filter({
      hasText: `Live updates cover ${registrationLimit} tabs`,
    });
    await limitWarning.waitFor();
    assert.ok(
      !right.view.open.includes(closingId),
      "the right view cannot get a targeted status for this chat",
    );
    await left.page
      .getByRole("button", { name: `Close Chat ${ids.length}` })
      .waitFor({ state: "attached" });

    await draft(right.page).fill("Keep this draft while another view closes a chat");
    const conversation = right.page.getByRole("region", { name: "Conversation" });
    await conversation.getByRole("button", { name: "History compacted" }).last().waitFor();
    await conversation.hover();
    const midpointDelta = await conversation.evaluate(
      (element) =>
        Math.round((element.scrollHeight - element.clientHeight) / 2) - element.scrollTop,
    );
    assert.ok(midpointDelta < 0, "the conversation must start at its scrollable tail");
    await right.page.mouse.wheel(0, midpointDelta);
    await right.page.getByRole("button", { name: "Jump to latest" }).waitFor();
    await right.page.evaluate(
      () =>
        new Promise<void>((done) =>
          requestAnimationFrame(() => requestAnimationFrame(() => done())),
        ),
    );
    const anchor = await conversation.evaluate((element) => {
      const top = element.getBoundingClientRect().top;
      const row = [...element.querySelectorAll<HTMLElement>("[data-transcript-row]")].find(
        (candidate) => candidate.getBoundingClientRect().top >= top,
      );
      return row ? { key: row.dataset.transcriptRow!, top: row.getBoundingClientRect().top } : null;
    });
    assert.ok(anchor, "a transcript row must anchor the reading view");

    const before = right.view.listReads;
    host.pin(readingId);
    await right.page.locator(`.is-pinned #tab-${readingId}`).waitFor();
    assert.equal(right.view.listReads, before, "tab layout invalidation only reads order and pins");
    assert.equal(await closingTab.count(), 1);

    const firstRead = host.holdNextList(right.view);
    await tab(left.page, closingId).press("Delete");
    await firstRead.started;
    assert.deepEqual(host.closed, [closingId]);
    assert.equal(
      await closingTab.count(),
      1,
      "membership is unchanged until the list read completes",
    );

    const layoutBarrier = right.page.waitForResponse("**/api/workspace/tabs");
    const burst = Array.from({ length: 12 }, () => "sessions-changed" as const);
    host.emit(right.view, [...burst, "workspace-tabs-changed"]);
    await layoutBarrier;
    assert.equal(
      right.view.listReads,
      before + 1,
      "an invalidation burst does not overlap list reads",
    );

    const trailingRead = host.holdNextList(right.view);
    firstRead.release();
    await trailingRead.started;
    assert.equal(await closingTab.count(), 1, "an invalidated enumeration does not reconcile tabs");
    trailingRead.release();
    await closingTab.waitFor({ state: "detached" });
    assert.equal(right.view.listReads, before + 2, "the burst coalesces to one trailing list read");
    assert.equal(await tab(right.page, readingId).getAttribute("aria-selected"), "true");
    assert.equal(
      await draft(right.page).inputValue(),
      "Keep this draft while another view closes a chat",
    );
    assert.equal(
      await draft(right.page).evaluate((element) => element === document.activeElement),
      true,
    );
    // Dropping to 128 tabs removes the limit warning above the transcript. The same
    // line should stay in place on screen even if the scroll container itself moves.
    await limitWarning.waitFor({ state: "hidden" });
    const top = await conversation
      .locator(`[data-transcript-row="${anchor.key}"]`)
      .evaluate((element) => element.getBoundingClientRect().top);
    assert.ok(Math.abs(top - anchor.top) <= 1, `reading anchor moved from ${anchor.top} to ${top}`);
  },
);

void test(
  "a transient first session-list failure recovers without reloading",
  { timeout: 15_000 },
  async (t) => {
    const host = await startMembershipHost(t, [readingId]);
    const { page, url, view } = await host.view(readingId, true);
    let pageLoads = 0;
    page.on("domcontentloaded", () => pageLoads++);
    const failure = page.waitForResponse(
      (response) =>
        new URL(response.url()).pathname === "/api/sessions" && response.status() === 503,
    );
    await Promise.all([page.goto(url), failure]);
    await page.locator(`#tab-${readingId}[aria-selected=true]`).waitFor();
    await page.getByRole("button", { name: "Retry loading chats" }).waitFor({ state: "detached" });
    assert.ok(view.listReads >= 2);
    assert.equal(pageLoads, 1);
  },
);

void test(
  "focus and SSE reconnect recover missed membership changes",
  { timeout: 15_000 },
  async (t) => {
    const addedBeforeFocus = chatId(2);
    const addedBeforeReconnect = chatId(3);
    const host = await startMembershipHost(t, [readingId]);
    const { page, url, view } = await host.view(readingId);
    await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
    await draft(page).fill("Keep this draft through both catch-ups");

    host.sessions.add(addedBeforeFocus);
    assert.equal(await tab(page, addedBeforeFocus).count(), 0);
    assert.equal(await page.evaluate(() => document.visibilityState), "visible");
    await page.evaluate(() => window.dispatchEvent(new Event("focus")));
    await tab(page, addedBeforeFocus).waitFor({ state: "attached" });

    host.sessions.add(addedBeforeReconnect);
    assert.equal(await tab(page, addedBeforeReconnect).count(), 0);
    const connected = view.connections;
    view.stream!.end();
    await tab(page, addedBeforeReconnect).waitFor({ state: "attached" });
    assert.ok(view.connections > connected);
    assert.equal(await tab(page, readingId).getAttribute("aria-selected"), "true");
    assert.equal(await draft(page).inputValue(), "Keep this draft through both catch-ups");
  },
);

const workingId = chatId(3);
const rightId = chatId(4);

async function assertSelection(page: Page, expected: string | null) {
  const selected = page.getByRole("tab", { selected: true });
  if (expected === null) {
    await page.locator('#chat-view[aria-label="New chat"]').waitFor();
    assert.equal(await selected.count(), 0, "New chat has no selected tab");
  } else {
    await page.locator(`#chat-view[aria-labelledby="tab-${expected}"]`).waitFor();
    assert.deepEqual(await selected.evaluateAll((tabs) => tabs.map((tab) => tab.id)), [
      `tab-${expected}`,
    ]);
  }
  await page.waitForFunction(
    (hash) => window.location.hash === hash,
    expected ? `#${expected}` : "",
  );
}

for (const { name, ids, active, expected, removal } of [
  {
    name: "closing the last visible tab opens New chat before acknowledgement",
    ids: [readingId, workingId],
    active: readingId,
    expected: null,
    removal: "local",
  },
  {
    name: "closing the active tab skips hidden work to select the visible right neighbour",
    ids: [readingId, chatId(2), workingId, rightId],
    active: chatId(2),
    expected: rightId,
    removal: "local",
  },
  {
    name: "membership refresh selects the nearest visible left neighbour if no right tab survives",
    ids: [readingId, chatId(2), rightId, workingId],
    active: rightId,
    expected: chatId(2),
    removal: "membership",
  },
  {
    name: "remote removal of the active tab leaves background work in the menu",
    ids: [readingId, workingId],
    active: readingId,
    expected: null,
    removal: "remote",
  },
  {
    name: "reloading after the saved active chat disappears does not select background work",
    ids: [readingId, workingId],
    active: readingId,
    expected: null,
    removal: "reload",
  },
]) {
  void test(name, { timeout: 20_000 }, async (t) => {
    const host = await startMembershipHost(t, ids);
    host.status(workingId, "running");
    const { page, url, view } = await host.view(active);
    await Promise.all([page.goto(url), waitForRegistration(page, active)]);
    const working = page.getByRole("button", { name: "Working sessions" });
    const removed = tab(page, active);
    await working.waitFor();
    await tab(page, workingId).waitFor({ state: "detached" });
    await assertSelection(page, active);

    const verifyFallback = async () => {
      await removed.waitFor({ state: "detached" });
      await assertSelection(page, expected);
      await working.waitFor();
      assert.equal(await tab(page, workingId).count(), 0);
    };
    if (removal === "local") {
      let release!: () => void;
      const held = new Promise<void>((resolve) => {
        release = resolve;
      });
      const closeUrl = `**/api/sessions/${active}/close`;
      await page.route(closeUrl, async (route) => {
        await held;
        await route.continue();
      });
      try {
        const closeStarted = page.waitForRequest(closeUrl);
        await removed.press("Delete");
        await closeStarted;
        await verifyFallback();
        assert.deepEqual(host.closed, [], "the server has not acknowledged the close yet");
      } finally {
        release();
      }
    } else if (removal === "membership") {
      host.sessions.delete(active);
      host.emit(view, ["sessions-changed"]);
      await verifyFallback();
    } else if (removal === "remote") {
      const other = await host.view(active);
      await Promise.all([other.page.goto(other.url), waitForRegistration(other.page, active)]);
      await tab(other.page, active).press("Delete");
      await verifyFallback();
    } else {
      host.sessions.delete(active);
      await page.reload();
      await working.or(tab(page, workingId)).waitFor();
      await verifyFallback();
    }
  });
}

void test(
  "unpinning a busy tab exposes it before its first working metrics push",
  { timeout: 20_000 },
  async (t) => {
    const background = chatId(2);
    const host = await startMembershipHost(t, [readingId, background]);
    host.pin(background);
    const { page, url, view } = await host.view(readingId);
    await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
    const pinned = page.locator(`.is-pinned #tab-${background}`);
    await pinned.waitFor();
    host.status(background, "running");
    await pinned.locator(".tab-activity-dot").waitFor();
    assert.deepEqual(view.metrics, []);

    host.holdMetrics(background);
    const registered = waitForRegistration(page, readingId);
    host.pin(null);
    await registered;
    assert.deepEqual(view.metrics, [background]);
    await tab(page, background).waitFor({ state: "detached" });
    const trigger = page.getByRole("button", { name: "Working sessions" });
    await trigger.press("ArrowDown");
    const menu = page.getByRole("menu", { name: "Working sessions" });
    const row = menu.getByRole("menuitem", { name: /Chat 2/ });
    await row.waitFor();
    assert.equal(await row.locator(".working-session-metrics").textContent(), "——");
    host.pushMetrics(background, 4.56, { estimated: true });
    const estimatedRow = menu.getByRole("menuitem", {
      name: "Chat 2 Working time: 1m Session API-equivalent cost: $4.56, includes estimates",
      exact: true,
    });
    const cost = estimatedRow.getByText("$4.56", { exact: true });
    await cost.waitFor();
    assert.equal(
      await cost.evaluate((value) => getComputedStyle(value).textDecorationStyle),
      "dotted",
    );
  },
);

void test(
  "working rows open on deliberate hover without taking focus",
  { timeout: 20_000 },
  async (t) => {
    const background = chatId(2);
    const host = await startMembershipHost(t, [readingId, background]);
    host.holdMetrics(background);
    const { page, url } = await host.view(readingId);
    await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
    host.status(background, "running");
    const trigger = page.getByRole("button", { name: "Working sessions" });
    const menu = page.getByRole("menu", { name: "Working sessions" });
    const row = menu.getByRole("menuitem", { name: /Chat 2/ });
    const composer = draft(page);
    await composer.focus();
    await page.clock.install();
    await page.clock.pauseAt(new Date(Date.now() + 1_000));

    await trigger.hover();
    assert.equal(await menu.count(), 0, "crossing the trigger does not immediately open the menu");
    await composer.hover();
    await page.clock.runFor(500);
    assert.equal(await menu.count(), 0, "leaving the trigger cancels the pending open");

    await trigger.hover();
    await page.clock.runFor(500);
    await row.waitFor();
    assert.equal(await composer.evaluate((element) => element === document.activeElement), true);
    await row.hover();
    await page.clock.runFor(500);
    assert.equal(await row.count(), 1, "the menu stays open while the pointer is inside it");
    await composer.hover();
    await page.clock.runFor(500);
    await menu.waitFor({ state: "detached" });

    await trigger.hover();
    await page.clock.runFor(500);
    await menu.waitFor();
    await page.keyboard.press("Escape");
    await page.clock.runFor(500);
    assert.equal(
      await menu.count(),
      0,
      "Escape dismisses the menu without reopening under the pointer",
    );
    assert.equal(await composer.evaluate((element) => element === document.activeElement), true);

    await composer.hover();
    await trigger.hover();
    await page.clock.runFor(500);
    await menu.waitFor();
    await trigger.press("ArrowDown");
    assert.equal(await row.evaluate((element) => element === document.activeElement), true);
    await row.click();
    await tab(page, background).waitFor();
    assert.equal(await tab(page, background).getAttribute("aria-selected"), "true");
  },
);

for (const activation of ["click", "hover then click", "Enter", "Space"] as const) {
  void test(
    `a single working session opens directly with ${activation}`,
    { timeout: 20_000 },
    async (t) => {
      const background = chatId(2);
      const host = await startMembershipHost(t, [readingId, background]);
      host.status(background, "running");
      const { page, url } = await host.view(readingId);
      await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
      const trigger = page.getByRole("button", { name: "Working sessions: 1", exact: true });
      await trigger.waitFor();
      assert.equal(await trigger.getAttribute("aria-keyshortcuts"), "ArrowDown");
      if (activation === "hover then click") {
        await trigger.hover();
        await page.getByRole("menu", { name: "Working sessions" }).waitFor();
      }
      if (activation === "click" || activation === "hover then click") await trigger.click();
      else await trigger.press(activation);
      await assertSelection(page, background);
      assert.equal(await page.getByRole("menu", { name: "Working sessions" }).count(), 0);
    },
  );
}

void test(
  "cycling and the hover menu share an in-place working title transition",
  { timeout: 20_000 },
  async (t) => {
    const first = chatId(2);
    const second = chatId(3);
    const third = chatId(4);
    const host = await startMembershipHost(t, [readingId, first, second, third]);
    for (const id of [first, second, third]) host.status(id, "running");
    const { page, url } = await host.view(readingId);
    await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
    const trigger = page.getByRole("button", { name: "Working sessions: 3", exact: true });
    const menu = page.getByRole("menu", { name: "Working sessions" });
    const slot = page.locator(".working-tab-slot");
    await page.evaluate(() => {
      const animate = Element.prototype.animate;
      Element.prototype.animate = function (...args) {
        const animation = animate.apply(this, args);
        if (this.matches(".working-tab-slot .tab-title")) animation.pause();
        return animation;
      };
    });
    const assertTitleSlide = async () => {
      const frames = await slot.locator(".tab-title").evaluate((el) =>
        el.getAnimations().flatMap((animation) =>
          (animation.effect as KeyframeEffect).getKeyframes().map(({ translate, opacity }) => ({
            translate,
            opacity,
          })),
        ),
      );
      assert.deepEqual(frames, [
        { translate: "8px", opacity: "0" },
        { translate: "0px", opacity: "1" },
      ]);
      assert.equal(await slot.locator(".chat-tab").evaluate((el) => el.getAnimations().length), 0);
    };

    await trigger.hover();
    await menu.waitFor();
    await trigger.click();
    await assertSelection(page, first);
    assert.equal(await menu.count(), 0, "clicking dismisses an open hover menu");
    await tab(page, first).click();
    await assertSelection(page, second);
    await assertTitleSlide();
    await trigger.press("Space");
    await assertSelection(page, third);
    assert.equal(await menu.count(), 0, "keyboard activation cycles without opening the list");
    await trigger.click();
    await assertSelection(page, first);
    await draft(page).hover();
    await trigger.hover();
    await menu.getByRole("menuitem", { name: /^Chat 4\b/ }).click();
    await assertSelection(page, third);
    await assertTitleSlide();
  },
);

void test("working time ticks after delayed metrics arrive", { timeout: 20_000 }, async (t) => {
  const background = chatId(2);
  const host = await startMembershipHost(t, [readingId, background]);
  host.holdMetrics(background);
  const { page, url } = await host.view(readingId);
  await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
  host.status(background, "running");
  const trigger = page.getByRole("button", { name: "Working sessions" });
  await trigger.press("ArrowDown");
  const row = page
    .getByRole("menu", { name: "Working sessions" })
    .getByRole("menuitem", { name: /Chat 2/ });
  await row.waitFor();
  host.pushMetrics(background, 1.23, { startedAt: new Date(Date.now() - 58_000).toISOString() });
  await row.getByLabel("Working time: 1m").waitFor();
  await row.getByLabel("Working time: 2m").waitFor({ timeout: 5_000 });
  await row.press("Enter");
  await tab(page, background).waitFor();
  assert.equal(await tab(page, background).getAttribute("aria-selected"), "true");
});

void test(
  "working sessions move between the strip and a keyboard-accessible menu without stealing focus",
  { timeout: 20_000 },
  async (t) => {
    const ids = Array.from({ length: 5 }, (_, index) => chatId(index + 1));
    const host = await startMembershipHost(t, ids);
    host.pin(ids[4]!);
    const { page, url, view } = await host.view(readingId);
    await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
    await tab(page, ids[4]!).waitFor();
    assert.deepEqual([...view.metrics].sort(), ids.slice(1, 4));
    await draft(page).fill("Keep focus during status changes");
    for (const id of ids.slice(1, 4)) host.holdMetrics(id);

    host.status(ids[0]!, "running");
    host.status(ids[1]!, "running");
    host.status(ids[2]!, "waiting");
    host.status(ids[3]!, "compacting");
    host.status(ids[4]!, "running");
    const trigger = page.getByRole("button", { name: "Working sessions" });
    await tab(page, ids[1]!).waitFor({ state: "detached" });
    await tab(page, ids[2]!).waitFor({ state: "detached" });
    await tab(page, ids[3]!).waitFor({ state: "detached" });
    await page.locator(`.working-tab-slot #tab-${ids[0]}[aria-selected="true"]`).waitFor();
    assert.equal(await tab(page, ids[4]!).count(), 1, "pinned work stays in the strip");
    await page.getByRole("button", { name: "Working sessions: 4", exact: true }).waitFor();
    assert.equal(await trigger.getAttribute("aria-keyshortcuts"), "ArrowDown");
    assert.equal(
      await trigger.textContent(),
      "4",
      "the visible count includes active work but excludes pinned work",
    );
    assert.equal(await draft(page).evaluate((element) => element === document.activeElement), true);
    await trigger.press("ArrowDown");
    const initialMenu = page.getByRole("menu", { name: "Working sessions" });
    assert.equal(await initialMenu.getByRole("menuitem").count(), 3);
    await page.keyboard.press("Escape");
    for (const id of ids.slice(1, 3)) host.pushMetrics(id, 1.23);
    host.status(ids[4]!, "running", true);
    // This later SSE status confirms both seeds crossed the stream.
    await tab(page, ids[4]!).locator(".tab-question-marker").waitFor();
    await trigger.waitFor();
    host.pushMetrics(ids[3]!, 1.23);
    await trigger.waitFor();
    const dropdownReads: string[] = [];
    const isDropdownRead = (url: URL) =>
      ids
        .slice(1, 4)
        .some(
          (id) =>
            url.pathname === `/api/sessions/${id}/snapshot` ||
            (url.pathname === "/api/usage" && url.searchParams.get("sessionId") === id),
        );
    await page.route(isDropdownRead, async (route) => {
      dropdownReads.push(route.request().url());
      await route.abort();
    });
    await trigger.focus();
    await page.evaluate(() => {
      let start = 0;
      document.addEventListener(
        "keydown",
        () => {
          start = performance.now();
        },
        { capture: true, once: true },
      );
      const observer = new MutationObserver(() => {
        const rows = [...document.querySelectorAll(".working-session-metrics")];
        if (rows.length !== 3) return;
        observer.disconnect();
        document.documentElement.dataset.firstMetrics = JSON.stringify(
          rows.map((row) => row.textContent),
        );
        document.documentElement.dataset.metricsRenderMs = String(performance.now() - start);
      });
      observer.observe(document.body, { childList: true, subtree: true });
    });
    await page.keyboard.press("ArrowDown");
    const menu = page.getByRole("menu", { name: "Working sessions" });
    await menu.waitFor();
    for (const number of [2, 3, 4])
      await menu.getByRole("menuitem", { name: new RegExp(`Chat ${number}`) }).waitFor();
    assert.equal(await menu.getByRole("menuitem").count(), 3);
    const firstRender = await page.locator("html").getAttribute("data-first-metrics");
    assert.ok(firstRender);
    assert.deepEqual(JSON.parse(firstRender), ["1m$1.23", "1m$1.23", "1m$1.23"]);
    const duration = Number(await page.locator("html").getAttribute("data-metrics-render-ms"));
    t.diagnostic(
      `Three warm rows contained all values on first render (${duration.toFixed(1)} ms from keydown); metrics reads were blocked.`,
    );
    host.pushMetrics(ids[2]!, 2.34);
    await menu
      .getByRole("menuitem", { name: /Chat 3/ })
      .getByText("$2.34", { exact: true })
      .waitFor();
    assert.deepEqual(dropdownReads, []);
    await page.keyboard.press("Escape");
    await menu.waitFor({ state: "hidden" });
    assert.equal(await trigger.evaluate((element) => element === document.activeElement), true);

    await trigger.press("ArrowDown");
    await menu.getByRole("menuitem", { name: /Chat 2/ }).waitFor();
    assert.match(await menu.innerText(), /\$2\.34/);
    assert.deepEqual(dropdownReads, []);
    await page.unroute(isDropdownRead);
    await page.keyboard.press("Home");
    await page.keyboard.press("ArrowUp");
    assert.equal(
      await menu.getByRole("menuitem", { name: /Chat 4/ }).evaluate((row) => row.matches(":focus")),
      true,
    );
    await page.keyboard.press("Home");
    await page.keyboard.press("ArrowDown");
    assert.equal(
      await menu
        .getByRole("menuitem", { name: /Chat 3/ })
        .evaluate((element) => element === document.activeElement),
      true,
    );
    await page.keyboard.press("Enter");
    await tab(page, ids[2]!).waitFor();
    assert.equal(await tab(page, ids[2]!).getAttribute("aria-selected"), "true");
    host.status(readingId, "idle");
    await tab(page, readingId).waitFor();
    host.holdMetrics(ids[2]!);
    await Promise.all([tab(page, readingId).click(), waitForRegistration(page, readingId)]);
    await assertSelection(page, readingId);
    await tab(page, ids[2]!).waitFor({ state: "detached" });
    await trigger.press("ArrowDown");
    await menu.waitFor();
    const pendingRow = menu.getByRole("menuitem", { name: /Chat 3/ });
    await pendingRow.waitFor();
    host.pushMetrics(ids[2]!, 3.45);
    await pendingRow.getByText("$3.45", { exact: true }).waitFor();
    await page.keyboard.press("Escape");
    await draft(page).focus();

    host.status(ids[1]!, "idle");
    host.status(ids[2]!, "waiting", true);
    await tab(page, ids[1]!).waitFor();
    await tab(page, ids[2]!).waitFor();
    await page.getByRole("button", { name: "Working sessions: 1", exact: true }).waitFor();
    assert.equal(await trigger.textContent(), "1", "the count updates while the menu is closed");
    assert.equal(await draft(page).evaluate((element) => element === document.activeElement), true);

    await page.evaluate((id) => (window.location.hash = id), ids[3]!);
    await page.locator(`#tab-${ids[3]}[aria-selected=true]`).waitFor();
    await assertSelection(page, ids[3]!);
    await tab(page, readingId).click();
    await assertSelection(page, readingId);
    await draft(page).focus();
    await tab(page, ids[3]!).waitFor({ state: "detached" });
    host.disconnect(view);
    await tab(page, ids[3]!).waitFor();
    await trigger.waitFor({ state: "detached" });
    assert.equal(await draft(page).evaluate((element) => element === document.activeElement), true);
    assert.deepEqual(
      await page
        .locator(".chat-tab")
        .evaluateAll((tabs) => tabs.map((element) => element.getAttribute("data-tab-id"))),
      [ids[4], ids[2], ids[3], ids[0], ids[1]],
    );
    const bounds = await tab(page, ids[4]!).evaluate((element) => {
      const tabBounds = element.getBoundingClientRect();
      const avatarBounds = element.querySelector(".tab-pin-avatar")!.getBoundingClientRect();
      return {
        tab: { width: tabBounds.width, height: tabBounds.height },
        avatar: { width: avatarBounds.width, height: avatarBounds.height },
      };
    });
    assert.ok(Math.abs(bounds.tab.width - bounds.avatar.width) <= 1);
    assert.ok(Math.abs(bounds.tab.height - bounds.avatar.height) <= 1);
  },
);

void test("a finished background chat returns after the tabs already in the strip", async (t) => {
  const finished = chatId(2);
  const review = chatId(3);
  const working = chatId(4);
  const question = chatId(5);
  const pinned = chatId(6);
  const host = await startMembershipHost(t, [
    readingId,
    finished,
    review,
    working,
    question,
    pinned,
  ]);
  host.pin(pinned);
  host.status(finished, "running");
  host.status(working, "running");
  host.status(question, "waiting", true);
  const { page, url } = await host.view(readingId);
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto(url);
  const workingButton = (count: number) =>
    page.getByRole("button", { name: `Working sessions: ${count}`, exact: true });
  await workingButton(2).waitFor();
  await draft(page).focus();
  await tab(page, review).hover();
  const close = page.getByRole("button", { name: "Close Chat 3", exact: true });
  await close.hover();
  const before = await close.boundingBox();
  assert.ok(before);

  host.status(finished, "idle");
  await workingButton(1).waitFor();
  await tab(page, finished).waitFor();
  assert.deepEqual(await close.boundingBox(), before, "completion moved the Close target");
  assert.deepEqual(
    await page
      .locator(".chat-tabs .chat-tab")
      .evaluateAll((tabs) => tabs.map((element) => element.getAttribute("data-tab-id"))),
    [pinned, question, readingId, review, finished],
  );
  await assertSelection(page, readingId);
  assert.equal(await draft(page).evaluate((element) => element === document.activeElement), true);
});

void test(
  "menu-opened working chats share a stable slot and return at the end when finished",
  { timeout: 20_000 },
  async (t) => {
    const first = chatId(2);
    const second = chatId(4);
    const ids = [readingId, first, chatId(3), second, chatId(5)];
    const host = await startMembershipHost(t, ids);
    host.status(first, "running");
    host.status(second, "waiting");
    const { page, url } = await host.view(readingId);
    await page.emulateMedia({ reducedMotion: "reduce" });
    await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
    const trigger = page.getByRole("button", { name: "Working sessions" });
    const menu = page.getByRole("menu", { name: "Working sessions" });
    const slot = page.locator(".working-tab-slot");
    await page.getByRole("button", { name: "Working sessions: 2", exact: true }).waitFor();

    const layout = () =>
      page.locator(".chat-tab").evaluateAll((tabs) =>
        tabs.map((element) => ({
          id: element.getAttribute("data-tab-id"),
          left: element.getBoundingClientRect().left,
        })),
      );
    await trigger.press("ArrowDown");
    await menu.getByRole("menuitem", { name: /^Chat 2\b/ }).click();
    await assertSelection(page, first);
    await slot.getByRole("tab", { selected: true }).waitFor();
    assert.equal(
      await slot.getByRole("tab", { selected: true }).getAttribute("id"),
      `tab-${first}`,
    );
    const firstBounds = await slot.boundingBox();
    assert.ok(firstBounds);
    const launcherBounds = await trigger.boundingBox();
    assert.ok(launcherBounds);
    assert.ok(
      Math.abs(firstBounds.x - (launcherBounds.x + launcherBounds.width)) <= 1,
      "the selected tab joins the launcher edge",
    );
    assert.equal(await trigger.textContent(), "2", "opening a working chat keeps the same count");
    const before = (await layout()).filter((entry) => entry.id !== first);

    const transcript = /\/api\/events\/[^/]+\/transcript$/;
    const started = deferred<void>();
    const released = deferred<void>();
    await page.route(transcript, async (route) => {
      const { session } = route.request().postDataJSON() as { session?: string };
      if (session === second) {
        started.resolve();
        await released.promise;
      }
      await route.continue();
    });
    try {
      await trigger.click();
      await started.promise;
      assert.equal(
        await slot.getByRole("tab", { selected: true }).getAttribute("id"),
        `tab-${first}`,
      );
      await page.locator(`#chat-view[aria-labelledby="tab-${first}"]`).waitFor();
    } finally {
      released.resolve();
    }
    await assertSelection(page, second);
    assert.equal(
      await slot.getByRole("tab", { selected: true }).getAttribute("id"),
      `tab-${second}`,
    );
    await tab(page, first).waitFor({ state: "detached" });
    assert.equal(await trigger.textContent(), "2", "switching working chats keeps the same count");
    assert.equal(await slot.locator(".tab-title").evaluate((el) => el.getAnimations().length), 0);
    const secondBounds = await slot.boundingBox();
    assert.ok(secondBounds);
    assert.ok(Math.abs(firstBounds.width - secondBounds.width) <= 1, "slot width remains stable");
    const after = (await layout()).filter((entry) => entry.id !== second);
    assert.deepEqual(
      after.map((entry) => entry.id),
      before.map((entry) => entry.id),
    );
    for (const [index, entry] of after.entries())
      assert.ok(Math.abs(entry.left - before[index]!.left) <= 1, `${entry.id} moved horizontally`);

    await page.setViewportSize({ width: 390, height: 800 });
    await tab(page, second).locator(".tab-activity-dot").waitFor();
    host.status(second, "idle");
    await tab(page, second).locator(".tab-activity-dot").waitFor({ state: "detached" });
    await page.getByRole("button", { name: "Working sessions: 1", exact: true }).waitFor();
    await page.locator(`.chat-tabs #tab-${second}[aria-selected="true"]`).waitFor();
    await assertSelection(page, second);
    assert.deepEqual(
      (await layout()).map((entry) => entry.id),
      [readingId, ids[2], ids[4], second],
    );
    await page.waitForFunction((id) => {
      const tab = document.getElementById(`tab-${id}`)?.closest(".chat-tab");
      const strip = tab?.closest(".chat-tabs");
      if (!tab || !strip) return false;
      const bounds = tab.getBoundingClientRect();
      const viewport = strip.getBoundingClientRect();
      return bounds.left >= viewport.left - 1 && bounds.right <= viewport.right + 1;
    }, second);
    await trigger.press("ArrowDown");
    await menu.getByRole("menuitem", { name: /^Chat 2\b/ }).waitFor();
    assert.equal(await menu.getByRole("menuitem", { name: /^Chat 4\b/ }).count(), 0);
  },
);

void test(
  "an attached working tab grows when its title arrives and truncates only when space runs out",
  { timeout: 20_000 },
  async (t) => {
    const working = chatId(2);
    const host = await startMembershipHost(t, [readingId, working]);
    host.status(working, "running");
    const { page, url } = await host.view(readingId);
    await page.emulateMedia({ reducedMotion: "reduce" });
    await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
    await page.getByRole("button", { name: "Working sessions: 1" }).click();
    const slot = page.locator(".working-tab-slot");
    await slot.getByRole("tab", { selected: true }).getByText("Chat 2").waitFor();
    const before = (await slot.boundingBox())!.width;
    await draft(page).focus();

    const title = "Prompt Queue Blocks Follow-Up Messages";
    host.retitle(working, title);
    const label = slot.getByText(title, { exact: true });
    await label.waitFor();
    assert.ok((await slot.boundingBox())!.width > before, "the tab grows with the title");
    assert.equal(await label.evaluate((el) => el.clientWidth >= el.scrollWidth), true);
    assert.equal(await draft(page).evaluate((el) => el === document.activeElement), true);

    await page.setViewportSize({ width: 320, height: 600 });
    assert.equal(await label.evaluate((el) => el.clientWidth < el.scrollWidth), true);
    assert.ok((await page.locator(".chat-tabs").boundingBox())!.width > 0);
    await slot.getByRole("tab").focus();
    await page.getByRole("tooltip").getByText(title, { exact: true }).waitFor();
  },
);

void test(
  "the last working chat counts itself but leaves the launcher menu empty",
  { timeout: 20_000 },
  async (t) => {
    const working = chatId(2);
    const host = await startMembershipHost(t, [readingId, working]);
    host.status(working, "running");
    const { page, url } = await host.view(readingId);
    await Promise.all([page.goto(url), waitForRegistration(page, readingId)]);
    const trigger = page.getByRole("button", { name: "Working sessions" });
    const menu = page.getByRole("menu", { name: "Working sessions" });
    await trigger.click();
    await assertSelection(page, working);
    const slot = page.locator(".working-tab-slot");
    await slot.getByRole("tab", { selected: true }).waitFor();
    await trigger.waitFor();
    assert.equal(await trigger.getAttribute("aria-label"), "Working sessions: 1");
    assert.equal(await trigger.textContent(), "1");
    await trigger.press("Enter");
    await assertSelection(page, working);
    assert.equal(await menu.count(), 0);
    await trigger.press("ArrowDown");
    await menu
      .getByRole("menuitem", { name: "No other working sessions", disabled: true })
      .waitFor();
    await page.keyboard.press("Escape");
    await tab(page, working).locator(".tab-activity-dot").waitFor();
    host.status(working, "idle");
    await tab(page, working).locator(".tab-activity-dot").waitFor({ state: "detached" });
    await assertSelection(page, working);
    const ordinary = page.locator(`.chat-tabs #tab-${working}[aria-selected="true"]`);
    await ordinary.waitFor();
    await trigger.waitFor({ state: "detached" });
    assert.equal(await ordinary.evaluate((el) => el.matches(":focus")), true);
  },
);

void test(
  "direct-linked work joins the launcher except while pinned or waiting for an answer",
  { timeout: 20_000 },
  async (t) => {
    const direct = chatId(2);
    const pinned = chatId(3);
    const host = await startMembershipHost(t, [readingId, direct, pinned]);
    host.pin(pinned);
    host.status(direct, "running");
    host.status(pinned, "running");
    const { page, url } = await host.view(direct);
    await Promise.all([page.goto(url), waitForRegistration(page, direct)]);
    await assertSelection(page, direct);
    const joined = page.locator(`.working-tab-slot #tab-${direct}[aria-selected="true"]`);
    const ordinary = page.locator(`.chat-tabs #tab-${direct}[aria-selected="true"]`);
    await joined.waitFor();
    await page.locator(`.is-pinned #tab-${pinned}`).waitFor();
    await draft(page).focus();
    host.status(direct, "waiting", true);
    await ordinary.locator(".tab-question-marker").waitFor();
    assert.equal(await draft(page).evaluate((el) => el.matches(":focus")), true);
    host.status(direct, "compacting");
    await joined.waitFor();
    host.status(direct, "paused");
    await ordinary.waitFor();
    host.status(direct, "running");
    await joined.waitFor();
    await tab(page, pinned).click();
    await assertSelection(page, pinned);
    await page.locator(`.chat-tabs .is-pinned #tab-${pinned}[aria-selected="true"]`).waitFor();
    await tab(page, readingId).click();
    await assertSelection(page, readingId);
    await tab(page, direct).waitFor({ state: "detached" });
    await page.locator(`.is-pinned #tab-${pinned}`).waitFor();
    const trigger = page.getByRole("button", { name: "Working sessions" });
    await trigger.press("ArrowDown");
    const menu = page.getByRole("menu", { name: "Working sessions" });
    await menu.getByRole("menuitem", { name: /^Chat 2\b/ }).waitFor();
    assert.equal(await menu.getByRole("menuitem", { name: /^Chat 3\b/ }).count(), 0);
  },
);
