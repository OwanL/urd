import type { SessionMetricsValue } from "../sessions/SessionMetrics.ts";

// Values and notifications are scoped to the page's current event registration.
export class WorkingSessionMetricsStore {
  private readonly values = new Map<string, SessionMetricsValue>();
  private readonly listeners = new Map<string, Set<() => void>>();
  private readonly availabilityListeners = new Set<() => void>();

  get(sessionId: string): SessionMetricsValue | null {
    return this.values.get(sessionId) ?? null;
  }

  subscribe(sessionId: string, listener: () => void): () => void {
    let listeners = this.listeners.get(sessionId);
    if (!listeners) {
      listeners = new Set();
      this.listeners.set(sessionId, listeners);
    }
    listeners.add(listener);
    return () => {
      listeners.delete(listener);
      if (!listeners.size) this.listeners.delete(sessionId);
    };
  }

  subscribeAvailability(listener: () => void): () => void {
    this.availabilityListeners.add(listener);
    return () => {
      this.availabilityListeners.delete(listener);
    };
  }

  set(sessionId: string, value: SessionMetricsValue): void {
    const first = !this.values.has(sessionId);
    this.values.set(sessionId, value);
    this.notify(sessionId);
    if (first) this.notifyAvailability();
  }

  delete(sessionId: string): void {
    if (!this.values.delete(sessionId)) return;
    this.notify(sessionId);
    this.notifyAvailability();
  }

  retain(sessions: ReadonlySet<string>): void {
    for (const id of this.values.keys()) {
      if (sessions.has(id)) continue;
      this.delete(id);
    }
  }

  clear(): void {
    this.retain(new Set());
  }

  private notifyAvailability(): void {
    for (const listener of this.availabilityListeners) listener();
  }

  private notify(sessionId: string): void {
    for (const listener of this.listeners.get(sessionId) ?? []) listener();
  }
}
