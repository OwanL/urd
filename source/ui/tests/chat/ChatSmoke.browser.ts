import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import test from "node:test";
import { PreferencesClient } from "../../src/preferences/PreferencesClient.ts";
import type { UserMessageReceipt } from "../../src/sessions/inputs/UserMessageSubmission.ts";
import type { PromptQueue } from "../../src/sessions/inputs/PromptQueue.ts";
import type { TranscriptWatch } from "../../src/sessions/transcript/TranscriptProtocol.ts";
import { emptyWorkspace, encodeWorkspace } from "../../src/workspace/WorkspaceState.ts";
import { chromiumFixture } from "../support/ChromiumFixture.ts";
import { deferred } from "../support/Deferred.ts";
import { afterPaint } from "../support/AfterPaint.ts";
import { visibleTranscriptText } from "./transcript/TranscriptFrames.ts";
import { transcriptHostFixture, waitForRun } from "./transcript/TranscriptHost.ts";

const chromium = chromiumFixture();
const getHost = transcriptHostFixture();

void test(
  "first Send waits for refocused defaults and ignores an older read",
  { timeout: 20_000 },
  async (t) => {
    const host = await getHost();
    const page = await host.browserPage(await chromium.newContext(t), await host.create());
    await page.getByRole("button", { name: "New chat", exact: true }).click();
    await page.getByRole("textbox", { name: "Message" }).fill("New draft");
    const send = page.getByRole("button", { name: "Send", exact: true });
    await send.and(page.locator('[aria-disabled="false"]')).waitFor();
    const focus = () => page.evaluate(() => window.dispatchEvent(new Event("focus")));
    // Keep failing reads through the click. A concurrent refresh hides Retry until it settles.
    const preferences = "**/api/preferences";
    await page.route(preferences, (route) => route.fulfill({ status: 503 }));
    await focus();
    const retry = page.getByRole("button", { name: "Retry defaults" });
    await retry.waitFor();
    assert.ok(await send.isDisabled(), "a failed refresh must not authorize stale defaults");
    const retried = page.waitForResponse(preferences);
    await retry.click();
    assert.equal((await retried).status(), 503);
    await retry.waitFor();

    const captured = deferred<void>();
    const release = deferred<void>();
    t.after(() => release.resolve());
    await page.route(preferences, async (route) => {
      const response = await route.fetch();
      captured.resolve();
      await release.promise;
      await route.fulfill({ response });
    });
    await focus();
    await captured.promise;
    const client = new PreferencesClient(host.origin);
    const { subagentProviderConnectionIds } = await client.get();
    t.after(async () => {
      await client.setSubagentProviders(subagentProviderConnectionIds);
    });
    await client.setSubagentProviders([]);
    await focus();
    await afterPaint(page);
    assert.ok(await send.isDisabled());
    release.resolve();
    const preparation = "**/api/sessions/*/preparation";
    await page.route(preparation, (route) => route.abort());
    const request = page.waitForRequest(preparation);
    await send.click();
    assert.deepEqual((await request).postDataJSON().connectionIds, []);
    await page.getByText(/First Send could not be confirmed/).waitFor();
    assert.equal(await page.getByRole("textbox", { name: "Message" }).inputValue(), "New draft");
    assert.equal(await page.locator("#chat-view .message-user").count(), 0);
    assert.ok(await page.getByRole("button", { name: "Retry", exact: true }).isEnabled());
    const checked = deferred<void>();
    t.after(() => checked.resolve());
    await page.route(preparation, async (route) => {
      await checked.promise;
      await route.abort();
    });
    await page.getByRole("button", { name: "Check", exact: true }).click();
    await page.getByText("Checking first Send…").waitFor();
    assert.equal(
      await page.locator("#chat-view .message-user").count(),
      0,
      "checking is not a send",
    );
    checked.resolve();
    await page.getByText(/First Send could not be confirmed/).waitFor();
  },
);

