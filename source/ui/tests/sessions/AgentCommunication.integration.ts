import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { RequestError } from "../../http/RequestError.ts";
import { requestJson } from "../../http/Requests.ts";
import { PreferencesClient } from "../../preferences/PreferencesClient.ts";
import { SessionClient } from "../../sessions/SessionClient.ts";
import type { UserQuestion } from "../../sessions/inputs/UserQuestion.ts";
import { SessionEvents } from "../../sessions/SessionEvents.ts";
import { readTranscript } from "../support/ReadTranscript.ts";
import { ServerProcess } from "../support/ServerProcess.ts";
import { startLocalModelServer, type ModelRequest } from "../support/LocalModelServer.ts";

const servers = ServerProcess.group();
test.after(() => servers.stop());

// Primary prepasses use separate providers; a child shares its bucket provider with its prepasses.
async function setup(t: TestContext) {
  const first = await startLocalModelServer();
  t.after(() => first.close());
  const second = await startLocalModelServer();
  t.after(() => second.close());
  const auxiliary = await startLocalModelServer();
  t.after(() => auxiliary.close());
  const titles = await startLocalModelServer();
  t.after(() => titles.close());
  const server = await servers.start();
  t.after(() => server.stop());
  const directory = await mkdtemp(join(tmpdir(), "urd-agent-communication-"));
  t.after(() => rm(directory, { recursive: true, force: true }));

  const client = new SessionClient(server.origin);
  const preferences = new PreferencesClient(server.origin);
  const firstConnection = await first.install(server.origin);
  const secondConnection = await second.install(server.origin);
  const auxiliaryConnection = await auxiliary.install(server.origin);
  const titleConnection = await titles.install(server.origin);
  const { modelChoices } = await preferences.get();
  for (const purpose of ["tools", "skills", "instructions", "title"] as const) {
    const connectionId = purpose === "title" ? titleConnection.id : auxiliaryConnection.id;
    await preferences.setModelChoice(
      purpose,
      { bucket: null, connectionId, modelId: "fixture-a" },
      modelChoices[purpose],
    );
  }
  await preferences.editBucketModels("small", modelChoices.small, [
    { connectionId: secondConnection.id, modelId: "fixture-a" },
  ]);

  const signal = AbortSignal.timeout(45_000);
  async function poll<T>(read: () => Promise<T>, ready: (value: T) => boolean): Promise<T> {
    while (true) {
      signal.throwIfAborted();
      const value = await read();
      if (ready(value)) return value;
      await delay(20, undefined, { signal });
    }
  }
  const questionUrl = (id: string, suffix = "") =>
    new URL(`/api/sessions/${encodeURIComponent(id)}/user-questions${suffix}`, server.origin);
  const questions = (id: string) =>
    requestJson<UserQuestion[]>(questionUrl(id), "GET", undefined, signal);
  const answer = (id: string, questionId: string, value: unknown) =>
    requestJson<{ answer: string }>(
      questionUrl(id, `/${encodeURIComponent(questionId)}/answer`),
      "POST",
      { answer: value },
      signal,
    );
  const pending = async (id: string) => {
    const items = await poll(
      () => questions(id),
      (value) => value.length > 0,
    );
    assert.equal(items.length, 1);
    return items[0]!;
  };
  const snapshot = (id: string) => client.getSnapshot(id, signal);
  const settle = async (id: string, executionId: string) => {
    const result = await poll(
      () => snapshot(id),
      (value) => value.lastSettlement?.executionId === executionId,
    );
    assert.deepEqual(result.lastSettlement, { executionId, outcome: "completed", error: null });
  };
  const create = async () => {
    const id = await client.create();
    await client.setWorkingDirectory(id, directory);
    return id;
  };
  const submit = async (id: string, connection: typeof firstConnection, text: string) => {
    const receipt = await client.submitMessage(id, {
      submissionId: randomUUID(),
      expectedHistoryRevision: 0,
      text,
      llmSelection: {
        connection,
        modelId: "fixture-a",
        family: "other",
        supportsImages: false,
        contextWindow: null,
        reasoningEffort: "high",
      },
    });
    assert.ok(receipt.executionId);
    return receipt.executionId;
  };
  const transcript = async (
    id: string,
    callId: string,
    name: string,
    input: object,
    output: string,
  ) => {
    const window = await readTranscript(server.origin, id, signal);
    const entry = window.rows
      .map((row) => row.entry)
      .find((candidate) => candidate.tool?.callId === callId);
    assert.ok(entry?.tool);
    assert.equal(entry.tool.name, name);
    assert.equal(entry.tool.outcome, "completed");
    const result = await client.readToolCallTranscript(
      id,
      entry.tool.requestId,
      callId,
      {
        expectedHistoryRevision: entry.entry.historyRevision,
        returned: false,
        full: false,
      },
      signal,
    );
    assert.ok(result);
    assert.equal(result.truncated, false);
    assert.deepEqual(JSON.parse(result.input), input);
    assert.equal(result.output, output);
  };
  return {
    first,
    second,
    titles,
    firstConnection,
    secondConnection,
    origin: server.origin,
    directory,
    client,
    questions,
    answer,
    pending,
    signal,
    poll,
    snapshot,
    settle,
    create,
    submit,
    transcript,
  };
}

