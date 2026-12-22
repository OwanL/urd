import assert from "node:assert/strict";
import test from "node:test";
import { SessionClient } from "../../src/sessions/SessionClient.ts";
import { RequestError } from "../../src/http/RequestError.ts";
import type { UserMessageReceipt } from "../../src/sessions/inputs/UserMessageSubmission.ts";
import { startHttpServer } from "../support/HttpTestServer.ts";
import { checkSessionMapping, type MappingCase } from "./SessionClientMapping.ts";
import { deferred } from "./SessionEventFixtures.ts";
import {
  sessionId,
  executionId,
  submissionId,
  operationId,
  compactionId,
  submission,
  receipt,
  continuationSubmission,
  continuationReceipt,
  stopReceipt,
  compactionSubmission,
  compactionReceipt,
  compactionSummary,
} from "./SessionClientFixtures.ts";

const queueRelease = { operationId, interruptId: executionId, status: "released" };
const mappings: MappingCase[] = [
  {
    name: "queue Resume preserves its exact checkpoint and operation ID",
    call: (client) => client.resumePromptQueue(sessionId, executionId, operationId),
    method: "POST",
    path: `/api/sessions/${sessionId}/prompt-queue/interrupts/${executionId}/resume/${operationId}`,
    body: {},
    response: queueRelease,
  },
  {
    name: "a lost queue Resume acknowledgement can be checked without replaying release",
    call: (client) => client.getPromptQueueResumeReceipt(sessionId, operationId),
    method: "GET",
    path: `/api/sessions/${sessionId}/prompt-queue/resumptions/${operationId}`,
    response: queueRelease,
  },
  {
    name: "manual Continue preserves its exact revision, prior execution and selection",
    call: (client) => client.continueSession(sessionId, continuationSubmission),
    method: "POST",
    path: `/api/sessions/${sessionId}/continuations`,
    body: continuationSubmission,
    response: continuationReceipt,
  },
  {
    name: "manual Continue receipt lookup uses the stable operation ID",
    call: (client) => client.getContinuationReceipt(sessionId, operationId),
    method: "GET",
    path: `/api/sessions/${sessionId}/continuations/${operationId}`,
    response: continuationReceipt,
  },
  {
    name: "pending-input removal targets its execution and submission",
    call: (client) => client.removePendingInput(sessionId, executionId, submissionId),
    method: "POST",
    path: `/api/sessions/${sessionId}/executions/${executionId}/pending-inputs/${submissionId}/remove`,
    body: {},
    response: true,
    expected: true,
  },
  {
    name: "submit preserves the original submission exactly",
    call: (client) => client.submitMessage(sessionId, submission),
    method: "POST",
    path: `/api/sessions/${sessionId}/message-submissions`,
    body: submission,
    response: receipt,
  },
  {
    name: "receipt",
    call: (client) => client.getMessageReceipt(sessionId, submissionId),
    method: "GET",
    path: `/api/sessions/${sessionId}/message-submissions/${submissionId}`,
    response: receipt,
  },
  {
    name: "Stop sends its expected action",
    call: (client) => client.stopExecution(sessionId, executionId, "interrupt"),
    method: "POST",
    path: `/api/sessions/${sessionId}/executions/${executionId}/stop`,
    body: { expectedAction: "interrupt" },
    response: stopReceipt,
  },
  {
    name: "Stop can fence a pending resume operation",
    call: (client) => client.stopExecution(sessionId, executionId, "interrupt", operationId),
    method: "POST",
    path: `/api/sessions/${sessionId}/executions/${executionId}/stop`,
    body: { expectedAction: "interrupt", expectedResumeOperationId: operationId },
    response: stopReceipt,
  },
  {
    name: "ending a paused execution can fence the exact interrupt checkpoint",
    call: (client) =>
      client.stopExecution(sessionId, executionId, "endPaused", undefined, operationId),
    method: "POST",
    path: `/api/sessions/${sessionId}/executions/${executionId}/stop`,
    body: { expectedAction: "endPaused", expectedInterruptId: operationId },
    response: stopReceipt,
  },
  {
    name: "manual compaction preserves the frozen selection and focus",
    call: (client) => client.startCompaction(sessionId, compactionSubmission),
    method: "POST",
    path: `/api/sessions/${sessionId}/compactions`,
    body: compactionSubmission,
    response: compactionReceipt,
  },
  {
    name: "compaction operation receipt lookup",
    call: (client) => client.getCompactionOperation(sessionId, operationId),
    method: "GET",
    path: `/api/sessions/${sessionId}/compactions/operations/${operationId}`,
    response: compactionReceipt,
  },
  {
    name: "compaction summary is fenced by history revision",
    call: (client) => client.getCompactionSummary(sessionId, compactionId, 8),
    method: "GET",
    path: `/api/sessions/${sessionId}/compactions/${compactionId}`,
    query: { expectedHistoryRevision: "8" },
    response: compactionSummary,
  },
];

