import { useEffect, useState } from "preact/hooks";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { SessionWorkingTime } from "../../../sessions/SessionSnapshot.ts";
import { WorkingTimeDetails } from "./WorkingTimeDetails.tsx";

type AgentTime =
  | { state: "loading" | "error" }
  | { state: "ready"; time: SessionWorkingTime | null };

// Mounted only while the popover is open. The server samples active descendant phases.
export function WorkingTimePopover({
  time,
  value,
  total,
  fenced,
  incomplete,
  client,
  sessionId,
  busy,
}: {
  time: SessionWorkingTime;
  value: string;
  total: number;
  fenced: boolean;
  incomplete: boolean;
  client?: SessionClient | undefined;
  sessionId?: string | undefined;
  busy: boolean;
}) {
  const [agentTime, setAgentTime] = useState<AgentTime>({ state: "loading" });
  useEffect(() => {
    if (!client || !sessionId) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    async function read() {
      try {
        const result = await client!.getAgentTime(sessionId!, controller.signal);
        if (!controller.signal.aborted) setAgentTime({ state: "ready", time: result });
      } catch {
        if (!controller.signal.aborted) setAgentTime({ state: "error" });
      }
      if (busy && !controller.signal.aborted) timer = setTimeout(() => void read(), 1_000);
    }
    void read();
    return () => {
      controller.abort();
      clearTimeout(timer);
    };
  }, [client, sessionId, busy]);
  return (
    <WorkingTimeDetails
      time={time}
      value={value}
      total={total}
      fenced={fenced}
      incomplete={incomplete}
      agentTime={agentTime.state === "ready" ? agentTime.time : null}
      agentTimeUnavailable={agentTime.state === "error"}
    />
  );
}
