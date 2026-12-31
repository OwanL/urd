import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { BrowserAudio, initialAudioState } from "../../../src/chat/browser/BrowserAudio.ts";
import type { BrowserPageCommand } from "../../../src/chat/browser/BrowserPage.ts";
import { FakeAudioContext } from "./FakeAudioContext.ts";

function listen(t: TestContext) {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  const original = Object.getOwnPropertyDescriptor(globalThis, "AudioContext");
  Object.assign(globalThis, { AudioContext: FakeAudioContext });
  let state = initialAudioState;
  const audio = new BrowserAudio((next) => (state = next));
  t.after(() => {
    audio.dispose();
    FakeAudioContext.created.length = 0;
    if (original) Object.defineProperty(globalThis, "AudioContext", original);
    else Reflect.deleteProperty(globalThis, "AudioContext");
  });
  const commands: Extract<BrowserPageCommand, { type: "audio" }>[] = [];
  audio.attach({
    send(command) {
      assert.ok(command.type === "audio");
      commands.push(command);
      return true;
    },
  });
  audio.connectionOpened();
  audio.setVolume(1);
  const requestId = commands[0]!.requestId;
  assert.ok(requestId > 0 && commands[0]!.enabled);
  const samples = new Uint8Array(960).fill(128);
  for (let byte = 1; byte <= 255; byte++) samples[byte] = byte;
  return {
    audio,
    commands,
    requestId,
    context: FakeAudioContext.created[0]!,
    state: () => state,
    packet: (id = requestId) => audio.receivePacket({ requestId: id, samples }),
  };
}

void test("24 kHz playback stays bounded through bursts and recovers from underruns", (t) => {
  const { context, packet } = listen(t);
  packet();
  assert.equal(context.state, "running");
  assert.equal(context.resumeCalls, 1);
  assert.equal(context.sampleRates[0], 24_000);
  const samples = context.buffers[0]!;
  assert.equal(samples[128], 0);
  assert.equal(samples[255], 1);
  assert.ok(Math.abs(samples[129]! - 0.000175) < 0.000001);
  for (let delta = 1; delta <= 127; delta++) {
    const positive = samples[128 + delta]!;
    assert.ok(positive > samples[127 + delta]!, `non-increasing amplitude at ${delta}`);
    assert.equal(samples[128 - delta], -positive);
  }
  for (let i = 0; i < 3; i++) packet();
  assert.deepEqual(context.starts, [0.05, 0.09, 0.13, 0.05]);
  assert.equal(context.stops, 3);
  for (const now of [0.01, 0.04, 0.09, 0.5, 3, 3.04]) {
    context.currentTime = now;
    const previous = context.starts.length;
    packet();
    assert.equal(context.starts.length, previous + 1);
    const lead = context.starts.at(-1)! - now;
    assert.ok(lead >= 0 && lead <= 0.16, `scheduled ${lead}s ahead`);
    assert.ok(context.starts.length - context.stops <= 4, "drop stale audio");
  }
  assert.ok(Math.abs(context.starts.at(-1)! - context.starts.at(-2)! - 0.04) < 1e-6);
});

void test("mute while disconnected cancels retries and stale audio cannot restart playback", (t) => {
  const { audio, context, commands, requestId, packet, state } = listen(t);
  audio.connectionClosed();
  assert.equal(state().status, "waiting");
  audio.setVolume(0);
  audio.connectionOpened();
  t.mock.timers.tick(10_000);
  assert.equal(state().status, "off");
  assert.equal(context.state, "closed");
  assert.equal(commands.length, 1);
  audio.setVolume(0.01);
  packet();
  assert.equal(state().status, "starting");
  const next = FakeAudioContext.created[1]!;
  assert.ok(commands.at(-1)!.requestId > requestId);
  assert.equal(next.state, "running");
  assert.equal(next.gain.value, 0.01);
  assert.equal(next.starts.length, 0);
  packet(commands.at(-1)!.requestId);
  assert.equal(state().status, "playing");
});

void test("only current packets renew playback; both start and stream timeouts stop the request", (t) => {
  const { audio, commands, requestId, packet, state } = listen(t);
  for (const streaming of [false, true]) {
    audio.setVolume(1);
    const start = commands.at(-1)!;
    assert.ok(start.enabled);
    if (streaming) packet(start.requestId);
    const limit = streaming ? 1500 : 5000;
    t.mock.timers.tick(limit - 1);
    if (streaming) {
      packet(start.requestId);
      t.mock.timers.tick(limit - 1);
    }
    packet(streaming ? requestId : requestId + 1);
    assert.equal(state().status, streaming ? "playing" : "starting");
    t.mock.timers.tick(1);
    assert.equal(
      state().error,
      streaming ? "Browser audio timed out." : "Browser audio did not start.",
    );
    const stop = commands.at(-1)!;
    assert.ok(!stop.enabled && stop.requestId > start.requestId);
    assert.equal(FakeAudioContext.created.at(-1)!.state, "closed");
  }
});
