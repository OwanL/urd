import assert from "node:assert/strict";
import { before, beforeEach, test } from "node:test";
import type { Page } from "playwright";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";
import type { BrowserAudioPacket, BrowserPageCommand } from "../../chat/browser/BrowserPage.ts";

const fixture = viteBrowserFixture("BrowserAudioFixture", { mobileViewport: true });
let page: Page;
let url: string;

before(async () => {
  url = await fixture.url();
  page = await fixture.newPage({ after: () => {} });
});

beforeEach(async () => {
  await page.setViewportSize({ width: 360, height: 800 });
  await page.goto(url);
  await installAudioContextStub();
});

interface AudioCommand {
  pageId: string;
  command: BrowserPageCommand;
}

interface AudioContextRecord {
  currentTime: number;
  state: string;
  resumeCalls: number;
  closeCalls: number;
  gain: { value: number } | null;
  buffers: Float32Array[];
  sampleRates: number[];
  starts: number[];
  stops: number[];
}

interface AudioTestWindow {
  browserAudioCommands: AudioCommand[];
  browserAudioContexts: AudioContextRecord[];
  browserAudioStream: {
    control(reply: { type: "audio"; requestId: number; error: true }): void;
    audio(packet: BrowserAudioPacket): void;
    close(): void;
    reopen(): void;
  };
}

async function installAudioContextStub() {
  await page.evaluate(() => {
    const records: AudioContextRecord[] = [];
    class FakeAudioContext {
      currentTime = 0;
      state = "suspended";
      destination = {};
      record: AudioContextRecord;

      constructor() {
        this.record = {
          currentTime: 0,
          state: this.state,
          resumeCalls: 0,
          closeCalls: 0,
          gain: null,
          buffers: [],
          sampleRates: [],
          starts: [],
          stops: [],
        };
        records.push(this.record);
      }

      createGain() {
        const gain = { value: 1 };
        this.record.gain = gain;
        return { gain, connect: () => {} };
      }

      createBuffer(_channels: number, length: number, sampleRate: number) {
        const samples = new Float32Array(length);
        this.record.buffers.push(samples);
        this.record.sampleRates.push(sampleRate);
        return { getChannelData: () => samples };
      }

      createBufferSource() {
        const context = this;
        const source = {
          buffer: null as { getChannelData: () => Float32Array } | null,
          onended: null as (() => void) | null,
          connect: () => {},
          disconnect: () => {},
          start: (time: number) => context.record.starts.push(time),
          stop: () => context.record.stops.push(context.record.stops.length + 1),
        };
        return source;
      }

      resume() {
        this.state = "running";
        this.record.state = this.state;
        this.record.resumeCalls += 1;
        return Promise.resolve();
      }

      close() {
        this.state = "closed";
        this.record.state = this.state;
        this.record.closeCalls += 1;
        return Promise.resolve();
      }
    }

    Object.defineProperty(window, "AudioContext", {
      configurable: true,
      writable: true,
      value: FakeAudioContext,
    });
    Object.defineProperty(window, "RTCPeerConnection", {
      configurable: true,
      writable: true,
      value: undefined,
    });
    Object.assign(window, { browserAudioContexts: records });
  });
}

async function audioCommands(): Promise<AudioCommand[]> {
  return page.evaluate(() =>
    (window as unknown as AudioTestWindow).browserAudioCommands.filter(
      ({ command }) => command.type === "audio",
    ),
  );
}

async function requests(): Promise<AudioCommand[]> {
  return (await audioCommands()).filter(
    ({ command }) => command.type === "audio" && command.enabled,
  );
}

async function deliverAudio(requestId: number, samples: number[] = []) {
  await page.evaluate(
    ({ requestId, values }) => {
      const packet = new Uint8Array(960);
      packet.fill(128);
      values.forEach((value, index) => (packet[index] = value));
      (window as unknown as AudioTestWindow).browserAudioStream.audio({
        requestId,
        samples: packet,
      });
    },
    { requestId, values: samples },
  );
}

async function currentRequest(pageId: string) {
  const requestsForPage = (await requests()).filter((item) => item.pageId === pageId);
  const request = requestsForPage.at(-1)?.command;
  assert.ok(request?.type === "audio" && request.enabled);
  return request;
}

