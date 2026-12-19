import assert from "node:assert/strict";
import test from "node:test";
import { SessionEvents } from "../../sessions/SessionEvents.ts";
import { encoder, sessionEventStream, waitFor } from "./SessionEventFixtures.ts";

void test("parses chunked SSE events and sends the browser registration", async (t) => {
  let streamController: ReadableStreamDefaultController<Uint8Array> | undefined;
  const calls: Array<{ url: URL; options: RequestInit | undefined }> = [];
  const connected: string[] = [];
  const streamIds: string[] = [];
  const features: unknown[] = [];
  const changes: Array<[string, string]> = [];
  const statuses: Array<[string, string, string | null, boolean]> = [];
  const created: string[] = [];
  let membershipChanges = 0;
  let healthAlerts = 0;
  let profileConfigurationChanges = 0;
  const errors: string[] = [];
  let disconnected = 0;

  const fetchMock = t.mock.method(
    globalThis,
    "fetch",
    async (input: RequestInfo | URL, options?: RequestInit) => {
      assert.ok(input instanceof URL);
      calls.push({ url: input, options });
      if (input.pathname === "/api/events") {
        const body = new ReadableStream<Uint8Array>({
          start(controller) {
            streamController = controller;
            const wire = [
              '\uFEFFevent: connected\r\ndata: {"stream":"stream-a","boot":"boot-a","providerHealthHints":true}\r\n\r\n',
              'event: status\ndata: {"session":"s1","boot":"boot-a","version":4,\ndata: "status":"running","title":null}\n\n',
              'event: status\ndata: {"session":"s2","boot":"boot-a","version":1,"status":"waiting","title":"Saved 雪","hasPendingUserQuestion":true}\n\n',
              'event: status\ndata: {"session":"s2","boot":"boot-a","version":2,"status":"waiting","title":"Saved 雪","hasPendingUserQuestion":false}\n\n',
              'event: change\ndata: {"session":"s1","boot":"boot-a","version":3}\n\n',
              'event: session-created\ndata: {"session":"session-雪"}\n\n',
              "event: provider-health\ndata: {}\n\n",
              "event: profile-configuration-changed\ndata: {}\n\n",
              "event: sessions-changed\ndata: {}\n\n",
            ].join("");
            const bytes = encoder.encode(wire);
            const snow = bytes.indexOf(0xe9);
            controller.enqueue(bytes.slice(0, 23));
            controller.enqueue(bytes.slice(23, snow + 1));
            controller.enqueue(bytes.slice(snow + 1));
          },
        });
        return new Response(body, {
          headers: { "Content-Type": "text/event-stream; charset=utf-8" },
        });
      }
      return new Response(null, { status: 204 });
    },
  );

  const events = new SessionEvents(new URL("https://server.example/path"), {
    connected(boot, streamId, capabilities) {
      features.push(capabilities);
      connected.push(boot);
      streamIds.push(streamId);
    },
    change(session, notice) {
      changes.push([session, notice]);
      throw new Error("consumer failed");
    },
    status(session, status, title, hasPendingUserQuestion) {
      statuses.push([session, status, title, hasPendingUserQuestion]);
    },
    created(session) {
      created.push(session);
    },
    providerHealthAttention() {
      healthAlerts++;
    },
    profileConfigurationChanged() {
      profileConfigurationChanges++;
    },
    sessionsChanged() {
      membershipChanges++;
    },
    disconnected() {
      disconnected++;
    },
    error(message) {
      errors.push(message);
    },
  });
  t.after(() => events.stop());
  events.update(["s1", "s2"], ["s1"]);
  events.start();
  await waitFor(
    () =>
      connected.length === 1 &&
      created.length === 1 &&
      membershipChanges === 1 &&
      profileConfigurationChanges === 1 &&
      calls.some((call) => call.options?.method === "POST"),
  );

  assert.deepEqual(features, [{ providerHealthHints: true, rowSplices: false }]);
  assert.equal(healthAlerts, 1);
  assert.equal(profileConfigurationChanges, 1);
  assert.deepEqual(connected, ["boot-a"]);
  assert.deepEqual(streamIds, ["stream-a"]);
  assert.deepEqual(changes, [["s1", "1:boot-a:3:1"]]);
  assert.deepEqual(statuses, [
    ["s1", "running", null, false],
    ["s2", "waiting", "Saved 雪", true],
    ["s2", "waiting", "Saved 雪", false],
  ]);
  assert.deepEqual(created, ["session-雪"]);
  assert.ok(errors.some((message) => message === "consumer failed"));

  const get = calls.find((call) => call.url.pathname === "/api/events");
  assert.ok(get);
  assert.equal(get.options?.method, "GET");
  assert.equal(get.options?.cache, "no-store");
  assert.equal(get.options?.credentials, "omit");
  assert.equal(get.options?.redirect, "error");
  const getHeaders = new Headers(get.options?.headers);
  assert.equal(getHeaders.get("X-Urd-Client"), "browser");
  assert.equal(getHeaders.get("Accept"), "text/event-stream");

  const post = calls.find((call) => call.url.pathname === "/api/events/stream-a");
  assert.ok(post);
  assert.equal(post.options?.method, "POST");
  assert.deepEqual(JSON.parse(String(post.options?.body)), { open: ["s1", "s2"], watched: ["s1"] });
  const postHeaders = new Headers(post.options?.headers);
  assert.equal(postHeaders.get("X-Urd-Client"), "browser");
  assert.equal(postHeaders.get("Content-Type"), "application/json");

  events.stop();
  const getSignal = get.options?.signal;
  assert.ok(getSignal instanceof AbortSignal);
  assert.equal(getSignal.aborted, true);
  assert.equal(disconnected, 1);
  assert.equal(fetchMock.mock.callCount(), calls.length);
  assert.ok(streamController);
});

