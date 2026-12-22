import type { RefObject, TargetedKeyboardEvent } from "preact";
import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Popover } from "../../../controls/Popover.tsx";
import { RequestError } from "../../../http/RequestError.ts";
import type { ActivityCall, ActivityNode } from "../../../sessions/SessionActivity.ts";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { BackgroundTools } from "../../../sessions/SessionSnapshot.ts";
import { subscribeToToolRowClock } from "../../transcript/tool-calls/ToolRowClock.ts";
import {
  activityCallKey,
  activityCalls,
  ActivityRows,
  tabbableActivityCall,
  type ActivityStopState,
} from "./ActivityRows.tsx";
import "./activity.css";

interface ActivityPopoverProps {
  anchor: RefObject<HTMLButtonElement | null>;
  id: string;
  open: boolean;
  client: SessionClient | null;
  rootId: string | null;
  executionId: string | null;
  fallback: string;
  backgroundTools: BackgroundTools | null;
  allowStop: boolean;
  entry: { edge: "first" | "last" } | null;
  onClose: () => void;
  onPointerEnter: () => void;
  onPointerLeave: () => void;
}

type StopStates = ReadonlyMap<string, ActivityStopState>;
const emptyStopStates: StopStates = new Map();
const maxRememberedStops = 128; // More than one full server snapshot.

// The surface and its polling unmount on dismissal. Acknowledged stops survive reopening
// the surface for the same execution until a subsequent read observes their removal.
export function ActivityPopover(props: ActivityPopoverProps) {
  const { anchor, id, open, client, rootId, executionId, onClose, onPointerEnter, onPointerLeave } =
    props;
  const stops = useRef(emptyStopStates);
  const visibleCalls = useRef<ReadonlySet<string>>(new Set());
  const [stopStates, setStopStates] = useState(stops.current);
  const [stopError, setStopError] = useState<string | null>(null);

  useLayoutEffect(() => {
    const control = anchor.current;
    return () => {
      if (
        control?.checkVisibility() &&
        document.getElementById(id)?.contains(document.activeElement)
      )
        control.focus({ preventScroll: true });
    };
  }, [anchor, id]);

  function updateStops(next: StopStates) {
    stops.current = next;
    setStopStates(next);
  }

  function setStopState(key: string, state: ActivityStopState) {
    const next = new Map(stops.current).set(key, state);
    // A repeatedly truncated tree may never prove some old rows have settled. Keep
    // every displayed row and discard the oldest unseen states if the cache fills.
    for (const seen of next.keys()) {
      if (next.size <= maxRememberedStops) break;
      if (!visibleCalls.current.has(seen)) next.delete(seen);
    }
    updateStops(next);
  }

  async function stop(node: ActivityNode, call: ActivityCall) {
    if (!client || !rootId || !executionId || !props.allowStop) return;
    const key = activityCallKey(node, call);
    const pending = stops.current.get(key);
    if (pending && pending !== "uncertain") return;
    setStopState(key, "requesting");
    setStopError(null);
    try {
      await client.cancelActivityCall(rootId, {
        rootExecutionId: executionId,
        sessionId: node.sessionId,
        executionId: node.executionId,
        requestId: call.requestId,
        callId: call.callId,
      });
      setStopState(key, "requested");
    } catch (error) {
      const unavailable = error instanceof RequestError && error.status === 409;
      setStopState(key, unavailable ? "unavailable" : "uncertain");
      setStopError(
        unavailable
          ? "This call is no longer available to stop."
          : "Couldn’t confirm the stop request.",
      );
    }
  }

  function reconcile(node: ActivityNode | null, beforeRead: StopStates) {
    const { keys, complete } = activityCalls(node);
    visibleCalls.current = keys;
    if (!beforeRead.size) return;
    // A bounded view may omit still-running calls. Their absence alone is not a settlement.
    if (!complete) return;
    const next = new Map(stops.current);
    for (const [key, state] of beforeRead) {
      if (state !== "requesting" && next.get(key) === state && !keys.has(key)) next.delete(key);
    }
    if (next.size !== stops.current.size) updateStops(next);
  }

  if (!open) return null;
  return (
    <Popover
      anchor={anchor}
      id={id}
      class="activity-popover"
      label="Activity"
      placement="above-end"
      autoFocus={false}
      onClose={onClose}
      onPointerEnter={onPointerEnter}
      onPointerLeave={onPointerLeave}
    >
      <ActivityContent
        anchor={anchor}
        client={client}
        rootId={rootId}
        executionId={executionId}
        fallback={props.fallback}
        backgroundTools={props.backgroundTools}
        allowStop={props.allowStop}
        entry={props.entry}
        stops={stops}
        stopStates={stopStates}
        stopError={stopError}
        onSnapshot={reconcile}
        onStop={(node, call) => void stop(node, call)}
      />
    </Popover>
  );
}

interface ActivityContentProps extends Pick<
  ActivityPopoverProps,
  | "anchor"
  | "client"
  | "rootId"
  | "executionId"
  | "fallback"
  | "backgroundTools"
  | "allowStop"
  | "entry"
> {
  stops: RefObject<StopStates>;
  stopStates: StopStates;
  stopError: string | null;
  onSnapshot: (node: ActivityNode | null, beforeRead: StopStates) => void;
  onStop: (node: ActivityNode, call: ActivityCall) => void;
}

function stopButtons(element: HTMLElement) {
  return [...element.querySelectorAll<HTMLButtonElement>("[data-activity-stop]")];
}