void test("audio starts on the viewer socket and decodes bounded 24 kHz playback", async () => {
  await page.getByRole("button", { name: "Join browser" }).click();
  const toggle = page.getByRole("button", { name: "Enable browser audio" });
  assert.equal(await toggle.getAttribute("aria-pressed"), "false");
  assert.equal(await page.getByRole("button", { name: "Browser audio volume" }).count(), 1);
  await toggle.click();

  const request = await currentRequest("first");
  assert.ok(request.requestId > 0);
  assert.equal(await page.evaluate(() => typeof RTCPeerConnection), "undefined");
  assert.equal(
    await page.getByRole("button", { name: "Mute browser audio" }).getAttribute("aria-busy"),
    "true",
  );

  // Unknown request IDs cannot start playback or change the waiting state.
  await deliverAudio(request.requestId + 1, [128, 129, 127]);
  assert.equal(
    await page.evaluate(() => (window as unknown as AudioTestWindow).browserAudioContexts.length),
    1,
  );
  assert.equal(
    await page.getByRole("button", { name: "Mute browser audio" }).getAttribute("aria-busy"),
    "true",
  );

  await deliverAudio(request.requestId, [128, 255, 1, 129, 127]);
  await page.getByText("Browser audio is on.").waitFor();
  const first = await page.evaluate(() => {
    const context = (window as unknown as AudioTestWindow).browserAudioContexts[0]!;
    return {
      state: context.state,
      resumeCalls: context.resumeCalls,
      sampleRate: context.sampleRates[0],
      samples: [...context.buffers[0]!.slice(0, 5)],
      start: context.starts[0],
    };
  });
  assert.equal(first.state, "running");
  assert.equal(first.resumeCalls, 1);
  assert.equal(first.sampleRate, 24_000);
  assert.deepEqual(first.samples.slice(0, 3), [0, 1, -1]);
  assert.ok(Math.abs(first.samples[3]! - 0.000175) < 0.000001);
  assert.equal(first.samples[4], -first.samples[3]!);
  assert.equal(first.start, 0.05);

  // Bursty packets never build an unbounded scheduled queue: stale scheduled
  // audio is dropped and playback catches up near the current time.
  await deliverAudio(request.requestId);
  await deliverAudio(request.requestId);
  await deliverAudio(request.requestId);
  const catchup = await page.evaluate(() => {
    const context = (window as unknown as AudioTestWindow).browserAudioContexts[0]!;
    return { starts: context.starts, stops: context.stops.length };
  });
  assert.deepEqual(catchup.starts, [0.05, 0.09, 0.13, 0.05]);
  assert.equal(catchup.stops, 3);

  await page.getByRole("button", { name: "Browser audio volume" }).click();
  const slider = page.getByRole("slider", { name: "Browser audio volume" });
  await slider.evaluate((element: HTMLInputElement) => {
    element.value = "37";
    element.dispatchEvent(new Event("input", { bubbles: true }));
  });
  await page.getByText("37%", { exact: true }).waitFor();
  assert.equal(
    await page.evaluate(
      () => (window as unknown as AudioTestWindow).browserAudioContexts[0]!.gain!.value,
    ),
    0.37,
  );

  await page.getByRole("button", { name: "Mute browser audio" }).click();
  const commands = await audioCommands();
  const stop = commands.at(-1)?.command;
  assert.ok(stop?.type === "audio" && !stop.enabled && stop.requestId > request.requestId);
  assert.equal(
    await page.getByRole("button", { name: "Enable browser audio" }).getAttribute("aria-pressed"),
    "false",
  );
  const stopped = await page.evaluate(() => {
    const context = (window as unknown as AudioTestWindow).browserAudioContexts[0]!;
    return { state: context.state, stops: context.stops.length };
  });
  assert.equal(stopped.state, "closed");
  assert.ok(stopped.stops >= 4);
});

