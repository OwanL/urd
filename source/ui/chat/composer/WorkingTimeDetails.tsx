import { useEffect, useState } from "preact/hooks";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { SessionWorkingTime } from "../../sessions/SessionSnapshot.ts";
import { formatWorkingTime } from "./SessionWorkingTime.ts";
import {
  formatWorkingTimeDetail,
  formatWorkingTimeRow,
  workingTimeGroups,
} from "./WorkingTimePresentation.ts";
import type { WorkingTimeGroup } from "./WorkingTimePresentation.ts";

type AgentTime =
  | { state: "loading" | "error" }
  | { state: "ready"; time: SessionWorkingTime | null };

function TimeDistribution({ rows }: { rows: readonly WorkingTimeGroup[] }) {
  if (!rows.length) return null;
  return (
    <div class="working-time-strip" aria-hidden="true">
      {rows.map(({ key, color, milliseconds }) => (
        <span key={key} style={{ flexGrow: milliseconds, backgroundColor: color }} />
      ))}
    </div>
  );
}

function TimeHeading({ title, value }: { title: string; value: string }) {
  return (
    <header class="detail-card-heading">
      <h2 class="detail-card-title">{title}</h2>
      <span class="detail-card-total">{value}</span>
    </header>
  );
}

function TimeSection({
  title,
  value,
  groups,
  incomplete,
}: {
  title: string;
  value: string;
  groups: readonly WorkingTimeGroup[];
  incomplete: boolean;
}) {
  return (
    <section class="working-time-section">
      <TimeHeading title={title} value={value} />
      <TimeDistribution rows={groups} />
      <ul class="working-time-categories">
        {groups.map((group) => {
          const content = (
            <>
              <span
                class="working-time-swatch"
                style={{ backgroundColor: group.color }}
                aria-hidden="true"
              />
              <span>{group.label}</span>
              <span class="working-time-value">{formatWorkingTimeRow(group.milliseconds)}</span>
            </>
          );
          const hasDetails = group.parts.length > 0 || group.note;
          return (
            <li key={group.key}>
              {hasDetails ? (
                <details class="working-time-category">
                  <summary class="working-time-category-summary">
                    <span class="working-time-row">{content}</span>
                  </summary>
                  {group.parts.length > 0 && (
                    <dl class="working-time-parts">
                      {group.parts.map((part) => (
                        <div key={part.key}>
                          <dt>{part.label}</dt>
                          <dd>{formatWorkingTimeDetail(part.milliseconds)}</dd>
                        </div>
                      ))}
                    </dl>
                  )}
                  {group.note && <p class="working-time-note">{group.note}</p>}
                </details>
              ) : (
                <div class="working-time-row">{content}</div>
              )}
            </li>
          );
        })}
      </ul>
      {incomplete ? (
        <p class="working-time-note">Interrupted work has unknown duration.</p>
      ) : groups.length === 0 ? (
        <p class="working-time-note">No time recorded yet.</p>
      ) : null}
    </section>
  );
}

export function WorkingTimeDetails({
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
    const currentClient = client;
    const currentSessionId = sessionId;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    async function read() {
      try {
        const result = await currentClient.getAgentTime(currentSessionId, controller.signal);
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

  const groups = workingTimeGroups(time, total, !fenced);
  const otherTime = agentTime.state === "ready" ? agentTime.time : null;
  const agentGroups = otherTime
    ? workingTimeGroups(otherTime, otherTime.completedMilliseconds, false)
    : [];
  return (
    <div class="working-time-summary">
      <TimeSection
        title={otherTime ? "Wall time" : "Working time"}
        value={value}
        groups={groups}
        incomplete={incomplete}
      />
      {agentTime.state === "error" && (
        <p class="working-time-note" role="status">
          Agent time unavailable.
        </p>
      )}
      {otherTime && (
        <div class="working-time-agent-section">
          <TimeSection
            title="Agent time"
            value={`${otherTime.hasUnknownDuration ? "≥" : ""}${formatWorkingTime(otherTime.completedMilliseconds)}`}
            groups={agentGroups}
            incomplete={otherTime.hasUnknownDuration}
          />
          <p class="working-time-note">Subagents only. Concurrent work counts for each agent.</p>
        </div>
      )}
    </div>
  );
}
