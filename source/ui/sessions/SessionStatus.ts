export function isBusySessionStatus(status: string | undefined): boolean {
  return status === "running" || status === "waiting" || status === "compacting";
}
