import {
  changeTabLayout,
  type WorkspaceTabChange,
  type WorkspaceTabLayout,
} from "../../../workspace/WorkspaceTabs.ts";
import { positionWindow, sessions, toolPayload } from "./Scenario.ts";

const connection = {
  id: "50000000-0000-0000-0000-000000000001",
  name: "OpenAI",
  route: "openAI",
  api: "openAIResponses",
  endpoint: "https://preview.invalid/v1/",
  authentication: "apiKey",
} as const;
const model = {
  id: "gpt-5.4",
  name: "GPT-5.4",
  family: "openAI",
  contextWindow: 400000,
  supportsImages: true,
  reasoningEfforts: ["none", "low", "medium", "high", "xhigh"],
  price: {
    inputPerMillion: 1.75,
    outputPerMillion: 14,
    cachedInputPerMillion: 0.175,
    source: "Preview rates",
    capturedAt: "2026-11-01T00:00:00Z",
  },
};
const selection = {
  connection,
  modelId: model.id,
  family: "openAI",
  supportsImages: true,
  contextWindow: model.contextWindow,
  reasoningEffort: "high",
};
const choice = { bucket: null, connectionId: connection.id, modelId: model.id };
const preferences = {
  workingDirectory: "/preview/urd",
  compactionTriggerTokenCount: null,
  modelChoices: {
    tools: choice,
    skills: choice,
    instructions: choice,
    title: choice,
    small: [],
    medium: [],
    large: [{ connectionId: connection.id, modelId: model.id }],
  },
  protectedResources: { tools: [], skills: [], instructions: [] },
  subagentProviderConnectionIds: [],
  modelFavorites: [],
  hiddenModels: [],
  maxSubagentDepth: 3,
  ui: { alwaysAnimate: false, attentionSounds: false },
};
const json = (value: unknown, status = 200) =>
  new Response(JSON.stringify(value), {
    status,
    headers: { "Content-Type": "application/json" },
  });

