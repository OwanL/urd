import type {
  TranscriptPositionWindow,
  TranscriptTailExtent,
} from "../../../sessions/transcript/Messages.ts";
import { sameEntry } from "./TranscriptRows.ts";

// The caller must first reconcile the extent's structural notice. An identical result
// needs no work, and null asks the caller to recover with a bounded position read.
export function extendTranscriptTail(
  window: TranscriptPositionWindow,
  extent: TranscriptTailExtent,
): TranscriptPositionWindow | null {
  const { state } = window;
  if (extent.historyRevision < state.historyRevision) return window;
  if (extent.historyRevision !== state.historyRevision) return null;
  // A tail-only change never moves a historical window's rows or source anchors.
  if (window.hasAfter) return window;
  const tail = window.entries.at(-1);
  const text = tail?.descriptor.text;
  if (
    !tail ||
    !text ||
    tail.position.kind !== "text" ||
    tail.position.executionId !== extent.executionId ||
    tail.position.entryId !== extent.entryId ||
    tail.position.rank !== state.entryCount - 1 ||
    tail.position.prefixWeight + tail.position.weight !== state.totalWeight
  )
    return null;

  // An HTTP read can already include this event (or later events).
  const segments = extent.throughSegment - text.availableThrough.segmentIndex;
  const bytes = extent.weight - tail.position.weight;
  if (segments < 0 || (segments === 0 && bytes === 0)) return window;
  const positionVersion = state.positionVersion + segments;
  const totalWeight = state.totalWeight + bytes;
  if (
    segments <= 0 ||
    bytes < segments ||
    text.availableThrough.utf8Offset !== 0 ||
    text.isClosed ||
    text.finalOutputCommitted ||
    !Number.isSafeInteger(positionVersion) ||
    !Number.isSafeInteger(totalWeight)
  )
    return null;

  // Each committed nonempty continuation adds a segment and advances positionVersion
  // once. Absolute cursor and weight include any coalesced intermediate appends.
  const position = { ...tail.position, weight: extent.weight };
  const descriptor = {
    ...tail.descriptor,
    text: {
      ...text,
      availableThrough: { ...text.availableThrough, segmentIndex: extent.throughSegment },
    },
  };
  return {
    ...window,
    state: { ...state, positionVersion, totalWeight },
    target: window.target && sameEntry(window.target, position) ? position : window.target,
    entries: [...window.entries.slice(0, -1), { descriptor, position }],
  };
}
