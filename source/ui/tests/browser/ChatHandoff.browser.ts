import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import type { TranscriptWatch } from "../../sessions/transcript/TranscriptProtocol.ts";
import { installHeldTranscriptSnapshot } from "./HeldTranscriptSnapshot.ts";
import { visibleTranscriptText } from "./TranscriptFrames.ts";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

void test("a slow chat switch keeps the tab label and New chat stable", async (t) => {
  const host = await startTranscriptHost(t);
  const first = await host.create();
  const second = await host.create();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const context = await browser.newContext({ viewport: { width: 1280, height: 800 } });
  const page = await host.browserPage(context, first);
  await page.getByRole("button", { name: "New chat", exact: true }).click();
  const local = page.getByRole("region", { name: "New chat", exact: true });
  const draft = local.getByRole("textbox", { name: "Message" });
  await draft.fill("A retained draft");
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  t.after(release);
  await page.route("**/api/events/*/transcript", async (route) => {
    const watch = route.request().postDataJSON() as TranscriptWatch;
    if (watch.session === second) await gate;
    await route.continue();
  });
  const watched = page.waitForRequest(
    (request) =>
      /\/api\/events\/[^/]+\/transcript$/.test(request.url()) &&
      (request.postDataJSON() as TranscriptWatch).session === second,
  );
  const target = page.locator(`#tab-${second}`);
  await target.click();
  await watched;
  assert.equal(await target.getAttribute("aria-busy"), "true");
  assert.doesNotMatch((await target.getAttribute("aria-label"))!, /Opening…/);
  assert.doesNotMatch(await target.innerText(), /Opening…/);
  assert.equal(await target.getAttribute("aria-selected"), "false");
  assert.equal(await draft.isVisible(), true);
  assert.equal(await draft.inputValue(), "A retained draft");
  assert.equal(await draft.getAttribute("readonly"), "");
  assert.equal(await local.getByRole("button", { name: "Send", exact: true }).isDisabled(), true);
  release();
  await page.waitForFunction(
    (id) => document.getElementById(`tab-${id}`)?.getAttribute("aria-selected") === "true",
    second,
  );
  assert.equal(await local.count(), 0);
});

void test("a ready root switch fades only the incoming transcript", async (t) => {
  const host = await startTranscriptHost(t);
  const first = await host.create();
  const second = await host.create();
  await waitForRun(
    host.client,
    second,
    await host.run(second, "Second transcript", { text: "Second answer" }),
  );
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const context = await browser.newContext({ viewport: { width: 1280, height: 800 } });
  const page = await host.browserPage(context, first, async (page) => {
    await page.addInitScript(() => {
      document.addEventListener("DOMContentLoaded", () => {
        const style = document.createElement("style");
        style.textContent = ".transcript-tab-enter { animation-play-state: paused !important; }";
        document.head.append(style);
      });
    });
  });
  await page.locator(`#tab-${first}[aria-selected=true]`).waitFor();
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  t.after(release);
  await page.route("**/api/events/*/transcript", async (route) => {
    const watch = route.request().postDataJSON() as TranscriptWatch;
    if (watch.session === second) await gate;
    await route.continue();
  });
  const watched = page.waitForRequest(
    (request) =>
      /\/api\/events\/[^/]+\/transcript$/.test(request.url()) &&
      (request.postDataJSON() as TranscriptWatch).session === second,
  );
  const target = page.locator(`#tab-${second}`);
  await target.click();
  await watched;
  assert.equal(await page.locator(`#tab-${first}`).getAttribute("aria-selected"), "true");
  assert.equal(await target.getAttribute("aria-busy"), "true");
  assert.equal(await page.getByRole("textbox", { name: "Message" }).isVisible(), true);
  assert.equal(
    await page.evaluate(() =>
      document
        .getAnimations()
        .some(
          (animation) =>
            animation instanceof CSSAnimation && animation.animationName === "transcript-tab-fade",
        ),
    ),
    false,
  );

  release();
  await page.waitForFunction(() =>
    document
      .getAnimations()
      .some(
        (animation) =>
          animation instanceof CSSAnimation && animation.animationName === "transcript-tab-fade",
      ),
  );
  const animation = await page.evaluate(() => {
    const animations = document
      .getAnimations()
      .filter(
        (item) => item instanceof CSSAnimation && item.animationName === "transcript-tab-fade",
      );
    const animation = animations[0]!;
    const effect = animation.effect as KeyframeEffect;
    return {
      count: animations.length,
      state: animation.playState,
      duration: effect.getTiming().duration,
      pseudo: effect.pseudoElement,
      targetIsViewport:
        effect.target ===
        document.querySelector("#chat-view[data-chat-session] .transcript-viewport"),
      targetHasEnterClass: (effect.target as Element | null)?.classList.contains(
        "transcript-tab-enter",
      ),
      frames: effect.getKeyframes().map((frame) => frame.opacity),
      selected: (effect.target as Element | null)
        ?.closest("#chat-view")
        ?.getAttribute("data-chat-session"),
    };
  });
  assert.equal(animation.count, 1);
  assert.equal(animation.state, "paused");
  assert.equal(animation.duration, 120);
  assert.equal(animation.pseudo, null);
  assert.equal(animation.targetIsViewport, true);
  assert.equal(animation.targetHasEnterClass, true);
  assert.deepEqual(animation.frames, ["0.45", "1"]);
  assert.equal(animation.selected, second);
  assert.equal(await target.getAttribute("aria-selected"), "true");
  assert.equal(await page.getByText("Second answer", { exact: true }).isVisible(), true);
  const composer = page.getByRole("textbox", { name: "Message" });
  assert.equal(await composer.isEditable(), true);
  await composer.fill("Already interactive");
  assert.equal(await composer.inputValue(), "Already interactive");
  // The first fade stays paused. A return switch must cancel it and fade the next transcript.
  await page.locator(`#tab-${first}`).click();
  await page.waitForFunction(
    (id) =>
      document.getElementById(`tab-${id}`)?.getAttribute("aria-selected") === "true" &&
      document
        .getAnimations()
        .filter(
          (item) => item instanceof CSSAnimation && item.animationName === "transcript-tab-fade",
        ).length === 1 &&
      (
        document
          .getAnimations()
          .find(
            (item) => item instanceof CSSAnimation && item.animationName === "transcript-tab-fade",
          )?.effect as KeyframeEffect | null
      )?.target === document.querySelector("#chat-view[data-chat-session] .transcript-viewport"),
    first,
  );
  await page.emulateMedia({ reducedMotion: "reduce" });
  await target.click();
  await page.waitForFunction(
    (id) => document.getElementById(`tab-${id}`)?.getAttribute("aria-selected") === "true",
    second,
  );
  assert.equal(
    await page.evaluate(() =>
      document
        .getAnimations()
        .some(
          (animation) =>
            animation instanceof CSSAnimation && animation.animationName === "transcript-tab-fade",
        ),
    ),
    false,
  );
  assert.equal(await composer.inputValue(), "Already interactive");
});

