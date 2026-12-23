import { useEffect, useState } from "preact/hooks";
import type { WorkingSessionMetricsStore } from "../../activity/WorkingSessionMetricsStore.ts";
import { workingSessionMetrics } from "./WorkingSessionMetricsPresentation.ts";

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
  store,
}: {
  sessionId: string;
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

  const metrics = workingSessionMetrics(value, now);
  return (
    <span class="working-session-metrics">
      <span aria-label={metrics.time.label} data-uncertain={metrics.time.uncertain || undefined}>
        {metrics.time.text}
      </span>
      <span aria-label={metrics.cost.label} data-uncertain={metrics.cost.uncertain || undefined}>
        {metrics.cost.text}
      </span>
    </span>
  );
}
