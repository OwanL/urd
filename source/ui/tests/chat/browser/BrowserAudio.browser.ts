import assert from "node:assert/strict";
import { after, before, beforeEach, test } from "node:test";
import type { FakeAudioContext } from "./FakeAudioContext.ts";
import type { Page } from "playwright";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";
import type {
  BrowserAudioPacket,
  BrowserPageCommand,
} from "../../../src/chat/browser/BrowserPage.ts";

const fixture = viteBrowserFixture("BrowserAudioFixture", { mobileViewport: true });
let page: Page;
let url: string;

before(async () => {
  url = await fixture.url();
  page = await fixture.newPage({ after: () => {} });
});
after(() => page?.close());

beforeEach(async () => {
  await page.setViewportSize({ width: 1200, height: 800 });
  await page.goto(url);
});

interface AudioCommand {
  pageId: string;
  command: BrowserPageCommand;
}

interface AudioTestWindow {
  browserAudioCommands: AudioCommand[];
  browserAudioContexts: FakeAudioContext[];
  browserAudioStream: {
    control(reply: { type: "audio"; requestId: number; error: true }): void;
    audio(packet: BrowserAudioPacket): void;
    close(): void;
    reopen(): void;
  };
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

async function openVolume() {
  await page.getByRole("button", { name: "Browser audio volume" }).click();
  return page.getByRole("slider", { name: "Browser audio volume" });
}

void test("audio starts on the viewer socket and follows volume until muted", async () => {
  await page.getByRole("button", { name: "Join browser" }).click();
  const trigger = page.getByRole("button", { name: "Browser audio volume" });
  assert.equal(await page.getByRole("slider", { name: "Browser audio volume" }).count(), 0);
  const slider = await openVolume();
  assert.equal(await slider.inputValue(), "0");
  await slider.press("End");

  const request = await currentRequest("first");
  assert.ok(request.requestId > 0);
  assert.equal(await page.evaluate(() => typeof RTCPeerConnection), "undefined");
  assert.equal(await trigger.getAttribute("aria-busy"), "true");

  // Unknown request IDs cannot start playback or change the waiting state.
  await deliverAudio(request.requestId + 1, [128, 129, 127]);
  assert.equal(
    await page.evaluate(() => (window as unknown as AudioTestWindow).browserAudioContexts.length),
    1,
  );
  assert.equal(await trigger.getAttribute("aria-busy"), "true");

  await deliverAudio(request.requestId, [128, 255, 1, 129, 127]);
  await page.getByText("Browser audio is on.").waitFor();
  await slider.evaluate((element: HTMLInputElement) => {
    element.value = "37";
    element.dispatchEvent(new Event("input", { bubbles: true }));
  });
  assert.equal(await slider.getAttribute("aria-valuetext"), "37%");
  assert.equal(await page.getByText(/^\d+%$/).count(), 0);
  assert.equal(
    await page.evaluate(
      () => (window as unknown as AudioTestWindow).browserAudioContexts[0]!.gain!.value,
    ),
    0.37,
  );

  await slider.press("Home");
  const commands = await audioCommands();
  const stop = commands.at(-1)?.command;
  assert.ok(stop?.type === "audio" && !stop.enabled && stop.requestId > request.requestId);
  assert.equal(await slider.inputValue(), "0");
  const stopped = await page.evaluate(() => {
    const context = (window as unknown as AudioTestWindow).browserAudioContexts[0]!;
    return { state: context.state, stops: context.stops };
  });
  assert.equal(stopped.state, "closed");
  assert.equal(stopped.stops, 1);
});

void test("dragging volume starts one stream without moving the viewer", async () => {
  await page.getByRole("button", { name: "Join browser" }).click();
  const slider = await openVolume();

  const panel = page.locator(".browser-viewer-panel");
  const before = await panel.boundingBox();
  const range = await slider.boundingBox();
  assert.ok(before && range);
  const x = range.x + range.width / 2;
  await page.mouse.move(x, range.y + range.height * 0.85);
  await page.mouse.down();
  await page.mouse.move(x, range.y + range.height * 0.4, { steps: 5 });
  await page.mouse.up();
  assert.deepEqual(await panel.boundingBox(), before);
  const volume = Number(await slider.inputValue());
  assert.ok(volume > 50 && volume < 70, "volume follows the drag");
  assert.equal((await requests()).length, 1);
  await slider.press("Escape");
  await slider.waitFor({ state: "detached" });
  await openVolume();
  assert.equal(Number(await slider.inputValue()), volume);
  assert.equal((await requests()).length, 1);

  await page.evaluate(() => (window as unknown as AudioTestWindow).browserAudioStream.close());
  await page.getByText("Waiting for the browser connection.").waitFor();
  await slider.press("Home");
  await page.evaluate(() => (window as unknown as AudioTestWindow).browserAudioStream.reopen());
  await page.getByText("Browser audio is off.").waitFor();
  assert.equal((await requests()).length, 1, "muting while disconnected cancels reconnect");
});

void test("the volume popup contains just a focused vertical slider", async () => {
  await page.setViewportSize({ width: 360, height: 800 });
  await page.getByRole("button", { name: "Join browser" }).click();
  const trigger = page.getByRole("button", { name: "Browser audio volume" });
  await trigger.click();
  const dialog = page.getByRole("dialog", { name: "Browser audio volume" });
  const slider = dialog.getByRole("slider", { name: "Browser audio volume" });
  assert.equal(await dialog.locator("button, svg").count(), 0);
  const range = await slider.boundingBox();
  assert.ok(range && range.height > range.width);
  assert.equal(await slider.getAttribute("aria-orientation"), "vertical");
  assert.ok(await slider.evaluate((element) => element === document.activeElement));
  assert.equal((await requests()).length, 0, "opening the popover leaves audio off");

  const before = Number(await slider.inputValue());
  await page.keyboard.press("ArrowUp");
  assert.equal(Number(await slider.inputValue()), before + 1);
  assert.equal(
    await slider.evaluate((element) => getComputedStyle(element).backgroundSize),
    "2px 100%",
    "the keyboard focus cue must not replace the volume track",
  );
  await deliverAudio((await currentRequest("first")).requestId);
  await page.getByText("Browser audio is on.").waitFor();
  await page.keyboard.press("Home");
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "detached" });
  assert.ok(await trigger.evaluate((element) => element === document.activeElement));
  await page.getByText("Browser audio is off.").waitFor();
  assert.equal((await requests()).length, 1);
});

