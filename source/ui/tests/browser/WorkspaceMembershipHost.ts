import type { IncomingMessage, ServerResponse } from "node:http";
import { json } from "node:stream/consumers";
import type { TestContext } from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer } from "vite";
import type { TranscriptHistoryPage } from "../../sessions/transcript/Messages.ts";
import { firstExecutionId, selection, snapshot } from "../workspace/WorkspaceCommandsFixture.ts";

export const registrationLimit = 128;
const pageSize = 60;
const boot = "membership-fixture";
const fixturePath = "/workspace-membership-test";
export const chatId = (number: number) =>
  `10000000-0000-0000-0000-${String(number).padStart(12, "0")}`;
const title = (id: string) => `Chat ${Number(id.slice(-12))}`;
type Invalidation = "sessions-changed" | "workspace-tabs-changed";

function sse(event: string, data: object = {}) {
  return `event: ${event}\ndata: ${JSON.stringify(data)}\n\n`;
}

class View {
  stream: ServerResponse | null = null;
  connections = 0;
  open: string[] = [];
  listReads = 0;
  usageReads: string[] = [];
  holdConnection = false;
  rejectFirstList = false;
  listGate: { started: () => void; released: Promise<void> } | null = null;
}

function deferred() {
  let resolve!: () => void;
  const promise = new Promise<void>((complete) => {
    resolve = complete;
  });
  return { promise, resolve };
}

function sendJson(response: ServerResponse, data: unknown) {
  response.writeHead(200, { "Content-Type": "application/json" }).end(JSON.stringify(data));
}

function history(sessionId: string): TranscriptHistoryPage {
  const historyRevision = snapshot().historyRevision;
  return {
    sessionId,
    historyRevision,
    entries:
      sessionId === chatId(1)
        ? Array.from({ length: 40 }, (_, index) => ({
            entry: {
              executionId: firstExecutionId,
              entryId: `marker-${index}`,
              kind: "compaction",
              historyRevision,
            },
            createdAt: null,
            text: null,
            tool: null,
            compaction: {
              reason: "manual",
              estimatedContextTokensBefore: 100,
              estimatedContextTokensAfter: 50,
            },
          }))
        : [],
    toolLabels: {},
    hasBefore: false,
    hasAfter: false,
    settlements: [],
  };
}

