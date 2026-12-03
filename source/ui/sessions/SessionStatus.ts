export const sessionStatusLabels: Readonly<Record<string, string>> = {
  running: "Running",
  waiting: "Waiting for tools",
  compacting: "Compacting",
  paused: "Paused",
  idle: "Idle",
  failed: "Failed",
  fenced: "New messages blocked",
  "needs-attention": "Needs recovery",
  "faulted-can-close": "Run ended without a saved result",
  unavailable: "Session unavailable",
  "updates-paused": "Updates paused",
};

export function isBusySessionStatus(status: string | undefined): boolean {
  return status === "running" || status === "waiting" || status === "compacting";
}
