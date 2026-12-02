// Page-local choices outlive virtual rows and evicted chats, but never a reload.
const sessions = new Map<string, { revision: number; open: readonly string[] }>();
const closed: readonly string[] = [];

export function expandedWork(sessionId: string, revision: number): readonly string[] {
  const session = sessions.get(sessionId);
  if (session?.revision === revision) return session.open;
  sessions.delete(sessionId);
  return closed;
}

export function toggleExpandedWork(sessionId: string, revision: number, executionId: string): void {
  const open = expandedWork(sessionId, revision);
  const next = open.includes(executionId)
    ? open.filter((id) => id !== executionId)
    : [...open, executionId];
  setExpandedWork(sessionId, revision, next);
}

export function setExpandedWork(
  sessionId: string,
  revision: number,
  open: readonly string[],
): void {
  if (open.length) sessions.set(sessionId, { revision, open });
  else sessions.delete(sessionId);
}

export function forgetExpandedWork(sessionId: string): void {
  sessions.delete(sessionId);
}
