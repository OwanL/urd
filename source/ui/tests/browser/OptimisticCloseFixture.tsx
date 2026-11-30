import { render } from "preact";
import { ProviderClient } from "../../providers/ProviderClient.ts";
import type { TranscriptHistoryPage } from "../../sessions/transcript/Messages.ts";
import { Workspace } from "../../workspace/Workspace.tsx";
import { sessionId, snapshot } from "../workspace/WorkspaceCommandsFixture.ts";
import "../../base.css";

const otherId = "10000000-0000-0000-0000-000000000002";
const sessions = new Map([
  [sessionId, "First chat"],
  [otherId, "Second chat"],
]);
const encoder = new TextEncoder();
let stream: ReadableStreamDefaultController<Uint8Array>;
let completeClose: ((response: Response) => void) | undefined;
let revision = 0;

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
    const { open } = JSON.parse(String(init?.body)) as { open: string[] };
    for (const id of open)
      send("status", {
        session: id,
        boot: "fixture",
        version: ++revision,
        status: sessions.has(id) ? "idle" : "unavailable",
        title: sessions.get(id),
      });
    return new Response(null, { status: 204 });
  }
  if (path === "/api/sessions")
    return Response.json({ sessionIds: [...sessions.keys()], nextCursor: null });
  if (path === "/api/sessions/snoozed")
    return Response.json({ now: new Date().toISOString(), sessions: [] });
  if (path === "/api/providers") return Response.json([]);
  if (path === "/api/preferences") return Response.json(null);
  const session = /^\/api\/sessions\/([^/]+)\/(close|snapshot|history|user-questions)$/.exec(path);
  if (session) {
    const id = session[1]!;
    const operation = session[2];
    const title = sessions.get(id);
    if (!title) return new Response(null, { status: 404 });
    if (operation === "close") {
      const response = await new Promise<Response>((resolve) => {
        completeClose = resolve;
      });
      if (response.ok) sessions.delete(id);
      return response;
    }
    if (operation === "snapshot") return Response.json(snapshot({ sessionId: id, title }));
    if (operation === "history")
      return Response.json({
        sessionId: id,
        historyRevision: snapshot().historyRevision,
        entries: [],
        toolLabels: {},
        hasBefore: false,
        hasAfter: false,
        settlements: [],
      } satisfies TranscriptHistoryPage);
    return Response.json([]);
  }
  return fetchFromServer(input, init);
};

const fixture = {
  get closePending() {
    return completeClose !== undefined;
  },
  settleClose(status: 204 | 409) {
    completeClose?.(new Response(null, { status }));
    completeClose = undefined;
  },
};

declare global {
  interface Window {
    optimisticClose: typeof fixture;
  }
}
window.optimisticClose = fixture;
render(<Workspace providerClient={new ProviderClient(new URL(location.href))} />, document.body);