void test("delivers valid tool drafts only for watched sessions", async (t) => {
  const drafts: unknown[] = [];
  let browserNotified = false;
  const { events, emit } = sessionEventStream(t, {
    toolDraft: (draft) => drafts.push(draft),
    browser() {
      browserNotified = true;
    },
  });
  events.update(["s1", "s2"], ["s1"]);
  events.start();
  const draft = {
    session: "s1",
    boot: "b",
    version: 1,
    executionId: "e",
    requestId: "r",
    callId: "c",
    entryId: "i",
    name: "read",
    order: 0,
    state: "drafting",
    argumentBytes: 3,
    head: "雪",
    tail: "",
  };
  const send = (data: object) => emit("tool-draft", data);
  send({ ...draft, session: "s2" });
  send({ ...draft, state: "unknown" });
  send({ ...draft, order: -1 });
  send({ ...draft, field: 42 });
  send(draft);
  send({ ...draft, field: null });
  send({ ...draft, field: "newText" });
  send({ ...draft, state: "promoted", head: "" });
  await waitFor(() => drafts.length === 4);
  assert.deepEqual(drafts, [
    draft,
    { ...draft, field: null },
    { ...draft, field: "newText" },
    { ...draft, state: "promoted", head: "" },
  ]);
  events.update(["s1", "s2"], ["s2"]);
  send({ ...draft, state: "discarded" });
  // A later frame on the same stream proves the discarded draft has been processed.
  emit("browser", { session: "s2" });
  await waitFor(() => browserNotified);
  assert.equal(drafts.length, 4);
});

void test("validates nested tool drafts against their transcript session", async (t) => {
  const frames: Array<{ drafts?: unknown }> = [];
  let registered = false;
  const { events, emit } = sessionEventStream(t, {
    registered() {
      registered = true;
    },
    transcript: (_name, frame) => frames.push(frame),
  });
  events.update(["s1"], ["s1"]);
  events.start();
  await waitFor(() => registered);

  const draft = {
    session: "s1",
    boot: "b",
    version: 1,
    executionId: "e",
    requestId: "r",
    callId: "c",
    entryId: "i",
    name: "read",
    order: 0,
    state: "drafting",
    argumentBytes: 3,
    head: "{",
    tail: "",
  };
  const frame = (drafts?: unknown) => ({
    session: "s1",
    requestId: "watch",
    epoch: "epoch",
    historyRevision: 1,
    formatterVersion: 2,
    sequence: 1,
    ...(drafts === undefined ? {} : { drafts }),
  });
  emit("transcriptDelta", frame([draft]));
  emit("transcriptDelta", frame([{ ...draft, state: "unknown" }]));
  emit("transcriptDelta", frame([{ ...draft, order: -1 }]));
  emit("transcriptDelta", frame([{ ...draft, field: 42 }]));
  emit("transcriptDelta", frame([{ ...draft, session: "s2" }]));
  emit("transcriptDelta", frame(42));
  emit("transcriptDelta", frame(null));
  emit("transcriptDelta", frame([]));
  emit("transcriptDelta", frame());

  await waitFor(() => frames.length >= 4);
  assert.deepEqual(
    frames.map(({ drafts }) => drafts),
    [[draft], null, [], undefined],
  );
});

