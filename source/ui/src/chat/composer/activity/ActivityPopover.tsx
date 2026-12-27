import type { RefObject } from "preact";
import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { DetailSkeleton } from "../../../controls/DetailSkeleton.tsx";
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
      growFromAnchor
      autoFocus={false}
      followAnchorTabOrder
      onClose={onClose}
      onPointerEnter={onPointerEnter}
      onPointerLeave={onPointerLeave}
    >
      <ActivityContent
        client={client}
        rootId={rootId}
        executionId={executionId}
        fallback={props.fallback}
        backgroundTools={props.backgroundTools}
        allowStop={props.allowStop}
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
  "client" | "rootId" | "executionId" | "fallback" | "backgroundTools" | "allowStop"
> {
  stops: RefObject<StopStates>;
  stopStates: StopStates;
  stopError: string | null;
  onSnapshot: (node: ActivityNode | null, beforeRead: StopStates) => void;
  onStop: (node: ActivityNode, call: ActivityCall) => void;
}

function ActivityContent({
  client,
  rootId,
  executionId,
  fallback,
  backgroundTools,
  allowStop,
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

  // If a poll removes the focused button, don't target another stop action.
  const hadFocus = content.current?.contains(document.activeElement);
  useLayoutEffect(() => {
    if (hadFocus && document.activeElement === document.body)
      content.current?.focus({ preventScroll: true });
  });

  return (
    <div class="activity-content" ref={content} tabIndex={-1}>
      <div class="activity-heading">Activity</div>
      {hasActivity && node ? (
        <ActivityRows
          node={node}
          now={now}
          stopStates={stopStates}
          canStop={canStop}
          onStop={onStop}
        />
      ) : (
        <>
          {canRead && !failed && node === undefined ? (
            <DetailSkeleton class="activity-note" label="Loading activity" />
          ) : (
            <div class="activity-note">
              {!canRead ? fallback : failed ? "Activity unavailable." : "No running activity."}
            </div>
          )}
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
