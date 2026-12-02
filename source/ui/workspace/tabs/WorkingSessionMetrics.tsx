import { useEffect, useState } from "preact/hooks";
import { SessionClient } from "../../sessions/SessionClient.ts";
import type { SessionSnapshot } from "../../sessions/SessionSnapshot.ts";
import { UsageClient } from "../../usage/UsageClient.ts";
import type { UsageSummary } from "../../usage/Usage.ts";
import { workingSessionMetrics } from "./WorkingSessionMetricsPresentation.ts";

interface Metrics {
  snapshot: SessionSnapshot | null;
  usage: UsageSummary | null;
  snapshotFailed: boolean;
  usageFailed: boolean;
}

interface Entry {
  id: string;
  listeners: Set<(metrics: Metrics) => void>;
  metrics: Metrics;
  controller: AbortController | null;
  queued: boolean;
}

const entries = new Map<string, Entry>();
const queue: Entry[] = [];
const maxReads = 4;
let reads = 0;
let refreshTimer: ReturnType<typeof setInterval> | undefined;
const clockListeners = new Set<(now: number) => void>();
let clockTimer: ReturnType<typeof setInterval> | undefined;

function subscribeClock(listener: (now: number) => void): () => void {
  clockListeners.add(listener);
  listener(Date.now());
  clockTimer ??= setInterval(() => {
    if (!document.hidden) for (const update of clockListeners) update(Date.now());
  }, 1_000);
  return () => {
    clockListeners.delete(listener);
    if (!clockListeners.size) {
      clearInterval(clockTimer);
      clockTimer = undefined;
    }
  };
}

function enqueue(entry: Entry) {
  if (entry.queued || entry.controller || document.hidden) return;
  entry.queued = true;
  queue.push(entry);
  drain();
}

function drain() {
  while (reads < maxReads && queue.length) {
    const entry = queue.shift()!;
    entry.queued = false;
    if (!entry.listeners.size || document.hidden) continue;
    reads++;
    const controller = new AbortController();
    entry.controller = controller;
    void read(entry, controller).finally(() => {
      if (entry.controller === controller) entry.controller = null;
      reads--;
      if (controller.signal.aborted && entry.listeners.size && !document.hidden) enqueue(entry);
      drain();
    });
  }
}

async function read(entry: Entry, controller: AbortController) {
  const origin = new URL(window.location.href);
  const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(15_000)]);
  const snapshotClient = new SessionClient(origin);
  const usageClient = new UsageClient(origin);
  const [snapshot, usage] = await Promise.allSettled([
    snapshotClient.getSnapshot(entry.id, signal),
    usageClient.getSummary({ sessionId: entry.id, detail: false }, signal),
  ]);
  if (controller.signal.aborted || !entry.listeners.size) return;
  const validSnapshot = snapshot.status === "fulfilled" && snapshot.value.sessionId === entry.id;
  entry.metrics = {
    snapshot: validSnapshot ? snapshot.value : entry.metrics.snapshot,
    usage: usage.status === "fulfilled" ? usage.value : entry.metrics.usage,
    snapshotFailed: !validSnapshot,
    usageFailed: usage.status === "rejected",
  };
  for (const listener of entry.listeners) listener(entry.metrics);
}

function refresh() {
  if (document.hidden) {
    for (const entry of entries.values()) entry.controller?.abort();
    return;
  }
  for (const entry of entries.values()) enqueue(entry);
}

function subscribe(id: string, listener: (metrics: Metrics) => void): () => void {
  let entry = entries.get(id);
  if (!entry) {
    entry = {
      id,
      listeners: new Set(),
      metrics: { snapshot: null, usage: null, snapshotFailed: false, usageFailed: false },
      controller: null,
      queued: false,
    };
    entries.set(id, entry);
  }
  entry.listeners.add(listener);
  listener(entry.metrics);
  enqueue(entry);
  if (refreshTimer === undefined) {
    refreshTimer = setInterval(refresh, 15_000);
    document.addEventListener("visibilitychange", refresh);
  }
  const subscribed = entry;
  return () => {
    subscribed.listeners.delete(listener);
    if (!subscribed.listeners.size) {
      subscribed.controller?.abort();
      entries.delete(id);
      const index = queue.indexOf(subscribed);
      if (index >= 0) queue.splice(index, 1);
      subscribed.queued = false;
    }
    if (!entries.size) {
      clearInterval(refreshTimer);
      refreshTimer = undefined;
      document.removeEventListener("visibilitychange", refresh);
    }
  };
}

export function WorkingSessionMetrics({ sessionId }: { sessionId: string }) {
  const [state, setState] = useState<{ id: string; metrics: Metrics } | null>(null);
  const [now, setNow] = useState(Date.now);
  useEffect(
    () => subscribe(sessionId, (metrics) => setState({ id: sessionId, metrics })),
    [sessionId],
  );
  const metrics = state?.id === sessionId ? state.metrics : null;
  const snapshot = metrics?.snapshot;
  const time = snapshot?.workingTime;
  useEffect(() => {
    if (!time?.startedAt || snapshot?.admissionFenced || metrics?.snapshotFailed) return;
    return subscribeClock(setNow);
  }, [time?.startedAt, snapshot?.admissionFenced, metrics?.snapshotFailed]);

  const usage = metrics?.usage ?? null;
  const {
    duration,
    incompleteTime,
    cost,
    partialCost,
    estimatedCost,
    activeCost,
    context,
    contextValue,
  } = workingSessionMetrics(snapshot ?? null, usage, now);
  const timeValue = time
    ? duration
    : metrics?.snapshotFailed
      ? "Unavailable"
      : snapshot
        ? "—"
        : "…";
  const costValue = usage ? cost : metrics?.usageFailed ? "Unavailable" : "…";
  const shownContext = snapshot ? contextValue : metrics?.snapshotFailed ? "Unavailable" : "…";
  return (
    <span class="working-session-metrics">
      <span
        aria-label={`Working time: ${timeValue}${incompleteTime ? ", incomplete" : ""}${metrics?.snapshotFailed ? ", stale" : ""}`}
      >
        {timeValue}
        {metrics?.snapshotFailed && time ? " · stale" : ""}
      </span>
      <span
        aria-label={`Session API-equivalent cost: ${costValue}${partialCost ? ", incomplete" : ""}${estimatedCost ? ", includes estimates" : ""}${activeCost ? ", active requests" : ""}${metrics?.usageFailed ? ", stale" : ""}`}
      >
        {costValue}
        {partialCost && cost !== "—" ? " · partial" : ""}
        {estimatedCost && cost !== "—" ? " · estimated" : ""}
        {metrics?.usageFailed && usage ? " · stale" : ""}
      </span>
      <span
        aria-label={`Context: ${shownContext}${context?.source === "lastMeasured" ? ", last measured" : context?.source === "estimated" ? ", estimated" : ""}${metrics?.snapshotFailed ? ", stale" : ""}`}
      >
        {shownContext}
        {context?.source === "lastMeasured" ? " · last measured" : ""}
        {metrics?.snapshotFailed && snapshot ? " · stale" : ""}
      </span>
    </span>
  );
}
