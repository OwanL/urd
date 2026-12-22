import { render } from "preact";
import { useState } from "preact/hooks";
import { WorkingTimeControl } from "../../../../src/chat/composer/working-time/WorkingTimeControl.tsx";
import type { SessionWorkingTime } from "../../../../src/sessions/SessionSnapshot.ts";
import { SessionClient } from "../../../../src/sessions/SessionClient.ts";
import "../../../../src/base.css";
import "../../../../src/chat/composer/composer.css";

const client = new SessionClient(new URL(window.location.href));
const withAgents = new URLSearchParams(window.location.search).has("agents");
const startedAt = new Date().toISOString();
const live: SessionWorkingTime = {
  completedMilliseconds: 940_000,
  startedAt,
  hasUnknownDuration: false,
  breakdown: {
    completed: [
      { category: "model", kind: "waitingForResponse", milliseconds: 52_000 },
      { category: "model", kind: "reasoning", milliseconds: 145_000 },
      { category: "model", kind: "generation", milliseconds: 235_000 },
      { category: "model", kind: "toolCallsAndData", milliseconds: 36_000 },
      { category: "model", kind: "historyCompaction", milliseconds: 84_000 },
      { category: "other", milliseconds: 67_000 },
      { category: "tools", kind: "bash", milliseconds: 112_000 },
      { category: "tools", kind: "browser", milliseconds: 54_000 },
      { category: "tools", kind: "read", milliseconds: 18_000 },
      { category: "tools", kind: "edit", milliseconds: 12_000 },
      { category: "tools", overlap: true, milliseconds: 12_000 },
      { category: "backgroundWait", kind: "bash", milliseconds: 63_000 },
      { category: "backgroundWait", kind: "browser", milliseconds: 32_000 },
      { category: "retryWait", kind: "retryDelay", milliseconds: 18_000 },
    ],
    active: { category: "model", kind: "generation", startedAt },
  },
};

function Fixture() {
  const [mode, setMode] = useState("live");
  const time =
    mode === "legacy" || mode === "zero"
      ? {
          startedAt: null,
          completedMilliseconds: mode === "legacy" ? 61_000 : 0,
          hasUnknownDuration: true,
        }
      : live;
  return (
    <>
      <label>
        Snapshot{" "}
        <select value={mode} onChange={(event) => setMode(event.currentTarget.value)}>
          <option>live</option>
          <option>fenced</option>
          <option>legacy</option>
          <option>zero</option>
        </select>
      </label>
      <main style={{ position: "fixed", bottom: "24px", right: "24%" }}>
        <WorkingTimeControl
          time={time}
          active
          visible
          fenced={mode === "fenced"}
          agentTimeClient={withAgents ? client : undefined}
          sessionId="root"
          busy={mode === "live"}
        />
      </main>
    </>
  );
}

render(<Fixture />, document.body);