// Real production bundle, backend, SQLite, event stream and credential-free provider.
void test(
  "first Send hands off a running turn and reload renders the durable transcript safely",
  { timeout: 20_000 },
  async (t) => {
    const prompt = "Write a short Markdown answer";
    const answer = [
      "Here is the **fixture answer**.",
      "[Safe destination](https://example.com/private) and [Unsafe destination](javascript:alert(1))",
      "```ts\nconst value = 42;\n```",
    ].join("\n\n");
    const host = await getHost();
    const previous = await host.create();
    const external: string[] = [];
    const workspace = emptyWorkspace();
    workspace.lastSelection = host.llmSelection;
    const page = await host.browserPage(await chromium.newContext(t), previous, async (page) => {
      await page.addInitScript((json) => {
        if (!sessionStorage.getItem("urd.workspace.v1"))
          sessionStorage.setItem("urd.workspace.v1", json);
      }, encodeWorkspace(workspace));
      page.on("request", (request) => {
        if (new URL(request.url()).origin !== host.origin.origin) external.push(request.url());
      });
    });
    const heldReply = host.model.enqueueHeld(
      { text: answer },
      (request) =>
        request.tools?.some((tool) => tool.function?.name === "write") === true &&
        JSON.stringify(request.messages).includes(prompt),
    );
    const acceptance = deferred<UserMessageReceipt>();
    const allowAcceptance = deferred<void>();
    const destinationRequested = deferred<void>();
    const allowDestination = deferred<void>();
    t.after(() => {
      allowAcceptance.resolve();
      allowDestination.resolve();
      heldReply.release();
    });
    await page.route("**/api/sessions/*/message-submissions", async (route) => {
      const response = await route.fetch();
      acceptance.resolve(await response.json());
      await allowAcceptance.promise;
      await route.fulfill({ response });
    });
    await page.getByRole("button", { name: "New chat", exact: true }).click();
    await page.getByRole("textbox", { name: "Message" }).fill(prompt);
    const glyphTransitions = await page.evaluateHandle(() => {
      const states: string[] = [];
      document.addEventListener("transitionrun", ({ propertyName, target }) => {
        if (propertyName !== "d" || !(target instanceof Element)) return;
        const state = target.closest(".composer-action")?.getAttribute("data-state");
        if (state) states.push(state);
      });
      return states;
    });
    await page.getByRole("button", { name: "Send", exact: true }).click();
    const { sessionId, executionId, acceptance: result } = await acceptance.promise;
    assert.equal(result, "accepted");
    assert.ok(executionId);
    const draft = page.getByRole("region", { name: "New chat", exact: true });
    const composer = draft.getByRole("textbox", { name: "Message" });
    const transcript = page.getByRole("region", { name: "Conversation" });
    const message = transcript.getByText(prompt, { exact: true });
    assert.equal(await composer.inputValue(), "");
    assert.ok(await message.isVisible(), "show the first prompt before the receipt");
    const bubble = transcript.locator(".message-user");
    const previewBounds = await bubble.boundingBox();
    assert.equal(await draft.locator(".composer-action").getAttribute("data-state"), "starting");
    await page.route("**/api/events/*/transcript", async (route) => {
      if ((route.request().postDataJSON() as TranscriptWatch).session === sessionId) {
        destinationRequested.resolve();
        await allowDestination.promise;
      }
      await route.fallback();
    });
    allowAcceptance.resolve();
    await destinationRequested.promise;
    await heldReply.requested;
    assert.equal(await draft.locator(".composer-action").getAttribute("data-state"), "starting");
    assert.equal(await composer.inputValue(), "");
    assert.ok(await message.isVisible(), "the accepted prompt stays visible while the chat opens");
    assert.deepEqual(await bubble.boundingBox(), previewBounds);
    assert.ok(await draft.getByRole("button", { name: "Stop", exact: true }).isEnabled());
    allowDestination.resolve();
    const stop = page.getByRole("button", { name: "Stop", exact: true });
    await stop.waitFor();
    assert.equal(await stop.isEnabled(), true);
    await visibleTranscriptText(page, "Waiting for model");
    await afterPaint(page);
    assert.deepEqual(await glyphTransitions.jsonValue(), ["starting"], "Stop must not morph twice");
    assert.equal(await draft.count(), 0);
    assert.equal(await message.count(), 1);
    assert.deepEqual(
      await bubble.boundingBox(),
      previewBounds,
      "the first message should not jump",
    );
    heldReply.release();
    await waitForRun(host.client, sessionId, executionId);
    await transcript.getByText("Here is the fixture answer.").waitFor();
    await stop.waitFor({ state: "hidden" });
    assert.equal(await transcript.locator('.run-activity:not([aria-hidden="true"])').count(), 0);
    await transcript.locator(".run-activity").waitFor({ state: "detached" });

    // Let real SSE frames beat the registration acknowledgement on reload.
    const acknowledge = deferred<void>();
    const registration = "**/api/events/*";
    let standalone = 0;
    page.on("request", (request) => {
      if (request.url().endsWith("/transcript")) standalone++;
    });
    await page.route(
      registration,
      async (route) => {
        const response = await route.fetch();
        await acknowledge.promise;
        await route.fulfill({ response });
      },
      { times: 1 },
    );
    const registering = page.waitForRequest(registration);
    try {
      await page.reload();
      const initial = (await registering).postDataJSON() as {
        watched: string[];
        transcript?: TranscriptWatch;
      };
      assert.equal(initial.transcript?.session, sessionId);
      assert.deepEqual(initial.watched, []);
      await page.waitForFunction(
        () => performance.getEntriesByName("urd:transcript:frame-parsed").length > 0,
      );
      assert.equal(await transcript.getByText(prompt, { exact: true }).count(), 0);
    } finally {
      acknowledge.resolve();
    }
    await transcript.getByText(prompt, { exact: true }).waitFor();
    assert.equal(standalone, 0);
    const safe = transcript.getByRole("link", { name: "Safe destination" });
    assert.equal(await safe.getAttribute("href"), "https://example.com/private");
    assert.equal(await transcript.getByRole("link", { name: "Unsafe destination" }).count(), 0);
    assert.equal(await transcript.getByText("Unsafe destination").count(), 1);
    assert.equal(await transcript.locator("strong").getByText("fixture answer").count(), 1);
    assert.match(
      await transcript.locator('pre[aria-label="Code"]').innerText(),
      /const value = 42;/u,
    );
    assert.deepEqual(external, [], "rendering links must not contact external destinations");
  },
);