void test("tab changes and reconnects stop old playback and resume with a fresh request", async () => {
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.getByRole("button", { name: "Enable browser audio" }).click();
  const first = await currentRequest("first");
  await deliverAudio(first.requestId, [129]);
  await page.getByText("Browser audio is on.").waitFor();

  await page.getByRole("tab", { name: "Second page" }).click();
  const second = await currentRequest("second");
  assert.ok(second.requestId > first.requestId);
  const commandsAfterSwitch = await audioCommands();
  assert.ok(
    commandsAfterSwitch.some(
      ({ pageId, command }) => pageId === "first" && command.type === "audio" && !command.enabled,
    ),
  );
  await deliverAudio(second.requestId, [130]);
  await page.getByText("Browser audio is on.").waitFor();
  assert.equal(
    await page.getByRole("button", { name: "Mute browser audio" }).getAttribute("aria-pressed"),
    "true",
  );

  await page.evaluate(() => (window as unknown as AudioTestWindow).browserAudioStream.close());
  await page.getByText("Waiting for the browser connection.").waitFor();
  const stopped = await page.evaluate(
    () => (window as unknown as AudioTestWindow).browserAudioContexts[0]!.stops.length,
  );
  assert.ok(stopped >= 2);
  await page.evaluate(() => (window as unknown as AudioTestWindow).browserAudioStream.reopen());
  const reconnected = await currentRequest("second");
  assert.ok(reconnected.requestId > second.requestId);
  await deliverAudio(reconnected.requestId, [131]);
  await page.getByText("Browser audio is on.").waitFor();

  await page.evaluate((requestId) => {
    (window as unknown as AudioTestWindow).browserAudioStream.control({
      type: "audio",
      requestId,
      error: true,
    });
  }, reconnected.requestId);
  await page.getByText("Browser audio is unavailable.").waitFor();
  assert.equal(
    await page.getByRole("button", { name: "Enable browser audio" }).getAttribute("aria-pressed"),
    "false",
  );
  assert.equal(
    await page.evaluate(
      () => (window as unknown as AudioTestWindow).browserAudioContexts[0]!.state,
    ),
    "closed",
  );

  await page.getByRole("button", { name: "Enable browser audio" }).click();
  const retry = await currentRequest("second");
  assert.ok(retry.requestId > reconnected.requestId);
});

void test("hiding the viewer tab closes its stream and returning resumes the selected page", async () => {
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.getByRole("tab", { name: "Second page" }).click();
  await page.getByRole("button", { name: "Enable browser audio" }).click();
  const before = await currentRequest("second");
  const input = page.getByRole("textbox", { name: "Input for Second page" });
  const hide = (hidden: boolean) =>
    page.evaluate((value) => {
      Object.defineProperty(document, "hidden", { configurable: true, value });
      document.dispatchEvent(new Event("visibilitychange"));
    }, hidden);
  await hide(true);
  await page.getByText("Waiting for the browser connection.").waitFor({ timeout: 2_000 });
  assert.equal(await input.isEditable(), false);
  assert.equal(
    await page.evaluate(() => (window as unknown as AudioTestWindow).browserAudioStream),
    undefined,
  );
  await hide(false);
  await page.waitForFunction(() => !!(window as unknown as AudioTestWindow).browserAudioStream);
  assert.ok((await currentRequest("second")).requestId > before.requestId);
  assert.equal(await input.isEditable(), true);
});

void test("missing the first audio packet times out and stops the server request", async () => {
  await page.clock.install();
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.getByRole("button", { name: "Enable browser audio" }).click();
  const request = await currentRequest("first");
  await page.clock.fastForward(5000);
  await page.getByText("Browser audio did not start.").waitFor();
  const firstStop = (await audioCommands()).at(-1)?.command;
  assert.ok(
    firstStop?.type === "audio" && !firstStop.enabled && firstStop.requestId > request.requestId,
  );

  await page.getByRole("button", { name: "Enable browser audio" }).click();
  const restarted = await currentRequest("first");
  await deliverAudio(restarted.requestId, [129]);
  await page.getByText("Browser audio is on.").waitFor();
  await page.clock.fastForward(1500);
  await page.getByText("Browser audio timed out.").waitFor();
  const lastStop = (await audioCommands()).at(-1)?.command;
  assert.ok(
    lastStop?.type === "audio" && !lastStop.enabled && lastStop.requestId > restarted.requestId,
  );
});
