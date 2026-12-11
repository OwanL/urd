import type { IncomingMessage, ServerResponse } from "node:http";
import { json } from "node:stream/consumers";
import type { TestContext } from "node:test";
import { chromium, type Browser } from "playwright";
import { createServer } from "vite";
import { isBusySessionStatus } from "../../sessions/SessionStatus.ts";
import {
  changeTabLayout,
  orderedWorkspaceTabs,
  type WorkspaceTabLayout,
} from "../../workspace/WorkspaceTabs.ts";
import type { TranscriptEntryDescriptor } from "../../sessions/transcript/Messages.ts";
import type {
  TranscriptClear,
  TranscriptWatch,
} from "../../sessions/transcript/TranscriptProtocol.ts";
import { firstExecutionId, selection, snapshot } from "../workspace/WorkspaceCommandsFixture.ts";

export const registrationLimit = 128;
const pageSize = 60;
const boot = "membership-fixture";
const fixturePath = "/workspace-membership-test";
export const chatId = (number: number) =>
  `10000000-0000-0000-0000-${String(number).padStart(12, "0")}`;
type Invalidation = "sessions-changed" | "workspace-tabs-changed";

function sse(event: string, data: object = {}) {
  return `event: ${event}\ndata: ${JSON.stringify(data)}\n\n`;
}

class View {
  stream: ServerResponse | null = null;
  connections = 0;
  open: string[] = [];
  listReads = 0;
  metrics: string[] = [];
  holdConnection = false;
  rejectFirstList = false;
  listGate: { started: () => void; released: Promise<void> } | null = null;
}

type MetricsOptions = { startedAt?: string; estimated?: boolean };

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

function transcriptEntries(session: string, historyRevision: number): TranscriptEntryDescriptor[] {
  if (session !== chatId(1)) return [];
  return Array.from({ length: 40 }, (_, index) => ({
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
  }));
}

