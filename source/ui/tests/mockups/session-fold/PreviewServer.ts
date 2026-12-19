import {
  changeTabLayout,
  type WorkspaceTabChange,
  type WorkspaceTabLayout,
} from "../../../workspace/WorkspaceTabs.ts";
import { fetchFixtureSnapshot, FixtureTranscript } from "../../browser/FixtureTranscript.ts";
import type {
  MessageContentPage,
  TranscriptTextFacts,
} from "../../../sessions/transcript/Messages.ts";
import type {
  TranscriptBlock,
  TranscriptRow,
} from "../../../sessions/transcript/TranscriptProtocol.ts";
import { sessions as sampleSessions, toolPayload, type Turn } from "./Scenario.ts";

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
const usage = {
  totals: {
    costUsd: 0.42,
    requests: 8,
    estimatedRequests: 0,
    unknownRequests: 0,
    activeRequests: 0,
  },
  totalsComplete: true,
};
const json = (value: unknown, status = 200) =>
  new Response(JSON.stringify(value), {
    status,
    headers: { "Content-Type": "application/json" },
  });

// Isolated in-page transport: even unknown URLs and mutations are never forwarded.
export function installPreviewServer({ tabs }: { tabs?: typeof sampleSessions } = {}): void {
  const sessions = tabs ?? sampleSessions;
  const open = new Set(sessions.map((session) => session.id));
  if (!location.hash && sessions[0]) history.replaceState(null, "", `#${sessions[0].id}`);
  let layout: WorkspaceTabLayout = { revision: 0, tabs: sessions.map((s) => s.id), pinnedCount: 0 };
  let controller: ReadableStreamDefaultController<Uint8Array> | null = null;
  let version = 0;
  let closedToday = 0;
  const send = (event: string, data: object) => {
    controller?.enqueue(
      new TextEncoder().encode(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`),
    );
  };
  const histories = new Map(sessions.map(({ id, turns }) => [id, previewHistory(turns)]));
  const transcript = new FixtureTranscript(
    (event, frame) =>
      send(event, {
        ...frame,
        metrics: { metrics: null, usage, snapshotFailed: false, usageFailed: false },
      }),
    (id) => (open.has(id) ? fetchFixtureSnapshot(window.fetch, id) : Promise.resolve(null)),
    (id) => histories.get(id) ?? { rows: [], blocks: [] },
  );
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
    if (tabs && path === "/api/events/preview/transcript" && method === "POST")
      return transcript.register(JSON.stringify(await body()));
    const close = /^\/api\/sessions\/([^/]+)\/close$/.exec(path);
    if (tabs && close && method === "POST" && open.delete(close[1]!)) {
      const index = layout.tabs.indexOf(close[1]!);
      layout = {
        ...layout,
        tabs: layout.tabs.filter((id) => id !== close[1]),
        pinnedCount: layout.pinnedCount - (index >= 0 && index < layout.pinnedCount ? 1 : 0),
        revision: layout.revision + 1,
      };
      send("sessions-changed", {});
      return new Response(null, {
        status: 204,
        headers: {
          "X-Urd-Closed-Day": "2026-12-01",
          "X-Urd-Closed-Today": String(++closedToday),
        },
      });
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
      return json({
        sessionIds: sessions.filter((s) => open.has(s.id)).map((s) => s.id),
        nextCursor: null,
      });
    if (path === "/api/sessions/snoozed")
      return json({ now: new Date().toISOString(), sessions: [] });
    if (path === "/api/usage")
      return json({
        ...usage,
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
      if (operation === "content") {
        const prompt = histories
          .get(session.id)
          ?.prompts.get(url.searchParams.get("messageId") ?? "");
        if (prompt) return json(prompt);
      }
      if (operation === "snapshot")
        return json({
          sessionId: session.id,
          historyRevision: 1,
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
      const tool = /^tool-calls\/[^/]+\/([^/]+)$/.exec(operation);
      if (tool) return json(toolPayload(session.id, decodeURIComponent(tool[1]!)));
      if (tabs && operation === "prompt-queue") return json({ sessionId: session.id, entries: [] });
      if (operation === "user-questions" || operation === "subagents/live") return json([]);
      if (operation === "not-sent") return json({ inputs: [], nextCursor: null });
      if (operation === "activity") return json(null);
    }
    return json({ error: "Not available in preview" }, 404);
  };
}

function previewHistory(turns: readonly Turn[]) {
  const rows: TranscriptRow[] = [];
  const blocks: TranscriptBlock[] = [];
  const prompts = new Map<string, MessageContentPage>();
  const messages = turns.flatMap(({ prompt, answer }) => [
    { kind: "user" as const, text: prompt },
    { kind: "text" as const, text: answer },
  ]);
  for (const [entryOrder, { kind, text }] of messages.entries()) {
    const id = `entry-${entryOrder}`;
    const source = { start: 0, end: new TextEncoder().encode(text).length };
    // The inline editor reads the original prompt, not the rendered markdown.
    let facts: TranscriptTextFacts | null = null;
    if (kind === "user") {
      const message = {
        executionId: "preview",
        messageId: id,
        role: kind,
        historyRevision: 1,
      } as const;
      const from = { message, segmentIndex: 0, utf8Offset: 0 };
      const availableThrough = { ...from, utf8Offset: source.end };
      facts = { from, availableThrough, isClosed: true, finalOutputCommitted: false };
      prompts.set(id, { ...facts, text, next: availableThrough, hasMore: false });
    }
    rows.push({
      entryOrder,
      entry: {
        entry: { executionId: "preview", entryId: id, kind, historyRevision: 1 },
        createdAt: null,
        text: facts,
        tool: null,
      },
      toolLabel: null,
      child: null,
      fold: null,
      managedImages: [],
    });
    blocks.push({
      id,
      contentStamp: id,
      entryOrder,
      kind: "markdown",
      markdown: {
        id,
        representationVersion: 1,
        identity: { entryId: id, messageId: id, entryOrder },
        order: 0,
        kind: "markdown",
        source,
        contentStamp: id,
        geometry: { textUtf8Bytes: source.end, lineBreaks: (text.match(/\n/g) ?? []).length },
        contexts: [{ kind: "paragraph", sourceStart: 0 }],
        text: [{ context: 1, kind: "text", text, source }],
        values: [],
      },
    });
  }
  return { rows, blocks, prompts };
}
