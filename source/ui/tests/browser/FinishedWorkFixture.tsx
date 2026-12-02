import { render } from "preact";
import { useEffect, useState } from "preact/hooks";
import "../../base.css";
import { applyMotionPreference } from "../../preferences/MotionPreference.ts";
import { VirtualTranscript } from "../../chat/transcript/VirtualTranscript.tsx";
import type { TranscriptDisplay } from "../../chat/transcript/TranscriptDisplay.ts";
import { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";

const sessionId = "finished-work-fixture";
const executionId = "execution-work";
const count = 180;
const weight = 600;
const size = 40;
const requests: string[] = [];
const bodies: string[] = [];
const first: TranscriptEntryRef = {
  executionId,
  entryId: "tool-0",
  kind: "tool",
  historyRevision: 1,
};

function descriptor(index: number) {
  const entry: TranscriptEntryRef =
    index === -1
      ? { executionId, entryId: "prompt", kind: "user", historyRevision: 1 }
      : index === count
        ? { executionId, entryId: "answer", kind: "text", historyRevision: 1 }
        : index === 1
          ? { executionId, entryId: "reasoning", kind: "text", historyRevision: 1 }
          : { ...first, entryId: `tool-${index}` };
  const cursor = {
    message: {
      executionId,
      messageId: entry.entryId,
      role: index === -1 ? "user" : "assistant",
      historyRevision: 1,
    },
    segmentIndex: 0,
    utf8Offset: 0,
  };
  return {
    entry,
    createdAt: null,
    text:
      index === -1 || index === 1 || index === count
        ? { from: cursor, availableThrough: cursor, isClosed: true, finalOutputCommitted: true }
        : null,
    tool:
      index >= 0 && index < count && index !== 1
        ? {
            requestId: `request-${index}`,
            callId: `call-${index}`,
            name: "read",
            started: true,
            interrupted: false,
            background: false,
            batchedWithPrevious: false,
            batchedWithNext: false,
            outcome: "completed",
            isClosed: true,
            startedAt: null,
            endedAt: null,
          }
        : null,
  };
}

function positionWindow(url: URL) {
  const open = (url.searchParams.get("openWork") ?? "").split(",").includes(executionId);
  const indices = open
    ? [-1, ...Array.from({ length: count }, (_, i) => i), count]
    : [-1, 0, count];
  const fraction = Number(url.searchParams.get("fraction") ?? 1);
  const entryId = decodeURIComponent(url.pathname.split("/").at(-1) ?? "");
  const found = indices.findIndex((index) => descriptor(index).entry.entryId === entryId);
  const rank =
    found >= 0 ? found : Math.min(indices.length - 1, Math.floor(fraction * indices.length));
  const start = Math.max(0, Math.min(indices.length - size, rank - Math.floor(size / 2)));
  const entries = indices.slice(start, start + size).map((index, offset) => {
    const value = descriptor(index);
    const current = start + offset;
    return {
      descriptor: value,
      position: { ...value.entry, rank: current, prefixWeight: current * weight, weight },
      ...(index >= 0 && index < count
        ? { work: { executionId, first: index === 0, firstEntry: first, workingMs: 12000 } }
        : {}),
    };
  });
  return {
    state: {
      sessionId,
      historyRevision: 1,
      positionVersion: 1,
      entryCount: indices.length,
      totalWeight: indices.length * weight,
    },
    workVersion: 1,
    target: entries[rank - start]?.position ?? null,
    entries,
    toolLabels: Object.fromEntries(
      indices
        .filter((index) => index >= 0 && index < count)
        .map((index) => [
          `request-${index}/call-${index}`,
          { icon: "read", title: `Read file ${index}`, detail: null, path: null },
        ]),
    ),
    hasBefore: start > 0,
    hasAfter: start + size < indices.length,
    settlements: [],
  };
}

const fixture = { requests, bodies, failNextPosition: false };
const originalFetch = window.fetch.bind(window);
window.fetch = async (input, init) => {
  const url = new URL(input instanceof Request ? input.url : String(input), location.href);
  if (!url.pathname.startsWith("/api/sessions/")) return originalFetch(input, init);
  requests.push(url.pathname + url.search);
  if (url.pathname.includes("/positions/")) {
    if (fixture.failNextPosition) {
      fixture.failNextPosition = false;
      return new Response("Fixture position failure", { status: 500 });
    }
    return Response.json(positionWindow(url));
  }
  if (url.pathname.includes("/tool-calls/"))
    return Response.json({
      input: "Fixture inspection input",
      output: "Fixture inspection output",
      truncated: false,
      projectionFinal: true,
      inputTokens: null,
      outputTokens: null,
    });
  return new Response("Unexpected fixture request", { status: 404 });
};

const client = new SessionClient(new URL(location.href));
const display = {
  MessageBody: ({ entry }: { entry: TranscriptEntryRef }) => {
    useEffect(() => {
      bodies.push(entry.entryId);
    }, [entry.entryId]);
    return (
      <div data-body={entry.entryId}>
        {entry.entryId === "answer"
          ? "Final answer"
          : entry.entryId === "reasoning"
            ? "Work reasoning"
            : "User prompt"}
      </div>
    );
  },
} as unknown as TranscriptDisplay;

function Fixture() {
  const [mounted, setMounted] = useState(true);
  return (
    <>
      <button onClick={() => setMounted(!mounted)}>
        {mounted ? "Evict chat" : "Remount chat"}
      </button>
      <div style={{ display: "flex", height: "calc(100% - 35px)" }}>
        {mounted && (
          <VirtualTranscript
            sessionId={sessionId}
            streamId={null}
            historyRevision={1}
            notice={null}
            transcriptRemoval={null}
            visible
            client={client}
            display={display}
            navigation={undefined}
            onNavigationChange={() => {}}
          />
        )}
      </div>
    </>
  );
}

Object.assign(window, { finishedWorkFixture: fixture });
applyMotionPreference(false);
render(<Fixture />, document.body);
