import { RequestError } from "../../../http/RequestError.ts";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { TranscriptPositionWindow } from "../../../sessions/transcript/Messages.ts";
import { entryKey, type PositionedRow } from "./TranscriptRows.ts";

// Missing entries outside the bounded window need their own position read. A failed
// read is not evidence of removal, and an obsolete read must not change selection.
export async function checkRetainedRows(
  client: Pick<SessionClient, "getEntryPosition">,
  sessionId: string,
  window: TranscriptPositionWindow,
  rows: Iterable<PositionedRow>,
  signal: AbortSignal,
  remove: (key: string) => void,
): Promise<void> {
  const present = new Set(window.entries.map(({ descriptor }) => entryKey(descriptor.entry)));
  const checked = new Set<string>();
  for (const row of rows) {
    const entry = row.descriptor.entry;
    const key = entryKey(entry);
    if (present.has(key) || checked.has(key)) continue;
    checked.add(key);
    if (entry.historyRevision !== window.state.historyRevision) {
      if (!signal.aborted) remove(key);
      continue;
    }
    try {
      await client.getEntryPosition(sessionId, entry, signal);
    } catch (error) {
      if (!signal.aborted && error instanceof RequestError && error.status === 404) remove(key);
    }
    if (signal.aborted) return;
  }
}
