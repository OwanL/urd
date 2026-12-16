import assert from "node:assert/strict";
import test from "node:test";
import { SessionClient } from "../../sessions/SessionClient.ts";
import { RequestError } from "../../http/RequestError.ts";
import { deferred } from "../support/Deferred.ts";
import { startHttpServer } from "../support/HttpTestServer.ts";
import { testSessionMappings, type MappingCase } from "./SessionClientMapping.ts";
import { sessionId, snapshot, page, notSentPage } from "./SessionClientFixtures.ts";

void test("session subagent provider requests preserve all, none, and explicit IDs", async (t) => {
  const path = "/api/sessions/session%2Fid/subagent-providers";
  const server = await startHttpServer((request, response) => {
    response.writeHead(200, { "Content-Type": "application/json" });
    response.end(request.method === "GET" ? '{"connectionIds":null}' : request.body);
  });
  t.after(() => server.close());

  const client = new SessionClient(server.origin);
  assert.deepEqual(await client.getSubagentProviders("session/id"), { connectionIds: null });
  assert.deepEqual(await client.setSubagentProviders("session/id", []), { connectionIds: [] });
  assert.deepEqual(await client.setSubagentProviders("session/id", null), { connectionIds: null });
  assert.deepEqual(await client.setSubagentProviders("session/id", ["provider"]), {
    connectionIds: ["provider"],
  });
  assert.deepEqual(
    server.requests.map(({ method, url, body }) => [method, url, body]),
    [
      ["GET", path, ""],
      ["POST", path, '{"connectionIds":[]}'],
      ["POST", path, '{"connectionIds":null}'],
      ["POST", path, '{"connectionIds":["provider"]}'],
    ],
  );
});

const mappings: MappingCase[] = [
  {
    name: "list without a cursor",
    call: (client) => client.list(),
    method: "GET",
    path: "/api/sessions",
    response: page,
  },
  {
    name: "create sends an empty JSON object and returns the ID",
    call: (client) => client.create(),
    method: "POST",
    path: "/api/sessions",
    body: {},
    response: { sessionId },
    expected: sessionId,
    status: 201,
  },
  {
    name: "snapshot",
    call: (client) => client.getSnapshot(sessionId),
    method: "GET",
    path: `/api/sessions/${sessionId}/snapshot`,
    response: snapshot,
  },
  {
    name: "set per-session working directory",
    call: (client) => client.setWorkingDirectory(sessionId, "C:\\workspace\\next"),
    method: "POST",
    path: `/api/sessions/${sessionId}/working-directory`,
    body: { workingDirectory: "C:\\workspace\\next" },
    response: { workingDirectory: "C:\\workspace\\next" },
    expected: "C:\\workspace\\next",
  },
  {
    name: "not-sent without a cursor",
    call: (client) => client.getNotSent(sessionId),
    method: "GET",
    path: `/api/sessions/${sessionId}/not-sent`,
    response: notSentPage,
  },
];

testSessionMappings(mappings);

void test("close posts the encoded session ID and requires 204", { timeout: 5_000 }, async (t) => {
  const replies = [
    [204, { "X-Urd-Closed-Day": "2026-12-07", "X-Urd-Closed-Today": "6" }],
    [204, { "X-Urd-Closed-Day": "invalid", "X-Urd-Closed-Today": "6" }],
    [204, {}],
    [404, {}],
    [409, {}],
    [200, {}],
  ] as const;
  let requestCount = 0;
  const server = await startHttpServer((_request, response) => {
    const [status, headers] = replies[requestCount++]!;
    response.writeHead(status, headers);
    response.end();
  });
  t.after(() => server.close());
  const client = new SessionClient(server.origin);

  assert.deepEqual(await client.closeSession("session/id"), { day: "2026-12-07", count: 6 });
  assert.equal(await client.closeSession("session/id"), undefined);
  assert.equal(await client.closeSession("session/id"), undefined);
  await assert.rejects(
    client.closeSession("session/id"),
    (cause) => cause instanceof RequestError && cause.status === 404,
  );
  await assert.rejects(
    client.closeSession("session/id"),
    (cause) => cause instanceof RequestError && cause.status === 409,
  );
  await assert.rejects(client.closeSession("session/id"), /HTTP 204/);
  assert.equal(server.requests.length, replies.length);
  for (const request of server.requests) {
    assert.equal(request.method, "POST");
    assert.equal(request.url, "/api/sessions/session%2Fid/close");
    assert.equal(request.body, "{}");
  }
});