// Isolated in-page transport: even unknown URLs and mutations are never forwarded.
export function installPreviewServer(): void {
  if (!location.hash && sessions[0]) history.replaceState(null, "", `#${sessions[0].id}`);
  let layout: WorkspaceTabLayout = { revision: 0, tabs: sessions.map((s) => s.id), pinnedCount: 0 };
  let controller: ReadableStreamDefaultController<Uint8Array> | null = null;
  let version = 0;
  const send = (event: string, data: object) => {
    controller?.enqueue(
      new TextEncoder().encode(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`),
    );
  };
  window.fetch = async (input, init) => {
    const url = new URL(input instanceof Request ? input.url : String(input), location.href);
    const path = url.pathname;
    const method = (
      init?.method ?? (input instanceof Request ? input.method : "GET")
    ).toUpperCase();
    const body = async () => {
      const text = init?.body
        ? String(init.body)
        : input instanceof Request
          ? await input.clone().text()
          : "";
      try {
        return JSON.parse(text);
      } catch {
        return {};
      }
    };
    if (path === "/api/events" && method === "GET") {
      const signal = init?.signal ?? (input instanceof Request ? input.signal : undefined);
      let timer: ReturnType<typeof setInterval> | undefined;
      let ownController: ReadableStreamDefaultController<Uint8Array> | null = null;
      const cleanup = () => {
        if (timer !== undefined) clearInterval(timer);
        timer = undefined;
        signal?.removeEventListener("abort", abort);
        if (controller === ownController) controller = null;
      };
      const abort = () => {
        const current = ownController;
        cleanup();
        ownController = null;
        current?.close();
      };
      const stream = new ReadableStream<Uint8Array>({
        start(next) {
          ownController = next;
          controller = next;
          send("connected", { stream: "preview", boot: "preview" });
          timer = setInterval(
            () => next.enqueue(new TextEncoder().encode(": heartbeat\n\n")),
            25_000,
          );
          if (signal?.aborted) abort();
          else signal?.addEventListener("abort", abort, { once: true });
        },
        cancel() {
          cleanup();
          ownController = null;
        },
      });
      return new Response(stream, { headers: { "Content-Type": "text/event-stream" } });
    }
    if (path === "/api/events/preview" && method === "POST") {
      const registration = (await body()) as { open?: string[]; watched?: string[] };
      for (const id of registration.open ?? []) {
        const session = sessions.find((item) => item.id === id);
        if (!session) continue;
        send("status", {
          session: id,
          boot: "preview",
          version: ++version,
          status: "idle",
          title: session.title,
        });
      }
      for (const id of registration.watched ?? []) {
        if (sessions.some((session) => session.id === id))
          send("change", { session: id, boot: "preview", version: ++version });
      }
      return new Response(null, { status: 204 });
    }
    if (path === "/api/workspace/tabs") {
      if (method === "POST") {
        const change = (await body()) as WorkspaceTabChange & { revision: number };
        if (change.revision !== layout.revision) return json(layout, 409);
        layout = { ...changeTabLayout(layout, change), revision: layout.revision + 1 };
      }
      if (method === "GET" || method === "POST") return json(layout);
    }
    if (path === `/api/providers/${connection.id}/models/refresh` && method === "POST")
      return json({
        connectionId: connection.id,
        refreshedAt: "2026-11-01T00:00:00Z",
        models: [model],
      });
    if (method !== "GET") return json({ error: "Preview is read-only" }, 403);
    if (path === "/api/setup") return json({ required: false });
    if (path === "/api/preferences") return json(preferences);
    if (path === "/api/preferences/resources")
      return json({ tools: [], skills: [], instructions: [] });
    if (path === "/api/providers" || path === "/api/providers/available") return json([connection]);
    if (path === "/api/providers/health") return json([]);
    if (path === `/api/providers/${connection.id}`) return json(connection);
    if (path === `/api/providers/${connection.id}/models`)
      return json({
        connectionId: connection.id,
        refreshedAt: "2026-11-01T00:00:00Z",
        models: [model],
      });
    if (path === `/api/providers/${connection.id}/model-settings`) return json([]);
    if (path === `/api/providers/${connection.id}/credentials`)
      return json({ connectionId: connection.id, isDisconnecting: false });
    if (path === "/api/sessions")
      return json({ sessionIds: sessions.map((s) => s.id), nextCursor: null });
    if (path === "/api/sessions/snoozed")
      return json({ now: new Date().toISOString(), sessions: [] });
    if (path === "/api/usage")
      return json({
        totals: {
          costUsd: 0.42,
          requests: 8,
          estimatedRequests: 0,
          unknownRequests: 0,
          activeRequests: 0,
        },
        breakdown: [],
        history: [],
        recent: [],
      });
    if (path === "/api/usage/prompt-cache")
      return json({
        lastTurn: null,
        session: { inputTokens: 0, cachedInputTokens: 0, reportedRequests: 0, totalRequests: 0 },
        warning: null,
      });
    const match = /^\/api\/sessions\/([^/]+)\/(.+)$/.exec(path);
    const session = sessions.find((s) => s.id === match?.[1]);
    if (session && match) {
      const operation = match[2]!;
      const latest = () => positionWindow(session.id, 1);
      if (operation === "snapshot")
        return json({
          sessionId: session.id,
          historyRevision: latest().state.historyRevision,
          workingDirectory: preferences.workingDirectory,
          canChangeWorkingDirectory: false,
          admissionFenced: false,
          canContinue: false,
          canCompact: true,
          unsettledExecutionId: null,
          stopRequested: false,
          lastSettlement: null,
          latestLlmSelection: selection,
          contextUsage: {
            usedTokens: session.id === sessions[0]?.id ? 48320 : 16780,
            source: "measured",
          },
          workingTime: {
            completedMilliseconds: session.id === sessions[0]?.id ? 162000 : 47000,
            startedAt: null,
            hasUnknownDuration: false,
          },
          firstUserPreview: null,
          title: session.title,
          pruning: null,
          pendingInputs: [],
        });
      if (operation === "positions") return json(latest().state);
      if (operation === "positions/locate")
        return json(positionWindow(session.id, Number(url.searchParams.get("fraction") ?? 1)));
      const anchor = /^positions\/(?:entries|prompts)\/[^/]+\/([^/]+)$/.exec(operation);
      if (anchor) return json(positionWindow(session.id, 1, decodeURIComponent(anchor[1]!)));
      if (operation === "positions/prompts")
        return json({ state: latest().state, prompts: [], nextAfterRank: null });
      if (operation === "history") {
        const window = positionWindow(session.id, 1, url.searchParams.get("entryId") ?? undefined);
        return json({
          sessionId: session.id,
          historyRevision: window.state.historyRevision,
          entries: window.entries.map((entry) => entry.descriptor),
          toolLabels: window.toolLabels,
          hasBefore: window.hasBefore,
          hasAfter: window.hasAfter,
          settlements: window.settlements,
        });
      }
      const tool = /^tool-calls\/[^/]+\/([^/]+)$/.exec(operation);
      if (tool) return json(toolPayload(session.id, decodeURIComponent(tool[1]!)));
      if (operation === "user-questions" || operation === "subagents/live") return json([]);
      if (operation === "not-sent") return json({ inputs: [], nextCursor: null });
      if (operation === "activity") return json(null);
    }
    return json({ error: "Not available in preview" }, 404);
  };
}
