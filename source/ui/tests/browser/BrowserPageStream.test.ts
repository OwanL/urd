import assert from "node:assert/strict";
import { after, before, test, type TestContext } from "node:test";
import type { BrowserPageControlReply } from "../../chat/browser/BrowserPage.ts";
import { BrowserPageStream } from "../../chat/browser/BrowserPageStream.ts";
import type { BrowserPageStreamState } from "../../chat/browser/BrowserPageStream.ts";

// First-frame retry budget and backoff constants from the stream.
const firstFrameTimeoutMs = 3000;
const reconnectBackoffMs = 500;

class FakeSocket {
  static readonly CONNECTING = 0;
  static readonly OPEN = 1;
  static readonly CLOSING = 2;
  static readonly CLOSED = 3;
  static created: FakeSocket[] = [];

  readonly url: string;
  readyState = FakeSocket.OPEN;
  binaryType = "blob";
  bufferedAmount = 0;
  onopen: (() => void) | null = null;
  onclose: ((event: { reason: string }) => void) | null = null;
  onmessage: ((event: { data: unknown }) => void) | null = null;
  sent: string[] = [];
  closeCount = 0;

  constructor(url: string) {
    this.url = url;
    FakeSocket.created.push(this);
  }

  send(data: string): void {
    this.sent.push(data);
  }

  close(): void {
    this.closeCount += 1;
  }
}

interface Recording {
  states: Array<[BrowserPageStreamState, string | null]>;
  frames: Blob[];
  replies: BrowserPageControlReply[];
}

function openStream(): { stream: BrowserPageStream; recording: Recording; socket: FakeSocket } {
  const recording: Recording = { states: [], frames: [], replies: [] };
  const stream = new BrowserPageStream("session", "page", {
    frame: (frame) => recording.frames.push(frame),
    control: (reply) => recording.replies.push(reply),
    stateChange: (state, failure) => recording.states.push([state, failure]),
  });
  stream.open();
  return { stream, recording, socket: FakeSocket.created[0]! };
}

before(() => {
  Object.assign(globalThis, { location: { protocol: "http:", host: "urd.test" } });
});

after(() => {
  delete (globalThis as { location?: unknown }).location;
});

function useFakeSockets(t: TestContext): void {
  const original = globalThis.WebSocket;
  globalThis.WebSocket = FakeSocket as unknown as typeof WebSocket;
  t.after(() => {
    globalThis.WebSocket = original;
  });
}

void test("an open socket delivers binary frames and carries commands", (t) => {
  useFakeSockets(t);
  FakeSocket.created = [];
  const { stream, recording, socket } = openStream();
  socket.onopen!();
  assert.deepEqual(recording.states, [
    ["connecting", null],
    ["open", null],
  ]);
  socket.onmessage!({ data: "unexpected" });
  const frame = new Blob([new Uint8Array([1, 2])]);
  socket.onmessage!({ data: frame });
  assert.deepEqual(recording.frames, [frame]);
  assert.equal(stream.send({ type: "click", x: 3, y: 4 }), true);
  assert.equal(stream.send({ type: "audio", requestId: 41, offer: "raw offer" }), true);
  assert.equal(stream.send({ type: "audio", requestId: 42, offer: null }), true);
  // Oversized offers must not take down the frame and input socket.
  const offer = "\r\n".repeat(4096);
  assert.equal(stream.send({ type: "audio", requestId: 43, offer }), false);
  assert.deepEqual(socket.sent, [
    JSON.stringify({ type: "click", x: 3, y: 4 }),
    JSON.stringify({ type: "audio", requestId: 41, offer: "raw offer" }),
    JSON.stringify({ type: "audio", requestId: 42, offer: null }),
  ]);
  socket.readyState = FakeSocket.CONNECTING;
  assert.equal(stream.send({ type: "click", x: 3, y: 4 }), false);
});

void test("copy and audio replies are validated control messages, not frames", (t) => {
  useFakeSockets(t);
  FakeSocket.created = [];
  const { stream, recording, socket } = openStream();
  socket.onopen!();
  assert.equal(stream.send({ type: "copy", requestId: 42 }), true);
  const selected = { type: "copy", requestId: 42, text: "selected 🐱\ntext" } as const;
  const missing = { type: "copy", requestId: 43, text: null } as const;
  const answer = { type: "audio", requestId: 52, answer: "raw answer" } as const;
  const failure = { type: "audio", requestId: 53, answer: null } as const;
  for (const message of [
    selected,
    missing,
    answer,
    failure,
    { ...selected, requestId: 0 },
    { ...selected, requestId: 0x80000000 },
    { ...selected, requestId: 1.5 },
    { ...selected, text: 2 },
    { ...answer, answer: 2 },
    {},
  ])
    socket.onmessage!({ data: JSON.stringify(message) });
  assert.deepEqual(recording.replies, [selected, missing, answer, failure]);
  assert.deepEqual(recording.frames, []);
  stream.close();
  socket.onmessage!({ data: JSON.stringify(selected) });
  assert.deepEqual(recording.replies, [selected, missing, answer, failure]);
});