function assertQuestion(
  question: UserQuestion,
  expected: Omit<UserQuestion, "questionMarkdown" | "contextMarkdown" | "answersMarkdown">,
): void {
  const { questionMarkdown, contextMarkdown, answersMarkdown, ...content } = question;
  assert.deepEqual(content, expected);
  assert.ok(questionMarkdown?.length);
  assert.equal(Boolean(contextMarkdown?.length), Boolean(expected.context));
  assert.equal(answersMarkdown?.length, expected.answers.length);
}

async function rejectsStatus(work: Promise<unknown>, status: number) {
  await assert.rejects(work, (error: unknown) => {
    assert.ok(error instanceof RequestError);
    assert.equal(error.status, status);
    return true;
  });
}

type WireMessage = {
  role?: string;
  content?: unknown;
  tool_call_id?: string;
  tool_calls?: { id?: string; function?: { name?: string } }[];
};

function messages(request: ModelRequest): WireMessage[] {
  return request.messages.filter(
    (message): message is WireMessage => typeof message === "object" && message !== null,
  );
}

function text(message: WireMessage): string {
  if (typeof message.content === "string") return message.content;
  if (Array.isArray(message.content))
    return message.content
      .map((part) =>
        typeof part === "object" && part !== null && "text" in part
          ? String((part as Record<string, unknown>).text)
          : JSON.stringify(part),
      )
      .join("");
  return JSON.stringify(message.content ?? null);
}

function assertToolResult(request: ModelRequest, name: string, callId: string, output: string) {
  const calls = messages(request)
    .flatMap((message) => message.tool_calls ?? [])
    .filter((call) => call.function?.name === name && call.id === callId);
  assert.equal(calls.length, 1);
  const results = messages(request).filter(
    (message) => message.role === "tool" && message.tool_call_id === callId,
  );
  assert.equal(results.length, 1);
  assert.equal(text(results[0]!), output);
}