export async function startMembershipHost(t: TestContext, initialSessions: string[]) {
  const sessions = new Set(initialSessions);
  const views = new Map<string, View>();
  const releaseOnCleanup = new Set<() => void>();
  const closed: string[] = [];
  const statuses = new Map<string, { status: string; question: boolean }>();
  let version = 0;
  let revision = 0;
  let pinned: string | null = null;
  const server = await createServer({
    configFile: false,
    optimizeDeps: { noDiscovery: true },
    server: { host: "127.0.0.1", port: 0 },
    appType: "custom",
  });
  server.middlewares.use((request, response, next) => {
    const url = new URL(request.url!, "http://127.0.0.1");
    if (url.pathname === fixturePath) {
      response.setHeader("Content-Type", "text/html");
      response.end(
        '<!doctype html><script type="module" src="/tests/browser/WorkspaceMembershipFixture.tsx"></script>',
      );
      return;
    }
    if (!url.pathname.startsWith("/api/")) return next();
    const view = views.get(String(request.headers["x-membership-view"]));
    if (!view) {
      response.writeHead(400).end();
      return;
    }
    void handleApi(request, response, url, view).catch(next);
  });
  let browser: Browser | undefined;
  // End owned streams and unblock held responses before Vite waits for active requests.
  t.after(async () => {
    for (const release of releaseOnCleanup) release();
    for (const view of views.values()) view.stream?.end();
    await browser?.close();
    await server.close();
  });
  await server.listen();
  const fixtureBrowser = await chromium.launch();
  browser = fixtureBrowser;

  async function handleApi(
    request: IncomingMessage,
    response: ServerResponse,
    url: URL,
    view: View,
  ) {
    const path = url.pathname;
    if (path === "/api/events" && request.method === "GET") {
      view.stream = response;
      view.connections++;
      response.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-store" });
      if (!view.holdConnection)
        response.write(sse("connected", { stream: `${boot}-${view.connections}`, boot }));
      response.once("close", () => {
        if (view.stream === response) view.stream = null;
      });
      return;
    }
    if (path === `/api/events/${boot}-${view.connections}` && request.method === "POST") {
      const { open, watched } = (await json(request)) as { open: string[]; watched: string[] };
      if (open.length > registrationLimit) {
        response.writeHead(400).end();
        return;
      }
      view.open = open;
      for (const session of open) {
        view.stream?.write(
          sse("status", {
            session,
            boot,
            version: ++version,
            status: sessions.has(session)
              ? (statuses.get(session)?.status ?? "idle")
              : "unavailable",
            hasPendingUserQuestion: statuses.get(session)?.question ?? false,
            title: title(session),
          }),
        );
      }
      for (const session of watched)
        view.stream?.write(sse("change", { session, boot, version: ++version }));
      response.writeHead(204).end();
      return;
    }
    if (path === "/api/sessions" && request.method === "GET") {
      const cursor = url.searchParams.get("cursor");
      const start = Number(cursor ?? 0);
      const listed = [...sessions].reverse();
      if (!cursor && ++view.listReads === 1 && view.rejectFirstList) {
        response.writeHead(503).end();
        return;
      }
      if (!cursor && view.listGate) {
        const gate = view.listGate;
        view.listGate = null;
        gate.started();
        await gate.released;
      }
      sendJson(response, {
        sessionIds: listed.slice(start, start + pageSize),
        nextCursor: start + pageSize < listed.length ? String(start + pageSize) : null,
      });
      return;
    }
    if (path === "/api/workspace/tabs" && request.method === "GET") {
      const tabs = [...sessions];
      if (pinned && tabs.includes(pinned)) {
        tabs.splice(tabs.indexOf(pinned), 1);
        tabs.unshift(pinned);
      }
      sendJson(response, { revision, tabs, pinnedCount: pinned && tabs[0] === pinned ? 1 : 0 });
      return;
    }
    if (path === "/api/sessions/snoozed")
      return sendJson(response, { now: new Date().toISOString(), sessions: [] });
    if (path === "/api/preferences") return sendJson(response, null);
    if (path === "/api/usage") {
      if (url.searchParams.get("detail") === "false")
        view.usageReads.push(url.searchParams.get("sessionId") ?? "");
      return sendJson(response, {
        totals: {
          costUsd: 1.23,
          requests: 1,
          estimatedRequests: 0,
          unknownRequests: 0,
          activeRequests: 0,
        },
        breakdown: [],
        history: [],
        recent: [],
        totalsComplete: true,
      });
    }
    if (path === "/api/providers" || path === "/api/providers/health")
      return sendJson(response, []);
    const match = /^\/api\/sessions\/([^/]+)\/(close|snapshot|history|user-questions)$/.exec(path);
    const id = match?.[1];
    const operation = match?.[2];
    if (id && sessions.has(id)) {
      if (operation === "close" && request.method === "POST") {
        sessions.delete(id);
        closed.push(id);
        revision++;
        for (const other of views.values()) {
          if (other.open.includes(id))
            other.stream?.write(
              sse("status", { session: id, boot, version: ++version, status: "unavailable" }),
            );
          emit(other, ["sessions-changed"]);
        }
        response.writeHead(204).end();
        return;
      }
      if (operation === "snapshot")
        return sendJson(
          response,
          snapshot({
            sessionId: id,
            title: title(id),
            canChangeWorkingDirectory: false,
            latestLlmSelection: { ...selection, contextWindow: 100_000 },
            contextUsage: { usedTokens: 2_000, source: "measured" },
            workingTime: {
              completedMilliseconds: 60_000,
              startedAt: null,
              hasUnknownDuration: false,
            },
          }),
        );
      if (operation === "history") return sendJson(response, history(id));
      if (operation === "user-questions") return sendJson(response, []);
    }
    response.writeHead(404).end();
  }

  function emit(view: View, events: Invalidation[]) {
    view.stream?.write(events.map((event) => sse(event)).join(""));
  }

  return {
    sessions,
    closed,
    status(id: string, status: string, question = false) {
      statuses.set(id, { status, question });
      for (const view of views.values())
        if (view.open.includes(id))
          view.stream?.write(
            sse("status", {
              session: id,
              boot,
              version: ++version,
              status,
              title: title(id),
              hasPendingUserQuestion: question,
            }),
          );
    },
    disconnect(view: View) {
      view.holdConnection = true;
      view.stream?.end();
    },
    pin(id: string) {
      pinned = id;
      revision++;
      for (const view of views.values()) emit(view, ["workspace-tabs-changed"]);
    },
    emit,
    holdNextList(view: View) {
      const started = deferred();
      const released = deferred();
      releaseOnCleanup.add(released.resolve);
      view.listGate = { started: started.resolve, released: released.promise };
      return { started: started.promise, release: released.resolve };
    },
    async view(selected: string, rejectFirstList = false) {
      const key = String(views.size + 1);
      const view = new View();
      view.rejectFirstList = rejectFirstList;
      views.set(key, view);
      const page = await fixtureBrowser.newPage({ extraHTTPHeaders: { "X-Membership-View": key } });
      page.setDefaultTimeout(5_000);
      const url = new URL(`${fixturePath}#${selected}`, server.resolvedUrls!.local[0]);
      return { view, page, url: url.href };
    },
  };
}