void test("tab changes and reconnects stop old playback and resume with a fresh request", async () => {
  await page.getByRole("button", { name: "Join browser" }).click();
  const slider = await openVolume();
  await slider.press("End");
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
  await openVolume();
  assert.equal(await slider.inputValue(), "100");

  await page.evaluate(() => (window as unknown as AudioTestWindow).browserAudioStream.close());
  await page.getByText("Waiting for the browser connection.").waitFor();
  const stopped = await page.evaluate(
    () => (window as unknown as AudioTestWindow).browserAudioContexts[0]!.stops,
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
  assert.equal(await slider.inputValue(), "0");
  assert.equal(
    await page.evaluate(
      () => (window as unknown as AudioTestWindow).browserAudioContexts[0]!.state,
    ),
    "closed",
  );

  // Exercise both timeout messages through the existing viewer and socket.
  await page.clock.install();
  let previous = reconnected.requestId;
  for (const streaming of [false, true]) {
    await slider.press("End");
    const retry = await currentRequest("second");
    assert.ok(retry.requestId > previous);
    if (streaming) {
      await deliverAudio(retry.requestId);
      await page.getByText("Browser audio is on.").waitFor();
    }
    await page.clock.fastForward(10_000);
    const error = streaming ? "Browser audio timed out." : "Browser audio did not start.";
    await page.getByText(error).waitFor();
    assert.equal(await slider.inputValue(), "0");
    const stop = (await audioCommands()).at(-1)!;
    assert.equal(stop.pageId, "second");
    assert.ok(stop.command.type === "audio" && !stop.command.enabled);
    assert.ok(stop.command.requestId > retry.requestId);
    previous = stop.command.requestId;
  }
});