void test("distinguishes per-session browser notices from host-wide provisioning", async (t) => {
  const browser: string[] = [];
  const provisioning: Array<[string, string | null]> = [];
  const { events, emit } = sessionEventStream(t, {
    browser: (session) => browser.push(session),
    provisioning: (stage, detail) => provisioning.push([stage, detail]),
  });
  events.start();
  emit("browser", { other: "s1" });
  emit("browser", { session: "s1" });
  emit("browser", { session: "session-雪" });
  emit("browser-provisioning", { state: "unknown", detail: "Downloading Chromium." });
  emit("browser-provisioning", { state: "downloading", detail: "Downloading Chromium." });
  emit("browser-provisioning", { state: "ready", detail: null });
  await waitFor(() => provisioning.some(([stage]) => stage === "ready"));
  assert.deepEqual(browser, ["s1", "session-雪"]);
  assert.deepEqual(provisioning, [
    ["downloading", "Downloading Chromium."],
    ["ready", null],
  ]);
});

void test("keeps structural and question watermarks when text extents coalesce", async (t) => {
  const seen: unknown[] = [];
  const { events, emit } = sessionEventStream(t, {
    change: (_session, _notice, details) => seen.push(details),
  });
  events.update(["s"], ["s"]);
  events.start();
  function send(event: string, data: object) {
    emit(event, { session: "s", boot: "b", ...data });
  }
  const tail = {
    executionId: "run",
    entryId: "text",
    historyRevision: 4,
    throughSegment: 8,
    weight: 500,
  };
  send("change", {
    version: 2,
    structureVersion: 2,
    questionsVersion: 2,
    transcriptRemovalVersion: 0,
  });
  send("change", {
    version: 7,
    structureVersion: 2,
    snapshotVersion: 5,
    questionsVersion: 2,
    transcriptRemovalVersion: 0,
    tailExtent: tail,
  });
  send("status", { version: 7, status: "running", hasPendingUserQuestion: true });
  await waitFor(() => seen.length === 1);
  send("change", {
    version: 8,
    transcriptRemovalVersion: 7,
    structureVersion: 7,
    questionsVersion: 2,
    tailExtent: { ...tail, weight: 520 },
  });
  // A malformed delta must fall back to an ordinary invalidation.
  send("change", {
    version: 9,
    transcriptRemovalVersion: 8,
    structureVersion: 2,
    questionsVersion: 2,
    tailExtent: { ...tail, weight: -1 },
  });
  send("change", {
    version: 10,
    structureVersion: 7,
    snapshotVersion: 6,
    questionsVersion: 2,
    transcriptRemovalVersion: 8,
  });
  send("change", {
    version: 11,
    structureVersion: 7,
    snapshotVersion: 12,
    questionsVersion: 2,
    transcriptRemovalVersion: 8,
  });
  await waitFor(() => seen.length === 5);
  assert.deepEqual(seen, [
    {
      structureNotice: "1:b:2:1",
      snapshotNotice: "1:b:5:1",
      questionsNotice: "1:b:2:1",
      transcriptRemoval: { boot: "b", version: 0 },
      tailExtent: tail,
    },
    {
      structureNotice: "1:b:7:1",
      snapshotNotice: "1:b:7:1",
      questionsNotice: "1:b:2:1",
      transcriptRemoval: { boot: "b", version: 7 },
      tailExtent: { ...tail, weight: 520 },
    },
    {
      structureNotice: "1:b:9:1",
      snapshotNotice: "1:b:9:1",
      questionsNotice: "1:b:9:1",
      transcriptRemoval: { boot: "b", version: 8 },
      tailExtent: null,
    },
    {
      structureNotice: "1:b:7:1",
      snapshotNotice: "1:b:10:1",
      questionsNotice: "1:b:2:1",
      transcriptRemoval: { boot: "b", version: 8 },
      tailExtent: null,
    },
    {
      structureNotice: "1:b:7:1",
      snapshotNotice: "1:b:11:1",
      questionsNotice: "1:b:2:1",
      transcriptRemoval: { boot: "b", version: 8 },
      tailExtent: null,
    },
  ]);
});
