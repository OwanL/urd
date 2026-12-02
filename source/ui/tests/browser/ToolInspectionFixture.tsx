import { render } from "preact";
import { useState } from "preact/hooks";
import { ToolInspection } from "../../chat/transcript/tool-calls/ToolInspection.tsx";
import { SessionClient } from "../../sessions/SessionClient.ts";

const client = new SessionClient(new URL(location.href));
const identity = {
  id: 1,
  requestId: "tool-request",
  callId: "tool-call",
  historyRevision: 7,
  payloadFinished: true,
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
            kind: "inspection",
            anchor: document.body,
            returned: true,
            label: "Tool inspection",
            pinned: true,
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
          copyState="idle"
          onPointerEnter={() => {}}
          onPointerLeave={() => {}}
          onCopy={() => {}}
        />
      )}
    </>
  );
}

render(<Fixture />, document.body);
