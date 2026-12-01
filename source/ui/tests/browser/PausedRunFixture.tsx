import { render } from "preact";
import "../../base.css";
import { ProviderClient } from "../../providers/ProviderClient.ts";
import { Workspace } from "../../workspace/Workspace.tsx";

const encoder = new TextEncoder();
let stream: ReadableStreamDefaultController<Uint8Array>;
let revision = 0;
declare global {
  interface Window {
    pausedRunFixture: { notify: (session: string, status: string) => void };
  }
}
window.pausedRunFixture = {
  notify(session, status) {
    send("status", { session, boot: "fixture", version: ++revision, status });
    send("change", { session, boot: "fixture", version: ++revision });
  },
};
function send(event: string, data: object) {
  stream.enqueue(encoder.encode(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`));
}
const fetchFromServer = window.fetch.bind(window);
window.fetch = async (input, init) => {
  const path = new URL(String(input), location.href).pathname;
  if (path === "/api/events") {
    const body = new ReadableStream<Uint8Array>({
      start(controller) {
        stream = controller;
        send("connected", { stream: "fixture", boot: "fixture" });
      },
    });
    return new Response(body, { headers: { "Content-Type": "text/event-stream" } });
  }
  if (path === "/api/events/fixture") {
    const { open, watched } = JSON.parse(String(init?.body)) as {
      open: string[];
      watched: string[];
    };
    for (const session of open)
      send("status", { session, boot: "fixture", version: ++revision, status: "running" });
    for (const session of watched)
      send("change", { session, boot: "fixture", version: ++revision });
    return new Response(null, { status: 204 });
  }
  return fetchFromServer(input, init);
};
render(<Workspace providerClient={new ProviderClient(new URL(location.href))} />, document.body);