void test("formatting an incoming chat does not move the displayed conversation", async (t) => {
  const host = await startTranscriptHost(t);
  const first = await host.create();
  const second = await host.create();
  await waitForRun(
    host.client,
    first,
    await host.run(first, "First transcript", { text: "Keep this answer still" }),
  );
  const lines = Array.from({ length: 3000 }, (_, index) => `history-line-${index}`);
  await waitForRun(
    host.client,
    second,
    await host.run(second, "Second transcript", {
      text: `\`\`\`text\n${lines.join("\n")}\n\`\`\``,
    }),
  );
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await host.browserPage(
    await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: "reduce" }),
    first,
    installHeldTranscriptSnapshot,
  );
  const answer = page.getByText("Keep this answer still", { exact: true });
  await visibleTranscriptText(page, "Keep this answer still");
  const conversation = page.getByRole("region", { name: "Conversation" });
  const before = await conversation.boundingBox();
  const textBefore = await answer.boundingBox();
  assert.ok(before && textBefore);
  await page.evaluate(() => window.transcriptSnapshotGate.arm("tail"));
  await page.locator(`#tab-${second}`).click();
  try {
    await page.getByRole("status").filter({ hasText: "Showing the previous chat." }).waitFor();
    await page.waitForFunction(() => window.transcriptSnapshotGate.received > 0);
    const during = await conversation.boundingBox();
    const textDuring = await answer.boundingBox();
    assert.ok(during && textDuring);
    assert.ok(Math.abs(during.y - before.y) <= 1, `viewport shifted by ${during.y - before.y}px`);
    assert.ok(
      Math.abs(textDuring.y - textBefore.y) <= 1,
      `previous answer shifted by ${textDuring.y - textBefore.y}px`,
    );
  } finally {
    await page.evaluate(() => window.transcriptSnapshotGate.release());
  }
  await visibleTranscriptText(page, lines.at(-1)!);
});

