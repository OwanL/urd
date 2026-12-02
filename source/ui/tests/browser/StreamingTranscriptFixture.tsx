import { render } from "preact";
import { Workspace } from "../../workspace/Workspace.tsx";
import { encodeWorkspace } from "../../workspace/WorkspaceState.ts";
import { ProviderClient } from "../../providers/ProviderClient.ts";
import type { TranscriptDisplay } from "../../chat/transcript/TranscriptDisplay.ts";
import type {
  MessageContentCursor,
  TranscriptPositionWindow,
} from "../../sessions/transcript/Messages.ts";
import type { UserQuestion } from "../../sessions/inputs/UserQuestion.ts";
import {
  firstExecutionId,
  fixture,
  sessionId,
  snapshot,
} from "../workspace/WorkspaceCommandsFixture.ts";
import "../../base.css";

const encoder = new TextEncoder();
const reads = { snapshots: 0, questions: 0, positions: 0 };
const source = { throughSegment: 1, weight: 300, positionVersion: 20, historyRevision: 7 };
const entryId = "assistant-reply";
let stream: ReadableStreamDefaultController<Uint8Array>;
let streamNumber = 0;
let version = 1;
let structureVersion = 1;
let snapshotVersion = 1;
let questionsVersion = 0;
let pending: UserQuestion[] = [];
let queued = false;
let closed = false;
let failPosition = false;
let failColdSnapshot: (() => void) | undefined;
let holdPosition: (() => void) | null = null;
let releasePosition: (() => void) | null = null;
let workingMilliseconds = 61_000;

