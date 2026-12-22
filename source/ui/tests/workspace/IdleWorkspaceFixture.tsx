import { render } from "preact";
import "../../src/base.css";
import { ProviderClient } from "../../src/providers/ProviderClient.ts";
import { Workspace } from "../../src/workspace/Workspace.tsx";
import { FixtureTranscript, fetchFixtureSnapshot } from "../chat/transcript/FixtureTranscript.ts";

const encoder = new TextEncoder();
let stream: ReadableStreamDefaultController<Uint8Array>;
let revision = 0;
let streamAvailable = true;
declare global {
  interface Window {
    setIdleFixtureStreamAvailable: (available: boolean) => void;
  }
}
window.setIdleFixtureStreamAvailable = (available) => {
  if (!available && streamAvailable) stream.close();
  streamAvailable = available;
};
function send(event: string, data: object) {
  stream.enqueue(encoder.encode(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`));
}
const fetchFromServer = window.fetch.bind(window);
const transcript = new FixtureTranscript(send, (session) =>
  fetchFixtureSnapshot(fetchFromServer, session),
);
window.fetch = async (input, init) => {
  const path = new URL(String(input), location.href).pathname;
  if (path === "/api/events") {
    if (!streamAvailable) return new Response(null, { status: 503 });
    const body = new ReadableStream<Uint8Array>({
      start(controller) {
        stream = controller;
        send("connected", { stream: "fixture", boot: "fixture" });
      },
    });
    return new Response(body, { headers: { "Content-Type": "text/event-stream" } });
  }
  if (path === "/api/events/fixture/transcript") return transcript.register(init?.body);
  if (path === "/api/events/fixture") {
    const { open } = JSON.parse(String(init?.body)) as { open: string[] };
    for (const session of open)
      send("status", { session, boot: "fixture", version: ++revision, status: "idle" });
    return new Response(null, { status: 204 });
  }
  return fetchFromServer(input, init);
};
render(<Workspace providerClient={new ProviderClient(new URL(location.href))} />, document.body);
