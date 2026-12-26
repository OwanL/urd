import { render } from "preact";
import { useState } from "preact/hooks";
import { ToolInspection } from "../../../../../src/chat/transcript/tool-calls/inspection/ToolInspection.tsx";
import { SessionClient } from "../../../../../src/sessions/SessionClient.ts";
import "../../../../../src/base.css";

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
              output: "bash#1 completed:\nElapsed time: 66.2s\nOutput:\nPreview body",
              outputBodyOffset: "bash#1 completed:\nElapsed time: 66.2s\nOutput:\n".length,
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

render(<Fixture />, document.body);
