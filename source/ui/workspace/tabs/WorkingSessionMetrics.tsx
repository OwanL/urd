import { useEffect, useState } from "preact/hooks";
import type { WorkingSessionMetricsStore } from "../WorkingSessionMetricsStore.ts";
import { workingSessionMetrics } from "./WorkingSessionMetricsPresentation.ts";
import { sessionStatusLabels } from "../../sessions/SessionStatus.ts";

const clockListeners = new Set<(now: number) => void>();
let clockTimer: ReturnType<typeof setInterval> | undefined;

function updateClock() {
  if (document.hidden) {
    clearInterval(clockTimer);
    clockTimer = undefined;
    return;
  }
  for (const update of clockListeners) update(Date.now());
  clockTimer ??= setInterval(() => {
    for (const update of clockListeners) update(Date.now());
  }, 1_000);
}

function subscribeClock(listener: (now: number) => void): () => void {
  clockListeners.add(listener);
  if (clockListeners.size === 1) document.addEventListener("visibilitychange", updateClock);
  updateClock();
  return () => {
    clockListeners.delete(listener);
    if (!clockListeners.size) {
      clearInterval(clockTimer);
      clockTimer = undefined;
      document.removeEventListener("visibilitychange", updateClock);
    }
  };
}

export function WorkingSessionMetrics({
  sessionId,
  status,
  store,
}: {
  sessionId: string;
  status?: string | undefined;
  store?: WorkingSessionMetricsStore | undefined;
}) {
  const [, setRevision] = useState(0);
  const [now, setNow] = useState(Date.now);
  useEffect(() => {
    if (!store) return;
    const unsubscribe = store.subscribe(sessionId, () => setRevision((revision) => revision + 1));
    setRevision((revision) => revision + 1);
    return unsubscribe;
  }, [store, sessionId]);
  const value = store?.get(sessionId) ?? null;
  const snapshot = value?.metrics ?? null;
  const time = snapshot?.workingTime;
  useEffect(() => {
    if (!time?.startedAt || snapshot?.admissionFenced || value?.snapshotFailed) return;
    return subscribeClock(setNow);
  }, [time?.startedAt, snapshot?.admissionFenced, value?.snapshotFailed]);

  const usage = value?.usage ?? null;
  const {
    duration,
    incompleteTime,
    cost,
    partialCost,
    estimatedCost,
    activeCost,
    context,
    contextValue,
  } = workingSessionMetrics(snapshot, usage, now);
  const timeValue = time ? duration : value?.snapshotFailed ? "Unavailable" : "—";
  const costValue = usage ? cost : value?.usageFailed ? "Unavailable" : "—";
  const shownContext = snapshot ? contextValue : value?.snapshotFailed ? "Unavailable" : "—";
  return (
    <span class="working-session-metrics">
      {status && <span>{sessionStatusLabels[status] ?? status}</span>}
      {(time || value?.snapshotFailed) && (
        <span
          aria-label={`Working time: ${timeValue}${incompleteTime ? ", incomplete" : ""}${value?.snapshotFailed && time ? ", stale" : ""}`}
        >
          {timeValue}
          {value?.snapshotFailed && time ? " · stale" : ""}
        </span>
      )}
      {(usage || value?.usageFailed) && (
        <span
          aria-label={`Session API-equivalent cost: ${costValue}${partialCost ? ", incomplete" : ""}${estimatedCost ? ", includes estimates" : ""}${activeCost ? ", active requests" : ""}${value?.usageFailed && usage ? ", stale" : ""}`}
        >
          {costValue}
          {partialCost && cost !== "—" ? " · partial" : ""}
          {estimatedCost && cost !== "—" ? " · estimated" : ""}
          {value?.usageFailed && usage ? " · stale" : ""}
        </span>
      )}
      {(snapshot || value?.snapshotFailed) && (
        <span
          aria-label={`Context: ${shownContext}${context?.source === "lastMeasured" ? ", last measured" : context?.source === "estimated" ? ", estimated" : ""}${value?.snapshotFailed && snapshot ? ", stale" : ""}`}
        >
          {shownContext}
          {context?.source === "lastMeasured" ? " · last measured" : ""}
          {value?.snapshotFailed && snapshot ? " · stale" : ""}
        </span>
      )}
    </span>
  );
}