void test("durable queue maps exact submissions, receipt checks and empty removals", async (t) => {
  const submission = {
    submissionId: "input/id",
    text: "queued text",
    imageIds: ["image/id"],
    llmSelection: null,
    expectedHistoryRevision: 4,
  };
  const queue = { sessionId: "session/id", held: true, entries: [{ submission }] };
  const receipt = { sessionId: queue.sessionId, status: "queued", submission };
  const server = await startHttpServer((request, response) => {
    if (request.method === "DELETE" || request.url?.endsWith("/missing")) {
      response.writeHead(request.method === "DELETE" ? 204 : 404).end();
    } else {
      response.writeHead(200, { "Content-Type": "application/json" });
      response.end(
        JSON.stringify(
          request.method === "GET" && request.url?.endsWith("/prompt-queue") ? queue : receipt,
        ),
      );
    }
  });
  t.after(() => server.close());
  const client = new SessionClient(server.origin);
  assert.deepEqual(await client.getPromptQueue(queue.sessionId), queue);
  assert.deepEqual(await client.enqueuePrompt(queue.sessionId, submission), receipt);
  assert.deepEqual(
    await client.getPromptQueueReceipt(queue.sessionId, submission.submissionId),
    receipt,
  );
  assert.equal(await client.getPromptQueueReceipt(queue.sessionId, "missing"), null);
  await client.removeQueuedPrompt(queue.sessionId, submission.submissionId);
  await client.clearPromptQueue(queue.sessionId);
  const base = "/api/sessions/session%2Fid/prompt-queue";
  assert.deepEqual(
    server.requests.map(({ method, url, body }) => [method, url, body]),
    [
      ["GET", base, ""],
      ["POST", base, JSON.stringify(submission)],
      ["GET", `${base}/input%2Fid`, ""],
      ["GET", `${base}/missing`, ""],
      ["DELETE", `${base}/input%2Fid`, ""],
      ["DELETE", base, ""],
    ],
  );
});

void test("optional reads map only 404 responses to null", { timeout: 5_000 }, async (t) => {
  let status = 404;
  let body: unknown = { error: "missing" };
  const server = await startHttpServer((_request, response) => {
    response.writeHead(status, { "Content-Type": "application/json" });
    response.end(JSON.stringify(body));
  });
  t.after(() => server.close());
  const client = new SessionClient(server.origin);
  const reads = [
    () => client.getSessionPreparation(sessionId),
    () => client.getSubagentForCall(sessionId, sessionId, "call"),
    () =>
      client.readToolCallTranscript(sessionId, sessionId, "call", {
        expectedHistoryRevision: 4,
        returned: true,
        full: false,
      }),
    () => client.getPromptQueueReceipt(sessionId, sessionId),
  ];

  for (const read of reads) assert.equal(await read(), null);
  status = 503;
  for (const read of reads)
    await assert.rejects(read(), (cause) => cause instanceof RequestError && cause.status === 503);
  status = 200;
  body = { sessionId, status: "prepared" };
  assert.deepEqual(await client.getSessionPreparation(sessionId), body);
  body = null;
  await assert.rejects(client.getSessionPreparation(sessionId), TypeError);
  assert.equal(server.requests.length, reads.length * 2 + 2);
});

void test("optional reads still reject cancellation", { timeout: 5_000 }, async (t) => {
  const received = deferred<void>();
  const server = await startHttpServer(() => received.resolve());
  t.after(() => server.close());
  const controller = new AbortController();
  const pending = new SessionClient(server.origin).getSessionPreparation(
    sessionId,
    controller.signal,
  );
  const rejected = assert.rejects(pending, { name: "AbortError" });
  await received.promise;
  controller.abort();
  await rejected;
  assert.equal(server.requests.length, 1);
});

void test(
  "prompt queue receipt lookup keeps its request deadline",
  { timeout: 5_000 },
  async (t) => {
    const deadline = new AbortController();
    const timeout = t.mock.method(AbortSignal, "timeout", () => deadline.signal);
    const received = deferred<void>();
    const server = await startHttpServer(() => received.resolve());
    t.after(() => server.close());
    const pending = new SessionClient(server.origin).getPromptQueueReceipt(sessionId, sessionId);
    const rejected = assert.rejects(pending, { name: "TimeoutError" });
    await received.promise;
    assert.equal(timeout.mock.callCount(), 1);
    deadline.abort(new DOMException("Deadline expired", "TimeoutError"));
    await rejected;
    assert.equal(server.requests.length, 1);
  },
);

void test("construction does no I/O", (t) => {
  const fetchMock = t.mock.method(globalThis, "fetch", async () => new Response("null"));
  new SessionClient(new URL("https://server.example"));
  assert.equal(fetchMock.mock.callCount(), 0);
});

void test("create rejects an invalid session identity", { timeout: 5_000 }, async (t) => {
  const server = await startHttpServer((_request, response) => {
    response.writeHead(201, { "Content-Type": "application/json" });
    response.end('{"sessionId":""}');
  });
  t.after(() => server.close());

  await assert.rejects(new SessionClient(server.origin).create(), TypeError);
  assert.equal(server.requests.length, 1);
});

void test("cancelling a read never sends Stop", { timeout: 5_000 }, async (t) => {
  const received = deferred<void>();
  const server = await startHttpServer(() => received.resolve());
  t.after(() => server.close());
  const controller = new AbortController();
  t.after(() => controller.abort());
  const pending = new SessionClient(server.origin).list(undefined, controller.signal);
  const rejected = assert.rejects(pending, { name: "AbortError" });
  await received.promise;
  controller.abort();
  await rejected;

  assert.equal(server.requests.length, 1);
  assert.equal(server.requests[0]?.method, "GET");
});