function canStopCall(button: HTMLButtonElement) {
  return button.getAttribute("aria-disabled") === "false";
}

function focusItem(button: HTMLButtonElement) {
  button.focus({ preventScroll: true });
  const surface = button.closest(".activity-popover");
  if (!surface) return;
  const row =
    button.closest(".activity-row")?.getBoundingClientRect() ?? button.getBoundingClientRect();
  const bounds = surface.getBoundingClientRect();
  if (row.top < bounds.top) surface.scrollTop -= bounds.top - row.top;
  else if (row.bottom > bounds.bottom) surface.scrollTop += row.bottom - bounds.bottom;
}

function ActivityContent({
  anchor,
  client,
  rootId,
  executionId,
  fallback,
  backgroundTools,
  allowStop,
  entry,
  stops,
  stopStates,
  stopError,
  onSnapshot,
  onStop,
}: ActivityContentProps) {
  const [node, setNode] = useState<ActivityNode | null | undefined>(undefined);
  const [failed, setFailed] = useState(false);
  const [now, setNow] = useState(Date.now);
  const content = useRef<HTMLDivElement>(null);
  const [focusedCall, setFocusedCall] = useState<string>();
  const handledEntry = useRef<typeof entry>(null);
  const snapshot = useRef(onSnapshot);
  snapshot.current = onSnapshot;
  const canRead = !!(client && rootId && executionId);
  const canStop = canRead && !failed && allowStop;

  useLayoutEffect(() => {
    setNode(undefined);
    setFailed(false);
    if (!client || !rootId || !executionId) return;
    const lifetime = new AbortController();
    let timer: number | undefined;
    const read = async () => {
      const beforeRead = stops.current;
      try {
        const value = await client.getActivity(
          rootId,
          executionId,
          AbortSignal.any([lifetime.signal, AbortSignal.timeout(5_000)]),
        );
        if (lifetime.signal.aborted) return;
        if (value && (value.sessionId !== rootId || value.executionId !== executionId))
          throw new TypeError("Activity belongs to a different execution.");
        snapshot.current(value, beforeRead);
        setNode(value);
        setFailed(false);
      } catch {
        if (!lifetime.signal.aborted) setFailed(true);
      } finally {
        if (!lifetime.signal.aborted) timer = window.setTimeout(() => void read(), 1_000);
      }
    };
    void read();
    return () => {
      lifetime.abort();
      window.clearTimeout(timer);
    };
  }, [client, rootId, executionId, stops]);

  const hasActivity = Boolean(node?.phase || node?.calls.length || node?.additionalCount);
  useEffect(() => {
    if (hasActivity) return subscribeToToolRowClock(setNow);
  }, [hasActivity]);

  const tabKey = canStop ? tabbableActivityCall(node, stopStates, focusedCall) : undefined;
  useLayoutEffect(() => {
    const element = content.current;
    if (!element) return;
    if (entry && handledEntry.current !== entry) {
      const focused = document.activeElement;
      if (focused !== anchor.current && focused !== element) return;
      const buttons = stopButtons(element).filter(canStopCall);
      const next = entry.edge === "first" ? buttons[0] : buttons.at(-1);
      if (next) {
        handledEntry.current = entry;
        focusItem(next);
      } else if (focused !== element) element.focus({ preventScroll: true });
      return;
    }
    if (!focusedCall || document.activeElement !== document.body) return;
    const buttons = stopButtons(element);
    if (buttons.some((button) => button.dataset.activityStop === focusedCall)) return;
    const first = buttons.find(canStopCall);
    if (first) focusItem(first);
    else {
      setFocusedCall(undefined);
      element.focus({ preventScroll: true });
    }
  }, [anchor, entry, focusedCall, node, tabKey]);

  function navigate(event: TargetedKeyboardEvent<HTMLDivElement>) {
    const { key, currentTarget } = event;
    if (key !== "ArrowDown" && key !== "ArrowUp" && key !== "Home" && key !== "End") return;
    event.preventDefault();
    const buttons = stopButtons(currentTarget);
    if (key === "ArrowUp" || key === "End") buttons.reverse();
    const start =
      key === "Home" || key === "End"
        ? 0
        : buttons.findIndex((button) => button === document.activeElement) + 1;
    const next = buttons.slice(start).find(canStopCall) ?? buttons.find(canStopCall);
    if (next) focusItem(next);
  }

  return (
    <div class="activity-content" ref={content} tabIndex={-1} onKeyDown={navigate}>
      <div class="activity-heading">Activity</div>
      {hasActivity && node ? (
        <ActivityRows
          node={node}
          now={now}
          stopStates={stopStates}
          tabKey={tabKey}
          canStop={canStop}
          onFocusCall={setFocusedCall}
          onStop={onStop}
        />
      ) : (
        <>
          <div class="activity-note">
            {!canRead
              ? fallback
              : failed
                ? "Activity unavailable."
                : node === undefined
                  ? "Loading…"
                  : "No running activity."}
          </div>
          {(!canRead || failed) && backgroundTools && (
            <ul class="activity-list activity-fallback-tools">
              {backgroundTools.names.map((name, index) => (
                <li key={index}>{name}</li>
              ))}
              {backgroundTools.additionalCount > 0 && (
                <li>{backgroundTools.additionalCount} more</li>
              )}
            </ul>
          )}
        </>
      )}
      {hasActivity && failed && <div class="activity-note">Activity unavailable.</div>}
      {stopError && (
        <div class="activity-note" role="alert">
          {stopError}
        </div>
      )}
    </div>
  );
}
