import { render } from "preact";
import { useState } from "preact/hooks";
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
            pinned: false,
            focusOpen: false,
          }}
          onFocusIn={() => {}}
          onFocusOut={() => {}}
        />
      )}
    </>
  );
}

render(<Fixture />, document.body);