for (const [kind, segment] of [
  ["message", "message-submissions"],
  ["continuation", "continuations"],
  ["queue", "prompt-queue"],
  ["queueResume", "prompt-queue/resumptions"],
] as const) {
  mappings.push({
    name: `interrupt targets the exact ${kind} operation`,
    call: (client) => client.interruptStart(sessionId, { kind, operationId }),
    method: "POST",
    path: `/api/sessions/${sessionId}/${segment}/${operationId}/interrupt`,
    body: {},
    response: { operationId, status: "prevented" },
  });
}

for (const mapping of mappings)
  void test(mapping.name, { timeout: 5_000 }, (t) => checkSessionMapping(t, mapping));

void test("a missing receipt is null, not a refused submission", { timeout: 5_000 }, async (t) => {
  const refused: UserMessageReceipt = {
    ...receipt,
    acceptance: "refused",
    refusalReason: "staleRevision",
    executionId: null,
  };
  const responses: unknown[] = [null, refused];
  const server = await startHttpServer((_request, response) => {
    response.writeHead(200, { "Content-Type": "application/json" });
    response.end(JSON.stringify(responses.shift()));
  });
  t.after(() => server.close());
  const client = new SessionClient(server.origin);

  assert.equal(await client.getMessageReceipt(sessionId, submissionId), null);
  assert.deepEqual(await client.getMessageReceipt(sessionId, submissionId), refused);
  assert.equal(server.requests.length, 2);
});

void test(
  "pending input reads the original receipt text on demand",
  { timeout: 5_000 },
  async (t) => {
    const text = "long input 🦉 ".repeat(200);
    const responses: unknown[] = [{ ...receipt, submission: { ...submission, text } }, null];
    const server = await startHttpServer((_request, response) => {
      response.writeHead(200, { "Content-Type": "application/json" });
      response.end(JSON.stringify(responses.shift()));
    });
    t.after(() => server.close());
    const client = new SessionClient(server.origin);
    assert.equal(await client.getPendingInputText(sessionId, submissionId), text);
    await assert.rejects(client.getPendingInputText(sessionId, submissionId), /unavailable/);
    assert.equal(
      server.requests[0]?.url,
      `/api/sessions/${sessionId}/message-submissions/${submissionId}`,
    );
  },
);

void test(
  "unavailable Stop remains an HTTP conflict with its original receipt",
  { timeout: 5_000 },
  async (t) => {
    const unavailable = { executionId, status: "unavailable", outcome: null };
    const server = await startHttpServer((_request, response) => {
      response.writeHead(409, { "Content-Type": "application/json" });
      response.end(JSON.stringify(unavailable));
    });
    t.after(() => server.close());

    await assert.rejects(
      new SessionClient(server.origin).stopExecution(sessionId, executionId, "endPaused"),
      (error) => {
        assert.ok(error instanceof RequestError);
        assert.equal(error.status, 409);
        assert.deepEqual(error.responseBody, unavailable);
        return true;
      },
    );
    assert.equal(server.requests.length, 1);
    assert.equal(server.requests[0]?.body, JSON.stringify({ expectedAction: "endPaused" }));
  },
);

for (const { name, call, method, partialBody } of [
  {
    name: "first Send preparation",
    call: (client: SessionClient) =>
      client.prepareSession(sessionId, { workingDirectory: null, connectionIds: null }),
    method: "PUT",
    partialBody: false,
  },
  {
    name: "Send before headers",
    call: (client: SessionClient) => client.submitMessage(sessionId, submission),
    method: "POST",
    partialBody: false,
  },
  {
    name: "Send while reading the receipt",
    call: (client: SessionClient) => client.submitMessage(sessionId, submission),
    method: "POST",
    partialBody: true,
  },
  {
    name: "Send receipt lookup",
    call: (client: SessionClient) =>
      client.getMessageReceipt(sessionId, submissionId, new AbortController().signal),
    method: "GET",
    partialBody: false,
  },
]) {
  void test(`${name} times out without retrying`, { timeout: 5_000 }, async (t) => {
    const deadline = new AbortController();
    const timeout = t.mock.method(AbortSignal, "timeout", () => deadline.signal);
    const received = deferred<void>();
    const headersReceived = deferred<void>();
    if (partialBody) {
      const fetchResponse = globalThis.fetch;
      t.mock.method(globalThis, "fetch", async (...args: Parameters<typeof fetch>) => {
        const response = await fetchResponse(...args);
        headersReceived.resolve();
        return response;
      });
    }
    const server = await startHttpServer((_request, response) => {
      if (partialBody) {
        response.writeHead(200, { "Content-Type": "application/json" });
        response.write("{");
      }
      received.resolve();
    });
    t.after(() => server.close());

    const result = call(new SessionClient(server.origin));
    void result.catch(() => {});
    await received.promise;
    assert.equal(timeout.mock.callCount(), 1, "The request must set its own deadline");
    if (partialBody) await headersReceived.promise;
    deadline.abort(new DOMException("Deadline expired", "TimeoutError"));
    await assert.rejects(result, { name: "TimeoutError" });
    assert.deepEqual(
      server.requests.map((request) => request.method),
      [method],
    );
  });
}
