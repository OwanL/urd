import type { TranscriptEntryRef } from "./Messages.ts";
import { isCounter, type TranscriptPosition } from "./TranscriptProtocol.ts";

// Keep saved reading positions from the earlier builds; the stored shape is unchanged.
// Keep reading positions saved by the v4 preview.
const positionKey = "urd.projected-transcript.position.v1.";
export const followLatest: TranscriptPosition = {
  target: null,
  viewportOffset: 0,
  followsLatest: true,
};

export function readTranscriptPosition(session: string): TranscriptPosition {
  try {
    const key = positionKey + session;
    const raw = sessionStorage.getItem(key);
    if (!raw) return followLatest;
    const position: unknown = raw.length <= 2_048 ? JSON.parse(raw) : null;
    if (isPosition(position)) return position;
    sessionStorage.removeItem(key);
  } catch {
    // This reading position is optional. An unavailable browser store is not a history failure.
  }
  return followLatest;
}

export function saveTranscriptPosition(session: string, position: TranscriptPosition): void {
  try {
    sessionStorage.setItem(positionKey + session, JSON.stringify(position));
  } catch {
    // The mounted page can still keep reading the current position.
  }
}

export function forgetTranscriptPosition(session: string): void {
  try {
    sessionStorage.removeItem(positionKey + session);
  } catch {
    // Closing a chat does not depend on storage for optional reading state.
  }
}

function isPosition(value: unknown): value is TranscriptPosition {
  if (typeof value !== "object" || value === null) return false;
  const position = value as Partial<TranscriptPosition>;
  const target = position.target;
  return (
    typeof position.followsLatest === "boolean" &&
    Number.isFinite(position.viewportOffset) &&
    (target === null ||
      (typeof target === "object" &&
        target.kind === "anchor" &&
        isCounter(target.utf8Offset) &&
        (target.before === undefined || typeof target.before === "boolean") &&
        isEntry(target.entry)))
  );
}

function isEntry(value: unknown): value is TranscriptEntryRef {
  if (typeof value !== "object" || value === null) return false;
  const entry = value as Partial<TranscriptEntryRef>;
  const id = (key: unknown) =>
    typeof key === "string" && /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/iu.test(key);
  return (
    id(entry.entryId) &&
    id(entry.executionId) &&
    isCounter(entry.historyRevision) &&
    ["user", "text", "tool", "toolCompletion", "compaction"].some((kind) => kind === entry.kind)
  );
}