function send(event: string, data: object) {
  stream.enqueue(encoder.encode(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`));
}
function notice(tailExtent: object | null = null) {
  send("change", {
    session: sessionId,
    boot: "boot",
    version,
    structureVersion,
    snapshotVersion,
    questionsVersion,
    tailExtent,
  });
}
function positionWindow(): TranscriptPositionWindow {
  const { throughSegment, weight, positionVersion, historyRevision } = source;
  const entry = { executionId: firstExecutionId, entryId, kind: "text", historyRevision } as const;
  const from: MessageContentCursor = {
    message: {
      executionId: firstExecutionId,
      messageId: entryId,
      role: "assistant",
      historyRevision,
    },
    segmentIndex: 0,
    utf8Offset: 0,
  };
  const position = { ...entry, weight, rank: 0, prefixWeight: 0 };
  return {
    state: { sessionId, historyRevision, positionVersion, entryCount: 1, totalWeight: weight },
    target: position,
    entries: [
      {
        position,
        descriptor: {
          entry,
          createdAt: null,
          tool: null,
          text: {
            from,
            availableThrough: { ...from, segmentIndex: throughSegment },
            isClosed: closed,
            finalOutputCommitted: closed,
          },
        },
      },
    ],
    toolLabels: {},
    hasBefore: false,
    hasAfter: false,
    settlements: [],
  };
}

const fetchFromServer = window.fetch.bind(window);
window.fetch = async (input, init) => {
  const url = new URL(String(input), location.href);
  const path = url.pathname;
  if (path === "/api/events") {
    const body = new ReadableStream<Uint8Array>({
      start(controller) {
        stream = controller;
        send("connected", { stream: `fixture-${++streamNumber}`, boot: "boot" });
      },
    });
    return new Response(body, { headers: { "Content-Type": "text/event-stream" } });
  }
  if (path === `/api/events/fixture-${streamNumber}`) {
    send("status", {
      session: sessionId,
      boot: "boot",
      version,
      status: closed ? "idle" : "running",
      hasPendingUserQuestion: pending.length > 0,
      title: "Streaming test",
    });
    notice();
    return new Response(null, { status: 204 });
  }
  if (path === "/api/workspace/tabs")
    return Response.json({ revision: 0, tabs: [sessionId], pinnedCount: 0 });
  if (path === "/api/sessions") return Response.json({ sessionIds: [sessionId], nextCursor: null });
  if (path === "/api/sessions/snoozed")
    return Response.json({ now: new Date().toISOString(), sessions: [] });
  if (path === "/api/providers") return Response.json([]);
  if (path === "/api/preferences") return Response.json(null);
  if (path === `/api/sessions/${sessionId}/snapshot`) {
    reads.snapshots++;
    if (reads.snapshots === 1 && location.search === "?cold") {
      await new Promise<void>((resolve) => {
        failColdSnapshot = resolve;
      });
      return new Response(null, { status: 503 });
    }
    return Response.json(
      snapshot({
        historyRevision: source.historyRevision,
        canChangeWorkingDirectory: false,
        workingTime: {
          completedMilliseconds: workingMilliseconds,
          startedAt: null,
          hasUnknownDuration: false,
        },
        unsettledExecutionId: closed ? null : firstExecutionId,
        pendingInputs: queued
          ? [
              {
                submissionId: "queued",
                preview: "Next message",
                canRemove: false,
                isClaimed: false,
              },
            ]
          : [],
      }),
    );
  }
  if (path === `/api/sessions/${sessionId}/user-questions`) {
    reads.questions++;
    return Response.json(pending);
  }
  if (path === `/api/sessions/${sessionId}/positions/locate`) {
    reads.positions++;
    if (failPosition) return new Response(null, { status: 503 });
    if (Number(url.searchParams.get("expectedHistoryRevision")) !== source.historyRevision)
      return new Response(null, { status: 409 });
    const result = positionWindow();
    if (holdPosition) {
      holdPosition();
      holdPosition = null;
      await new Promise<void>((resolve) => {
        releasePosition = resolve;
      });
    }
    return Response.json(result);
  }
  return fetchFromServer(input, init);
};

const streaming = {
  reads,
  failColdSnapshot: () => failColdSnapshot?.(),
  updateWorkingTime(milliseconds: number) {
    workingMilliseconds = milliseconds;
    snapshotVersion = ++version;
    notice();
  },
  extend(throughSegment: number, weight: number, unexpectedIdentity = false) {
    source.positionVersion += throughSegment - source.throughSegment;
    source.throughSegment = throughSegment;
    source.weight = weight;
    version++;
    notice({
      throughSegment,
      weight,
      executionId: firstExecutionId,
      entryId: unexpectedIdentity ? "unexpected" : entryId,
      historyRevision: source.historyRevision,
    });
  },
  queue() {
    queued = true;
    snapshotVersion = structureVersion = ++version;
    notice();
  },
  ask(ids: string[]) {
    pending = ids.map((id) => ({
      id,
      question: `${id}?`,
      askingSessionId: sessionId,
      answers: ["Yes", "No"],
      context: null,
      sourceTitle: null,
      background: true,
    }));
    questionsVersion = snapshotVersion = structureVersion = ++version;
    notice();
  },
  settleAndEdit() {
    queued = false;
    closed = true;
    source.throughSegment = 1;
    source.historyRevision++;
    source.positionVersion++;
    snapshotVersion = structureVersion = ++version;
    notice();
  },
  reconnect() {
    stream.close();
  },
  failReads(fail: boolean) {
    failPosition = fail;
  },
  holdNextPosition() {
    return new Promise<void>((resolve) => {
      holdPosition = resolve;
    });
  },
  releasePosition() {
    releasePosition?.();
  },
};

declare global {
  interface Window {
    streamingTranscript: typeof streaming;
  }
}
window.streamingTranscript = streaming;
const workspace = fixture().read();
workspace.chats[sessionId]!.knownExecutionId = firstExecutionId;
sessionStorage.setItem("urd.workspace.v1", encodeWorkspace(workspace));
const display = {
  retainedPieces: 256,
  retainedTabs: 3,
  MessageBody: ({ text, entry }) => (
    <div class="message message-assistant">
      Revision {entry.historyRevision} · Segment {text.availableThrough.segmentIndex} ·{" "}
      {text.isClosed ? "closed" : "open"}
    </div>
  ),
} satisfies Pick<TranscriptDisplay, "retainedPieces" | "retainedTabs" | "MessageBody">;
render(
  <Workspace
    providerClient={new ProviderClient(new URL(location.href))}
    transcript={display as TranscriptDisplay}
  />,
  document.body,
);
