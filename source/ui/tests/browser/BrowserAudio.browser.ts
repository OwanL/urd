import assert from "node:assert/strict";
import { before, beforeEach, test } from "node:test";
import type { Page } from "playwright";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";
import type { BrowserPageCommand } from "../../chat/browser/BrowserPage.ts";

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
  await installPeerStub();
});

interface AudioCommand {
  pageId: string;
  command: BrowserPageCommand;
}

interface AudioTestWindow {
  browserAudioCommands: AudioCommand[];
  browserAudioPeers: Array<{
    configuration: { iceServers?: unknown[] };
    transceivers: Array<{ kind: string; direction: string }>;
    localDescription: { type: string; sdp: string } | null;
    remoteDescription: { type: string; sdp: string } | null;
    closed: boolean;
  }>;
  browserAudioStream: {
    control(reply: { type: "audio"; requestId: number; answer: string | null }): void;
    close(): void;
    reopen(): void;
  };
  browserAudioGetUserMediaCalls: number;
}

async function installPeerStub() {
  await page.evaluate(() => {
    const peers: AudioTestWindow["browserAudioPeers"] = [];
    const contexts: AudioContext[] = [];
    let getUserMediaCalls = 0;

    class FakePeer {
      configuration: { iceServers?: unknown[] };
      transceivers: Array<{ kind: string; direction: string }> = [];
      localDescription: { type: string; sdp: string } | null = null;
      remoteDescription: { type: string; sdp: string } | null = null;
      connectionState = "new";
      iceGatheringState = "new";
      onicegatheringstatechange: (() => void) | null = null;
      ontrack: ((event: { track: MediaStreamTrack }) => void) | null = null;
      onconnectionstatechange: (() => void) | null = null;
      closed = false;

      constructor(configuration: { iceServers?: unknown[] }) {
        this.configuration = configuration;
        peers.push(this);
      }

      addTransceiver(kind: string, init: { direction: string }) {
        this.transceivers.push({ kind, direction: init.direction });
        return {};
      }

      setLocalDescription() {
        this.localDescription = { type: "offer", sdp: "raw local SDP" };
        this.iceGatheringState = "complete";
        this.onicegatheringstatechange?.();
        return Promise.resolve();
      }

      setRemoteDescription(description: { type: string; sdp: string }) {
        this.remoteDescription = description;
        this.connectionState = "connected";
        this.onconnectionstatechange?.();
        const context = new AudioContext();
        contexts.push(context);
        const track = context.createMediaStreamDestination().stream.getAudioTracks()[0]!;
        this.ontrack?.({ track });
        return Promise.resolve();
      }

      close() {
        this.closed = true;
        this.connectionState = "closed";
        this.onconnectionstatechange?.();
      }
    }

    Object.defineProperty(window, "RTCPeerConnection", {
      configurable: true,
      writable: true,
      value: FakePeer,
    });
    HTMLMediaElement.prototype.play = function () {
      return Promise.resolve();
    };
    if (navigator.mediaDevices)
      Object.defineProperty(navigator.mediaDevices, "getUserMedia", {
        configurable: true,
        value: () => {
          getUserMediaCalls += 1;
          return Promise.reject(new Error("Unexpected microphone access."));
        },
      });
    Object.assign(window, {
      browserAudioPeers: peers,
      browserAudioContexts: contexts,
    });
    Object.defineProperty(window, "browserAudioGetUserMediaCalls", {
      configurable: true,
      get: () => getUserMediaCalls,
    });
  });
}

async function audioCommands() {
  return page.evaluate(() =>
    (window as unknown as AudioTestWindow).browserAudioCommands.filter(
      ({ command }) => command.type === "audio",
    ),
  );
}

async function waitForOffer(count: number) {
  await page.waitForFunction((expected) => {
    const commands = (window as unknown as AudioTestWindow).browserAudioCommands;
    return (
      commands.filter(({ command }) => command.type === "audio" && command.offer !== null).length >=
      expected
    );
  }, count);
}

async function answerOffer(index: number, answer: string | null) {
  const command = (await audioCommands()).filter(
    ({ command }) => command.type === "audio" && command.offer !== null,
  )[index]?.command;
  assert.ok(command?.type === "audio" && command.offer !== null);
  await page.evaluate(
    ({ requestId, answer }) =>
      (window as unknown as AudioTestWindow).browserAudioStream.control({
        type: "audio",
        requestId,
        answer,
      }),
    { requestId: command.requestId, answer },
  );
}

