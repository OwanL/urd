import { useEffect, useState } from "preact/hooks";
import { HoverPopover } from "../../../controls/HoverPopover.tsx";
import type { SessionWorkingTime } from "../../../sessions/SessionSnapshot.ts";
import { formatWorkingTime, workingMilliseconds } from "../../../sessions/SessionWorkingTime.ts";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import { WorkingTimePopover } from "./WorkingTimePopover.tsx";
import "./working-time.css";

export function WorkingTimeControl({
  time,
  active,
  fenced,
  visible,
  agentTimeClient,
  sessionId,
  busy = false,
}: {
  time: SessionWorkingTime | null;
  active: boolean;
  fenced: boolean;
  visible: boolean;
  agentTimeClient?: SessionClient | undefined;
  sessionId?: string | undefined;
  busy?: boolean;
}) {
  const [now, setNow] = useState(Date.now);
  const startedAt = time?.startedAt;
  useEffect(() => {
    if (!visible || !active || !startedAt || fenced) return;
    setNow(Date.now());
    const timer = setInterval(() => setNow(Date.now()), 1_000);
    return () => clearInterval(timer);
  }, [visible, active, startedAt, fenced]);

  const incomplete = Boolean(time?.hasUnknownDuration || (fenced && startedAt));
  if (!time || (!startedAt && time.completedMilliseconds === 0 && !incomplete)) return null;
  const total = fenced ? time.completedMilliseconds : workingMilliseconds(time, now);
  const duration = formatWorkingTime(total);
  const value = incomplete ? `≥${duration}` : duration;
  return (
    <div class="session-indicator-item" data-accounting-item="time">
      <span class="session-indicator-name" aria-hidden="true">
        Time
      </span>
      <HoverPopover
        label={`Agent working time: ${duration}${incomplete ? ", incomplete" : ""}`}
        surfaceLabel="Working time breakdown"
        class="session-indicator working-time-control"
        surfaceClass="working-time-popover detail-card detail-card-text"
        placement="above-end"
        enabled={visible}
        content={
          <WorkingTimePopover
            client={agentTimeClient}
            sessionId={sessionId}
            busy={busy}
            time={time}
            value={value}
            total={total}
            fenced={fenced}
            incomplete={incomplete}
          />
        }
      >
        {value}
      </HoverPopover>
    </div>
  );
}