void test("a phone keeps the keyboard closed after first Send and an edit", async (t) => {
  const host = await getHost();
  const context = await chromium.newContext(t, {
    viewport: { width: 390, height: 750 },
    hasTouch: true,
    isMobile: true,
  });
  const workspace = { ...emptyWorkspace(), lastSelection: host.llmSelection };
  const page = await host.browserPage(context, await host.create(), async (tab) => {
    await tab.addInitScript(
      (json) => sessionStorage.setItem("urd.workspace.v1", json),
      encodeWorkspace(workspace),
    );
  });
  const input = page.getByRole("textbox", { name: "Message" });
  await page.getByRole("button", { name: "New chat", exact: true }).tap();
  assert.ok(await input.evaluate((node) => node === document.activeElement));
  await page.keyboard.insertText("First prompt");
  const reply = (text: string) =>
    host.model.enqueue(
      { text },
      (request) => request.tools?.some((tool) => tool.function?.name === "write") === true,
    );
  reply("First response");
  await page.getByRole("button", { name: "Send", exact: true }).tap();
  await visibleTranscriptText(page, "First response");
  assert.equal(await page.locator("textarea:focus").count(), 0);

  await page.getByText("First prompt", { exact: true }).tap();
  const edit = page.getByRole("textbox", { name: "Edit message" });
  await edit.fill("Edited prompt");
  reply("Edited response");
  await page.getByRole("button", { name: "Send edited message" }).tap();
  await visibleTranscriptText(page, "Edited response");
  assert.equal(await page.locator("textarea:focus").count(), 0);
});

void test(
  "Stop follows the main agent through a background wait on a follow-up message",
  { timeout: 20_000 },
  async (t) => {
    const host = await getHost();
    const id = await host.create();
    await waitForRun(host.client, id, await host.run(id, "First message", { text: "Ready." }));
    const page = await host.browserPage(await chromium.newContext(t), id);
    await page.getByText("Ready.", { exact: true }).waitFor();
    host.model.enqueue({
      text: "",
      toolCall: {
        id: "call-question",
        name: "ask_user",
        arguments: { question: "Which colour?", choices: [], background: true },
      },
    });
    const beforeWait = host.model.enqueueHeld({ text: "Waiting for a colour." });
    const afterWait = host.model.enqueueHeld({ text: "Colour received." });
    t.after(() => {
      beforeWait.release();
      afterWait.release();
    });
    await page.getByRole("textbox", { name: "Message" }).fill("Ask in the background.");
    await page.getByRole("button", { name: "Send", exact: true }).click();
    const stop = page.getByRole("button", { name: "Stop", exact: true });
    const working = stop.and(page.locator('[data-state="working"]'));
    await beforeWait.requested;
    await working.waitFor();
    await visibleTranscriptText(page, "Waiting for model");
    beforeWait.release();
    await stop.and(page.locator('[data-state="background"]')).waitFor();
    await page.locator(".run-activity").waitFor({ state: "detached" });
    assert.ok(await stop.isEnabled());
    const [question] = await host.client.getUserQuestions(id);
    assert.ok(question);
    await host.client.answerUserQuestion(id, question.id, "Green");
    await afterWait.requested;
    await working.waitFor();
    await visibleTranscriptText(page, "Waiting for model");
    afterWait.release();
    await page.locator('.composer-action[data-state="idle"]').waitFor();
  },
);

void test(
  "a queue hold published during the initial read causes a fresh queue read",
  { timeout: 15_000 },
  async (t) => {
    const host = await getHost();
    const sessionId = await host.create();
    const finishInitialRead = deferred<void>();
    const initialRead = deferred<PromptQueue>();
    t.after(() => finishInitialRead.resolve());
    let reads = 0;
    const page = await host.browserPage(await chromium.newContext(t), sessionId, async (page) => {
      await page.route(`**/api/sessions/${sessionId}/prompt-queue`, async (route) => {
        if (route.request().method() !== "GET" || ++reads !== 1) return route.fallback();
        const stale = await route.fetch();
        initialRead.resolve(await stale.json());
        await finishInitialRead.promise;
        await route.fulfill({ response: stale });
      });
    });
    assert.equal((await initialRead.promise).held, false);
    const hold = await host.client.interruptStart(sessionId, {
      kind: "queue",
      operationId: randomUUID(),
    });
    assert.ok(hold.interruptId);
    await page.getByRole("button", { name: "Resume", exact: true }).waitFor();
    assert.equal(reads, 1);
    finishInitialRead.resolve();
    const held = page.getByText("Queue held", { exact: true });
    await held.waitFor();
    assert.equal(reads, 2);
    await page.getByRole("button", { name: "Resume", exact: true }).click();
    await held.waitFor({ state: "hidden" });
    assert.equal((await host.client.getPromptQueue(sessionId)).held, false);
  },
);