void test("superseding a held switch restores the New chat draft", async (t) => {
  const host = await startTranscriptHost(t);
  const first = await host.create();
  const second = await host.create();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const context = await browser.newContext();
  const page = await host.browserPage(context, first);
  const newChat = page.getByRole("button", { name: "New chat", exact: true });
  await newChat.click();
  const draft = page
    .getByRole("region", { name: "New chat" })
    .getByRole("textbox", { name: "Message" });
  await draft.fill("Keep this draft");
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  t.after(release);
  await page.route("**/api/events/*/transcript", async (route) => {
    const watch = route.request().postDataJSON() as TranscriptWatch;
    if (watch.session === second) await gate;
    await route.continue();
  });
  const watched = page.waitForRequest(
    (request) =>
      /\/api\/events\/[^/]+\/transcript$/.test(request.url()) &&
      (request.postDataJSON() as TranscriptWatch).session === second,
  );
  const target = page.locator(`#tab-${second}`);
  await target.click();
  await watched;
  await newChat.click();
  assert.equal(await draft.getAttribute("readonly"), null);
  assert.equal(await draft.inputValue(), "Keep this draft");
  assert.equal(await target.getAttribute("aria-busy"), "false");
  release();
  await page.waitForTimeout(200);
  assert.equal(await draft.isVisible(), true);
  assert.equal(await target.getAttribute("aria-selected"), "false");
});

void test("a failed switch keeps the draft stable and can be retried", async (t) => {
  const host = await startTranscriptHost(t);
  const first = await host.create();
  const second = await host.create();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const context = await browser.newContext();
  const page = await host.browserPage(context, first);
  await page.getByRole("button", { name: "New chat", exact: true }).click();
  const local = page.getByRole("region", { name: "New chat" });
  const draft = local.getByRole("textbox", { name: "Message" });
  await draft.fill("Keep through failure");
  const before = await local.boundingBox();
  assert.ok(before);
  let fail = true;
  await page.route("**/api/events/*/transcript", async (route) => {
    const watch = route.request().postDataJSON() as TranscriptWatch;
    if (watch.session === second && fail) {
      fail = false;
      await route.fulfill({ status: 503, body: "Unavailable" });
    } else await route.continue();
  });
  const target = page.locator(`#tab-${second}`);
  await target.click();
  const error = page
    .getByRole("alert")
    .filter({ has: page.getByRole("button", { name: "Retry", exact: true }) });
  await error.waitFor();
  const during = await local.boundingBox();
  assert.ok(during);
  assert.ok(Math.abs(during.y - before.y) <= 1, "a failed switch must not move New chat");
  assert.equal(await target.getAttribute("aria-busy"), "false");
  assert.match((await target.getAttribute("aria-label"))!, /Could not open/);
  assert.equal(await draft.inputValue(), "Keep through failure");
  assert.equal(await draft.getAttribute("readonly"), "");
  await error.getByRole("button", { name: "Retry", exact: true }).click();
  await page.waitForFunction(
    (id) => document.getElementById(`tab-${id}`)?.getAttribute("aria-selected") === "true",
    second,
  );
  await page.getByRole("button", { name: "New chat", exact: true }).click();
  assert.equal(await draft.inputValue(), "Keep through failure");
});

void test("sending in the visible chat supersedes a held switch", async (t) => {
  const host = await startTranscriptHost(t);
  const first = await host.create();
  const second = await host.create();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await host.browserPage(await browser.newContext(), first);
  await page.locator(`#tab-${first}[aria-selected=true]`).waitFor();
  const draft = page.getByRole("textbox", { name: "Message" });
  await draft.fill("Send from the visible chat");
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  t.after(release);
  await page.route("**/api/events/*/transcript", async (route) => {
    const watch = route.request().postDataJSON() as TranscriptWatch;
    if (watch.session === second) await gate;
    await route.continue();
  });
  const watched = page.waitForRequest(
    (request) =>
      /\/api\/events\/[^/]+\/transcript$/.test(request.url()) &&
      (request.postDataJSON() as TranscriptWatch).session === second,
  );
  const target = page.locator(`#tab-${second}`);
  await target.click();
  await watched;
  assert.equal(await draft.isVisible(), true);
  assert.equal(await draft.isEditable(), true);
  const send = page.waitForResponse(
    (response) =>
      response.url().endsWith(`/api/sessions/${first}/prompt-queue`) &&
      response.request().method() === "POST",
  );
  await page.getByRole("button", { name: "Send", exact: true }).click();
  assert.equal((await send).ok(), true);
  await page.waitForFunction(
    (id) => document.getElementById(`tab-${id}`)?.getAttribute("aria-selected") === "true",
    first,
  );
  release();
  await page.getByText("Send from the visible chat", { exact: true }).first().waitFor();
  await page.waitForTimeout(200);
  assert.equal(await page.locator(`#tab-${first}`).getAttribute("aria-selected"), "true");
  assert.equal(await target.getAttribute("aria-selected"), "false");
});
