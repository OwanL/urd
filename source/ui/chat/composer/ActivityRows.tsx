import { Icon, type IconName } from "../../controls/Icon.tsx";
import type { ActivityCall, ActivityNode, ActivityPhase } from "../../sessions/SessionActivity.ts";
import { formatWorkingTime } from "./SessionWorkingTime.ts";

export type ActivityStopState = "requesting" | "requested" | "unavailable" | "uncertain";

export function activityCallKey(node: ActivityNode, call: ActivityCall): string {
  return JSON.stringify([node.sessionId, node.executionId, call.requestId, call.callId]);
}

export function activityCalls(node: ActivityNode | null | undefined) {
  const keys = new Set<string>();
  let complete = true;
  function visit(branch: ActivityNode) {
    if (branch.additionalCount) complete = false;
    for (const call of branch.calls) {
      keys.add(activityCallKey(branch, call));
      if (call.agent) visit(call.agent);
    }
  }
  if (node) visit(node);
  return { keys, complete };
}

function callIcon(call: ActivityCall): IconName {
  if (call.agent || ["subagent", "subagent_silent"].includes(call.name)) return "subagents";
  if (call.name === "bash") return "terminal";
  if (call.name === "ask_user") return "ask";
  return "tool";
}

function formatActivityDuration(milliseconds: number) {
  if (milliseconds >= 86_400_000) return `${Math.floor(milliseconds / 86_400_000)}d`;
  if (milliseconds >= 3_600_000) return `${Math.floor(milliseconds / 3_600_000)}h`;
  return formatWorkingTime(milliseconds);
}

function formatElapsed(start: string | null | undefined, now: number) {
  const timestamp = Date.parse(start ?? "");
  return Number.isFinite(timestamp) ? formatActivityDuration(now - timestamp) : "";
}

function PhaseRow({ phase, now }: { phase: ActivityPhase; now: number }) {
  const retry = Date.parse(phase.retryAt ?? "");
  const time = Number.isFinite(retry)
    ? retry > now
      ? `in ${formatActivityDuration(Math.ceil((retry - now) / 1_000) * 1_000)}`
      : ""
    : formatElapsed(phase.startedAt, now);
  return (
    <li>
      <div class="activity-row">
        <span class="activity-kind">
          <Icon name={Number.isFinite(retry) ? "refresh" : "list"} />
        </span>
        <span class="activity-label" title={phase.label}>
          <span class="activity-call-title">{phase.label}</span>
        </span>
        <span class="activity-time">{time}</span>
      </div>
    </li>
  );
}

interface ActivityRowsProps {
  node: ActivityNode;
  nested?: boolean;
  now: number;
  stopStates: ReadonlyMap<string, ActivityStopState>;
  tabKey: string | undefined;
  canStop: boolean;
  onFocusCall: (key: string) => void;
  onStop: (node: ActivityNode, call: ActivityCall) => void;
}

export function ActivityRows({ node, nested, ...props }: ActivityRowsProps) {
  return (
    <ul class={nested ? "activity-list activity-branch" : "activity-list"}>
      {node.phase && <PhaseRow phase={node.phase} now={props.now} />}
      {node.calls.map((call) => {
        const key = activityCallKey(node, call);
        const label = call.agent?.title?.trim() || call.label?.trim();
        const title = label && label !== call.name ? `${call.name} · ${label}` : call.name;
        const state = props.stopStates.get(key);
        const stopping = call.stopping || state === "requesting" || state === "requested";
        const disabled =
          !props.canStop || call.canCancel === false || stopping || state === "unavailable";
        return (
          <li key={key}>
            <div class="activity-row" data-stoppable={!disabled}>
              <span class="activity-leading">
                <span class="activity-kind">
                  <Icon name={callIcon(call)} />
                </span>
                {(call.canCancel !== false || (stopping && state !== undefined)) && (
                  <button
                    type="button"
                    class="activity-stop"
                    data-activity-stop={key}
                    aria-label={`Stop ${label || call.name}`}
                    aria-disabled={disabled}
                    tabIndex={key === props.tabKey ? 0 : -1}
                    onFocus={() => props.onFocusCall(key)}
                    onKeyDown={(event) => {
                      if (event.repeat && (event.key === " " || event.key === "Enter"))
                        event.preventDefault();
                    }}
                    onClick={() => {
                      if (!disabled) props.onStop(node, call);
                    }}
                  >
                    <Icon name="stop" />
                  </button>
                )}
              </span>
              <span class="activity-label" title={title}>
                <span class="activity-call-title">
                  {label && label !== call.name ? (
                    <>
                      <span class="activity-tool-name">{call.name} · </span>
                      {label}
                    </>
                  ) : (
                    call.name
                  )}
                </span>
                {stopping && (
                  <span class="activity-call-status" role="status">
                    Stopping…
                  </span>
                )}
              </span>
              {call.isBackground && (
                <span
                  class="activity-background"
                  role="img"
                  aria-label="Background call"
                  title="Background call"
                >
                  <Icon name="background" />
                </span>
              )}
              <span class="activity-time">{formatElapsed(call.startedAt, props.now)}</span>
            </div>
            {call.agent && <ActivityRows {...props} node={call.agent} nested />}
          </li>
        );
      })}
      {Boolean(node.additionalCount) && <li class="activity-note">+{node.additionalCount} more</li>}
    </ul>
  );
}

export function tabbableActivityCall(
  node: ActivityNode | null | undefined,
  stopStates: ReadonlyMap<string, ActivityStopState>,
  preferred: string | undefined,
): string | undefined {
  let first: string | undefined;
  function findPreferred(branch: ActivityNode): boolean {
    for (const call of branch.calls) {
      const key = activityCallKey(branch, call);
      const state = stopStates.get(key);
      if (
        call.canCancel !== false &&
        !call.stopping &&
        (state === undefined || state === "uncertain")
      ) {
        first ??= key;
        if (preferred === undefined || key === preferred) return true;
      }
      if (call.agent && findPreferred(call.agent)) return true;
    }
    return false;
  }
  return node && findPreferred(node) ? (preferred ?? first) : first;
}