void test("audio stays off until asked, negotiates recvonly without a microphone, and stops on mute", async () => {
  await page.getByRole("button", { name: "Join browser" }).click();
  const toggle = page.getByRole("button", { name: "Enable browser audio" });
  assert.equal(await toggle.getAttribute("aria-pressed"), "false");
  assert.equal(await page.getByRole("button", { name: "Browser audio volume" }).count(), 1);
  await toggle.click();
  await waitForOffer(1);

  const first = await page.evaluate(() => {
    const fake = (window as unknown as AudioTestWindow).browserAudioPeers[0]!;
    return {
      configuration: fake.configuration,
      transceivers: fake.transceivers,
      localDescription: fake.localDescription,
      getUserMediaCalls: (window as unknown as AudioTestWindow).browserAudioGetUserMediaCalls,
    };
  });
  assert.deepEqual(first.configuration.iceServers, []);
  assert.deepEqual(first.transceivers, [{ kind: "audio", direction: "recvonly" }]);
  assert.equal(first.localDescription?.sdp, "raw local SDP");
  assert.equal(first.getUserMediaCalls, 0);

  const offer = (await audioCommands()).find(
    ({ command }) => command.type === "audio" && command.offer !== null,
  )?.command;
  assert.equal(offer?.type, "audio");
  if (offer?.type !== "audio") throw new Error("Audio offer not sent.");
  assert.equal(offer.offer, "raw local SDP");
  await answerOffer(0, "raw remote SDP");
  await page.getByText("Browser audio is on.").waitFor();
  assert.equal(
    await page.getByRole("button", { name: "Mute browser audio" }).getAttribute("aria-pressed"),
    "true",
  );
  const appliedAnswer = await page.evaluate(
    () => (window as unknown as AudioTestWindow).browserAudioPeers[0]?.remoteDescription?.sdp,
  );
  assert.equal(appliedAnswer, "raw remote SDP");

  await page.getByRole("button", { name: "Mute browser audio" }).click();
  await page.waitForFunction(() =>
    (window as unknown as AudioTestWindow).browserAudioCommands.some(
      ({ command }) => command.type === "audio" && command.offer === null,
    ),
  );
  const stop = (await audioCommands()).find(
    ({ command }) => command.type === "audio" && command.offer === null,
  )?.command;
  assert.ok(stop?.type === "audio" && stop.requestId > 0);
  assert.equal(
    await page.getByRole("button", { name: "Enable browser audio" }).getAttribute("aria-pressed"),
    "false",
  );
});

void test("audio follows the selected tab and keeps volume/control state while open", async () => {
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.getByRole("button", { name: "Enable browser audio" }).click();
  await waitForOffer(1);
  await answerOffer(0, "first answer");
  await page.getByText("Browser audio is on.").waitFor();

  await page.getByRole("button", { name: "Browser audio volume" }).click();
  const slider = page.getByRole("slider", { name: "Browser audio volume" });
  await slider.evaluate((element: HTMLInputElement) => {
    element.value = "37";
    element.dispatchEvent(new Event("input", { bubbles: true }));
  });
  await page.getByText("37%", { exact: true }).waitFor();

  await page.getByRole("tab", { name: "Second page" }).click();
  await waitForOffer(2);
  const currentToggle = page.getByRole("button", { name: "Mute browser audio" });
  assert.equal(await currentToggle.getAttribute("aria-pressed"), "true");
  const commands = await audioCommands();
  assert.ok(
    commands.some(
      ({ pageId, command }) =>
        pageId === "first" && command.type === "audio" && command.offer === null,
    ),
    "the previous page receives a stop message",
  );
  assert.ok(
    commands.some(
      ({ pageId, command }) =>
        pageId === "second" && command.type === "audio" && command.offer !== null,
    ),
    "the selected page renegotiates audio",
  );

  await page.getByRole("button", { name: "Browser audio volume" }).click();
  assert.equal(await page.getByRole("slider", { name: "Browser audio volume" }).inputValue(), "37");
  await page.getByRole("tab", { name: "Second page" }).click();
  assert.equal(await page.getByRole("button", { name: "Mute browser audio" }).count(), 1);
  assert.equal(await page.getByRole("button", { name: "Browser audio volume" }).count(), 1);

  await answerOffer(1, "second answer");
  await page.getByText("Browser audio is on.").waitFor();
  await page.getByRole("button", { name: "Minimize viewer" }).click();
  await page.locator(".browser-viewer-panel").waitFor({ state: "detached" });
  assert.equal(await page.getByRole("button", { name: "Browser audio volume" }).count(), 0);
  const peerStates = await page.evaluate(() =>
    (window as unknown as AudioTestWindow).browserAudioPeers.map((peer) => peer.closed),
  );
  assert.deepEqual(peerStates, [true, true]);
});

void test("socket reconnect renegotiates enabled audio and server failure remains actionable", async () => {
  await page.getByRole("button", { name: "Join browser" }).click();
  await page.getByRole("button", { name: "Enable browser audio" }).click();
  await waitForOffer(1);
  await page.evaluate(() => (window as unknown as AudioTestWindow).browserAudioStream.close());
  await page.getByText("Waiting for the browser connection.").waitFor();
  await page.evaluate(() => (window as unknown as AudioTestWindow).browserAudioStream.reopen());
  await waitForOffer(2);
  await answerOffer(1, null);
  await page.getByText("Browser audio is unavailable.").waitFor();
  const retry = page.getByRole("button", { name: "Enable browser audio" });
  assert.equal(await retry.getAttribute("aria-pressed"), "false");
  await retry.click();
  await waitForOffer(3);
});