void test.describe("agent communication integration", { concurrency: 5 }, () => {
  void test(
    "a waking question delivers the sender's prompt and answer",
    { timeout: 90_000 },
    async (t) => {
      const f = await setup(t);
      const recipientTitle = "Fixture Recipient";
      const askerTitle = "Fixture Asker";
      const prompt = "What is the fixture answer for the broker scenario?";
      const answer = "The fixture answer is 42 — café verified.";

      f.titles.enqueue({ text: recipientTitle });
      f.first.enqueue({ text: "Recipient standing by." });
      const recipient = await f.create();
      const recipientBoot = await f.submit(recipient, f.firstConnection, "Stand by for questions.");
      await f.settle(recipient, recipientBoot);
      await f.poll(
        () => f.snapshot(recipient),
        (value) => value.title === recipientTitle,
      );

      f.titles.enqueue({ text: askerTitle });
      f.second.enqueue({ text: "Asker standing by." });
      const asker = await f.create();
      const askerBoot = await f.submit(asker, f.secondConnection, "Stand by for questions.");
      await f.settle(asker, askerBoot);
      await f.poll(
        () => f.snapshot(asker),
        (value) => value.title === askerTitle,
      );

      f.first.enqueue({
        text: "",
        toolCall: {
          id: "call-answer",
          name: "answer_agent",
          arguments: { answer },
        },
      });
      f.first.enqueue({ text: "Answer delivered." });
      const args = { recipient: recipientTitle, prompt, wake: true };
      f.second.enqueue({
        text: "",
        toolCall: { id: "call-ask", name: "ask_agent", arguments: args },
      });
      f.second.enqueue({ text: "Answer relayed." });
      const execution = await f.submit(
        asker,
        f.secondConnection,
        "Ask the recipient for the answer.",
      );
      const woken = await f.poll(
        () => f.snapshot(recipient),
        (value) =>
          value.unsettledExecutionId !== null ||
          (value.lastSettlement !== null && value.lastSettlement.executionId !== recipientBoot),
      );
      const wakeId = woken.unsettledExecutionId ?? woken.lastSettlement?.executionId;
      assert.ok(wakeId);
      await f.settle(recipient, wakeId);
      await f.settle(asker, execution);

      assert.equal(f.first.calls.length, 3);
      assert.equal(f.second.calls.length, 3);
      const question = messages(f.first.calls[1]!.request).find((message) =>
        text(message).includes(prompt),
      );
      assert.ok(question);
      assert.ok(text(question).includes('[QUESTION FROM agent "Fixture Asker"'));
      assert.ok(text(question).endsWith(prompt));
      const window = await readTranscript(f.origin, recipient, f.signal);
      const entries = window.rows.map((row) => row.entry);
      const questionEntry = entries.find(
        (entry) => entry.entry.executionId === wakeId && entry.entry.kind === "user",
      );
      assert.ok(questionEntry);
      assert.equal(questionEntry.agentQuestion?.senderTitle, askerTitle);
      assert.equal(
        entries.find((entry) => entry.entry.executionId === recipientBoot)?.agentQuestion,
        null,
      );
      assert.deepEqual(
        entries
          .filter((entry) => entry.entry.kind === "user" && entry.agentQuestion === null)
          .map((entry) => entry.entry.executionId),
        [recipientBoot],
      );
      assertToolResult(
        f.first.calls[2]!.request,
        "answer_agent",
        "call-answer",
        "The answer was delivered.",
      );
      assertToolResult(f.second.calls[2]!.request, "ask_agent", "call-ask", answer);
      await f.transcript(asker, "call-ask", "ask_agent", args, answer);
    },
  );

  void test(
    "ask_user validates answers and expires them on Stop",
    { timeout: 90_000 },
    async (t) => {
      const f = await setup(t);
      const answer = '{\r\n  "answer": "Custom 東京 🧭"\r\n}';
      const png = Buffer.from(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aXioAAAAASUVORK5CYII=",
        "base64",
      );
      await writeFile(join(f.directory, "preview.png"), png);
      const args = {
        question: "Which option?",
        context: "Context café\n\n![preview](preview.png)",
        choices: ["Choose café", "Other"],
      };
      f.first.enqueue({
        text: "",
        toolCall: { id: "call-user", name: "ask_user", arguments: args },
      });
      f.first.enqueue({ text: "Answered." });
      const id = await f.create();
      const execution = await f.submit(id, f.firstConnection, "Ask me.");
      const question = await f.pending(id);
      const key = question.contextImages?.[0]?.key;
      assert.ok(key);
      const image = (session: string, questionId: string) =>
        fetch(
          new URL(
            `/api/sessions/${session}/user-questions/${questionId}/markdown-images/${key}`,
            f.origin,
          ),
          { headers: { "X-Urd-Client": "browser" }, signal: f.signal },
        );
      assertQuestion(question, {
        id: question.id,
        askingSessionId: id,
        question: args.question,
        context: args.context,
        answers: args.choices,
        contextImages: [{ key, byteLength: png.length, width: 1, height: 1 }],
        sourceTitle: null,
        background: false,
      });
      assert.ok(question.id);
      const response = await image(id, question.id);
      assert.equal(response.status, 200);
      assert.equal(response.headers.get("Cache-Control"), "no-store");
      assert.equal(response.headers.get("Content-Type"), "image/png");
      assert.deepEqual(Buffer.from(await response.arrayBuffer()), png);
      assert.equal((await image(id, randomUUID())).status, 404);
      let hasPendingUserQuestion: boolean | undefined;
      const events = new SessionEvents(f.origin, {
        connected() {},
        change() {},
        status(session, _status, _title, pending) {
          if (session === id) hasPendingUserQuestion = pending;
        },
        created() {},
        disconnected() {},
      });
      t.after(() => events.stop());
      events.update([id], []);
      events.start();
      await f.poll(
        () => Promise.resolve(hasPendingUserQuestion),
        (pending) => pending === true,
      );
      await rejectsStatus(f.answer(id, question.id, "  \n "), 400);
      await rejectsStatus(f.answer(id, question.id, 42), 400);
      assert.equal((await f.questions(id)).length, 1);
      assert.deepEqual(await f.answer(id, question.id, answer), { answer });
      assert.equal((await image(id, question.id)).status, 404);
      await f.poll(
        () => Promise.resolve(hasPendingUserQuestion),
        (pending) => pending === false,
      );
      events.stop();
      await rejectsStatus(f.answer(id, question.id, answer), 409);
      await f.settle(id, execution);
      assert.deepEqual(await f.questions(id), []);
      assertToolResult(f.first.calls[1]!.request, "ask_user", "call-user", answer);
      await f.transcript(id, "call-user", "ask_user", args, answer);
      f.first.enqueue({
        text: "",
        toolCall: {
          id: "call-stop-user",
          name: "ask_user",
          arguments: { question: "Stop?", context: args.context, choices: [] },
        },
      });
      const stoppedId = await f.create();
      const stoppedExecution = await f.submit(stoppedId, f.firstConnection, "Ask and wait.");
      const stoppedQuestion = await f.pending(stoppedId);
      assert.equal(stoppedQuestion.contextImages?.[0]?.key, key);
      assert.equal((await image(id, stoppedQuestion.id)).status, 404);
      await f.client.stopExecution(stoppedId, stoppedExecution, "interrupt");
      assert.equal((await image(stoppedId, stoppedQuestion.id)).status, 404);
      await f.poll(
        () => f.questions(stoppedId),
        (items) => items.length === 0,
      );
      await rejectsStatus(f.answer(stoppedId, stoppedQuestion.id, "Too late"), 409);
    },
  );

  void test(
    "background ask_user permits steering and activity cancellation",
    { timeout: 90_000 },
    async (t) => {
      const f = await setup(t);
      const args = { question: "Background question?", choices: [], background: true };
      f.first.enqueue({
        text: "",
        toolCall: { id: "call-background-user", name: "ask_user", arguments: args },
      });
      f.first.enqueue({ text: "Waiting for the answer." });
      f.first.enqueue({ text: "Steering received." });
      f.first.enqueue({ text: "Answer received." });
      const id = await f.create();
      const execution = await f.submit(id, f.firstConnection, "Ask in the background.");
      const question = await f.pending(id);
      assertQuestion(question, {
        id: question.id,
        askingSessionId: id,
        question: args.question,
        context: null,
        answers: [],
        contextImages: [],
        sourceTitle: null,
        background: true,
      });
      const waiting = await f.poll(
        () => f.snapshot(id),
        (snapshot) => snapshot.isWaitingForBackgroundTools === true,
      );
      assert.deepEqual(waiting.backgroundTools, { names: ["ask_user"], additionalCount: 0 });
      await f.submit(id, f.firstConnection, "Steering before the answer.");
      await f.poll(
        async () => f.first.calls.length,
        (count) => count >= 3,
      );
      assert.ok(
        messages(f.first.calls[2]!.request).some((message) =>
          text(message).includes("Steering before the answer."),
        ),
      );
      assert.equal((await f.questions(id)).length, 1);
      const answer = "Background answer";
      assert.deepEqual(await f.answer(id, question.id, answer), { answer });
      await f.settle(id, execution);
      assert.equal((await f.snapshot(id)).backgroundTools, undefined);
      assert.ok(
        f.first.calls
          .slice(3)
          .some(({ request }) =>
            messages(request).some((message) => text(message).includes(answer)),
          ),
      );
      f.first.enqueue({
        text: "",
        toolCall: {
          id: "call-cancel-question",
          name: "ask_user",
          arguments: { question: "Stay pending until cancelled?", choices: [], background: true },
        },
      });
      f.first.enqueue({ text: "Waiting for the answer." });
      const cancelledId = await f.create();
      const executionId = await f.submit(cancelledId, f.firstConnection, "Ask in the background.");
      await f.pending(cancelledId);
      const running = await f.poll(
        () => f.client.getActivity(cancelledId, executionId, f.signal),
        (activity) =>
          activity?.calls.some((call) => call.callId === "call-cancel-question") === true,
      );
      assert.ok(running);
      const call = running.calls.find((item) => item.callId === "call-cancel-question");
      assert.ok(call);
      assert.equal(call.name, "ask_user");
      assert.equal(call.isBackground, true);
      assert.ok(Number.isFinite(Date.parse(call.startedAt)));
      assert.equal(call.stopping, false);
      assert.equal(call.agent, null);

      const target = {
        rootExecutionId: executionId,
        sessionId: cancelledId,
        executionId,
        requestId: call.requestId,
        callId: call.callId,
      };
      await rejectsStatus(
        f.client.cancelActivityCall(cancelledId, { ...target, executionId: randomUUID() }),
        409,
      );
      assert.equal((await f.questions(cancelledId)).length, 1);
      assert.deepEqual(await f.client.cancelActivityCall(cancelledId, target), { requested: true });
      await f.settle(cancelledId, executionId);
      assert.equal(await f.client.getActivity(cancelledId, executionId, f.signal), null);
      assert.deepEqual(await f.questions(cancelledId), []);
      const continuation = messages(f.first.calls.at(-1)!.request).map(text).join("\n");
      assert.match(
        continuation,
        /ask_user#1 cancelled:\s+The user stopped this tool call after it ran for /,
      );
    },
  );

  void test(
    "activity scopes nested tool cancellation to the owning primary run",
    { timeout: 90_000 },
    async (t) => {
      const f = await setup(t);
      const recipientTitle = "Separate Recipient";
      f.titles.enqueue({ text: recipientTitle });
      f.first.enqueue({
        text: "",
        toolCall: {
          id: "call-hold-recipient",
          name: "ask_user",
          arguments: { question: "Continue?", choices: [] },
        },
      });
      const recipient = await f.create();
      const recipientExecution = await f.submit(recipient, f.firstConnection, "Wait for the user.");
      const userQuestion = await f.pending(recipient);
      await f.poll(
        () => f.snapshot(recipient),
        (value) => value.title === recipientTitle,
      );

      const task = "This delegation task must not be published in activity data.";
      const prompt = "This question must not be published in activity data.";
      f.first.enqueue({
        text: "",
        toolCall: {
          id: "call-delegate",
          name: "subagent",
          arguments: { bucket: "small", includeUserInput: false, task },
        },
      });
      const childConversation = (request: ModelRequest) =>
        request.tools?.some((tool) => tool.function?.name === "ask_agent") === true;
      f.second.enqueue(
        {
          text: "",
          toolCall: {
            id: "call-child-ask",
            name: "ask_agent",
            arguments: { recipient: recipientTitle, prompt, wake: true },
          },
        },
        childConversation,
      );
      const root = await f.create();
      const rootExecutionId = await f.submit(root, f.firstConnection, "Ask via a subagent.");
      const activity = await f.poll(
        () => f.client.getActivity(root, rootExecutionId, f.signal),
        (node) =>
          node?.calls.some(
            (call) =>
              call.callId === "call-delegate" &&
              call.agent?.calls.some((leaf) => leaf.callId === "call-child-ask"),
          ) === true,
      );
      assert.ok(activity);
      assert.equal(activity.sessionId, root);
      assert.equal(activity.executionId, rootExecutionId);
      const child = activity.calls.find((call) => call.callId === "call-delegate")?.agent;
      assert.ok(child);
      const call = child.calls.find((call) => call.callId === "call-child-ask");
      assert.ok(call);
      assert.equal(call.name, "ask_agent");
      assert.ok(!JSON.stringify(activity).includes(task));
      assert.ok(!JSON.stringify(activity).includes(prompt));

      const target = {
        rootExecutionId,
        sessionId: child.sessionId,
        executionId: child.executionId,
        requestId: call.requestId,
        callId: call.callId,
      };
      assert.equal(await f.client.getActivity(recipient, rootExecutionId, f.signal), null);
      assert.equal(await f.client.getActivity(child.sessionId, child.executionId, f.signal), null);
      await rejectsStatus(
        f.client.cancelActivityCall(recipient, { ...target, rootExecutionId: recipientExecution }),
        409,
      );
      assert.deepEqual(await f.client.cancelActivityCall(root, target), { requested: true });
      await f.settle(root, rootExecutionId);
      const childResponse = f.second.calls
        .filter(({ request }) => childConversation(request))
        .at(-1);
      assert.ok(childResponse);
      const cancelled = messages(childResponse.request).find(
        (message) => message.role === "tool" && message.tool_call_id === call.callId,
      );
      assert.ok(cancelled);
      assert.match(text(cancelled), /^The user stopped this tool call after it ran for /);
      assert.deepEqual(await f.questions(recipient), [userQuestion]);
      await f.answer(recipient, userQuestion.id, "Proceed.");
      await f.settle(recipient, recipientExecution);
    },
  );

  void test("ask_user is offered only to the primary agent", { timeout: 90_000 }, async (t) => {
    const f = await setup(t);
    const args = { bucket: "small", includeUserInput: false, task: "Return a short report." };
    const report = "Child report — café 東京.";
    f.first.enqueue({
      text: "",
      toolCall: { id: "call-child", name: "subagent", arguments: args },
    });
    f.first.enqueue({ text: "Child finished." });
    // Auxiliary requests expose only read/bash. Do not let a title or skill pass consume the report.
    const isChildConversation = (request: ModelRequest) =>
      request.tools?.some((tool) => tool.function?.name === "write") === true;
    f.second.enqueue(
      { text: report, usage: { inputTokens: 23, outputTokens: 7 } },
      isChildConversation,
    );
    const id = await f.create();
    const execution = await f.submit(id, f.firstConnection, "Delegate a task.");
    await f.settle(id, execution);

    const childCalls = f.second.calls.filter(({ request }) => isChildConversation(request));
    assert.equal(childCalls.length, 1);
    const childRequest = childCalls[0]!.request;
    const childTools = (childRequest.tools ?? []).map((tool) => tool.function?.name);
    assert.ok(childTools.includes("ask_agent"));
    assert.ok(!childTools.includes("ask_user"));
    assert.ok(f.first.calls[0]!.request.tools?.some((tool) => tool.function?.name === "ask_user"));
    assertToolResult(f.first.calls[1]!.request, "subagent", "call-child", report);
    await f.transcript(id, "call-child", "subagent", args, report);
    const childUsers = messages(childRequest).filter((message) => message.role === "user");
    assert.equal(childUsers.length, 1);
    assert.equal(text(childUsers[0]!), args.task);
    const window = await readTranscript(f.origin, id, f.signal);
    const call = window.rows
      .map((row) => row.entry)
      .find((entry) => entry.tool?.callId === "call-child");
    assert.ok(call?.tool);
    const child = await f.client.getSubagentForCall(
      id,
      call.tool.requestId,
      call.tool.callId,
      f.signal,
    );
    assert.ok(child);
    assert.equal(child.parentId, id);
    assert.ok(child.title);
    const view = await f.client.getSubagentView(child.id, f.signal);
    assert.equal(view.parentId, id);
    assert.equal(view.title, child.title);
    assert.equal(view.live, false);
    assert.equal(view.modelId, "fixture-a");
    assert.equal(view.reasoningEffort, "high");
    assert.deepEqual(view.contextUsage, { usedTokens: 30, source: "measured" });
    assert.equal(view.workingTime?.startedAt, null);
    assert.equal(view.workingTime?.hasUnknownDuration, false);
    const childWindow = await readTranscript(f.origin, child.id, f.signal, id);
    assert.ok(childWindow.rows.length > 0);
    assert.deepEqual(await f.client.getLiveSubagents(id, f.signal), []);
    assert.deepEqual(await f.questions(id), []);
  });
});
