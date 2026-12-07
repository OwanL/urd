import { render } from "preact";
import { ProviderClient } from "../../providers/ProviderClient.ts";
import { Workspace } from "../../workspace/Workspace.tsx";
import { sessionId, snapshot } from "../workspace/WorkspaceCommandsFixture.ts";
import { FixtureTranscript } from "./FixtureTranscript.ts";
import "../../base.css";

const otherId = "10000000-0000-0000-0000-000000000002";
const sessions = new Map([
  [sessionId, "First chat"],
  [otherId, "Second chat"],
]);
const encoder = new TextEncoder();
let stream: ReadableStreamDefaultController<Uint8Array>;
const pendingCloses = new Map<string, (response: Response) => void>();
let revision = 0;
let tabReads = 0;
const tabsKey = "fixture.workspace.tabs";
type Tabs = { revision: number; tabs: string[]; pinnedCount: number };

function readTabs(): Tabs {
  const saved = localStorage.getItem(tabsKey);
  return saved
    ? (JSON.parse(saved) as Tabs)
    : { revision: 0, tabs: [...sessions.keys()], pinnedCount: 0 };
}

function writeTabs(tabs: Tabs) {
  localStorage.setItem(tabsKey, JSON.stringify(tabs));
  send("workspace-tabs-changed", {});
}

window.addEventListener("storage", (event) => {
  if (event.key === tabsKey && stream && !document.hidden) send("workspace-tabs-changed", {});
});

function send(event: string, data: object) {
  stream.enqueue(encoder.encode(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`));
}

const fetchFromServer = window.fetch.bind(window);
const transcript = new FixtureTranscript(send, (id) =>
  Promise.resolve(sessions.has(id) ? snapshot({ sessionId: id, title: sessions.get(id)! }) : null),
);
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
  if (path === "/api/events/fixture/transcript") return transcript.register(init?.body);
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
  if (path === "/api/workspace/tabs") {
    const tabs = readTabs();
    if (!init?.method || init.method === "GET") {
      tabReads++;
      return Response.json(tabs);
    }
    const command = JSON.parse(String(init.body)) as {
      revision: number;
      sessionId: string;
      pinned?: boolean;
      beforeId?: string | null;
    };
    if (command.revision !== tabs.revision) return Response.json(tabs, { status: 409 });
    const index = tabs.tabs.indexOf(command.sessionId);
    if (index < 0 || (command.beforeId && !tabs.tabs.includes(command.beforeId)))
      return Response.json(tabs, { status: 409 });
    const wasPinned = index < tabs.pinnedCount;
    if (command.pinned === wasPinned || command.beforeId === command.sessionId)
      return Response.json(tabs);
    tabs.tabs.splice(index, 1);
    if (command.pinned !== undefined) {
      if (wasPinned) tabs.pinnedCount--;
      tabs.tabs.splice(tabs.pinnedCount, 0, command.sessionId);
      if (command.pinned) tabs.pinnedCount++;
    } else {
      const before = command.beforeId ? tabs.tabs.indexOf(command.beforeId) : tabs.tabs.length;
      const destination = wasPinned
        ? Math.min(before, tabs.pinnedCount - 1)
        : Math.max(before, tabs.pinnedCount);
      if (destination === index) return Response.json(readTabs());
      tabs.tabs.splice(destination, 0, command.sessionId);
    }
    tabs.revision++;
    writeTabs(tabs);
    return Response.json(tabs);
  }
  if (path === "/api/sessions")
    return Response.json({ sessionIds: [...sessions.keys()], nextCursor: null });
  if (path === "/api/sessions/snoozed")
    return Response.json({ now: new Date().toISOString(), sessions: [] });
  if (path === "/api/providers") return Response.json([]);
  if (path === "/api/preferences") return Response.json(null);
  const session = /^\/api\/sessions\/([^/]+)\/(close|snapshot|user-questions)$/.exec(path);
  if (session) {
    const id = session[1]!;
    const operation = session[2];
    const title = sessions.get(id);
    if (!title) return new Response(null, { status: 404 });
    if (operation === "close") {
      const response = await new Promise<Response>((resolve) => {
        pendingCloses.set(id, resolve);
      });
      if (response.ok) {
        sessions.delete(id);
        const tabs = readTabs();
        const index = tabs.tabs.indexOf(id);
        if (index >= 0) {
          tabs.tabs.splice(index, 1);
          if (index < tabs.pinnedCount) tabs.pinnedCount--;
          tabs.revision++;
          writeTabs(tabs);
        }
      }
      return response;
    }
    if (operation === "snapshot") return Response.json(snapshot({ sessionId: id, title }));
    return Response.json([]);
  }
  return fetchFromServer(input, init);
};

const fixture = {
  get savedTabIds() {
    return readTabs().tabs;
  },
  get tabReads() {
    return tabReads;
  },
  setHidden(hidden: boolean) {
    Object.defineProperty(document, "hidden", { configurable: true, value: hidden });
    document.dispatchEvent(new Event("visibilitychange"));
  },
  get closePending() {
    return pendingCloses.size;
  },
  settleClose(status: 204 | 409, count?: number, id = pendingCloses.keys().next().value) {
    if (!id) throw new Error("No close is pending");
    const complete = pendingCloses.get(id);
    if (!complete) throw new Error(`No close is pending for ${id}`);
    pendingCloses.delete(id);
    const headers =
      count === undefined
        ? undefined
        : { "X-Urd-Closed-Day": "2026-12-07", "X-Urd-Closed-Today": String(count) };
    complete(new Response(null, { status, ...(headers && { headers }) }));
  },
};

declare global {
  interface Window {
    optimisticClose: typeof fixture;
  }
}
window.optimisticClose = fixture;
render(<Workspace providerClient={new ProviderClient(new URL(location.href))} />, document.body);
