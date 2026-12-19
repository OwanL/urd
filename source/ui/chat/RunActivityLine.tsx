import { useEffect, useState } from "preact/hooks";
import type { ActivityPhase } from "../sessions/SessionActivity.ts";
import { formatLiveDuration } from "./LiveDuration.ts";
import { subscribeToToolRowClock } from "./transcript/tool-calls/ToolRowClock.ts";
import "./run-activity.css";

export function RunActivityLine({ phase }: { phase: ActivityPhase }) {
  const [now, setNow] = useState(Date.now);
  const start = Date.parse(phase.startedAt ?? "");
  useEffect(() => {
    if (Number.isFinite(start)) return subscribeToToolRowClock(setNow);
  }, [start]);
  const elapsed = now - start;
  return (
    <span class="run-activity">
      <span class="activity-dot" aria-hidden="true" />
      <span class="run-activity-label">{phase.label}</span>
      {elapsed >= 3_000 && (
        <span class="run-activity-time" role="timer" aria-live="off">
          {formatLiveDuration(elapsed)}
        </span>
      )}
    </span>
  );
}
