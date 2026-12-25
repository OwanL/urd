import { render } from "preact";
import { useState } from "preact/hooks";
import {
  startMotionPreference,
  useMotionPreference,
} from "../../../src/preferences/MotionPreference.ts";
import { PreferencesClient } from "../../../src/preferences/PreferencesClient.ts";
import { usePreferences } from "../../../src/preferences/usePreferences.ts";
import { UiPreferenceSwitch } from "../../../src/settings/UiPreferenceSwitch.tsx";
import { useAttentionSounds } from "../../../src/workspace/activity/useAttentionSounds.ts";
import { useSessionEvents } from "../../../src/workspace/activity/useSessionEvents.ts";

const tab = "chat";
const open = [tab];
const noop = () => {};
const isClosed = () => false;
const frequencies: number[] = [];
const registrations: unknown[] = [];
let stream: ReadableStreamDefaultController<Uint8Array>;
let streamCount = 0;
function send(name: string, data: object) {
  stream.enqueue(new TextEncoder().encode(`event: ${name}\ndata: ${JSON.stringify(data)}\n\n`));
}

const originalStart = OscillatorNode.prototype.start;
OscillatorNode.prototype.start = function (when?: number) {
  frequencies.push(this.frequency.value);
  originalStart.call(this, when);
};

const fetchFromServer = window.fetch.bind(window);
window.fetch = async (input, init) => {
  const path = new URL(String(input), location.href).pathname;
  if (path === "/api/events") {
    const body = new ReadableStream<Uint8Array>({
      start(controller) {
        stream = controller;
        streamCount++;
        send("connected", { stream: `stream-${streamCount}`, boot: "host" });
      },
    });
    return new Response(body, { headers: { "Content-Type": "text/event-stream" } });
  }
  if (path.startsWith("/api/events/")) {
    registrations.push(JSON.parse(String(init?.body)));
    return new Response(null, { status: 204 });
  }
  if (path === "/api/workspace/tabs")
    return Response.json({ revision: 0, tabs: [tab], pinnedCount: 0 });
  if (path === "/api/sessions") return Response.json({ sessionIds: [tab], nextCursor: null });
  return fetchFromServer(input, init);
};

const preferences = new PreferencesClient(new URL(location.href));
startMotionPreference();

function Fixture() {
  const state = usePreferences(preferences);
  useMotionPreference(state.ui.alwaysAnimate);
  const playSound = useAttentionSounds(state.ui.attentionSounds);
  const [tabs, setTabs] = useState(open);
  const events = useSessionEvents(
    noop,
    noop,
    isClosed,
    true,
    tabs,
    tabs[0] ?? null,
    noop,
    playSound,
  );
  return (
    <>
      <button type="button">Use Urd</button>
      <UiPreferenceSwitch
        state={state}
        preference="attentionSounds"
        label="Question and completion sounds"
      />
      <UiPreferenceSwitch state={state} preference="alwaysAnimate" label="Always animate" />
      <button type="button" onClick={() => setTabs([])}>
        Close chat
      </button>
      <output data-refresh={Object.keys(events.browserRefresh).join(",")}>
        {events.provisioning}
      </output>
    </>
  );
}

export const fixture = {
  send,
  frequencies,
  registrations,
  setHidden(hidden: boolean) {
    Object.defineProperty(document, "hidden", { configurable: true, value: hidden });
    document.dispatchEvent(new Event("visibilitychange"));
  },
  get streamCount() {
    return streamCount;
  },
};

declare global {
  interface Window {
    attentionFixture: typeof fixture;
  }
}
window.attentionFixture = fixture;
render(<Fixture />, document.body);