void test("socket backpressure drops drag samples but not releases", (t) => {
  useFakeSockets(t);
  FakeSocket.created = [];
  const { stream, socket } = openStream();
  socket.bufferedAmount = 64 * 1024;
  assert.equal(stream.send({ type: "pointer", phase: "move", x: 3, y: 4 }), false);
  assert.equal(stream.send({ type: "pointer", phase: "up", x: 3, y: 4 }), true);
  assert.equal(stream.send({ type: "pointer", phase: "cancel" }), true);
  assert.deepEqual(
    socket.sent.map((data) => JSON.parse(data)),
    [
      { type: "pointer", phase: "up", x: 3, y: 4 },
      { type: "pointer", phase: "cancel" },
    ],
  );
  stream.close();
});

void test("silently opened streams get a bounded number of retries", (t) => {
  useFakeSockets(t);
  t.mock.timers.enable({ apis: ["setTimeout"] });
  FakeSocket.created = [];
  openStream();
  // First open: the watchdog drops a connection that never seeded a frame.
  let socket = FakeSocket.created[0]!;
  socket.onopen!();
  socket.onmessage!({ data: "ignored text" });
  t.mock.timers.tick(firstFrameTimeoutMs);
  assert.equal(socket.closeCount, 1);
  socket.onclose!({ reason: "" });
  t.mock.timers.tick(reconnectBackoffMs);
  // Second open: still silent, still within the bounded budget.
  socket = FakeSocket.created[1]!;
  socket.onopen!();
  t.mock.timers.tick(firstFrameTimeoutMs);
  assert.equal(socket.closeCount, 1);
  socket.onclose!({ reason: "" });
  t.mock.timers.tick(reconnectBackoffMs);
  // Third open: retries are exhausted, the connection stays open.
  socket = FakeSocket.created[2]!;
  socket.onopen!();
  t.mock.timers.tick(firstFrameTimeoutMs * 10);
  assert.equal(socket.closeCount, 0);
});

void test("received frames restore the retry budget and stop the watchdog", (t) => {
  useFakeSockets(t);
  t.mock.timers.enable({ apis: ["setTimeout"] });
  FakeSocket.created = [];
  openStream();
  const socket = FakeSocket.created[0]!;
  socket.onopen!();
  socket.onmessage!({ data: new Blob([new Uint8Array([1])]) });
  t.mock.timers.tick(firstFrameTimeoutMs * 10);
  assert.equal(socket.closeCount, 0);
  // The stream drops, and the next silent open retries again.
  socket.onclose!({ reason: "Lost." });
  t.mock.timers.tick(reconnectBackoffMs);
  const reconnected = FakeSocket.created[1]!;
  reconnected.onopen!();
  t.mock.timers.tick(firstFrameTimeoutMs);
  assert.equal(reconnected.closeCount, 1);
});

void test("connections that close reconnect with backoff until closed", (t) => {
  useFakeSockets(t);
  t.mock.timers.enable({ apis: ["setTimeout"] });
  FakeSocket.created = [];
  const { stream, recording } = openStream();
  let socket = FakeSocket.created[0]!;
  socket.onopen!();
  socket.onclose!({ reason: "Lost." });
  assert.deepEqual(recording.states[2], ["closed", "Lost."]);
  t.mock.timers.tick(reconnectBackoffMs);
  // The retries count as failures until a connection opens again.
  socket = FakeSocket.created[1]!;
  assert.equal(socket.url, "ws://urd.test/browser-view/session/page");
  socket.onclose!({ reason: "" });
  assert.deepEqual(recording.states[3], ["connecting", null]);
  assert.deepEqual(recording.states[4], ["closed", "Connection lost."]);
  t.mock.timers.tick(reconnectBackoffMs * 2 - 1);
  assert.equal(FakeSocket.created.length, 2);
  t.mock.timers.tick(1);
  assert.equal(FakeSocket.created[2]!.url, socket.url);
  // Owner-initiated close stops the retries.
  stream.close();
  t.mock.timers.tick(60_000);
  assert.equal(FakeSocket.created.length, 3);
});
