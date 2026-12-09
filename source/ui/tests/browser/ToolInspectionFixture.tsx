import { render } from "preact";
import { useState } from "preact/hooks";
import { TranscriptViewport } from "../../chat/transcript/TranscriptViewport.tsx";
import type { TranscriptWindow } from "../../sessions/transcript/TranscriptProtocol.ts";
import { ToolInspection } from "../../chat/transcript/tool-calls/ToolInspection.tsx";
import { SessionClient } from "../../sessions/SessionClient.ts";
import "../../base.css";

const client = new SessionClient(new URL(location.href));
const identity = {
  id: 1,
  returned: true,
  requestId: "tool-request",
  callId: "tool-call",
  historyRevision: 7,
  payloadFinished: true,
  resultStamp: "completed",
};

function Fixture() {
  const [open, setOpen] = useState(true);
  return (
    <>
      <button type="button" onClick={() => setOpen(!open)}>
        {open ? "Close inspection" : "Open inspection"}
      </button>
      {open && (
        <ToolInspection
          client={client}
          sessionId="session"
          active={{
            ...identity,
            anchor: document.body,
            returned: true,
            label: "Tool inspection",
            iconName: "terminal",
            toolName: "bash",
            target: null,
            status: "completed",
            elapsedMs: null,
            touchOpen: false,
            focusOpen: false,
          }}
          shownPreview={{
            ...identity,
            state: "ready",
            transcript: {
              input: "{}",
              output: "Output prefix",
              truncated: true,
              projectionFinal: true,
              inputTokens: 1,
              outputTokens: null,
            },
          }}
          onFocusIn={() => {}}
          onFocusOut={() => {}}
        />
      )}
    </>
  );
}

type LifecycleState = {
  status: "pending" | "running" | "completed";
  active: boolean;
  folded: boolean;
  historyRevision: number;
  formatterVersion: number;
};

declare global {
  interface Window {
    setInspectionLifecycle: (change: Partial<LifecycleState>) => void;
  }
}

function LifecycleFixture() {
  const [state, setState] = useState<LifecycleState>({
    status: "pending",
    active: true,
    folded: false,
    historyRevision: 7,
    formatterVersion: 10,
  });
  window.setInspectionLifecycle = (change) => setState((current) => ({ ...current, ...change }));
  const { status, active, folded, historyRevision, formatterVersion } = state;
  const count = folded ? 0 : 1;
  const finished = status === "completed";
  const transcript: TranscriptWindow = {
    state: {
      sessionId: "session",
      historyRevision,
      positionVersion: status === "pending" ? 1 : status === "running" ? 2 : 3,
      entryCount: count,
      totalWeight: count,
    },
    formatterVersion,
    blocks: folded ? [] : [{ id: "bash", contentStamp: status, entryOrder: 0, kind: "tool" }],
    rows: folded
      ? []
      : [
          {
            entryOrder: 0,
            entry: {
              entry: { executionId: "execution", entryId: "bash", kind: "tool", historyRevision },
              createdAt: null,
              text: null,
              tool: {
                requestId: identity.requestId,
                callId: identity.callId,
                name: "bash",
                started: status !== "pending",
                interrupted: false,
                background: false,
                batchedWithPrevious: false,
                batchedWithNext: false,
                outcome: finished ? "completed" : null,
                isClosed: finished,
                startedAt: null,
                endedAt: null,
              },
            },
            child: null,
            fold: null,
            managedImages: [],
            toolLabel: { icon: "terminal", title: "printf ready", detail: null, path: null },
          },
        ],
    hasAfter: false,
    hasBefore: false,
    anchor: null,
    beforeCursor: null,
    afterCursor: null,
  };
  return (
    <div style={{ paddingTop: 580 }}>
      <style>{".transcript-viewport { height: 120px; }"}</style>
      <TranscriptViewport
        client={client}
        sessionId="session"
        active={active}
        window={transcript}
        target={{ kind: "tail" }}
        position={undefined}
        onPositionChange={() => {}}
        onSeek={() => {}}
        onApplied={() => {}}
        validateViewport={() => true}
        onIncomplete={() => {}}
      />
    </div>
  );
}

render(location.search ? <LifecycleFixture /> : <Fixture />, document.body);
