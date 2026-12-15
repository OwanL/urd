import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import test from "node:test";
import type { UserMessageReceipt } from "../../sessions/inputs/UserMessageSubmission.ts";
import type { PromptQueue } from "../../sessions/inputs/PromptQueue.ts";
import type { TranscriptWatch } from "../../sessions/transcript/TranscriptProtocol.ts";
import { emptyWorkspace, encodeWorkspace } from "../../workspace/WorkspaceState.ts";
import { chromiumFixture } from "../support/ChromiumFixture.ts";
import { deferred } from "../support/Deferred.ts";
import { transcriptHostFixture, waitForRun } from "./TranscriptHost.ts";

const chromium = chromiumFixture();
const getHost = transcriptHostFixture();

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
    await page.getByRole("button", { name: "Send", exact: true }).click();
    const { sessionId, executionId, acceptance: result } = await acceptance.promise;
    assert.equal(result, "accepted");
    assert.ok(executionId);
    const draft = page.getByRole("region", { name: "New chat", exact: true });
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
    allowDestination.resolve();
    const stop = page.getByRole("button", { name: "Stop", exact: true });
    await stop.waitFor();
    assert.equal(await stop.isEnabled(), true);
    heldReply.release();
    await waitForRun(host.client, sessionId, executionId);
    const transcript = page.getByRole("region", { name: "Conversation" });
    await transcript.getByText("Here is the fixture answer.").waitFor();
    await stop.waitFor({ state: "hidden" });

    await page.reload();
    await transcript.getByText(prompt, { exact: true }).waitFor();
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
    beforeWait.release();
    await stop.and(page.locator('[data-state="background"]')).waitFor();
    assert.ok(await stop.isEnabled());
    const [question] = await host.client.getUserQuestions(id);
    assert.ok(question);
    await host.client.answerUserQuestion(id, question.id, "Green");
    await afterWait.requested;
    await working.waitFor();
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