export async function startMembershipHost(t: TestContext, initialSessions: string[]) {
  const sessions = new Set(initialSessions);
  const views = new Map<string, View>();
  const releaseOnCleanup = new Set<() => void>();
  const closed: string[] = [];
  const statuses = new Map<string, { status: string; question: boolean }>();
  const titles = new Map<string, string>();
  const title = (id: string) => titles.get(id) ?? `Chat ${Number(id.slice(-12))}`;
  const heldMetrics = new Set<string>();
  let version = 0;
  let layout: WorkspaceTabLayout = { revision: 0, tabs: initialSessions, pinnedCount: 0 };
  function currentLayout() {
    return {
      ...layout,
      tabs: orderedWorkspaceTabs([...sessions], layout),
      pinnedCount: layout.tabs.slice(0, layout.pinnedCount).filter((id) => sessions.has(id)).length,
    };
  }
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
    if (
      path === `/api/events/${boot}-${view.connections}/transcript` &&
      request.method === "POST"
    ) {
      const watch = (await json(request)) as TranscriptWatch | TranscriptClear;
      if ("session" in watch && sessions.has(watch.session)) {
        const snapshot = sessionSnapshot(watch.session);
        const { historyRevision } = snapshot;
        const entries = transcriptEntries(watch.session, historyRevision);
        view.stream?.write(
          sse("transcriptSnapshot", {
            session: watch.session,
            requestId: watch.requestId,
            epoch: watch.requestId,
            historyRevision,
            formatterVersion: 10,
            sequence: 1,
            watermark: "1",
            snapshot,
            snapshotVersion: 1,
            questionsVersion: 0,
            target: watch.target,
            window: {
              state: {
                sessionId: watch.session,
                historyRevision,
                positionVersion: 0,
                entryCount: entries.length,
                totalWeight: entries.length,
              },
              formatterVersion: 10,
              blockCount: entries.length,
              blocks: entries.map((entry, entryOrder) => ({
                id: entry.entry.entryId,
                contentStamp: "1",
                entryOrder,
                kind: "compaction",
              })),
              rows: entries.map((entry, entryOrder) => ({
                entryOrder,
                entry,
                toolLabel: null,
                child: null,
                fold: null,
                managedImages: [],
              })),
              hasBefore: false,
              hasAfter: false,
            },
          }),
        );
      }
      response.writeHead(204).end();
      return;
    }
    if (path === `/api/events/${boot}-${view.connections}` && request.method === "POST") {
      const { open, metrics = [] } = (await json(request)) as {
        open: string[];
        metrics?: string[];
      };
      if (open.length > registrationLimit) {
        response.writeHead(400).end();
        return;
      }
      view.open = open;
      view.metrics = metrics;
      for (const session of open) writeStatus(view, session);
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
    if (path === "/api/workspace/tabs" && request.method === "GET")
      return sendJson(response, currentLayout());
    if (path === "/api/sessions/snoozed")
      return sendJson(response, { now: new Date().toISOString(), sessions: [] });
    if (path === "/api/preferences") return sendJson(response, null);
    if (path === "/api/usage") {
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
    const match = /^\/api\/sessions\/([^/]+)\/(close|snapshot|user-questions|prompt-queue)$/.exec(
      path,
    );
    const id = match?.[1];
    const operation = match?.[2];
    if (id && sessions.has(id)) {
      if (operation === "close" && request.method === "POST") {
        sessions.delete(id);
        closed.push(id);
        layout = { ...layout, revision: layout.revision + 1 };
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
      if (operation === "snapshot") return sendJson(response, sessionSnapshot(id));
      if (operation === "user-questions") return sendJson(response, []);
      if (operation === "prompt-queue" && request.method === "GET")
        return sendJson(response, { sessionId: id, held: false, entries: [] });
    }
    response.writeHead(404).end();
  }

  function sessionSnapshot(id: string) {
    return snapshot({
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
    });
  }

  function writeStatus(view: View, session: string) {
    const activity = statuses.get(session);
    const status = sessions.has(session) ? (activity?.status ?? "idle") : "unavailable";
    const question = activity?.question ?? false;
    const metrics =
      !question &&
      !heldMetrics.has(session) &&
      view.metrics.includes(session) &&
      ["running", "waiting", "compacting"].includes(status)
        ? metricsFrame(session, 1.23)
        : "";
    view.stream?.write(
      sse("status", {
        session,
        boot,
        version: ++version,
        status,
        hasPendingUserQuestion: question,
        title: title(session),
      }) + metrics,
    );
  }

  function metricsFrame(session: string, costUsd: number, options: MetricsOptions = {}) {
    return sse("session-metrics", {
      session,
      boot,
      metrics: {
        admissionFenced: false,
        workingTime: {
          completedMilliseconds: 60_000,
          startedAt: options.startedAt ?? null,
          hasUnknownDuration: false,
        },
        contextUsage: { usedTokens: 2_000, source: "measured" },
        contextWindow: 100_000,
      },
      usage: {
        totals: {
          costUsd,
          requests: 1,
          estimatedRequests: options.estimated ? 1 : 0,
          unknownRequests: 0,
          activeRequests: 0,
        },
        totalsComplete: true,
      },
      snapshotFailed: false,
      usageFailed: false,
    });
  }

  function emit(view: View, events: Invalidation[]) {
    view.stream?.write(events.map((event) => sse(event)).join(""));
  }

  return {
    sessions,
    closed,
    status(id: string, status: string, question = false) {
      const previous = statuses.get(id);
      if (
        status === "idle" &&
        !question &&
        !previous?.question &&
        isBusySessionStatus(previous?.status)
      ) {
        const current = currentLayout();
        if (current.tabs.indexOf(id) >= current.pinnedCount) {
          const next = changeTabLayout(current, { sessionId: id, beforeId: null });
          if (next !== current) {
            layout = { ...next, revision: current.revision + 1 };
            for (const view of views.values())
              view.stream?.write(
                sse("workspace-tab-returned", { sessionId: id, revision: layout.revision }),
              );
          }
        }
      }
      statuses.set(id, { status, question });
      for (const view of views.values()) if (view.open.includes(id)) writeStatus(view, id);
    },
    retitle(id: string, name: string) {
      titles.set(id, name);
      for (const view of views.values()) if (view.open.includes(id)) writeStatus(view, id);
    },
    holdMetrics(id: string) {
      heldMetrics.add(id);
    },
    pushMetrics(id: string, costUsd: number, options?: MetricsOptions) {
      heldMetrics.delete(id);
      for (const view of views.values())
        if (view.metrics.includes(id)) view.stream?.write(metricsFrame(id, costUsd, options));
    },
    disconnect(view: View) {
      view.holdConnection = true;
      view.stream?.end();
    },
    pin(id: string | null) {
      const current = currentLayout();
      const tabs =
        id && sessions.has(id) ? [id, ...current.tabs.filter((tab) => tab !== id)] : current.tabs;
      layout = {
        revision: current.revision + 1,
        tabs,
        pinnedCount: id && sessions.has(id) ? 1 : 0,
      };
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
